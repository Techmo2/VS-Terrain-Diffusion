using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using VSTerrainDiffusion.Api;
using VSTerrainDiffusion.Core;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Algernon's Watersheds as a river input source: its streams, drawn for the model so the terrain has
/// valleys where they run, at the levels Watersheds lays their beds at.
///
/// <para><b>How the two are kept from waiting on each other.</b> Watersheds routes by the ground's heights,
/// and here the ground waits on Watersheds' streams. So while its streams are drawn, Watersheds routes
/// over a surface that exists before any terrain does - the roughened coarse map,
/// <see cref="RoutingSurface"/> - and <see cref="WatershedsCompat"/> answers every height question its
/// network building asks from it. Only when a chunk is built are its heights the model's.</para>
///
/// <para><b>What is drawn.</b> Each pixel whose centre column is in a stream's bed (bed alpha at least
/// <see cref="BedThreshold"/>) is marked as river water, its width measured by the canvas. Its level is
/// the bed Watersheds intends there: the routing surface's height less the stream's carve
/// (<c>heightDisplacementFromStream</c>), in the model's metres. Where Rivers runs, the routing surface is
/// first brought down into its valley, as Watersheds lays its network out against
/// (<see cref="WatershedsCompat.NetworkGroundY"/>), so a tributary is drawn coming down to the river.
/// The model brings its valley floor to that. A bed is narrower than the model's pixels, so the floor is
/// flat across it; at chunk build <see cref="WatershedsCompat"/> cuts the bed into that floor and, wherever
/// the model did not get down to it, brings the ground down to the bed with walls of bounded slope
/// (<see cref="WatershedsBedValleys"/>, from the same bed pixels: <see cref="BedsInChunk"/>).</para>
///
/// <para><b>What is not said.</b> Watersheds' streams are many but not every valley real terrain has, so
/// the drawing covers a corridor around them (<see cref="RiverCanvas.DefaultCorridorPixels"/>) and leaves
/// the rest to the model.</para>
///
/// <para><b>Through the game's pauses.</b> The pause menu, an autosave, a chunk peek and
/// <c>/wgen regen</c> all pause world generation, and Watersheds then stops advancing its chunks for any
/// thread not building a chunk column. A drawing caught in one lost its streams, and the tile made from it
/// was stored without its valleys for good. Each chunk is therefore drawn marked as chunk generation's
/// work (<see cref="WatershedsStreams.AsColumnWork"/>), which it is: the chunks are built from it.</para>
///
/// <para><b>Cost.</b> Drawing a window advances every Watersheds chunk under it (and its margin, 54 x 54
/// chunks at the default scale) to where its streams are known, which is the routing Watersheds would do
/// for those chunks anyway, only earlier, and asks it for the streams at every pixel's centre. The chunks
/// are worked on in parallel.</para>
///
/// <para><b>Each chunk once.</b> The model's windows overlap by half each way, so every pixel lies in four
/// of them. What a pixel gets depends only on its own column (pixel centres lie on the world's fixed
/// pixel grid, whichever window they are drawn for), so each chunk's bed pixels are found once and kept
/// (<see cref="_beds"/>), and the windows over it paint them from there: a quarter of the questions to
/// Watersheds, and of the allocation and lock traffic they cost it (profile 2026-12-19: drawing had been the
/// largest source of both in a game with Watersheds). Kept only when Watersheds reads through the game's
/// pauses (<see cref="WatershedsStreams.ReadsThroughPauses"/>): otherwise a chunk read during a pause can
/// come back without its streams, and that must not be kept.</para>
/// </summary>
internal sealed class WatershedsRiverSource : IRiverInputSource, IReportsDrawingStatus
{
    /// <summary>The id it registers under.</summary>
    public const string SourceId = "watersheds";

    /// <summary>Blocks per Watersheds small chunk (a game chunk).</summary>
    private const int ChunkBlocks = 32;

    /// <summary>
    /// The least bed alpha drawn as water: the stream's bed, where its water runs, rather than its banks.
    /// A half, so a bed a pixel wide is drawn where its middle crosses a pixel's centre.
    /// </summary>
    private const float BedThreshold = 0.5f;

    /// <summary>
    /// The least bed alpha found and kept (<see cref="BedsInChunk"/>): the bed's whole width but its very
    /// edge (bed alpha falls as 1 - (d / radius)^2 across it), so a bed only a few blocks wide still crosses
    /// a pixel centre every pixel or so along its length, and the valleys built down to it
    /// (<see cref="WatershedsBedValleys"/>) have no gaps to leave dams in. Only those at
    /// <see cref="BedThreshold"/> or more are drawn.
    /// </summary>
    private const float KeptBedThreshold = 0.1f;

    /// <summary>
    /// The version of how the streams are drawn, part of <see cref="Identity"/>: bumped when the drawing
    /// changes, so stored tiles are regenerated.
    /// </summary>
    private const string DrawingVersion = "watersheds1";

    /// <summary>Chunks worked on at once while drawing: Watersheds' own routing runs on further threads.</summary>
    private static readonly int Parallelism = Math.Max(1, Environment.ProcessorCount / 2);

    /// <summary>
    /// Chunks per generation of <see cref="_beds"/>: 32768 chunks, some 11 windows' worth at the default
    /// scale, so a chunk is kept until the windows around it are drawn. Most chunks have no bed and share
    /// one empty array, so this is a few megabytes.
    /// </summary>
    private const int KeptChunksPerGeneration = 32768;

    /// <summary>Reads Watersheds' streams.</summary>
    private readonly WatershedsStreams _streams;

    /// <summary>The surface Watersheds routes over, from the world's provider once it exists.</summary>
    private readonly Func<RoutingSurface> _routing;

    /// <summary>What it draws, fixed for the world.</summary>
    private readonly string _identity;

    /// <summary>Block X of native pixel column 0's first block.</summary>
    private readonly int _originBlockX;

    /// <summary>Block Z of native pixel row 0's first block.</summary>
    private readonly int _originBlockZ;

    /// <summary>Blocks per native pixel.</summary>
    private readonly int _blocksPerPixel;

    /// <summary>Each chunk's bed pixels, found once; null when they cannot be kept (see the class remarks).</summary>
    private readonly ComputeOnceCache<(int X, int Z), BedPixel[]> _beds;

    /// <summary>A native pixel in a stream's bed: its centre column and the bed's level there.</summary>
    /// <param name="BlockX">World block X of the pixel's centre.</param>
    /// <param name="BlockZ">World block Z of the pixel's centre.</param>
    /// <param name="BedY">The bed's level, block Y (fractional): the routing ground less the stream's carve.</param>
    /// <param name="BedAlpha">How much the centre is the stream's bed, <see cref="KeptBedThreshold"/> to 1.</param>
    internal readonly record struct BedPixel(int BlockX, int BlockZ, float BedY, float BedAlpha);

    /// <summary>A source drawing what <paramref name="streams"/> reads.</summary>
    /// <param name="streams">Watersheds' streams.</param>
    /// <param name="routing">The routing surface; asked for at draw time, when the world's terrain exists.</param>
    /// <param name="watershedsConfig">Watersheds' config as text, or null: its settings move and widen streams.</param>
    /// <param name="settings">The world's settings: the native pixel grid.</param>
    public WatershedsRiverSource(WatershedsStreams streams, Func<RoutingSurface> routing, string watershedsConfig,
                                 DiffusionWorldSettings settings)
    {
        _streams = streams;
        _routing = routing;
        _originBlockX = settings.OriginBlockX;
        _originBlockZ = settings.OriginBlockZ;
        _blocksPerPixel = Math.Max(1, settings.Scale);
        _identity = $"{DrawingVersion}:{streams.Version}:{RoutingSurface.Identity}:" +
                    $"{RiversRiverSource.StableHash(watershedsConfig ?? ""):x16}";
        _beds = streams.ReadsThroughPauses
            ? new ComputeOnceCache<(int X, int Z), BedPixel[]>(KeptChunksPerGeneration)
            : null;
    }

    /// <inheritdoc/>
    public string Id => SourceId;

    /// <inheritdoc/>
    public string Identity => _identity;

    /// <inheritdoc/>
    public string DrawingStatus => _beds == null
        ? "watersheds chunks not kept"
        : $"watersheds chunks {_beds.Computed} found, {_beds.Reused} reused";

    /// <summary>
    /// Draws the beds of every stream under the canvas, one chunk per task: each pixel belongs to the chunk
    /// holding its centre, so no two tasks paint the same pixel.
    /// </summary>
    /// <param name="canvas">The area to draw.</param>
    public void Draw(RiverCanvas canvas)
    {
        RoutingSurface routing = _routing();
        int chunkX0 = canvas.MinBlockX / ChunkBlocks, chunkX1 = (canvas.MaxBlockX - 1) / ChunkBlocks;
        int chunkZ0 = canvas.MinBlockZ / ChunkBlocks, chunkZ1 = (canvas.MaxBlockZ - 1) / ChunkBlocks;
        var chunks = new List<(int X, int Z)>((chunkX1 - chunkX0 + 1) * (chunkZ1 - chunkZ0 + 1));
        for (int chunkZ = Math.Max(0, chunkZ0); chunkZ <= chunkZ1; chunkZ++)
        for (int chunkX = Math.Max(0, chunkX0); chunkX <= chunkX1; chunkX++)
            chunks.Add((chunkX, chunkZ));

        Parallel.ForEach(chunks, new ParallelOptions { MaxDegreeOfParallelism = Parallelism },
                         chunk => DrawChunk(canvas, routing, chunk.X, chunk.Z));
    }

    /// <summary>Paints the stream beds whose pixels' centres fall in one chunk and under the canvas.</summary>
    private void DrawChunk(RiverCanvas canvas, RoutingSurface routing, int chunkX, int chunkZ)
    {
        foreach (BedPixel bed in KeptBeds(routing, chunkX, chunkZ))
        {
            if (bed.BedAlpha < BedThreshold) continue;

            // A pixel's centre maps back to its own pixel: ColumnAt(centre) is column + a fraction below 1.
            int column = (int)Math.Floor(canvas.ColumnAt(bed.BlockX));
            int row = (int)Math.Floor(canvas.RowAt(bed.BlockZ));
            if ((uint)column >= (uint)canvas.Size || (uint)row >= (uint)canvas.Size) continue;
            canvas.PaintWater(row, column, canvas.ElevationOfBlockY(bed.BedY));
        }
    }

    /// <summary>
    /// The bed pixels whose centres lie in one chunk: every native pixel whose centre column is in a stream's
    /// bed (bed alpha <see cref="KeptBedThreshold"/> or more), found once and kept where they can be (see the
    /// class remarks). What a chunk gets depends on Watersheds' network alone, never on what is cached or
    /// which window asks, so the drawing and the valleys built down to the beds agree.
    /// </summary>
    /// <param name="chunkX">Chunk X.</param>
    /// <param name="chunkZ">Chunk Z.</param>
    internal BedPixel[] BedsInChunk(int chunkX, int chunkZ) => KeptBeds(_routing(), chunkX, chunkZ);

    /// <summary><see cref="BedsInChunk"/> with the routing surface already in hand.</summary>
    private BedPixel[] KeptBeds(RoutingSurface routing, int chunkX, int chunkZ) => _beds == null
        ? FindBeds(routing, chunkX, chunkZ)
        : _beds.GetOrCompute((chunkX, chunkZ), () => FindBeds(routing, chunkX, chunkZ));

    /// <summary>
    /// Asks Watersheds for the streams at each native pixel centre in one chunk and keeps those in a bed:
    /// the work of <see cref="BedsInChunk"/>.
    /// </summary>
    private BedPixel[] FindBeds(RoutingSurface routing, int chunkX, int chunkZ)
    {
        // Chunk generation's work, so Watersheds routes the chunk through the game's pauses rather than
        // handing it back unrouted (see the class remarks).
        using WatershedsStreams.ColumnWork columnWork = _streams.AsColumnWork();

        var chunks = _streams.Chunks(chunkX, chunkZ);
        if (!chunks.Influenced) return Array.Empty<BedPixel>();

        int blockX0 = chunkX * ChunkBlocks, blockZ0 = chunkZ * ChunkBlocks;
        List<BedPixel> beds = null;
        for (int blockZ = FirstCentre(blockZ0, _originBlockZ); blockZ < blockZ0 + ChunkBlocks; blockZ += _blocksPerPixel)
        {
            for (int blockX = FirstCentre(blockX0, _originBlockX); blockX < blockX0 + ChunkBlocks; blockX += _blocksPerPixel)
            {
                WatershedsStreams.Sample stream = _streams.At(blockX, blockZ, chunks);
                if (stream.BedAlpha < KeptBedThreshold) continue;

                float bedY = WatershedsCompat.NetworkGroundY(routing, blockX, blockZ) - stream.Displacement;
                (beds ??= new List<BedPixel>()).Add(new BedPixel(blockX, blockZ, bedY, stream.BedAlpha));
            }
        }
        return beds?.ToArray() ?? Array.Empty<BedPixel>();
    }

    /// <summary>
    /// The first native pixel centre at or after a block coordinate along one axis. Centres are where
    /// <see cref="RiverCanvas.BlockXOf"/> puts them: the origin, plus whole pixels, plus half a pixel
    /// rounded down.
    /// </summary>
    /// <param name="block">The block coordinate.</param>
    /// <param name="originBlock">The axis' origin: the first block of native pixel 0.</param>
    private int FirstCentre(int block, int originBlock)
    {
        int centre0 = originBlock + _blocksPerPixel / 2;
        int pixel = (int)Math.Ceiling((block - centre0) / (double)_blocksPerPixel);
        return centre0 + pixel * _blocksPerPixel;
    }
}

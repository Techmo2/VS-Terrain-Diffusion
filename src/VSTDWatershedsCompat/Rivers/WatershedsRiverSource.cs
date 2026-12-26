using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using VSTerrainDiffusion.Api;
using VSTerrainDiffusion.Core;
using VSTerrainDiffusion.WorldGen;
using VSTDWatershedsCompat.Terrain;

namespace VSTDWatershedsCompat.Rivers;

/// <summary>
/// Algernon's Watersheds as a river input source: its streams, drawn for the model at the levels Watersheds lays
/// their beds, so the terrain has valleys where they run.
///
/// <para><b>No mutual wait.</b> Watersheds routes by ground height, and here the ground waits on its streams. While
/// streams are drawn, Watersheds therefore routes over a surface that exists before any terrain, the roughened coarse
/// map (<see cref="RoutingSurface"/>); <see cref="WatershedsCompat"/> answers every network-building height query
/// from it. Chunk builds use the model's heights.</para>
///
/// <para><b>Drawn.</b> Each pixel whose centre column lies in a stream bed (bed alpha ≥ <see cref="BedThreshold"/>)
/// is river water; the canvas measures its width. Its level is Watersheds' intended bed: routing surface height less
/// the stream's carve (<c>heightDisplacementFromStream</c>), in model metres. Where Rivers runs, the routing surface
/// is first lowered into its valley, as for Watersheds' network (<see cref="WatershedsCompat.NetworkGroundY"/>), so
/// tributaries descend to the river. The model brings its valley floor to that level, flat across the bed (narrower
/// than a pixel); at chunk build <see cref="WatershedsCompat"/> cuts the bed into the floor and, where the model
/// stayed higher, lowers the ground to the bed with bounded-slope walls (<see cref="WatershedsBedValleys"/>, from the
/// same bed pixels: <see cref="BedsInChunk"/>).</para>
///
/// <para><b>Cover.</b> Watersheds' streams are not every valley real terrain has, so the drawing covers a corridor
/// around them (<see cref="RiverCanvas.DefaultCorridorPixels"/>) and leaves the rest to the model.</para>
///
/// <para><b>Pauses.</b> During a world generation pause Watersheds stops advancing chunks for threads not building a
/// chunk column, and a drawing would lose its streams for good. Each chunk is drawn marked as chunk generation work
/// (<see cref="WatershedsStreams.AsColumnWork"/>).</para>
///
/// <para><b>Cost.</b> Drawing a window advances every Watersheds chunk under it and its margin (54 x 54 chunks at the
/// default scale) to where its streams are known, routing Watersheds would do anyway, only earlier, and queries the
/// streams at every pixel centre. Chunks are processed in parallel.</para>
///
/// <para><b>Each chunk once.</b> Windows overlap by half each way, so each pixel lies in four. A pixel depends only on
/// its column (centres lie on the world's fixed pixel grid), so each chunk's bed pixels are found once and kept
/// (<see cref="_beds"/>): a quarter of the queries, allocations and lock traffic. Safe because this source is
/// registered only when Watersheds reads through pauses (<see cref="WatershedsStreams.ReadsThroughPauses"/>), so a
/// chunk's beds are the same whenever found.</para>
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
    /// changes, so stored tiles are regenerated. 2: routed by the coarse map's rainfall, to the model's sea in
    /// every world, with landforms from a private map.
    /// </summary>
    private const string DrawingVersion = "watersheds2";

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

    /// <summary>Each chunk's bed pixels, found once (see the class remarks).</summary>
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
        _identity = $"{DrawingVersion}:{streams.Version}:{VSTerrainDiffusion.Api.TerrainDiffusion.RoutingIdentity}:" +
                    $"{RiversRiverSource.StableHash(watershedsConfig ?? ""):x16}";
        _beds = new ComputeOnceCache<(int X, int Z), BedPixel[]>(KeptChunksPerGeneration);
    }

    /// <inheritdoc/>
    public string Id => SourceId;

    /// <inheritdoc/>
    public string Identity => _identity;

    /// <inheritdoc/>
    public string DrawingStatus => $"watersheds chunks {_beds.Computed} found, {_beds.Reused} reused";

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
    private BedPixel[] KeptBeds(RoutingSurface routing, int chunkX, int chunkZ) =>
        _beds.GetOrCompute((chunkX, chunkZ), () => FindBeds(routing, chunkX, chunkZ));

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

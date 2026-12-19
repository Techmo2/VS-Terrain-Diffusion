using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using VSTerrainDiffusion.Api;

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
/// The model brings its valley floor to that, so Watersheds' carve, its water and its banks, all reckoned
/// on the routing surface, land on ground that agrees with them; at chunk build
/// <see cref="WatershedsCompat"/> lowers the model's ground to the stream's carved surface wherever the
/// model did not quite get there.</para>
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
/// <para><b>Cost.</b> Drawing a window advances every Watersheds chunk under it (and its margin, 36 x 36
/// chunks at the default scale) to where its streams are known, which is the routing Watersheds would do
/// for those chunks anyway, only earlier. The chunks are worked on in parallel.</para>
/// </summary>
internal sealed class WatershedsRiverSource : IRiverInputSource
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
    /// The version of how the streams are drawn, part of <see cref="Identity"/>: bumped when the drawing
    /// changes, so stored tiles are regenerated.
    /// </summary>
    private const string DrawingVersion = "watersheds1";

    /// <summary>Chunks worked on at once while drawing: Watersheds' own routing runs on further threads.</summary>
    private static readonly int Parallelism = Math.Max(1, Environment.ProcessorCount / 2);

    /// <summary>Reads Watersheds' streams.</summary>
    private readonly WatershedsStreams _streams;

    /// <summary>The surface Watersheds routes over, from the world's provider once it exists.</summary>
    private readonly Func<RoutingSurface> _routing;

    /// <summary>What it draws, fixed for the world.</summary>
    private readonly string _identity;

    /// <summary>A source drawing what <paramref name="streams"/> reads.</summary>
    /// <param name="streams">Watersheds' streams.</param>
    /// <param name="routing">The routing surface; asked for at draw time, when the world's terrain exists.</param>
    /// <param name="watershedsConfig">Watersheds' config as text, or null: its settings move and widen streams.</param>
    public WatershedsRiverSource(WatershedsStreams streams, Func<RoutingSurface> routing, string watershedsConfig)
    {
        _streams = streams;
        _routing = routing;
        _identity = $"{DrawingVersion}:{streams.Version}:{RoutingSurface.Identity}:" +
                    $"{RiversRiverSource.StableHash(watershedsConfig ?? ""):x16}";
    }

    /// <inheritdoc/>
    public string Id => SourceId;

    /// <inheritdoc/>
    public string Identity => _identity;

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

    /// <summary>Draws the stream beds whose pixels' centres fall in one chunk.</summary>
    private void DrawChunk(RiverCanvas canvas, RoutingSurface routing, int chunkX, int chunkZ)
    {
        // Chunk generation's work, so Watersheds routes the chunk through the game's pauses rather than
        // handing it back unrouted (see the class remarks).
        using WatershedsStreams.ColumnWork columnWork = _streams.AsColumnWork();

        var chunks = _streams.Chunks(chunkX, chunkZ);
        if (!chunks.Influenced) return;

        int blockX0 = chunkX * ChunkBlocks, blockZ0 = chunkZ * ChunkBlocks;
        int column0 = Math.Max(0, (int)Math.Floor(canvas.ColumnAt(blockX0)));
        int column1 = Math.Min(canvas.Size - 1, (int)Math.Floor(canvas.ColumnAt(blockX0 + ChunkBlocks - 1)));
        int row0 = Math.Max(0, (int)Math.Floor(canvas.RowAt(blockZ0)));
        int row1 = Math.Min(canvas.Size - 1, (int)Math.Floor(canvas.RowAt(blockZ0 + ChunkBlocks - 1)));

        for (int row = row0; row <= row1; row++)
        {
            int blockZ = canvas.BlockZOf(row);
            if (blockZ < blockZ0 || blockZ >= blockZ0 + ChunkBlocks) continue;
            for (int column = column0; column <= column1; column++)
            {
                int blockX = canvas.BlockXOf(column);
                if (blockX < blockX0 || blockX >= blockX0 + ChunkBlocks) continue;

                WatershedsStreams.Sample stream = _streams.At(blockX, blockZ, chunks);
                if (stream.BedAlpha < BedThreshold) continue;

                float bedY = WatershedsCompat.NetworkGroundY(routing, blockX, blockZ) - stream.Displacement;
                canvas.PaintWater(row, column, canvas.ElevationOfBlockY(bedY));
            }
        }
    }
}

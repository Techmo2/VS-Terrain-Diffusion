using System;
using VSTerrainDiffusion.Core;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// How high the ground may stand around Watersheds' stream beds, while its streams are drawn into the model:
/// at a bed's own level on the bed, rising from there at <see cref="WallSlope"/>, so where the model did not
/// bring its valley down to a stream the ground comes down to it in valley walls rather than cliffs.
/// </summary>
/// <remarks>
/// <para><b>Why.</b> Watersheds lays its streams out on the routing surface (<see cref="RoutingSurface"/>),
/// the roughened coarse map, and the model is told each bed's level. The model follows to within its
/// pixels, and not always that: a stream's head in high ground is where the coarse map is most below the
/// terrain and a small stream least able to move it, and a bed can run a latent cell (24 blocks) beside
/// the valley the model made for it. The ground used to be brought down to the stream's carved surface
/// across Watersheds' whole stream zone, whose influence is 1 from the bed out to the valley's edge and
/// then 0 within a block, so the ground dropped there in a sheer wall as high as the model stood above
/// the stream: 10 to 45 blocks in a player's world (2026-12-19), walls beside streams and pits at their
/// heads, where the model's own terrain had no step of even 5 blocks.</para>
///
/// <para><b>The ceiling.</b> At a column x, the lowest over the bed pixels p within <see cref="Reach"/>
/// (<see cref="WatershedsRiverSource.BedsInChunk"/>) of
/// <c>bedY(p) + WallSlope * max(0, |x - p| - FloorRadius)</c>: a cone standing on each bed pixel, flat
/// across the bed, whose lower envelope is a valley of bounded slope down to the stream. The ground is cut
/// to it (<see cref="WatershedsCompat"/>); ground already below it, where the model made the valley, is
/// left as the model made it. Beyond <see cref="Reach"/> a bed lowers nothing, which leaves a step only
/// where the model stood more than <c>WallSlope * (Reach - FloorRadius)</c> blocks above the bed.</para>
///
/// <para><b>One answer per column.</b> The ceiling is read while a chunk is built and whenever Watersheds
/// asks for a carved height (its water and banks), from any thread and in any order, and the two must
/// agree or the water parts from its bed. It depends only on the bed pixels, which depend only on
/// Watersheds' network, so it is the same whenever and wherever it is worked out; it is worked out once per
/// chunk and kept (<see cref="KeptChunks"/>).</para>
///
/// <para><b>Cost.</b> A chunk's ceiling reads the bed pixels of the 5 x 5 chunks around it, which the
/// drawing has nearly always found already, and is a few hundred thousand cone tests where streams run
/// (about a millisecond), nothing where none does.</para>
/// </remarks>
internal sealed class WatershedsBedValleys
{
    /// <summary>
    /// How steeply the ground may rise from a bed, blocks per block: 45 degrees, a steep valley side, about
    /// as steep as loose ground stands and steeper than the terrain's bare-rock threshold, so the walls
    /// that a big gap between the model and the stream leaves are rock.
    /// </summary>
    public const float WallSlope = 1f;

    /// <summary>
    /// Blocks around a bed pixel's centre held at the bed's own level: the pixel spacing at the default
    /// scale, so the chain of pixels along a bed makes an unbroken floor.
    /// </summary>
    public const float FloorRadius = 3f;

    /// <summary>Blocks from a bed pixel beyond which it lowers nothing.</summary>
    public const int Reach = 64;

    /// <summary>Blocks per chunk.</summary>
    private const int ChunkBlocks = 32;

    /// <summary>Chunks around a chunk whose bed pixels can reach into it.</summary>
    private const int ChunkReach = (Reach + ChunkBlocks - 1) / ChunkBlocks;

    /// <summary>Chunks per generation of kept ceilings: 4 KB each where streams run, nothing elsewhere.</summary>
    private const int KeptChunks = 4096;

    /// <summary>Each chunk's bed pixels.</summary>
    private readonly Func<int, int, WatershedsRiverSource.BedPixel[]> _beds;

    /// <summary>Each chunk's ceilings, 32 x 32 row-major; null for a chunk no bed reaches.</summary>
    private readonly ComputeOnceCache<(int X, int Z), float[]> _ceilings = new(KeptChunks);

    /// <summary>
    /// The chunk this thread last read, so a chunk's columns, built one after another on the same worker, take
    /// the cache's lock once rather than a thousand times.
    /// </summary>
    [ThreadStatic]
    private static LastChunk _last;

    /// <summary>A chunk and its ceilings, as <see cref="_last"/> holds them.</summary>
    private sealed class LastChunk
    {
        /// <summary>Which valleys they belong to: one per world, but a thread outlives a world.</summary>
        public WatershedsBedValleys Owner;

        /// <summary>Chunk X.</summary>
        public int X;

        /// <summary>Chunk Z.</summary>
        public int Z;

        /// <summary>Its ceilings, or null.</summary>
        public float[] Ceilings;
    }

    /// <summary>The valleys around the beds <paramref name="beds"/> finds.</summary>
    /// <param name="beds">Each chunk's bed pixels (<see cref="WatershedsRiverSource.BedsInChunk"/>).</param>
    public WatershedsBedValleys(Func<int, int, WatershedsRiverSource.BedPixel[]> beds)
    {
        _beds = beds;
    }

    /// <summary>Chunks whose ceilings were worked out, and reads of ones already worked out, for status lines.</summary>
    public string Status => $"valley ceilings {_ceilings.Computed} chunks worked out, {_ceilings.Reused} reused";

    /// <summary>
    /// The highest the ground may stand at a column, block Y (fractional); positive infinity where no bed is
    /// within <see cref="Reach"/>.
    /// </summary>
    /// <param name="blockX">Column X.</param>
    /// <param name="blockZ">Column Z.</param>
    public float CeilingAt(int blockX, int blockZ)
    {
        int chunkX = blockX / ChunkBlocks, chunkZ = blockZ / ChunkBlocks;   // world coordinates are never negative
        LastChunk last = _last ??= new LastChunk();
        if (last.Owner != this || last.X != chunkX || last.Z != chunkZ)
        {
            last.Ceilings = _ceilings.GetOrCompute((chunkX, chunkZ), () => Ceilings(chunkX, chunkZ));
            last.Owner = this;
            last.X = chunkX;
            last.Z = chunkZ;
        }

        float[] ceilings = last.Ceilings;
        return ceilings == null
            ? float.PositiveInfinity
            : ceilings[(blockZ - chunkZ * ChunkBlocks) * ChunkBlocks + blockX - chunkX * ChunkBlocks];
    }

    /// <summary>One chunk's ceilings: the lower envelope of the cones on every bed pixel within reach.</summary>
    private float[] Ceilings(int chunkX, int chunkZ)
    {
        int x0 = chunkX * ChunkBlocks, z0 = chunkZ * ChunkBlocks;
        float[] ceilings = null;

        for (int dz = -ChunkReach; dz <= ChunkReach; dz++)
        {
            for (int dx = -ChunkReach; dx <= ChunkReach; dx++)
            {
                if (chunkX + dx < 0 || chunkZ + dz < 0) continue;
                foreach (WatershedsRiverSource.BedPixel bed in _beds(chunkX + dx, chunkZ + dz))
                {
                    // The chunk's columns within the cone's square.
                    int fromX = Math.Max(x0, bed.BlockX - Reach), toX = Math.Min(x0 + ChunkBlocks - 1, bed.BlockX + Reach);
                    int fromZ = Math.Max(z0, bed.BlockZ - Reach), toZ = Math.Min(z0 + ChunkBlocks - 1, bed.BlockZ + Reach);
                    if (fromX > toX || fromZ > toZ) continue;

                    if (ceilings == null)
                    {
                        ceilings = new float[ChunkBlocks * ChunkBlocks];
                        Array.Fill(ceilings, float.PositiveInfinity);
                    }

                    for (int z = fromZ; z <= toZ; z++)
                    {
                        int offsetZ = z - bed.BlockZ, row = (z - z0) * ChunkBlocks - x0;
                        for (int x = fromX; x <= toX; x++)
                        {
                            int offsetX = x - bed.BlockX;
                            float distance = MathF.Sqrt(offsetX * offsetX + offsetZ * offsetZ);
                            if (distance > Reach) continue;
                            float ceiling = bed.BedY + WallSlope * Math.Max(0f, distance - FloorRadius);
                            if (ceiling < ceilings[row + x]) ceilings[row + x] = ceiling;
                        }
                    }
                }
            }
        }
        return ceilings;
    }
}

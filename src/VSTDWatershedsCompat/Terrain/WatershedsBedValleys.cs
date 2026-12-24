using System;
using VSTerrainDiffusion.Core;
using VSTerrainDiffusion.WorldGen;
using VSTDWatershedsCompat.Rivers;

namespace VSTDWatershedsCompat.Terrain;

/// <summary>
/// How high the ground may stand around Watersheds' stream beds, while its streams are drawn into the model:
/// at a bed's own level on the bed, rising from there at <see cref="WallSlope"/>, so where the model did not
/// bring its valley down to a stream the ground comes down to it in valley walls rather than cliffs.
/// </summary>
/// <remarks>
/// <para><b>Why.</b> Watersheds lays out its streams on the routing surface (<see cref="RoutingSurface"/>), and the
/// model is given each bed's level. The model follows only to within its pixels, and not always that: stream heads in
/// high ground are where the coarse map lies furthest below the terrain and small streams pull least, and a bed can
/// run a latent cell (24 blocks) beside its model valley. Lowering the ground to the carved surface across
/// Watersheds' stream zone, whose influence drops from 1 to 0 within a block at the valley edge, left sheer walls as
/// high as the model stood above the stream, and pits at stream heads.</para>
///
/// <para><b>Ceiling.</b> At column x: the minimum over bed pixels p within <see cref="Reach"/>
/// (<see cref="WatershedsRiverSource.BedsInChunk"/>) of <c>bedY(p) + WallSlope * max(0, |x - p| - FloorRadius)</c>,
/// the lower envelope of cones on each bed pixel, flat across the bed. Ground above it is cut to it
/// (<see cref="WatershedsCompat"/>); ground below is left as the model made it. Beyond <see cref="Reach"/> a bed
/// lowers nothing, leaving a step only where the model stands more than <c>WallSlope * (Reach - FloorRadius)</c>
/// blocks above the bed.</para>
///
/// <para><b>One answer per column.</b> The ceiling is read at chunk build and for Watersheds' carved heights (water,
/// banks), from any thread in any order; the two must agree or water parts from its bed. It depends only on the bed
/// pixels, hence only on Watersheds' network, and is computed once per chunk and kept (<see cref="KeptChunks"/>).</para>
///
/// <para><b>Cost.</b> A chunk reads the bed pixels of the surrounding 5 x 5 chunks, usually already found by drawing:
/// a few hundred thousand cone tests where streams run, none elsewhere.</para>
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

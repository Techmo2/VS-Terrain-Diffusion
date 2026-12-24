using System;
using Vintagestory.API.Server;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Asking Rivers' network where the rivers are, per chunk as it is generated or ahead of time.
/// </summary>
public static partial class RiversCompat
{
    /// <summary>
    /// The river network over one chunk, as a boxed <c>RiverSample[1024]</c>, or null when Rivers is
    /// not carving this world. Also writes the flow vectors and river distances that its boat
    /// physics and rendering read back, so this has to be called for every chunk generated.
    /// </summary>
    public static Array SamplesForChunk(int chunkX, int chunkZ, IServerChunk[] chunks)
    {
        if (!_available) return null;

        try
        {
            return (Array)_samplesForChunk.Invoke(null, new object[] { chunkX, chunkZ, chunks });
        }
        catch (Exception)
        {
            // A river region that will not build is Rivers' business; the chunk still gets terrain.
            return null;
        }
    }

    /// <summary>One column's river network, in the terms the terrain generator needs.</summary>
    public readonly struct Sample
    {
        /// <summary>Blocks to the nearest river; 0 or less is inside one.</summary>
        public readonly double Distance;

        /// <summary>Half the channel's depth, as a fraction of the world above sea level.</summary>
        public readonly double BankFactor;

        /// <summary>Creates a sample.</summary>
        /// <param name="distance">Blocks to the nearest river.</param>
        /// <param name="bankFactor">
        /// Half the channel's depth, as a fraction of the world above sea level.
        /// </param>
        public Sample(double distance, double bankFactor)
        {
            Distance = distance;
            BankFactor = bankFactor;
        }

        /// <summary>Whether the column is within a valley's reach of a river.</summary>
        /// <param name="maxValleyWidth">Rivers' <c>maxValleyWidth</c>.</param>
        /// <returns>True inside the valley.</returns>
        public bool InValley(double maxValleyWidth) => Distance < maxValleyWidth;
    }

    /// <summary>One column's sample out of <see cref="SamplesForChunk"/>'s array.</summary>
    /// <param name="samples">The chunk's samples.</param>
    /// <param name="index">The column, z * 32 + x.</param>
    /// <returns>The sample.</returns>
    public static Sample At(Array samples, int index)
    {
        object boxed = samples.GetValue(index);
        return new Sample(_riverDistance(boxed), _bankFactor(boxed));
    }

    /// <summary>
    /// Rivers' <c>maxValleyWidth</c>: blocks from a river within which the ground is pulled down.
    /// </summary>
    public static double MaxValleyWidth => _maxValleyWidth;

    /// <summary>
    /// The river sample at one column, asked of the network without generating anything, or null
    /// when it cannot say. It is the same <c>SampleRiver</c> call <see cref="SamplesForChunk"/> makes
    /// for every column of a chunk, minus the flow data that call writes into the chunk.
    /// </summary>
    public static Sample? SampleAt(int worldX, int worldZ) => SampleAt(ChunkContext(worldX >> 5, worldZ >> 5), worldX, worldZ);

    /// <summary>
    /// <see cref="SampleAt(int, int)"/> with the column's chunk context already resolved, for a
    /// walk over many columns that can resolve each chunk once (<see cref="ChunkContext"/>).
    /// </summary>
    public static Sample? SampleAt(object context, int worldX, int worldZ)
    {
        if (context is not object[] { Length: 2 } parts) return null;

        try
        {
            return _sampleRiver(worldX, worldZ, parts[1], parts[0]);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// The river network over one chunk, asked without generating it: the same samples
    /// <see cref="SamplesForChunk"/> takes, without the flow data that call writes into the chunk.
    /// </summary>
    /// <remarks>
    /// Rivers samples a chunk against the segments its region keeps near it. With none, every column
    /// keeps <c>RiverSample</c>'s default distance of 5000 blocks, far outside any valley, so such a
    /// chunk is answered with <see cref="ChunkRivers.None"/> and no column is sampled. A chunk the
    /// network cannot answer for is <see cref="ChunkRivers.Unknown"/>, never None: a river may run
    /// through it, and lakes must not be worked out as if none did. Safe from any thread: Rivers builds
    /// its regions behind a thread-safe cache.
    /// </remarks>
    /// <param name="chunkX">The chunk's X, in chunks.</param>
    /// <param name="chunkZ">The chunk's Z, in chunks.</param>
    /// <param name="into">Receives 1024 samples, indexed z * 32 + x; meaningful only when Sampled.</param>
    /// <returns>What the network says about the chunk.</returns>
    public static ChunkRivers SampleChunk(int chunkX, int chunkZ, Sample[] into) => SampleChunkGrid(chunkX, chunkZ, 1, into);

    /// <summary>
    /// <see cref="SampleChunk"/> on a coarser grid: one sample at the centre of every <paramref name="step"/>-block
    /// square of the chunk, for questions that need a river's whereabouts to a few blocks, at a fraction of the
    /// cost (Rivers measures every sample against each segment near the chunk).
    /// </summary>
    /// <param name="chunkX">The chunk's X, in chunks.</param>
    /// <param name="chunkZ">The chunk's Z, in chunks.</param>
    /// <param name="step">The squares' side in blocks: 1, 2, 4, 8, 16 or 32.</param>
    /// <param name="into">Receives (32 / step)² samples, indexed row * (32 / step) + column; meaningful only when
    /// Sampled.</param>
    /// <returns>What the network says about the chunk.</returns>
    /// <exception cref="ArgumentOutOfRangeException">If <paramref name="step"/> does not divide a chunk.</exception>
    public static ChunkRivers SampleChunkGrid(int chunkX, int chunkZ, int step, Sample[] into)
    {
        if (step < 1 || ChunkBlocks % step != 0) throw new ArgumentOutOfRangeException(nameof(step), step, "Must divide 32.");
        if (ChunkContext(chunkX, chunkZ) is not object[] { Length: 2 } parts) return ChunkRivers.Unknown;
        if (parts[1] is Array { Length: 0 }) return ChunkRivers.None;

        int side = ChunkBlocks / step, x0 = chunkX * ChunkBlocks + step / 2, z0 = chunkZ * ChunkBlocks + step / 2;
        try
        {
            for (int row = 0; row < side; row++)
            for (int column = 0; column < side; column++)
                into[row * side + column] = _sampleRiver(x0 + column * step, z0 + row * step, parts[1], parts[0]);
            return ChunkRivers.Sampled;
        }
        catch (Exception)
        {
            return ChunkRivers.Unknown;
        }
    }

    /// <summary>What Rivers' network says about one chunk's ground (<see cref="SampleChunk"/>).</summary>
    public enum ChunkRivers
    {
        /// <summary>No river comes near the chunk.</summary>
        None,

        /// <summary>A river is near and every column was sampled.</summary>
        Sampled,

        /// <summary>The network could not say: its region would not build, or a sample failed.</summary>
        Unknown
    }

    /// <summary>Blocks per chunk edge.</summary>
    private const int ChunkBlocks = 32;

    /// <summary>Whether the river network can be asked about ground no chunk has been made for.</summary>
    public static bool CanSampleNetwork => _networkResolved;

    /// <summary>
    /// The river network around one chunk: the region it belongs to and the segments near it.
    ///
    /// Resolving this is an R-tree search that allocates, and it can generate a whole river region
    /// the first time a plate is touched, so a walk over many sample points has to pay for each
    /// chunk once rather than once per point. Null when the network cannot say.
    /// </summary>
    public static object ChunkContext(int chunkX, int chunkZ)
    {
        if (!CanSampleNetwork) return null;

        try
        {
            object region = _getRiverRegion.Invoke(_instance, new object[] { chunkX, chunkZ });
            object segments = _getSegments.Invoke(_instance, new object[] { chunkX, chunkZ });
            return region == null || segments == null ? null : new[] { region, segments };
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether any of Rivers' segments come near the chunk a <see cref="ChunkContext"/> belongs to. Without
    /// one, every column of the chunk is far from any river (<see cref="SampleChunk"/>'s remarks).
    /// </summary>
    /// <param name="context">A chunk's context.</param>
    public static bool HasSegments(object context) => context is object[] { Length: 2 } parts && parts[1] is Array { Length: > 0 };

    // ---------------------------------------------------------------- per-thread context cache

    /// <summary>
    /// The last chunk context one thread asked for. Columns are asked about in runs - a chunk's columns,
    /// a stream's banks, a sampler's neighbourhood - so one remembered chunk per thread answers nearly
    /// every lookup without the R-tree search behind <see cref="ChunkContext"/>.
    /// </summary>
    private sealed class CachedContext
    {
        /// <summary>The <see cref="_contextGeneration"/> this was resolved in; any other is stale.</summary>
        public int Generation = -1;

        /// <summary>The chunk's X.</summary>
        public int ChunkX;

        /// <summary>The chunk's Z.</summary>
        public int ChunkZ;

        /// <summary>Its context, or null where the network could not say.</summary>
        public object Context;
    }

    /// <summary>This thread's remembered context.</summary>
    [ThreadStatic]
    private static CachedContext _cachedContext;

    /// <summary>
    /// Bumped whenever the network is forgotten (<see cref="Uninstall"/>), so a context a thread remembers
    /// from another world is never used: the threads that remember them outlive worlds.
    /// </summary>
    private static int _contextGeneration;

    /// <summary>Makes every thread's remembered context stale.</summary>
    private static void ForgetCachedContexts() => System.Threading.Interlocked.Increment(ref _contextGeneration);

    /// <summary>
    /// <see cref="ChunkContext"/>, remembering the last chunk asked for on this thread. A context that could
    /// not be resolved is remembered too (as null), so a region that will not build is not retried for
    /// every column of it.
    /// </summary>
    /// <param name="chunkX">The chunk's X, in chunks.</param>
    /// <param name="chunkZ">The chunk's Z, in chunks.</param>
    private static object CachedChunkContext(int chunkX, int chunkZ)
    {
        CachedContext cached = _cachedContext ??= new CachedContext();
        int generation = System.Threading.Volatile.Read(ref _contextGeneration);
        if (cached.Generation != generation || cached.ChunkX != chunkX || cached.ChunkZ != chunkZ)
        {
            cached.Context = ChunkContext(chunkX, chunkZ);
            cached.ChunkX = chunkX;
            cached.ChunkZ = chunkZ;
            cached.Generation = generation;
        }

        return cached.Context;
    }
}

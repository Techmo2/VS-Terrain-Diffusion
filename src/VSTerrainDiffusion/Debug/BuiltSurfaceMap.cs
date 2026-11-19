using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;

namespace VSTerrainDiffusion.Debug;

/// <summary>
/// The world as the game built it, seen from above: per loaded chunk column, what the top of each block
/// column shows (<see cref="SurfaceKind"/>, vegetation looked through), its water depth and surface height.
/// Rendered on request at any zoom (<see cref="Render"/>) for the debug map's "built world" overlay and for
/// <see cref="WorldRender"/>'s files.
/// </summary>
/// <remarks>
/// <para>Columns are sampled on the server's main thread (<see cref="Record"/>), from the debug map's chunk
/// load listener or from a render job, and stored as immutable arrays, so renders read them from any thread.
/// At most <see cref="MaxChunks"/> chunk columns are kept; past that the oldest tenth is dropped.</para>
/// </remarks>
public sealed class BuiltSurfaceMap
{
    /// <summary>Chunk columns kept, at most (about 4 KB each).</summary>
    public const int MaxChunks = 65_536;

    /// <summary>Blocks scanned down from the rain height for the surface.</summary>
    private const int ScanBlocks = 64;

    /// <summary>Edge of a chunk, blocks.</summary>
    private const int ChunkBlocks = GlobalConstants.ChunkSize;

    /// <summary>Columns in a chunk.</summary>
    private const int ChunkColumns = ChunkBlocks * ChunkBlocks;

    /// <summary>The server.</summary>
    private readonly ICoreServerAPI _api;

    /// <summary>The sampled chunk columns, by <see cref="Key"/>.</summary>
    private readonly ConcurrentDictionary<long, ChunkSurface> _chunks = new();

    /// <summary>The last sequence number handed out.</summary>
    private long _sequence;

    /// <summary>An empty map for one server.</summary>
    /// <param name="api">The server.</param>
    public BuiltSurfaceMap(ICoreServerAPI api)
    {
        _api = api;
    }

    /// <summary>Chunk columns held.</summary>
    public int ChunkCount => _chunks.Count;

    /// <summary>Bumped whenever a chunk column is recorded, so a viewer knows to fetch again.</summary>
    public long Sequence => Interlocked.Read(ref _sequence);

    /// <summary>One chunk column's surface, row-major (Z then X).</summary>
    private sealed class ChunkSurface
    {
        /// <summary>Surface block Y per column.</summary>
        public readonly short[] Height = new short[ChunkColumns];

        /// <summary>What each column shows.</summary>
        public readonly SurfaceKind[] Kind = new SurfaceKind[ChunkColumns];

        /// <summary>Water depth per column, blocks (capped at 255).</summary>
        public readonly byte[] Depth = new byte[ChunkColumns];

        /// <summary>When it was recorded.</summary>
        public long Seq;
    }

    /// <summary>
    /// Samples a loaded chunk column (main thread). Returns false when it is not loaded, or not through every
    /// generation pass that places blocks (<see cref="EnumWorldGenPass.PreDone"/>).
    /// </summary>
    /// <param name="chunkX">Chunk X.</param>
    /// <param name="chunkZ">Chunk Z.</param>
    /// <param name="vegetation">Draw vegetation instead of looking through it.</param>
    /// <returns>Whether it was sampled.</returns>
    public bool Record(int chunkX, int chunkZ, bool vegetation = false)
    {
        IMapChunk map = _api.WorldManager.GetMapChunk(chunkX, chunkZ);
        if (map == null || map.CurrentPass < EnumWorldGenPass.PreDone) return false;

        IBlockAccessor blocks = _api.World.BlockAccessor;
        int mapHeight = _api.WorldManager.MapSizeY;
        var surface = new ChunkSurface();
        var pos = new BlockPos(0, 0, 0, 0);
        for (int lz = 0; lz < ChunkBlocks; lz++)
        for (int lx = 0; lx < ChunkBlocks; lx++)
        {
            int i = lz * ChunkBlocks + lx;
            int x = chunkX * ChunkBlocks + lx, z = chunkZ * ChunkBlocks + lz;
            int top = Math.Min(mapHeight - 1, map.RainHeightMap[i] + 2);
            int bottom = Math.Max(1, top - ScanBlocks);
            for (int y = top; y >= bottom; y--)
            {
                pos.Set(x, y, z);
                SurfaceKind water = SurfacePalette.OfFluid(blocks.GetBlock(pos, BlockLayersAccess.Fluid));
                if (water != SurfaceKind.Unknown)
                {
                    surface.Kind[i] = water;
                    surface.Height[i] = (short)y;
                    surface.Depth[i] = (byte)WaterDepth(blocks, pos, x, y, z, bottom);
                    break;
                }
                Block solid = blocks.GetBlock(pos, BlockLayersAccess.Solid);
                if (solid.Id == 0 || (!vegetation && SurfacePalette.IsVegetation(solid))) continue;
                surface.Kind[i] = SurfacePalette.OfSolid(solid);
                surface.Height[i] = (short)y;
                break;
            }
        }

        surface.Seq = Interlocked.Increment(ref _sequence);
        _chunks[Key(chunkX, chunkZ)] = surface;
        if (_chunks.Count > MaxChunks) DropOldest();
        return true;
    }

    /// <summary>
    /// A region rendered at one pixel per <paramref name="zoom"/> × <paramref name="zoom"/> blocks: each pixel
    /// the mean colour of its sampled columns, ground hillshaded from the north-west. Alpha is the share of the
    /// pixel's columns sampled (0 where nothing is known). Thread safe.
    /// </summary>
    /// <param name="x0">Block X of the region's west edge.</param>
    /// <param name="z0">Block Z of the region's north edge.</param>
    /// <param name="widthPixels">Pixels across.</param>
    /// <param name="heightPixels">Pixels down.</param>
    /// <param name="zoom">Blocks per pixel along each axis, at least 1.</param>
    /// <returns>RGBA, row-major, four bytes per pixel.</returns>
    public byte[] Render(int x0, int z0, int widthPixels, int heightPixels, int zoom)
    {
        zoom = Math.Max(1, zoom);
        var sums = new int[widthPixels * heightPixels * 4];       // r, g, b, count
        long xEnd = x0 + (long)widthPixels * zoom, zEnd = z0 + (long)heightPixels * zoom;
        int cx0 = FloorDiv(x0, ChunkBlocks), cz0 = FloorDiv(z0, ChunkBlocks);
        int cx1 = FloorDiv((int)(xEnd - 1), ChunkBlocks), cz1 = FloorDiv((int)(zEnd - 1), ChunkBlocks);

        for (int cz = cz0; cz <= cz1; cz++)
        for (int cx = cx0; cx <= cx1; cx++)
        {
            if (!_chunks.TryGetValue(Key(cx, cz), out ChunkSurface chunk)) continue;
            _chunks.TryGetValue(Key(cx - 1, cz), out ChunkSurface west);
            _chunks.TryGetValue(Key(cx + 1, cz), out ChunkSurface east);
            _chunks.TryGetValue(Key(cx, cz - 1), out ChunkSurface north);
            _chunks.TryGetValue(Key(cx, cz + 1), out ChunkSurface south);

            for (int lz = 0; lz < ChunkBlocks; lz++)
            {
                int z = cz * ChunkBlocks + lz;
                if (z < z0 || z >= zEnd) continue;
                int row = (z - z0) / zoom;
                for (int lx = 0; lx < ChunkBlocks; lx++)
                {
                    int x = cx * ChunkBlocks + lx;
                    if (x < x0 || x >= xEnd) continue;
                    int i = lz * ChunkBlocks + lx;
                    if (chunk.Kind[i] == SurfaceKind.Unknown) continue;

                    int h = chunk.Height[i];
                    int hw = lx > 0 ? chunk.Height[i - 1] : west?.Height[i + ChunkBlocks - 1] ?? h;
                    int he = lx < ChunkBlocks - 1 ? chunk.Height[i + 1] : east?.Height[i - ChunkBlocks + 1] ?? h;
                    int hn = lz > 0 ? chunk.Height[i - ChunkBlocks] : north?.Height[i + ChunkColumns - ChunkBlocks] ?? h;
                    int hs = lz < ChunkBlocks - 1 ? chunk.Height[i + ChunkBlocks] : south?.Height[i - ChunkColumns + ChunkBlocks] ?? h;
                    // Facing north-west lights up, south-east darkens: 6 % per block of slope each way.
                    double shade = Math.Clamp(1.0 + 0.06 * ((hw - he) + (hn - hs)), 0.55, 1.45);
                    (byte r, byte g, byte b) = SurfacePalette.Colour(chunk.Kind[i], chunk.Depth[i], shade);

                    int pixel = (row * widthPixels + (x - x0) / zoom) * 4;
                    sums[pixel] += r;
                    sums[pixel + 1] += g;
                    sums[pixel + 2] += b;
                    sums[pixel + 3]++;
                }
            }
        }

        var rgba = new byte[widthPixels * heightPixels * 4];
        int area = zoom * zoom;
        for (int p = 0; p < widthPixels * heightPixels; p++)
        {
            int n = sums[4 * p + 3];
            if (n == 0) continue;
            rgba[4 * p] = (byte)((sums[4 * p] + n / 2) / n);
            rgba[4 * p + 1] = (byte)((sums[4 * p + 1] + n / 2) / n);
            rgba[4 * p + 2] = (byte)((sums[4 * p + 2] + n / 2) / n);
            rgba[4 * p + 3] = (byte)((255 * n + area / 2) / area);
        }
        return rgba;
    }

    /// <summary>The share of each surface kind among the sampled columns of a region.</summary>
    /// <param name="x0">Block X of the region's west edge.</param>
    /// <param name="z0">Block Z of the region's north edge.</param>
    /// <param name="size">Edge of the square region, blocks.</param>
    /// <returns>Per kind (indexed by <see cref="SurfaceKind"/>), the share of the region's columns.</returns>
    public double[] Shares(int x0, int z0, int size)
    {
        var counts = new long[Enum.GetValues<SurfaceKind>().Length];
        for (int cz = FloorDiv(z0, ChunkBlocks); cz <= FloorDiv(z0 + size - 1, ChunkBlocks); cz++)
        for (int cx = FloorDiv(x0, ChunkBlocks); cx <= FloorDiv(x0 + size - 1, ChunkBlocks); cx++)
        {
            if (!_chunks.TryGetValue(Key(cx, cz), out ChunkSurface chunk))
            {
                counts[0] += ChunkColumns;
                continue;
            }
            foreach (SurfaceKind kind in chunk.Kind) counts[(int)kind]++;
        }
        double total = Math.Max(1, counts.Sum());
        return counts.Select(c => c / total).ToArray();
    }

    /// <summary>Blocks of fluid from <paramref name="y"/> down to the first solid block (at most 255).</summary>
    private static int WaterDepth(IBlockAccessor blocks, BlockPos pos, int x, int y, int z, int bottom)
    {
        int depth = 0;
        for (int at = y; at >= bottom && depth < 255; at--, depth++)
        {
            pos.Set(x, at, z);
            Block solid = blocks.GetBlock(pos, BlockLayersAccess.Solid);
            if (solid.Id != 0 && !SurfacePalette.IsVegetation(solid)) break;
        }
        return depth;
    }

    /// <summary>Drops the oldest tenth of the chunk columns.</summary>
    private void DropOldest()
    {
        long[] oldest = _chunks.OrderBy(e => e.Value.Seq).Take(MaxChunks / 10).Select(e => e.Key).ToArray();
        foreach (long key in oldest) _chunks.TryRemove(key, out _);
    }

    /// <summary>A chunk column's key: X in the high half, Z in the low.</summary>
    private static long Key(int chunkX, int chunkZ) => ((long)chunkX << 32) | (uint)chunkZ;

    /// <summary>Floor division.</summary>
    private static int FloorDiv(int a, int b) => (int)Math.Floor(a / (double)b);
}

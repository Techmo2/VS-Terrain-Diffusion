using System;
using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using static VSTerrainDiffusion.Core.IntMath;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>What the water standing in a column belongs to.</summary>
public enum ColumnSea : byte
{
    /// <summary>Not under the sea: dry land, or a river away from its mouth. Any water there is fresh.</summary>
    None,

    /// <summary>The open sea: salt water.</summary>
    Open,

    /// <summary>
    /// Below 0 m but cut off from the open sea: a land-locked hollow. Fresh water, which the lakes fill to its
    /// spill level where the hollow lies within one of their boxes (<see cref="OpenSea.HollowsWithin"/>), and
    /// which stands at sea level otherwise.
    /// </summary>
    Hollow
}

/// <summary>
/// Which columns below the model's sea level belong to the open sea, and which are land-locked hollows or
/// river channels that hold fresh water.
/// </summary>
/// <remarks>
/// <para><b>The rule.</b> The cells below 0 m that are not part of a river zone (within
/// <see cref="RiverZoneBlocks"/> of a Rivers channel) are joined into 8-connected bodies. A body at least
/// <see cref="HollowExtentBlocks"/> across, along either axis, is the open sea; a smaller one is a hollow.
/// River zones are left out of the bodies so that a river cut to sea level does not join every hollow beside it
/// to the sea and turn itself salt. A river zone column is the sea's only where its river has opened into it:
/// where most of the columns outside river zones within <see cref="MouthRadiusBlocks"/> (a square) are open sea.
/// So a river turns salt at the coastline.</para>
///
/// <para><b>Seamless.</b> Every column's answer is the same whichever tile asks. A tile is classified over a
/// window reaching <see cref="MarginBlocks"/> past it on every side. A body smaller than
/// <see cref="HollowExtentBlocks"/> that touches the tile fits inside the window, so it is seen whole. A body
/// the window clips reaches its edge, at least <see cref="HollowExtentBlocks"/> from the tile, so it is the open
/// sea either way, and a body touching the window's edge counts as such. The same holds for every column within
/// <see cref="MouthRadiusBlocks"/> of the tile, which the river mouth rule reads: the margin is the extent plus
/// that radius.</para>
///
/// <para><b>Cost.</b> A tile is classified once while it is held (<see cref="ConditionalWeakTable{TKey,TValue}"/>
/// on the tile). One with no column below 0 m within <see cref="MouthRadiusBlocks"/> reads nothing past that,
/// and one in open water throughout costs no flood. Rivers' channels are sampled once per tile, on a coarse grid,
/// only for tiles the answer depends on. The window lies within the terrain a chunk's generation reads anyway
/// (<see cref="TerrainFootprint"/>); the lakes, which read further, find their hollows box by box instead
/// (<see cref="HollowsWithin"/>), so that they read no terrain past their boxes.</para>
///
/// <para>Thread safe.</para>
/// </remarks>
public sealed class OpenSea
{
    /// <summary>
    /// The extent, in blocks along either axis, from which a body of water below 0 m is the open sea rather
    /// than a hollow.
    /// </summary>
    public const int HollowExtentBlocks = 128;

    /// <summary>
    /// Half the side of the square a river zone column looks across to see whether it is the sea's. Wider than
    /// a zone's half-width over the sea (a channel's half-width, at most 50, plus <see cref="RiverZoneBlocks"/>),
    /// so that a column in the middle of a channel drawn out over the sea still sees the sea beyond its zone.
    /// </summary>
    public const int MouthRadiusBlocks = 192;

    /// <summary>
    /// How far outside a Rivers channel its zone reaches, in blocks. The river base model cuts its valley below
    /// 0 m wider than Rivers' channel: inland, on seed 777 (2026-12-22), 99 % of the columns below 0 m lay
    /// within 54 blocks of a channel's edge and all within 87. Left out of the zone, those banks join the sea
    /// at the river's mouth and turn salt beside a fresh river.
    /// </summary>
    public const int RiverZoneBlocks = 96;

    /// <summary>How far past a tile its window reaches (see the remarks).</summary>
    public const int MarginBlocks = HollowExtentBlocks + MouthRadiusBlocks;

    /// <summary>Blocks per chunk edge, the unit Rivers is sampled in.</summary>
    private const int ChunkBlocks = 32;

    /// <summary>
    /// Side of the squares river zones are sampled in, in blocks: every column of a square takes the zone of its
    /// centre. A zone reaches <see cref="RiverZoneBlocks"/> past its channel, so a few blocks either way change
    /// nothing that matters, and sampling every column made zones most of the cost of telling the sea apart.
    /// </summary>
    private const int ZoneStepBlocks = 8;

    /// <summary>Window flag: the model puts the column below 0 m.</summary>
    private const byte Below = 1;

    /// <summary>Window flag: the column is in a river zone.</summary>
    private const byte Zone = 2;

    /// <summary>Window flag: the column's body has been flooded.</summary>
    private const byte Visited = 4;

    /// <summary>Window flag: the column's body is the open sea.</summary>
    private const byte Sea = 8;

    /// <summary>The world's terrain tiles.</summary>
    private readonly TerrainDiffusionProvider _provider;

    /// <summary>Every tile's classification, for as long as the tile is held.</summary>
    private readonly ConditionalWeakTable<TerrainTile, TileSea> _tiles = new();

    /// <summary>Every tile's river zones, for as long as the tile is held.</summary>
    private readonly ConditionalWeakTable<TerrainTile, TileZones> _zones = new();

    /// <summary>Tiles classified, for <see cref="Describe"/>.</summary>
    private long _tilesClassified;

    /// <summary>Stopwatch ticks spent classifying tiles, tiles generated for their windows included.</summary>
    private long _classifyTicks;

    /// <summary>Squares searched for the lakes' hollows (<see cref="HollowsWithin"/>), for <see cref="Describe"/>.</summary>
    private long _squaresSearched;

    /// <summary>Stopwatch ticks spent searching squares for hollows.</summary>
    private long _searchTicks;

    /// <summary>The answer for a tile in open water throughout, shared: never written.</summary>
    private readonly ColumnSea[] _allOpen;

    /// <summary><see cref="Classify"/>, made once rather than per lookup.</summary>
    private readonly ConditionalWeakTable<TerrainTile, TileSea>.CreateValueCallback _classify;

    /// <summary><see cref="ZonesOf"/>, made once rather than per lookup.</summary>
    private readonly ConditionalWeakTable<TerrainTile, TileZones>.CreateValueCallback _zonesOf;

    /// <summary>A classifier for one world.</summary>
    /// <param name="provider">The world's terrain tiles.</param>
    public OpenSea(TerrainDiffusionProvider provider)
    {
        _provider = provider;
        _allOpen = new ColumnSea[provider.TileSize * provider.TileSize];
        Array.Fill(_allOpen, ColumnSea.Open);
        _classify = Classify;
        _zonesOf = ZonesOf;
    }

    /// <summary>
    /// What every column of a tile belongs to, row-major as the tile's arrays (<see cref="TerrainTile.Index"/>);
    /// null when none is under the sea or a hollow. Never write to it.
    /// </summary>
    /// <remarks>
    /// A chunk peek (<see cref="ChunkPeekScope"/>) that finds the tile unclassified gets the plain rule instead,
    /// every column below 0 m the sea's: classifying reads tiles up to <see cref="MarginBlocks"/> away, and a
    /// peek's chunks are thrown away.
    /// </remarks>
    /// <param name="tile">The tile.</param>
    /// <returns>The tile's columns, or null.</returns>
    public ColumnSea[] For(TerrainTile tile)
    {
        if (_tiles.TryGetValue(tile, out TileSea known)) return known.Columns;
        if (ChunkPeekScope.Active) return BelowZero(tile);
        return _tiles.GetValue(tile, _classify).Columns;
    }

    /// <summary>What one column of a tile belongs to.</summary>
    /// <param name="tile">The tile.</param>
    /// <param name="index">The column's index in the tile (<see cref="TerrainTile.Index"/>).</param>
    public ColumnSea At(TerrainTile tile, int index) => For(tile)?[index] ?? ColumnSea.None;

    /// <summary>Whether a column of a tile holds salt water: the open sea's.</summary>
    /// <param name="tile">The tile.</param>
    /// <param name="index">The column's index in the tile (<see cref="TerrainTile.Index"/>).</param>
    public bool IsOpen(TerrainTile tile, int index) => At(tile, index) == ColumnSea.Open;

    /// <summary>
    /// The land-locked hollows of a square of heights, judged from the square alone: the bodies (as
    /// <see cref="For"/> forms them) that lie wholly inside it, short of its edge, and are narrower than
    /// <see cref="HollowExtentBlocks"/>. For the lakes (<see cref="WorldWater"/>), whose every box must read
    /// the same whichever box is solved, without reading terrain past the boxes it reads already.
    /// </summary>
    /// <remarks>
    /// Every column marked is one <see cref="For"/> calls a <see cref="ColumnSea.Hollow"/>: a body that does not
    /// reach the square's edge is seen whole. A hollow the edge cuts is left unmarked; it holds fresh water at
    /// sea level rather than a lake filled to its spill level.
    /// </remarks>
    /// <param name="blockX0">Block X of the square's first column.</param>
    /// <param name="blockZ0">Block Z of the square's first row.</param>
    /// <param name="size">The square's side, in blocks.</param>
    /// <param name="heights">The model's elevation over it, metres, row-major (<see cref="TerrainTile.ElevationMeters"/>).</param>
    /// <returns>Per column, row-major, whether it is a hollow; null when none is.</returns>
    public bool[] HollowsWithin(int blockX0, int blockZ0, int size, ReadOnlySpan<float> heights)
    {
        long start = Stopwatch.GetTimestamp();
        var window = new Window(blockX0, blockZ0, size);
        byte[] flags = ArrayPool<byte>.Shared.Rent(window.Cells);
        int[] queue = null;
        try
        {
            bool any = false;
            for (int cell = 0; cell < window.Cells; cell++)
            {
                bool below = heights[cell] < 0f;
                flags[cell] = below ? Below : (byte)0;
                any |= below;
            }
            if (!any) return null;
            ReadZones(window, flags, 0, 0);

            queue = ArrayPool<int>.Shared.Rent(window.Cells);
            bool[] hollows = null;
            for (int cell = 0; cell < window.Cells; cell++)
            {
                if ((flags[cell] & (Below | Zone | Visited)) == Below) Flood(window, flags, queue, cell);
                if ((flags[cell] & (Below | Zone | Sea)) == Below) (hollows ??= new bool[window.Cells])[cell] = true;
            }
            return hollows;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(flags);
            if (queue != null) ArrayPool<int>.Shared.Return(queue);
            Interlocked.Add(ref _searchTicks, Stopwatch.GetTimestamp() - start);
            Interlocked.Increment(ref _squaresSearched);
        }
    }

    /// <summary>One line on the work done, for <c>/tdiff status</c>.</summary>
    /// <returns>The line.</returns>
    public string Describe()
    {
        long tiles = Interlocked.Read(ref _tilesClassified), squares = Interlocked.Read(ref _squaresSearched);
        double tileMs = Interlocked.Read(ref _classifyTicks) * 1000.0 / Stopwatch.Frequency;
        double squareMs = Interlocked.Read(ref _searchTicks) * 1000.0 / Stopwatch.Frequency;
        return $"{tiles} tiles classified ({(tiles > 0 ? tileMs / tiles : 0):0.#} ms each), " +
               $"{squares} lake boxes searched for hollows ({(squares > 0 ? squareMs / squares : 0):0.#} ms each)";
    }

    /// <summary>The plain rule, for a peek: every column below 0 m the sea's.</summary>
    private static ColumnSea[] BelowZero(TerrainTile tile)
    {
        ColumnSea[] columns = null;
        float[] elevation = tile.ElevationMeters;
        for (int i = 0; i < elevation.Length; i++)
        {
            if (elevation[i] < 0f) (columns ??= new ColumnSea[elevation.Length])[i] = ColumnSea.Open;
        }
        return columns;
    }

    /// <summary>
    /// Classifies a tile over its window: reads the window's elevations and river zones, floods the bodies that
    /// reach within <see cref="MouthRadiusBlocks"/> of the tile, and settles each of the tile's columns.
    /// </summary>
    /// <param name="tile">The tile.</param>
    /// <returns>Its classification.</returns>
    private TileSea Classify(TerrainTile tile)
    {
        long start = Stopwatch.GetTimestamp();
        int size = tile.Size;
        var window = new Window(tile.BlockX - MarginBlocks, tile.BlockZ - MarginBlocks, size + 2 * MarginBlocks);
        byte[] flags = ArrayPool<byte>.Shared.Rent(window.Cells);
        int[] queue = null;
        try
        {
            Array.Clear(flags, 0, window.Cells);

            // The inner square: the tile and the columns its river mouths read. With nothing below 0 m there,
            // no column of the tile can be the sea's or a hollow, and nothing further out matters.
            int inner0 = MarginBlocks - MouthRadiusBlocks, inner1 = MarginBlocks + size + MouthRadiusBlocks;
            if (!ReadBelow(window, flags, inner0, inner0, inner1, inner1)) return TileSea.Dry;
            ReadBelow(window, flags, 0, 0, window.Side, window.Side);
            bool zones = ReadZones(window, flags, inner0, inner1);

            if (!zones && AllBelow(window, flags, inner0, inner1)) return new TileSea(_allOpen);

            queue = ArrayPool<int>.Shared.Rent(window.Cells);
            for (int z = inner0; z < inner1; z++)
            for (int x = inner0; x < inner1; x++)
            {
                int cell = z * window.Side + x;
                if ((flags[cell] & (Below | Zone | Visited)) == Below) Flood(window, flags, queue, cell);
            }

            return new TileSea(Settle(window, flags, size, inner0, inner1));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(flags);
            if (queue != null) ArrayPool<int>.Shared.Return(queue);
            Interlocked.Add(ref _classifyTicks, Stopwatch.GetTimestamp() - start);
            Interlocked.Increment(ref _tilesClassified);
        }
    }

    /// <summary>
    /// Marks <see cref="Below"/> over a rectangle of the window, in window cells, maximum exclusive, from the
    /// tiles under it (generating any not made yet). Returns whether any column is below 0 m.
    /// </summary>
    private bool ReadBelow(Window window, byte[] flags, int fromX, int fromZ, int toX, int toZ)
    {
        bool any = false;
        int tileSize = _provider.TileSize;
        int blockX0 = window.BlockX + fromX, blockZ0 = window.BlockZ + fromZ;
        int blockX1 = window.BlockX + toX, blockZ1 = window.BlockZ + toZ;
        for (int tz = FloorDiv(blockZ0, tileSize); tz <= FloorDiv(blockZ1 - 1, tileSize); tz++)
        for (int tx = FloorDiv(blockX0, tileSize); tx <= FloorDiv(blockX1 - 1, tileSize); tx++)
        {
            TerrainTile part = _provider.GetTile(tx, tz);
            int x0 = Math.Max(blockX0, part.BlockX), x1 = Math.Min(blockX1, part.BlockX + part.Size);
            int z0 = Math.Max(blockZ0, part.BlockZ), z1 = Math.Min(blockZ1, part.BlockZ + part.Size);
            float[] elevation = part.ElevationMeters;
            for (int z = z0; z < z1; z++)
            {
                int source = part.Index(x0 - part.BlockX, z - part.BlockZ);
                int target = (z - window.BlockZ) * window.Side + x0 - window.BlockX;
                for (int x = x0; x < x1; x++, source++, target++)
                {
                    if (!(elevation[source] < 0f)) continue;
                    flags[target] |= Below;
                    any = true;
                }
            }
        }
        return any;
    }

    /// <summary>
    /// Marks <see cref="Zone"/> from Rivers' channels, tile by tile, for the tiles the answer depends on: those
    /// over the inner square [<paramref name="inner0"/>, <paramref name="inner1"/>) of window cells, where every
    /// column counts (none when the two are equal), and those with a column below 0 m. Returns whether the window
    /// holds any river zone.
    /// </summary>
    private bool ReadZones(Window window, byte[] flags, int inner0, int inner1)
    {
        if (!RiversCompat.CanSampleNetwork) return false;

        bool any = false;
        int tileSize = _provider.TileSize;
        int blockX1 = window.BlockX + window.Side, blockZ1 = window.BlockZ + window.Side;
        for (int tz = FloorDiv(window.BlockZ, tileSize); tz <= FloorDiv(blockZ1 - 1, tileSize); tz++)
        for (int tx = FloorDiv(window.BlockX, tileSize); tx <= FloorDiv(blockX1 - 1, tileSize); tx++)
        {
            TerrainTile part = _provider.GetTile(tx, tz);
            int x0 = Math.Max(window.BlockX, part.BlockX) - window.BlockX;
            int x1 = Math.Min(blockX1, part.BlockX + part.Size) - window.BlockX;
            int z0 = Math.Max(window.BlockZ, part.BlockZ) - window.BlockZ;
            int z1 = Math.Min(blockZ1, part.BlockZ + part.Size) - window.BlockZ;
            bool overInner = x0 < inner1 && x1 > inner0 && z0 < inner1 && z1 > inner0;
            if (!overInner && !AnyFlag(window, flags, Below, x0, z0, x1, z1)) continue;

            bool[] zone = _zones.GetValue(part, _zonesOf).Cells;
            if (zone == null) continue;
            for (int z = z0; z < z1; z++)
            {
                int source = part.Index(x0 + window.BlockX - part.BlockX, z + window.BlockZ - part.BlockZ);
                int target = z * window.Side + x0;
                for (int x = x0; x < x1; x++, source++, target++)
                {
                    if (!zone[source]) continue;
                    flags[target] |= Zone;
                    any = true;
                }
            }
        }
        return any;
    }

    /// <summary>
    /// A tile's river zones, sampled chunk by chunk from Rivers on a <see cref="ZoneStepBlocks"/> grid; none where
    /// Rivers has no river near or cannot say (its region would not build: the column is then taken to be
    /// outside any zone).
    /// </summary>
    private TileZones ZonesOf(TerrainTile tile)
    {
        const int side = ChunkBlocks / ZoneStepBlocks;
        bool[] cells = null;
        var samples = new RiversCompat.Sample[side * side];
        int blockX1 = tile.BlockX + tile.Size, blockZ1 = tile.BlockZ + tile.Size;
        for (int chunkZ = FloorDiv(tile.BlockZ, ChunkBlocks); chunkZ <= FloorDiv(blockZ1 - 1, ChunkBlocks); chunkZ++)
        for (int chunkX = FloorDiv(tile.BlockX, ChunkBlocks); chunkX <= FloorDiv(blockX1 - 1, ChunkBlocks); chunkX++)
        {
            if (RiversCompat.SampleChunkGrid(chunkX, chunkZ, ZoneStepBlocks, samples) != RiversCompat.ChunkRivers.Sampled)
                continue;

            int x0 = Math.Max(tile.BlockX, chunkX * ChunkBlocks), x1 = Math.Min(blockX1, (chunkX + 1) * ChunkBlocks);
            int z0 = Math.Max(tile.BlockZ, chunkZ * ChunkBlocks), z1 = Math.Min(blockZ1, (chunkZ + 1) * ChunkBlocks);
            for (int z = z0; z < z1; z++)
            {
                int row = (z - chunkZ * ChunkBlocks) / ZoneStepBlocks * side;
                for (int x = x0; x < x1; x++)
                {
                    if (samples[row + (x - chunkX * ChunkBlocks) / ZoneStepBlocks].Distance > RiverZoneBlocks) continue;
                    (cells ??= new bool[tile.Size * tile.Size])[tile.Index(x - tile.BlockX, z - tile.BlockZ)] = true;
                }
            }
        }
        return new TileZones(cells);
    }

    /// <summary>Whether any cell of a rectangle of the window, maximum exclusive, carries <paramref name="flag"/>.</summary>
    private static bool AnyFlag(Window window, byte[] flags, byte flag, int x0, int z0, int x1, int z1)
    {
        for (int z = z0; z < z1; z++)
        {
            int row = z * window.Side;
            for (int x = x0; x < x1; x++)
            {
                if ((flags[row + x] & flag) != 0) return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Whether every cell of the inner square is below 0 m: one body, wider than any hollow, so the open sea.
    /// Only asked with no river zone in the window.
    /// </summary>
    private static bool AllBelow(Window window, byte[] flags, int inner0, int inner1)
    {
        for (int z = inner0; z < inner1; z++)
        {
            int row = z * window.Side;
            for (int x = inner0; x < inner1; x++)
            {
                if ((flags[row + x] & Below) == 0) return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Floods the body holding <paramref name="seed"/> over the window, 8-connected through columns below 0 m
    /// outside river zones, and marks it <see cref="Visited"/>, and <see cref="Sea"/> if it is the open sea:
    /// as wide as <see cref="HollowExtentBlocks"/>, or reaching the window's edge.
    /// </summary>
    /// <param name="window">The window.</param>
    /// <param name="flags">Its flags.</param>
    /// <param name="queue">Scratch for the body's cells, at least <see cref="Window.Cells"/> long.</param>
    /// <param name="seed">A cell of the body.</param>
    private static void Flood(Window window, byte[] flags, int[] queue, int seed)
    {
        int side = window.Side;
        int minX = int.MaxValue, maxX = int.MinValue, minZ = int.MaxValue, maxZ = int.MinValue;
        bool edge = false;

        int head = 0, tail = 0;
        queue[tail++] = seed;
        flags[seed] |= Visited;
        while (head < tail)
        {
            int cell = queue[head++];
            int z = cell / side, x = cell - z * side;
            if (x < minX) minX = x;
            if (x > maxX) maxX = x;
            if (z < minZ) minZ = z;
            if (z > maxZ) maxZ = z;
            if (x == 0 || z == 0 || x == side - 1 || z == side - 1) edge = true;

            for (int dz = -1; dz <= 1; dz++)
            {
                int nz = z + dz;
                if ((uint)nz >= (uint)side) continue;
                for (int dx = -1; dx <= 1; dx++)
                {
                    int nx = x + dx;
                    if ((uint)nx >= (uint)side) continue;
                    int next = nz * side + nx;
                    if ((flags[next] & (Below | Zone | Visited)) != Below) continue;
                    flags[next] |= Visited;
                    queue[tail++] = next;
                }
            }
        }

        bool open = edge || maxX - minX + 1 >= HollowExtentBlocks || maxZ - minZ + 1 >= HollowExtentBlocks;
        if (!open) return;
        for (int i = 0; i < tail; i++) flags[queue[i]] |= Sea;
    }

    /// <summary>
    /// Each column of the tile: the open sea or a hollow by its body, and a river zone column the sea's where
    /// most columns outside river zones in the square around it are (see the remarks). Null if none is either.
    /// </summary>
    private static ColumnSea[] Settle(Window window, byte[] flags, int size, int inner0, int inner1)
    {
        int side = window.Side;
        var columns = new ColumnSea[size * size];
        bool any = false, anyZone = false;
        for (int z = 0; z < size; z++)
        {
            int row = (z + MarginBlocks) * side + MarginBlocks;
            for (int x = 0; x < size; x++)
            {
                byte flag = flags[row + x];
                if ((flag & Zone) != 0)
                {
                    anyZone = true;
                    continue;
                }
                if ((flag & Below) == 0) continue;
                columns[z * size + x] = (flag & Sea) != 0 ? ColumnSea.Open : ColumnSea.Hollow;
                any = true;
            }
        }

        if (anyZone) any |= SettleMouths(window, flags, size, inner0, inner1, columns);
        return any ? columns : null;
    }

    /// <summary>
    /// Settles the tile's river zone columns by the river mouth rule, with summed-area tables over the inner
    /// square of the open sea's columns and of every column outside river zones. Returns whether any is the
    /// sea's.
    /// </summary>
    private static bool SettleMouths(Window window, byte[] flags, int size, int inner0, int inner1, ColumnSea[] columns)
    {
        int side = window.Side, span = inner1 - inner0, stride = span + 1;
        int[] sea = ArrayPool<int>.Shared.Rent(stride * stride);
        int[] outside = ArrayPool<int>.Shared.Rent(stride * stride);
        try
        {
            Array.Clear(sea, 0, stride);
            Array.Clear(outside, 0, stride);
            for (int z = 0; z < span; z++)
            {
                int row = (z + inner0) * side + inner0, above = z * stride, here = above + stride;
                sea[here] = outside[here] = 0;
                int seaRun = 0, outsideRun = 0;
                for (int x = 0; x < span; x++)
                {
                    byte flag = flags[row + x];
                    if ((flag & Zone) == 0)
                    {
                        outsideRun++;
                        if ((flag & Sea) != 0) seaRun++;
                    }
                    sea[here + x + 1] = sea[above + x + 1] + seaRun;
                    outside[here + x + 1] = outside[above + x + 1] + outsideRun;
                }
            }

            bool any = false;
            int offset = MarginBlocks - inner0;   // the tile's first column within the inner square
            for (int z = 0; z < size; z++)
            {
                int row = (z + MarginBlocks) * side + MarginBlocks;
                for (int x = 0; x < size; x++)
                {
                    if ((flags[row + x] & Zone) == 0) continue;
                    // The square around the column, within the inner square by construction.
                    int top = z + offset - MouthRadiusBlocks, bottom = z + offset + MouthRadiusBlocks + 1;
                    int left = x + offset - MouthRadiusBlocks, right = x + offset + MouthRadiusBlocks + 1;
                    int seaCount = Sum(sea, stride, top, left, bottom, right);
                    int outsideCount = Sum(outside, stride, top, left, bottom, right);
                    if (2 * seaCount <= outsideCount) continue;
                    columns[z * size + x] = ColumnSea.Open;
                    any = true;
                }
            }
            return any;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(sea);
            ArrayPool<int>.Shared.Return(outside);
        }
    }

    /// <summary>The sum over rows [top, bottom) and columns [left, right) of a summed-area table.</summary>
    private static int Sum(int[] table, int stride, int top, int left, int bottom, int right) =>
        table[bottom * stride + right] - table[top * stride + right] - table[bottom * stride + left] + table[top * stride + left];

    /// <summary>The square a tile is classified over.</summary>
    /// <param name="BlockX">Block X of its first column.</param>
    /// <param name="BlockZ">Block Z of its first row.</param>
    /// <param name="Side">Its side, in blocks.</param>
    private readonly record struct Window(int BlockX, int BlockZ, int Side)
    {
        /// <summary>Its cells, row-major.</summary>
        public int Cells => Side * Side;
    }

    /// <summary>A tile's classification (<see cref="For"/>).</summary>
    /// <param name="Columns">Per column, or null when none is the sea's or a hollow.</param>
    private sealed record TileSea(ColumnSea[] Columns)
    {
        /// <summary>A tile with no column of either.</summary>
        public static readonly TileSea Dry = new((ColumnSea[])null);
    }

    /// <summary>A tile's river zone columns.</summary>
    /// <param name="Cells">Per column, row-major; null when there are none.</param>
    private sealed record TileZones(bool[] Cells);
}

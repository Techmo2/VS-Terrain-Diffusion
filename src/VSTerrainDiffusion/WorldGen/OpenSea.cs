using System;
using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using VSTerrainDiffusion.Core;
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
    /// Below 0 m but cut off from the open sea: a land-locked hollow, or a body beyond the open sea's reach
    /// (<see cref="OpenSea.SeaReachBlocks"/>). Fresh water, which the lakes fill to its spill level where the
    /// hollow lies within one of their boxes (<see cref="OpenSea.HollowsWithin"/>), and which stands at sea level
    /// otherwise.
    /// </summary>
    Hollow,

    /// <summary>
    /// A land-locked hollow whose water at sea level would cover fewer than
    /// <see cref="DiffusionWorldSettings.MinLakeColumns"/> columns: left dry, as the lakes leave their small bodies of water (<see cref="TerrainDiffusion.Water.Valleys.SmallLakes"/>),
    /// unless a lake large enough stands over it.
    /// </summary>
    Puddle
}

/// <summary>
/// Which columns below the model's sea level belong to the open sea, and which are land-locked hollows, lakes at
/// sea level or river channels that hold fresh water.
/// </summary>
/// <remarks>
/// <para><b>The rule.</b> The cells below 0 m that are not part of a river zone (within
/// <see cref="RiverZoneBlocks"/> of a Rivers channel) are joined into 8-connected bodies. A body narrower than
/// <see cref="HollowExtentBlocks"/> along both axes is a hollow. A wider one is the open sea where it lies within
/// <see cref="SeaReachBlocks"/> of the coarse model's sea (<see cref="CoarseSea"/>) through its own water, counted
/// in 8-connected steps from its columns the coarse model puts below 0 m, and fresh beyond: a body wider than a
/// hollow that the coarse model holds no sea in is a lake at sea level. River zones are left out of the bodies so
/// that a river cut to sea level does not join every hollow beside it to the sea and turn itself salt. A river
/// zone column is the sea's only where its river has opened into it: where most of the columns outside river
/// zones within <see cref="MouthRadiusBlocks"/> (a square) are open sea. So a river turns salt at the
/// coastline.</para>
///
/// <para><b>Puddles.</b> A hollow's water stands at sea level over the columns whose ground lies below the water's
/// surface block. Where those columns, 8-connected, number fewer than <see cref="DiffusionWorldSettings.MinLakeColumns"/>, they
/// are a <see cref="ColumnSea.Puddle"/> and stay dry: the same rule the lakes follow, so that the coast is not
/// strewn with one-block ponds. A hollow is narrower than the window's margin, so each is counted whole,
/// whatever the minimum. Bodies as wide as <see cref="HollowExtentBlocks"/> are never puddles.</para>
///
/// <para><b>Why the coarse sea.</b> It is the one sea every river ends at, and the base model's coast follows it
/// to within about a coarse cell (measured on 2026-12-19: a median 128 blocks apart, 90th percentile 590, at 768
/// blocks a cell). So the open sea reaches a coarse cell past it, as far as the model draws the sea there, and an
/// inlet longer than that turns fresh beyond, as an estuary would. A body only its size made the open sea before
/// 2026-12-28: a land-locked lake 128 blocks across was salt. The water's level and extent are the same either
/// way, and other mods still see every column below 0 m as the sea: the ocean map
/// (<see cref="DiffusionOceanMapLayer"/>) and the heights they read are the model's.</para>
///
/// <para><b>Seamless.</b> Every column's answer is the same whichever tile asks. A tile is classified over a
/// window reaching <see cref="MarginBlocks"/> past it on every side: the larger of
/// <see cref="HollowExtentBlocks"/> and <see cref="SeaReachBlocks"/>, plus <see cref="MouthRadiusBlocks"/>, which
/// the river mouth rule reads. Size: a body narrower than <see cref="HollowExtentBlocks"/> that touches the tile,
/// or a column within <see cref="MouthRadiusBlocks"/> of it, fits inside the window, so it is seen whole; a body
/// the window clips reaches its edge, at least that far from the tile, so it is wide either way, and a body
/// touching the window's edge counts as such. Reach: a way through the water no longer than
/// <see cref="SeaReachBlocks"/> stays within that many blocks of its column, so inside the window for each of
/// those columns, and a way that leaves the window is longer. And whether a column is in the coarse sea is read
/// at the centre of its own world-aligned <see cref="SeedStepBlocks"/> square, from that square's own
/// coordinates (<see cref="CoarseSea.ElevationRoots(ReadOnlySpan{double}, ReadOnlySpan{double}, Span{float})"/>),
/// the same in every window.</para>
///
/// <para><b>Cost.</b> A tile is classified once while it is held (<see cref="ConditionalWeakTable{TKey,TValue}"/>
/// on the tile). One with no column below 0 m within <see cref="MouthRadiusBlocks"/> reads nothing past that,
/// and one in the coarse sea's open water throughout costs no flood. Rivers' channels are sampled once per tile,
/// on a coarse grid, only for tiles the answer depends on. The lakes, which read further, find their hollows box
/// by box instead (<see cref="HollowsWithin"/>), so that they read no terrain past their boxes.</para>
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

    /// <summary>
    /// Side of the world-aligned squares the coarse sea is read in, in blocks: every column of a square is in the
    /// coarse sea where the square's centre is. The coarse map changes over a coarse cell, hundreds of blocks, so
    /// reading it at every column would change nothing that matters.
    /// </summary>
    public const int SeedStepBlocks = 1 << SeedShift;

    /// <summary>log2 of <see cref="SeedStepBlocks"/>: a column's square is its block coordinates shifted by this.</summary>
    private const int SeedShift = 3;

    /// <summary>
    /// How far the open sea reaches from the coarse model's sea through its own water, in coarse cells (see the
    /// remarks).
    /// </summary>
    public const int SeaReachCells = 1;

    /// <summary>
    /// How far the open sea reaches from the coarse model's sea through its own water, in 8-connected steps:
    /// <see cref="SeaReachCells"/> coarse cells.
    /// </summary>
    public int SeaReachBlocks { get; }

    /// <summary>How far past a tile its window reaches (see the remarks).</summary>
    public int MarginBlocks { get; }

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

    /// <summary>Window flag: the column's body is wider than a hollow (<see cref="HollowExtentBlocks"/>).</summary>
    private const byte Wide = 8;

    /// <summary>Window flag: the column is the open sea's: wide, and within reach of the coarse sea.</summary>
    private const byte Sea = 16;

    /// <summary>Window flag: the column's ground lies below the surface block of water at sea level, so would hold
    /// some.</summary>
    private const byte Deep = 32;

    /// <summary>Window flag: a hollow's column counted into its body of water (<see cref="MarkPuddles"/>).</summary>
    private const byte Counted = 64;

    /// <summary>Window flag: the column's body of water is under <see cref="DiffusionWorldSettings.MinLakeColumns"/>.</summary>
    private const byte Small = 128;

    /// <summary>The world's terrain tiles.</summary>
    private readonly TerrainDiffusionProvider _provider;

    /// <summary>The highest ground block that water at sea level covers: the sea's surface block is one below the
    /// sea level, and water stands above the ground.</summary>
    private readonly int _highestFloodedGround;

    /// <summary>The fewest columns a hollow's body of water keeps (<see cref="DiffusionWorldSettings.MinLakeColumns"/>).</summary>
    private readonly int _minLakeColumns;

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
        _highestFloodedGround = provider.Settings.SeaLevel - 2;
        _minLakeColumns = provider.Settings.MinLakeColumns;
        SeaReachBlocks = SeaReachCells * provider.CoarseCellBlocks;
        MarginBlocks = Math.Max(HollowExtentBlocks, SeaReachBlocks) + MouthRadiusBlocks;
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
    /// Every column marked is one <see cref="For"/> calls a <see cref="ColumnSea.Hollow"/> or a
    /// <see cref="ColumnSea.Puddle"/>: a body that does not reach the square's edge is seen whole. A hollow the edge cuts is left unmarked; it holds fresh water at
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
                if ((flags[cell] & (Below | Zone | Wide)) == Below) (hollows ??= new bool[window.Cells])[cell] = true;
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
    /// reach within <see cref="MouthRadiusBlocks"/> of the tile, finds how far the wide ones lie from the coarse
    /// sea, and settles each of the tile's columns.
    /// </summary>
    /// <param name="tile">The tile.</param>
    /// <returns>Its classification.</returns>
    private TileSea Classify(TerrainTile tile)
    {
        long start = Stopwatch.GetTimestamp();
        int size = tile.Size, margin = MarginBlocks;
        var window = new Window(tile.BlockX - margin, tile.BlockZ - margin, size + 2 * margin);
        byte[] flags = ArrayPool<byte>.Shared.Rent(window.Cells);
        int[] queue = null;
        CoarseGrid coarse = null;
        try
        {
            Array.Clear(flags, 0, window.Cells);

            // The inner square: the tile and the columns its river mouths read. With nothing below 0 m there,
            // no column of the tile can be the sea's or a hollow, and nothing further out matters.
            int inner0 = margin - MouthRadiusBlocks, inner1 = margin + size + MouthRadiusBlocks;
            if (!ReadBelow(window, flags, inner0, inner0, inner1, inner1)) return TileSea.Dry;
            ReadBelow(window, flags, 0, 0, window.Side, window.Side);
            bool zones = ReadZones(window, flags, inner0, inner1);

            // Open water throughout, all of it in the coarse sea: one body wider than any hollow, every column at
            // the coarse sea itself.
            if (!zones && AllBelow(window, flags, inner0, inner1))
            {
                coarse = ReadCoarse(window);
                if (coarse.AllSea(window, inner0, inner1)) return new TileSea(_allOpen);
            }

            queue = ArrayPool<int>.Shared.Rent(window.Cells);
            bool anyWide = false, anyHollow = false;
            for (int z = inner0; z < inner1; z++)
            for (int x = inner0; x < inner1; x++)
            {
                int cell = z * window.Side + x;
                if ((flags[cell] & (Below | Zone | Visited)) != Below) continue;
                bool wide = Flood(window, flags, queue, cell);
                anyWide |= wide;
                anyHollow |= !wide;
            }

            if (anyWide) ReachFromSea(window, flags, queue, coarse ??= ReadCoarse(window), SeaReachBlocks);
            if (anyHollow && _minLakeColumns > 1) MarkPuddles(window, flags, queue, size, margin);
            return new TileSea(Settle(window, flags, size, margin, inner0, inner1));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(flags);
            if (queue != null) ArrayPool<int>.Shared.Return(queue);
            coarse?.Dispose();
            Interlocked.Add(ref _classifyTicks, Stopwatch.GetTimestamp() - start);
            Interlocked.Increment(ref _tilesClassified);
        }
    }

    /// <summary>The coarse model's elevation at every <see cref="SeedStepBlocks"/> square the window overlaps.</summary>
    private CoarseGrid ReadCoarse(Window window)
    {
        // A side of the window touches at most this many squares, wherever it starts.
        int firstX = window.BlockX >> SeedShift, firstZ = window.BlockZ >> SeedShift;
        int count = ((window.Side + SeedStepBlocks - 1) >> SeedShift) + 1;
        var grid = new CoarseGrid(firstX, firstZ, count);

        // Each coordinate from its square's own centre block, so a square reads the same in every window.
        double[] rows = ArrayPool<double>.Shared.Rent(count), columns = ArrayPool<double>.Shared.Rent(count);
        try
        {
            const int centre = SeedStepBlocks / 2;
            for (int k = 0; k < count; k++)
            {
                rows[k] = _provider.CoarseRowOf(((firstZ + k) << SeedShift) + centre);
                columns[k] = _provider.CoarseColumnOf(((firstX + k) << SeedShift) + centre);
            }
            _provider.CoarseSea.ElevationRoots(rows.AsSpan(0, count), columns.AsSpan(0, count), grid.Roots);
        }
        finally
        {
            ArrayPool<double>.Shared.Return(rows);
            ArrayPool<double>.Shared.Return(columns);
        }
        return grid;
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
            int[] surface = part.SurfaceY;
            for (int z = z0; z < z1; z++)
            {
                int source = part.Index(x0 - part.BlockX, z - part.BlockZ);
                int target = (z - window.BlockZ) * window.Side + x0 - window.BlockX;
                for (int x = x0; x < x1; x++, source++, target++)
                {
                    if (!(elevation[source] < 0f)) continue;
                    flags[target] |= surface[source] <= _highestFloodedGround ? (byte)(Below | Deep) : Below;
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
    /// Whether every cell of the inner square is below 0 m: one body, wider than any hollow. Only asked with no
    /// river zone in the window.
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
    /// outside river zones, and marks it <see cref="Visited"/>, and <see cref="Wide"/> if it is wider than a
    /// hollow: as wide as <see cref="HollowExtentBlocks"/>, or reaching the window's edge. Returns whether it is.
    /// </summary>
    /// <param name="window">The window.</param>
    /// <param name="flags">Its flags.</param>
    /// <param name="queue">Scratch for the body's cells, at least <see cref="Window.Cells"/> long.</param>
    /// <param name="seed">A cell of the body.</param>
    private static bool Flood(Window window, byte[] flags, int[] queue, int seed)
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

        bool wide = edge || maxX - minX + 1 >= HollowExtentBlocks || maxZ - minZ + 1 >= HollowExtentBlocks;
        if (!wide) return false;
        for (int i = 0; i < tail; i++) flags[queue[i]] |= Wide;
        return true;
    }

    /// <summary>
    /// Marks <see cref="Sea"/> on the wide bodies' columns within <paramref name="reach"/> 8-connected steps of
    /// the coarse sea through their own water: a breadth-first search, one ring of steps at a time, from every
    /// wide column the coarse map puts below 0 m.
    /// </summary>
    /// <param name="window">The window.</param>
    /// <param name="flags">Its flags, the wide bodies flooded.</param>
    /// <param name="queue">Scratch, at least <see cref="Window.Cells"/> long.</param>
    /// <param name="coarse">The coarse sea over the window.</param>
    /// <param name="reach">Most steps from the coarse sea.</param>
    private static void ReachFromSea(Window window, byte[] flags, int[] queue, CoarseGrid coarse, int reach)
    {
        int side = window.Side, tail = 0;
        for (int z = 0; z < side; z++)
        {
            int row = z * side;
            int squareRow = coarse.RowOf(window.BlockZ + z);
            for (int x = 0; x < side; x++)
            {
                int cell = row + x;
                if ((flags[cell] & Wide) == 0 || !coarse.IsSea(squareRow, window.BlockX + x)) continue;
                flags[cell] |= Sea;
                queue[tail++] = cell;
            }
        }

        int head = 0;
        for (int ring = 0; ring < reach && head < tail; ring++)
        {
            for (int end = tail; head < end; head++)
            {
                int cell = queue[head];
                int z = cell / side, x = cell - z * side;
                for (int dz = -1; dz <= 1; dz++)
                {
                    int nz = z + dz;
                    if ((uint)nz >= (uint)side) continue;
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int nx = x + dx;
                        if ((uint)nx >= (uint)side) continue;
                        int next = nz * side + nx;
                        if ((flags[next] & (Wide | Sea)) != Wide) continue;
                        flags[next] |= Sea;
                        queue[tail++] = next;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Marks <see cref="Small"/> on the tile's hollow columns whose body of water (the hollow's <see cref="Deep"/>
    /// columns, 8-connected) has fewer than <see cref="DiffusionWorldSettings.MinLakeColumns"/> columns. A hollow touching the
    /// tile lies wholly inside the window, so its water is counted whole.
    /// </summary>
    /// <param name="window">The window.</param>
    /// <param name="flags">Its flags, the bodies flooded.</param>
    /// <param name="queue">Scratch, at least <see cref="Window.Cells"/> long.</param>
    /// <param name="size">The tile's side, blocks.</param>
    /// <param name="margin">The window's margin past the tile, blocks.</param>
    private void MarkPuddles(Window window, byte[] flags, int[] queue, int size, int margin)
    {
        const byte test = Below | Zone | Wide | Deep | Counted, hollowWater = Below | Deep;
        int side = window.Side;
        for (int z = margin; z < margin + size; z++)
        for (int x = margin; x < margin + size; x++)
        {
            int seed = z * side + x;
            if ((flags[seed] & test) != hollowWater) continue;

            int head = 0, tail = 0;
            queue[tail++] = seed;
            flags[seed] |= Counted;
            while (head < tail)
            {
                int cell = queue[head++];
                int cz = cell / side, cx = cell - cz * side;
                for (int nz = Math.Max(0, cz - 1); nz <= Math.Min(side - 1, cz + 1); nz++)
                for (int nx = Math.Max(0, cx - 1); nx <= Math.Min(side - 1, cx + 1); nx++)
                {
                    int next = nz * side + nx;
                    if ((flags[next] & test) != hollowWater) continue;
                    flags[next] |= Counted;
                    queue[tail++] = next;
                }
            }
            if (tail >= _minLakeColumns) continue;
            for (int i = 0; i < tail; i++) flags[queue[i]] |= Small;
        }
    }

    /// <summary>
    /// Each column of the tile: the open sea or a hollow by its body, and a river zone column the sea's where
    /// most columns outside river zones in the square around it are (see the remarks). Null if none is either.
    /// </summary>
    private static ColumnSea[] Settle(Window window, byte[] flags, int size, int margin, int inner0, int inner1)
    {
        int side = window.Side;
        var columns = new ColumnSea[size * size];
        bool any = false, anyZone = false;
        for (int z = 0; z < size; z++)
        {
            int row = (z + margin) * side + margin;
            for (int x = 0; x < size; x++)
            {
                byte flag = flags[row + x];
                if ((flag & Zone) != 0)
                {
                    anyZone = true;
                    continue;
                }
                if ((flag & Below) == 0) continue;
                columns[z * size + x] = (flag & Sea) != 0 ? ColumnSea.Open
                    : (flag & Small) != 0 ? ColumnSea.Puddle
                    : ColumnSea.Hollow;
                any = true;
            }
        }

        if (anyZone) any |= SettleMouths(window, flags, size, margin, inner0, inner1, columns);
        return any ? columns : null;
    }

    /// <summary>
    /// Settles the tile's river zone columns by the river mouth rule, with summed-area tables over the inner
    /// square of the open sea's columns and of every column outside river zones. Returns whether any is the
    /// sea's.
    /// </summary>
    private static bool SettleMouths(Window window, byte[] flags, int size, int margin, int inner0, int inner1,
                                     ColumnSea[] columns)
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
            int offset = margin - inner0;   // the tile's first column within the inner square
            for (int z = 0; z < size; z++)
            {
                int row = (z + margin) * side + margin;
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

    /// <summary>
    /// The coarse model's elevation over a window's <see cref="SeedStepBlocks"/> squares, row-major, in pooled
    /// storage returned on <see cref="Dispose"/>.
    /// </summary>
    private sealed class CoarseGrid : IDisposable
    {
        /// <summary>The first square's X and Z, in squares, and the squares along each side.</summary>
        private readonly int _firstX, _firstZ, _count;

        /// <summary>The elevations, signed-square-root metres; pooled, so longer than the grid.</summary>
        private float[] _roots;

        /// <summary>A grid of <paramref name="count"/> squares a side from square (<paramref name="firstX"/>, <paramref name="firstZ"/>).</summary>
        public CoarseGrid(int firstX, int firstZ, int count)
        {
            _firstX = firstX;
            _firstZ = firstZ;
            _count = count;
            _roots = ArrayPool<float>.Shared.Rent(count * count);
        }

        /// <summary>Where the elevations are written.</summary>
        public Span<float> Roots => _roots.AsSpan(0, _count * _count);

        /// <summary>The first value of a block row's squares.</summary>
        /// <param name="blockZ">The row's Z.</param>
        public int RowOf(int blockZ) => ((blockZ >> SeedShift) - _firstZ) * _count;

        /// <summary>Whether a column is in the coarse sea.</summary>
        /// <param name="row">Its row's first value (<see cref="RowOf"/>).</param>
        /// <param name="blockX">Its X.</param>
        public bool IsSea(int row, int blockX) => _roots[row + (blockX >> SeedShift) - _firstX] < 0f;

        /// <summary>Whether every column of a square of window cells, maximum exclusive, is in the coarse sea.</summary>
        public bool AllSea(Window window, int from, int to)
        {
            int x0 = (window.BlockX + from) >> SeedShift, x1 = (window.BlockX + to - 1) >> SeedShift;
            int z0 = (window.BlockZ + from) >> SeedShift, z1 = (window.BlockZ + to - 1) >> SeedShift;
            for (int z = z0; z <= z1; z++)
            {
                int row = (z - _firstZ) * _count - _firstX;
                for (int x = x0; x <= x1; x++)
                {
                    if (!(_roots[row + x] < 0f)) return false;
                }
            }
            return true;
        }

        /// <summary>Returns the storage.</summary>
        public void Dispose()
        {
            if (_roots == null) return;
            ArrayPool<float>.Shared.Return(_roots);
            _roots = null;
        }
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

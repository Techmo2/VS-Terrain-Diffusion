using System;
using System.Collections.Generic;
using TerrainDiffusion.Water.Valleys;
using Vintagestory.API.Common;
using VSTerrainDiffusion.Core;
using static VSTerrainDiffusion.Core.IntMath;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// The coarse order of the world's rivers (<see cref="ICoarseOrder"/>): a priority flood from the sea over the
/// coarse model's grid, which gives every coarse cell a parent (the neighbour its trunk river leaves toward) and
/// the discharge its trunk carries. From the coarse model alone, so it costs no fine terrain.
/// </summary>
/// <remarks>
/// <para><b>The flood.</b> A priority flood with 4-neighbour steps over the coarse cells' valley floors (the fifth
/// percentile of elevation: water runs along valleys, and a cell's mean stands far above them in hilly ground), started
/// from every sea cell (at or below 0 m; a cell beyond the world's edge counts as sea, so a world with no sea
/// drains off its edge). Cells are flooded lowest first, ties by lower ground and then by position, so the order
/// depends on the heights alone. The cell a cell is flooded from is its parent; 4-neighbour steps keep the tree
/// of parents planar, so two trunks can only meet in a cell, where they join.</para>
/// <para><b>An endless world.</b> The flood can only cover the coarse cells loaded so far. The cells on the rim
/// of that region are started as well, at their own height, as stand-ins for whatever lies beyond: a cell the
/// flood reaches from the sea before it could be reached from the rim is <em>settled</em>, and comes out the same
/// however much more is loaded later. A cell reached from the rim first is not, and the region is grown beyond
/// that part of the rim until it is. So a place far inland loads the coarse cells between it and its sea, once,
/// and coarse cells are cheap.</para>
/// <para><b>Discharge.</b> Each land cell adds its own runoff, as the fine cells of drainage that would give it
/// at typical runoff (<see cref="RiverGeometry.TypicalRunoffMm"/>), and passes the sum to its parent: a trunk
/// only ever grows downstream, and a wet basin makes a large river sooner than a dry one. It is counted up to
/// the drainage at which a channel is drawn full width (<see cref="RiverGeometry.WidestAreaCells"/>), so no
/// more of a basin is ever read than that takes.</para>
/// <para><b>Basins.</b> Where the flood has to fill a closed basin to get out of it (a cell's level stands above its
/// ground), a river that only runs downhill cannot cross. Each basin (connected cells filled to the same level)
/// holds a lake no deeper than <see cref="_lakeDepth"/> above its floor (its lowest valley floor), unless that
/// would leave more than <see cref="_canyonDepth"/> to cut through its rim: its surface is the higher of those two
/// levels, or the basin's overflow level if lower. The rest of the way out is cut: a cell's canyon level is the
/// lowest lake surface among the cells under a lake that its trunk drains, and its trunk never stands above it
/// (<see cref="ICoarseOrder.CanyonLevel"/>). Inside a basin the flood spreads lowest valley floor first from the
/// overflow, so the basin drains into its lake and out the way of the lowest valleys.</para>
/// <para>Thread safe: one lock. Loading coarse cells takes the inference scheduler, so callers must not hold a
/// lock the terrain generator may wait on.</para>
/// </remarks>
public sealed class CoarseOrder : ICoarseOrder
{
    /// <summary>Coarse cells per side of the squares the coarse model is read in.</summary>
    private const int TileCells = 32;

    /// <summary>Most coarse squares loaded before a place is given up on (it then gets no trunk rivers).</summary>
    private const int MaxTiles = 4096;

    /// <summary>
    /// Most cells of a trunk's catchment searched for basins upstream (<see cref="TryCanyon"/>): a basin further
    /// up a catchment larger than this does not cut the river below it.
    /// </summary>
    private const int MaxCanyonCells = 4096;

    /// <summary>Height given to a coarse cell beyond the world's edge, metres: sea.</summary>
    private const float BeyondTheEdge = -1f;

    /// <summary>The coarse model.</summary>
    private readonly TerrainDiffusionProvider _provider;

    /// <summary>The world's settings, for its size.</summary>
    private readonly DiffusionWorldSettings _settings;

    /// <summary>The server log.</summary>
    private readonly ILogger _logger;

    /// <summary>Fine cells of drainage a coarse cell of typical runoff adds.</summary>
    private readonly double _cellsPerCoarse;

    /// <summary>Discharge at which the count stops, fine cells: where a channel is drawn full width.</summary>
    private readonly double _cap;

    /// <summary>The deepest a basin's lake is filled above its floor, metres; the rest of the way out is cut.</summary>
    private readonly float _lakeDepth;

    /// <summary>The deepest a trunk is cut through a basin's rim, metres: a basin with a higher rim fills deeper.</summary>
    private readonly float _canyonDepth;

    /// <summary>Guards everything below.</summary>
    private readonly object _lock = new();

    /// <summary>The coarse squares loaded so far, by (row, column) of the square.</summary>
    private readonly Dictionary<(int, int), Tile> _tiles = new();

    /// <summary>What is settled for good about each cell asked for so far.</summary>
    private readonly Dictionary<BoxCoord, Facts> _facts = new();

    /// <summary>The flood of the loaded region; null when squares were loaded since.</summary>
    private Flood _flood;

    /// <summary>Whether the order has been given up on somewhere (logged once).</summary>
    private bool _warned;

    /// <summary>The coarse order of one world.</summary>
    /// <param name="provider">The world's terrain provider (its coarse model).</param>
    /// <param name="settings">The world's settings.</param>
    /// <param name="capCells">Discharge at which the count stops, fine cells.</param>
    /// <param name="lakeDepthMetres">The deepest a basin's lake is filled above its floor, metres.</param>
    /// <param name="canyonDepthMetres">The deepest a trunk is cut through a basin's rim, metres.</param>
    /// <param name="logger">The server log.</param>
    public CoarseOrder(TerrainDiffusionProvider provider, DiffusionWorldSettings settings, double capCells,
                       float lakeDepthMetres, float canyonDepthMetres, ILogger logger)
    {
        _lakeDepth = lakeDepthMetres;
        _canyonDepth = canyonDepthMetres;
        _provider = provider;
        _settings = settings;
        _logger = logger;
        _cellsPerCoarse = (double)provider.CoarseCellBlocks * provider.CoarseCellBlocks;
        _cap = capCells;
    }

    /// <summary>Coarse squares loaded so far.</summary>
    public int TileCount
    {
        get { lock (_lock) return _tiles.Count; }
    }

    /// <summary>
    /// Settles the order of a rectangle of coarse cells (rows <paramref name="i0"/> to <paramref name="i1"/>,
    /// columns <paramref name="j0"/> to <paramref name="j1"/>, inclusive), loading the coarse cells that takes.
    /// </summary>
    /// <returns>False where it had to be given up on (the coarse model failed, or too much of the world was
    /// needed): those cells then count as having no trunk.</returns>
    public bool Ensure(int i0, int j0, int i1, int j1)
    {
        lock (_lock)
        {
            if (Known(i0, j0, i1, j1)) return true;

            // The cells themselves and the ring around them, whose rank each cell is compared with
            bool loaded = true;
            for (int ti = FloorDiv(i0 - 1, TileCells); ti <= FloorDiv(i1 + 1, TileCells) && loaded; ti++)
            for (int tj = FloorDiv(j0 - 1, TileCells); tj <= FloorDiv(j1 + 1, TileCells) && loaded; tj++)
                loaded = Load(ti, tj);

            var wanted = new HashSet<(int, int)>();
            while (loaded)
            {
                _flood ??= new Flood(_tiles, _lakeDepth, _canyonDepth);
                wanted.Clear();
                for (int i = i0; i <= i1; i++)
                for (int j = j0; j <= j1; j++)
                {
                    var box = new BoxCoord(i, j);
                    if (!_facts.ContainsKey(box) && TrySettle(box, wanted, out Facts facts)) _facts[box] = facts;
                }
                if (wanted.Count == 0) return true;
                foreach ((int ti, int tj) in wanted)
                {
                    if (!(loaded = Load(ti, tj))) break;
                }
            }

            // Given up: what is not settled has no trunk
            if (!_warned)
            {
                _warned = true;
                _logger.Warning("[{0}] The coarse drainage around coarse cell ({1}, {2}) could not be worked out; " +
                                "there are no trunk rivers there.", DiffusionPaths.ModId, i0, j0);
            }
            for (int i = i0; i <= i1; i++)
            for (int j = j0; j <= j1; j++)
                _facts.TryAdd(new BoxCoord(i, j), Facts.None);
            return false;
        }
    }

    /// <inheritdoc />
    public int ParentSide(BoxCoord box) => FactsOf(box).ParentSide;

    /// <inheritdoc />
    public double Discharge(BoxCoord box) => FactsOf(box).Discharge;

    /// <inheritdoc />
    public float LakeLevel(BoxCoord box) => FactsOf(box).Lake;

    /// <inheritdoc />
    public float CanyonLevel(BoxCoord box) => FactsOf(box).Canyon;

    /// <inheritdoc />
    public bool RanksBelow(BoxCoord box, BoxCoord than)
    {
        Facts facts = FactsOf(than);
        for (int side = 0; side < BoxSide.Count; side++)
        {
            if (than.Neighbour(side) == box) return (facts.LowerSides & (1 << side)) != 0;
        }
        return false;
    }

    /// <summary>What is settled about a cell; <see cref="Facts.None"/> for one never settled
    /// (<see cref="Ensure"/>).</summary>
    private Facts FactsOf(BoxCoord box)
    {
        lock (_lock) return _facts.TryGetValue(box, out Facts facts) ? facts : Facts.None;
    }

    /// <summary>Whether every cell of a rectangle is settled.</summary>
    private bool Known(int i0, int j0, int i1, int j1)
    {
        for (int i = i0; i <= i1; i++)
        for (int j = j0; j <= j1; j++)
            if (!_facts.ContainsKey(new BoxCoord(i, j))) return false;
        return true;
    }

    /// <summary>
    /// Settles one cell from the current flood: its parent, which neighbours rank below it, and its discharge.
    /// False where the loaded region does not settle it yet; the squares to load are added to
    /// <paramref name="wanted"/>.
    /// </summary>
    private bool TrySettle(BoxCoord box, HashSet<(int, int)> wanted, out Facts facts)
    {
        facts = Facts.None;
        Flood flood = _flood;
        int cell = flood.IdOf(box.Row, box.Column);
        bool settled = flood.RequireSettled(cell, wanted);
        byte lower = 0;
        for (int side = 0; side < BoxSide.Count; side++)
        {
            int neighbour = flood.Neighbour(cell, side);
            if (neighbour < 0)
            {
                wanted.Add(flood.TileBeyond(cell, side));
                settled = false;
            }
            else if (!flood.RequireSettled(neighbour, wanted)) settled = false;
            else if (settled && flood.Order[neighbour] < flood.Order[cell]) lower |= (byte)(1 << side);
        }
        if (!settled || !TryDischarge(cell, wanted, out double discharge) || !TryCanyon(cell, wanted, out float canyon))
        {
            return false;
        }
        facts = new Facts(flood.Parent[cell], discharge, lower, flood.Lake[cell], canyon);
        return true;
    }

    /// <summary>
    /// A settled cell's canyon level: the lowest basin lake surface among the cell and the cells whose way down
    /// passes through it (up to <see cref="MaxCanyonCells"/> of them, searched in a fixed order); positive
    /// infinity where none lies in a basin. False where a cell beside its catchment is not settled yet.
    /// </summary>
    private bool TryCanyon(int cell, HashSet<(int, int)> wanted, out float canyon)
    {
        Flood flood = _flood;
        canyon = float.PositiveInfinity;
        if (flood.Parent[cell] < 0) return true;        // the sea

        bool complete = true;
        var stack = new Stack<int>();
        stack.Push(cell);
        for (int searched = 0; stack.Count > 0 && searched < MaxCanyonCells; searched++)
        {
            int at = stack.Pop();
            if (flood.UnderLake[at]) canyon = Math.Min(canyon, flood.Lake[at]);
            for (int side = 0; side < BoxSide.Count; side++)
            {
                int neighbour = flood.Neighbour(at, side);
                if (neighbour < 0)
                {
                    wanted.Add(flood.TileBeyond(at, side));
                    complete = false;
                }
                else if (!flood.RequireSettled(neighbour, wanted)) complete = false;
                else if (flood.Parent[neighbour] == BoxSide.Opposite(side)) stack.Push(neighbour);
            }
        }
        return complete;
    }

    /// <summary>
    /// A settled cell's discharge: its own and that of every cell whose way down passes through it, up to the
    /// cap. False where a cell beside its basin is not settled yet, so might still belong to it.
    /// </summary>
    private bool TryDischarge(int cell, HashSet<(int, int)> wanted, out double discharge)
    {
        Flood flood = _flood;
        discharge = 0.0;
        if (flood.Parent[cell] < 0) return true;        // the sea carries no trunk

        bool complete = true;
        var stack = new Stack<int>();
        stack.Push(cell);
        while (stack.Count > 0)
        {
            int at = stack.Pop();
            discharge += flood.Runoff[at] / RiverGeometry.TypicalRunoffMm * _cellsPerCoarse;
            if (discharge >= _cap)
            {
                // Everything counted does drain here, so the cap is reached whatever else there is
                discharge = _cap;
                return true;
            }
            for (int side = 0; side < BoxSide.Count; side++)
            {
                int neighbour = flood.Neighbour(at, side);
                if (neighbour < 0)
                {
                    wanted.Add(flood.TileBeyond(at, side));
                    complete = false;
                }
                else if (!flood.RequireSettled(neighbour, wanted)) complete = false;
                else if (flood.Parent[neighbour] == BoxSide.Opposite(side)) stack.Push(neighbour);
            }
        }
        return complete;
    }

    /// <summary>Loads a coarse square from the coarse model, if it is not held. False on failure.</summary>
    private bool Load(int ti, int tj)
    {
        if (_tiles.ContainsKey((ti, tj))) return true;
        if (_tiles.Count >= MaxTiles) return false;

        int cells = TileCells * TileCells;
        var elevation = new float[cells];
        var low = new float[cells];
        var runoff = new float[cells];
        // A square wholly beyond the world's edge is sea, and needs no model
        bool inside = false;
        for (int k = 0; k < cells && !inside; k++) inside = InWorld(ti * TileCells + k / TileCells, tj * TileCells + k % TileCells);
        if (inside)
        {
            var precipitation = new float[cells];
            var temperature = new float[cells];
            if (!_provider.CoarseRegion(ti * TileCells, tj * TileCells, TileCells, elevation, precipitation, temperature, low))
                return false;
            for (int k = 0; k < cells; k++)
            {
                if (InWorld(ti * TileCells + k / TileCells, tj * TileCells + k % TileCells))
                {
                    runoff[k] = elevation[k] > 0f ? RiverGeometry.Runoff(precipitation[k], temperature[k]) : 0f;
                }
                else
                {
                    elevation[k] = low[k] = BeyondTheEdge;
                }
            }
        }
        else
        {
            Array.Fill(elevation, BeyondTheEdge);
            Array.Fill(low, BeyondTheEdge);
        }
        _tiles[(ti, tj)] = new Tile(ti, tj, elevation, low, runoff);
        _flood = null;
        return true;
    }

    /// <summary>Whether a coarse cell's centre lies within the world.</summary>
    private bool InWorld(int i, int j)
    {
        (double x, double z) = _provider.CoarseCellCentre(i, j);
        return x >= 0 && z >= 0 && x < _settings.MapSizeX && z < _settings.MapSizeZ;
    }

    /// <summary>What is settled about one coarse cell.</summary>
    /// <param name="ParentSide">The side of its parent, or <see cref="BoxSide.None"/> for sea.</param>
    /// <param name="Discharge">Its trunk's discharge, fine cells.</param>
    /// <param name="LowerSides">Bit per side: whether the neighbour across it ranks below this cell.</param>
    /// <param name="Lake">The surface of the basin lake it lies in, metres, or NaN.</param>
    /// <param name="Canyon">The highest its trunk may stand, metres, or positive infinity.</param>
    private readonly record struct Facts(int ParentSide, double Discharge, byte LowerSides, float Lake, float Canyon)
    {
        /// <summary>A cell with no trunk: sea, or one the order was given up on.</summary>
        public static readonly Facts None = new(BoxSide.None, 0.0, 0, float.NaN, float.PositiveInfinity);
    }

    /// <summary>One loaded square of coarse cells.</summary>
    /// <param name="Row">The square's row (coarse rows over <see cref="TileCells"/>).</param>
    /// <param name="Column">The square's column.</param>
    /// <param name="Elevation">Mean height per cell, metres, row-major; sea at or below 0.</param>
    /// <param name="Low">Fifth percentile of elevation per cell, metres: its valley floors.</param>
    /// <param name="Runoff">Runoff per cell, mm/yr; 0 in the sea.</param>
    private sealed record Tile(int Row, int Column, float[] Elevation, float[] Low, float[] Runoff);

    /// <summary>
    /// The priority flood of the loaded region (see the class remarks). Cells are numbered square by square.
    /// </summary>
    private sealed class Flood
    {
        /// <summary>Marks a cell the flood reached from the sea: settled.</summary>
        private const int FromSea = -1;

        /// <summary>The loaded squares, in the order their cells are numbered.</summary>
        private readonly Tile[] _tiles;

        /// <summary>Each loaded square's place in <see cref="_tiles"/>.</summary>
        private readonly Dictionary<(int, int), int> _index = new();

        /// <summary>The order each cell was flooded in: lower is nearer the sea.</summary>
        public readonly int[] Order;

        /// <summary>The side of the neighbour each cell was flooded from; −1 for a cell the flood started at.</summary>
        public readonly sbyte[] Parent;

        /// <summary>Runoff of each cell, mm/yr.</summary>
        public readonly float[] Runoff;

        /// <summary>The surface of the basin lake each cell lies in, metres; NaN outside basins.</summary>
        public readonly float[] Lake;

        /// <summary>The rim cell each cell's flood came from, or <see cref="FromSea"/>.</summary>
        private readonly int[] _root;

        /// <summary>Floods the loaded squares.</summary>
        /// <param name="tiles">The loaded squares.</param>
        /// <param name="lakeDepth">The deepest a basin's lake is filled above its floor, metres.</param>
        /// <param name="canyonDepth">The deepest a trunk is cut through a basin's rim, metres.</param>
        public Flood(Dictionary<(int, int), Tile> tiles, float lakeDepth, float canyonDepth)
        {
            _tiles = new Tile[tiles.Count];
            foreach (Tile tile in tiles.Values)
            {
                _index[(tile.Row, tile.Column)] = _index.Count;
                _tiles[_index.Count - 1] = tile;
            }

            int perTile = TileCells * TileCells, cells = _tiles.Length * perTile;
            Order = new int[cells];
            Parent = new sbyte[cells];
            Runoff = new float[cells];
            _root = new int[cells];
            var height = new float[cells];
            var low = new float[cells];
            var level = new float[cells];
            var queued = new bool[cells];
            Array.Fill(Parent, (sbyte)-1);
            for (int t = 0; t < _tiles.Length; t++)
            {
                Array.Copy(_tiles[t].Elevation, 0, height, t * perTile, perTile);
                Array.Copy(_tiles[t].Low, 0, low, t * perTile, perTile);
                Array.Copy(_tiles[t].Runoff, 0, Runoff, t * perTile, perTile);
            }

            // Over the valley floors, where water runs. Lowest level first, then lower ground, then position: an
            // order the heights alone decide
            var heap = new PriorityQueue<int, (float Level, float Height, long Position)>();
            for (int cell = 0; cell < cells; cell++)
            {
                bool sea = height[cell] <= 0f, rim = false;   // sea by its mean: a coast's valley floors dip below 0
                for (int side = 0; side < BoxSide.Count && !rim; side++) rim = Neighbour(cell, side) < 0;
                if (!sea && !rim) continue;
                queued[cell] = true;
                _root[cell] = sea ? FromSea : cell;
                heap.Enqueue(cell, (low[cell], low[cell], Position(cell)));
            }

            int popped = 0;
            while (heap.TryDequeue(out int cell, out (float Level, float Height, long Position) key))
            {
                Order[cell] = popped++;
                level[cell] = key.Level;
                for (int side = 0; side < BoxSide.Count; side++)
                {
                    int neighbour = Neighbour(cell, side);
                    if (neighbour < 0 || queued[neighbour]) continue;
                    queued[neighbour] = true;
                    // The neighbour was reached from this cell: its way down is back across the opposite side
                    Parent[neighbour] = (sbyte)BoxSide.Opposite(side);
                    _root[neighbour] = _root[cell];
                    heap.Enqueue(neighbour, (Math.Max(low[neighbour], key.Level), low[neighbour], Position(neighbour)));
                }
            }
            (Lake, UnderLake) = BasinLakes(height, low, level, lakeDepth, canyonDepth);
        }

        /// <summary>Whether each cell's valley floor lies under its basin's lake: where canyons start.</summary>
        public readonly bool[] UnderLake;

        /// <summary>A cell counts as filled where the flood's level stands this far above its ground, metres.</summary>
        private const float FilledMetres = 0.01f;

        /// <summary>
        /// The lake surface of every basin, and the cells under it. A basin is a set of land cells the flood filled to
        /// one level, joined side to side; it holds a lake at that level or <paramref name="lakeDepth"/> above its
        /// lowest valley floor, whichever is lower, but no lower than <paramref name="canyonDepth"/> below that
        /// level (the rest of the rim is cut, and a canyon deeper than that would be a gorge through hills). A basin counts only where the cells' mean heights enclose it
        /// too (some cell of it lies lower than every cell around it): valley floors alone make many hollows the
        /// fine terrain does not have. A basin is found whole wherever any of its cells is settled: the flood fills
        /// it from its overflow in one go, so a basin that reached the rim of the loaded region would have been
        /// reached from there.
        /// </summary>
        /// <param name="height">Mean height per cell, metres.</param>
        /// <param name="low">Valley floor per cell, metres: what the flood ran over.</param>
        /// <param name="level">The flood's level per cell, metres.</param>
        /// <param name="lakeDepth">The deepest a lake is filled above its basin's floor, metres.</param>
        /// <param name="canyonDepth">The deepest a trunk is cut through a basin's rim, metres.</param>
        private (float[] Lake, bool[] UnderLake) BasinLakes(float[] height, float[] low, float[] level, float lakeDepth,
                                                            float canyonDepth)
        {
            int cells = height.Length;
            var lake = new float[cells];
            var under = new bool[cells];
            var taken = new bool[cells];
            Array.Fill(lake, float.NaN);
            var basin = new List<int>();
            var stack = new Stack<int>();
            for (int start = 0; start < cells; start++)
            {
                if (taken[start] || !Filled(start)) continue;
                basin.Clear();
                float floor = float.PositiveInfinity, lowestInside = float.PositiveInfinity, lowestAround = float.PositiveInfinity;
                taken[start] = true;
                stack.Push(start);
                while (stack.Count > 0)
                {
                    int cell = stack.Pop();
                    basin.Add(cell);
                    floor = Math.Min(floor, low[cell]);
                    lowestInside = Math.Min(lowestInside, height[cell]);
                    for (int side = 0; side < BoxSide.Count; side++)
                    {
                        int neighbour = Neighbour(cell, side);
                        if (neighbour < 0) continue;
                        bool member = Filled(neighbour) && Math.Abs(level[neighbour] - level[start]) <= FilledMetres;
                        if (!member)
                        {
                            lowestAround = Math.Min(lowestAround, height[neighbour]);
                            continue;
                        }
                        if (taken[neighbour]) continue;
                        taken[neighbour] = true;
                        stack.Push(neighbour);
                    }
                }
                if (!(lowestInside < lowestAround)) continue;   // not a basin of the mean heights
                float surface = Math.Min(level[start], Math.Max(floor + lakeDepth, level[start] - canyonDepth));
                foreach (int cell in basin)
                {
                    lake[cell] = surface;
                    under[cell] = low[cell] < surface;
                }
            }
            return (lake, under);

            bool Filled(int cell) => low[cell] > 0f && height[cell] > 0f && level[cell] > low[cell] + FilledMetres;
        }

        /// <summary>The number of a loaded coarse cell.</summary>
        public int IdOf(int i, int j)
        {
            int ti = FloorDiv(i, TileCells), tj = FloorDiv(j, TileCells);
            return _index[(ti, tj)] * TileCells * TileCells + (i - ti * TileCells) * TileCells + j - tj * TileCells;
        }

        /// <summary>The coarse (row, column) of a cell.</summary>
        private (int I, int J) CoordOf(int cell)
        {
            int perTile = TileCells * TileCells, local = cell % perTile;
            Tile tile = _tiles[cell / perTile];
            return (tile.Row * TileCells + local / TileCells, tile.Column * TileCells + local % TileCells);
        }

        /// <summary>A cell's position as one number, for breaking ties the same way always.</summary>
        private long Position(int cell)
        {
            (int i, int j) = CoordOf(cell);
            return ((long)i << 32) | (uint)j;
        }

        /// <summary>The cell across a side of a cell, or −1 where its square is not loaded.</summary>
        public int Neighbour(int cell, int side)
        {
            int perTile = TileCells * TileCells, local = cell % perTile;
            int row = local / TileCells + BoxSide.RowStep[side], column = local % TileCells + BoxSide.ColumnStep[side];
            if ((uint)row < TileCells && (uint)column < TileCells) return cell - local + row * TileCells + column;
            Tile tile = _tiles[cell / perTile];
            int ti = tile.Row + BoxSide.RowStep[side], tj = tile.Column + BoxSide.ColumnStep[side];
            if (!_index.TryGetValue((ti, tj), out int index)) return -1;
            return index * perTile + (row + TileCells) % TileCells * TileCells + (column + TileCells) % TileCells;
        }

        /// <summary>The square across a side of a cell on the edge of its own.</summary>
        public (int, int) TileBeyond(int cell, int side)
        {
            Tile tile = _tiles[cell / (TileCells * TileCells)];
            return (tile.Row + BoxSide.RowStep[side], tile.Column + BoxSide.ColumnStep[side]);
        }

        /// <summary>
        /// Whether a cell is settled: the flood reached it from the sea. Where it came from the rim instead, the
        /// squares beyond that part of the rim are added to <paramref name="wanted"/>.
        /// </summary>
        public bool RequireSettled(int cell, HashSet<(int, int)> wanted)
        {
            int root = _root[cell];
            if (root == FromSea) return true;
            for (int side = 0; side < BoxSide.Count; side++)
            {
                if (Neighbour(root, side) < 0) wanted.Add(TileBeyond(root, side));
            }
            return false;
        }
    }
}

using System;
using System.Collections.Generic;
using TerrainDiffusion.Water.Grid;
using TerrainDiffusion.Water.World;

namespace TerrainDiffusion.Water.Lakes;

/// <summary>
/// How far each cell of a flat (a lake surface) is from the flat's outlets, worked out over the whole flat once
/// every cell of it and around it has its final level, however many tiles it spans. Routing then steps across
/// lakes by these distances and never has to see a lake whole itself.
/// </summary>
/// <remarks>
/// <para>A flat is the cells of one level, joined through neighbours, around a land cell with no strictly lower
/// neighbour; its outlets are its cells that have one. With every level filled from the sea, every flat has an
/// outlet: the lowest way from any of its cells to the sea leaves it through a lower cell.</para>
/// <para>The distance is the least-cost one across the flat: a step costs its length times the mean of its two
/// cells' costs, and a cell costs 1 over the flat's lowest ground, rising to 1 + the ground weight where the
/// ground reaches the level, so a river crossing a lake follows its drowned valley. Dijkstra's distances do not
/// depend on the order equal cells are taken in, so they are the same whatever order the tiles arrived in.</para>
/// <para>A flat whose cells, or whose cells' neighbours, are not all generated with final levels waits; the tiles
/// it waits on are kept in <see cref="TileState.FlatBlockers"/>.</para>
/// <para>Not thread safe: one call at a time.</para>
/// </remarks>
internal sealed class FlatResolver
{
    /// <summary>√2: a diagonal step's length.</summary>
    private static readonly double Sqrt2 = Math.Sqrt(2.0);

    /// <summary>The tiles.</summary>
    private readonly TileStore store;
    /// <summary>Tile side in cells.</summary>
    private readonly int size;
    /// <summary>See <see cref="RiverGraphSettings.FlatGroundWeight"/>.</summary>
    private readonly double groundWeight;
    /// <summary>Per tile touched by the current flat, its cells' index in the flat (−1 when not in it).</summary>
    private readonly Dictionary<TileState, int[]> local = new();
    /// <summary>The current flat's cells.</summary>
    private readonly List<(TileState Tile, int Cell)> cells = new();
    /// <summary>The current flat's cell costs.</summary>
    private readonly List<double> cost = new();
    /// <summary>The current flat's distances; −1 for unreached.</summary>
    private readonly List<double> distance = new();
    /// <summary>Per tile, the cells on flats found this call to be waiting (not known whole yet).</summary>
    private readonly Dictionary<TileState, bool[]> waiting = new();
    /// <summary>Tiles given distances by the current scan.</summary>
    private readonly HashSet<TileState> written = new();
    /// <summary>Dijkstra's queue over one flat, by index in it.</summary>
    private readonly PriorityQueue<int, double> frontier = new();

    /// <summary>A resolver over the tiles of <paramref name="store"/>.</summary>
    /// <param name="store">The tiles.</param>
    /// <param name="groundWeight">See <see cref="RiverGraphSettings.FlatGroundWeight"/>.</param>
    public FlatResolver(TileStore store, double groundWeight)
    {
        this.store = store;
        size = store.TileSize;
        this.groundWeight = groundWeight;
    }

    /// <summary>Flats given their distances so far.</summary>
    public long Lakes { get; private set; }

    /// <summary>Cells of the largest flat so far.</summary>
    public long LargestLakeCells { get; private set; }

    /// <summary>Land cells of flats that had no outlet (made sinks; never expected with levels filled from the
    /// sea).</summary>
    public long OutletlessFlats { get; private set; }

    /// <summary>
    /// Gives every flat that holds a cell of <paramref name="tiles"/> its distances, where it can be known whole.
    /// </summary>
    /// <param name="tiles">Tiles to look at (those with flats not all resolved).</param>
    /// <param name="changed">Receives every tile some of whose cells got distances.</param>
    /// <param name="throwIfCancelled">Called between flats; throws to abandon the work.</param>
    public void Resolve(IEnumerable<TileState> tiles, ISet<TileCoord> changed, Action throwIfCancelled)
    {
        try
        {
            ResolveEach(tiles, changed, throwIfCancelled);
        }
        finally
        {
            local.Clear();                          // the marks of one call: no tile is kept alive by them
            waiting.Clear();
        }
    }

    /// <summary>The body of <see cref="Resolve"/>: scans each tile, and scans again any tile a lake resolved
    /// from elsewhere wrote into while it still had flats waiting.</summary>
    private void ResolveEach(IEnumerable<TileState> tiles, ISet<TileCoord> changed, Action throwIfCancelled)
    {
        var queue = new Queue<TileState>(tiles);
        var queued = new HashSet<TileState>(queue);
        while (queue.Count > 0)
        {
            TileState state = queue.Dequeue();
            queued.Remove(state);
            written.Clear();
            Scan(state, changed, throwIfCancelled);
            foreach (TileState other in written)
            {
                if (other != state && !other.FlatsResolved && queued.Add(other))
                {
                    queue.Enqueue(other);
                }
            }
        }
    }

    /// <summary>Resolves the flats of one tile's cells that can be known whole; sets whether all are.</summary>
    private void Scan(TileState state, ISet<TileCoord> changed, Action throwIfCancelled)
    {
        if (state.FlatsResolved)
        {
            return;
        }
        state.FlatBlockers.Clear();
        bool pending = false;
        for (int cell = 0; cell < state.Elevation.Length; cell++)
        {
            if (!state.IsLevelFinal[cell])
            {
                state.FlatBlockers.Add(state.Tile);
                pending = true;
                continue;
            }
            float level = state.Level[cell];
            if (level <= 0.0f || (state.FlatDistance is { } done && !float.IsNaN(done[cell])))
            {
                continue;
            }
            if (IsWaiting(state, cell))
            {
                pending = true;                     // on a flat found this call to be waiting
                continue;
            }
            switch (Classify(state, cell, state.FlatBlockers))
            {
                case CellKind.Slope:
                    continue;
                case CellKind.Unknown:
                    pending = true;
                    continue;
            }
            throwIfCancelled();
            if (!TryResolveFlat(state, cell, changed))
            {
                pending = true;
            }
        }
        state.FlatsResolved = !pending;
    }

    /// <summary>What a cell's neighbours make of it.</summary>
    private enum CellKind
    {
        /// <summary>It has a strictly lower neighbour: water runs off it.</summary>
        Slope,
        /// <summary>None of its neighbours is lower: it is on a flat.</summary>
        Flat,
        /// <summary>No lower neighbour is known, and some are missing or not final.</summary>
        Unknown,
    }

    /// <summary>Whether a final land cell drains, is on a flat, or cannot be told yet (its missing or open
    /// neighbours' tiles go into <paramref name="blockers"/>).</summary>
    private CellKind Classify(TileState state, int cell, HashSet<TileCoord> blockers)
    {
        float level = state.Level[cell];
        bool unknown = false;
        for (int d = 0; d < D8.NeighbourCount; d++)
        {
            TileState? owner = Step(state, cell, d, out int neighbour, out TileCoord ownerTile);
            if (owner is null)
            {
                blockers.Add(ownerTile);
                unknown = true;
            }
            else if (!owner.IsLevelFinal[neighbour])
            {
                blockers.Add(ownerTile);
                unknown = true;
            }
            else if (owner.Level[neighbour] < level)
            {
                return CellKind.Slope;
            }
        }
        return unknown ? CellKind.Unknown : CellKind.Flat;
    }

    /// <summary>Finds the flat around a flat cell and, if it is known whole, its distances. Returns false (with
    /// the tiles it waits on in the seed tile's blockers) if it is not.</summary>
    private bool TryResolveFlat(TileState seedTile, int seed, ISet<TileCoord> changed)
    {
        float flatLevel = seedTile.Level[seed];
        cells.Clear();
        cost.Clear();
        distance.Clear();
        try
        {
            // The whole flat, as far as final cells go, so that a flat that must wait is found once per call
            Add(seedTile, seed);
            bool whole = true;
            for (int next = 0; next < cells.Count; next++)
            {
                (TileState state, int cell) = cells[next];
                for (int d = 0; d < D8.NeighbourCount; d++)
                {
                    TileState? owner = Step(state, cell, d, out int neighbour, out TileCoord ownerTile);
                    if (owner is null || !owner.IsLevelFinal[neighbour])
                    {
                        seedTile.FlatBlockers.Add(ownerTile);
                        whole = false;
                    }
                    else if (owner.Level[neighbour] == flatLevel && IndexOf(owner, neighbour) < 0)
                    {
                        Add(owner, neighbour);
                    }
                }
            }
            if (!whole)
            {
                foreach ((TileState state, int cell) in cells)
                {
                    MarkWaiting(state, cell);
                }
                return false;
            }
            ComputeDistances(flatLevel);
            foreach ((TileState state, int cell) in cells)
            {
                float[] across = state.FlatDistance ??= NewDistances();
                across[cell] = (float)distance[IndexOf(state, cell)];
                changed.Add(state.Tile);
                written.Add(state);
            }
            Lakes++;
            LargestLakeCells = Math.Max(LargestLakeCells, cells.Count);
            return true;
        }
        finally
        {
            foreach ((TileState state, int cell) in cells)
            {
                local[state][cell] = -1;
            }
        }
    }

    /// <summary>Costs from the flat's lowest ground, its outlets, and Dijkstra's distances from them.</summary>
    private void ComputeDistances(float flatLevel)
    {
        int lowest = 0;
        for (int k = 1; k < cells.Count; k++)
        {
            if (Ground(k) < Ground(lowest))
            {
                lowest = k;
            }
        }
        double floor = Ground(lowest), depth = flatLevel - floor;
        frontier.Clear();
        for (int k = 0; k < cells.Count; k++)
        {
            cost[k] = 1.0 + (depth > 0.0 ? groundWeight * (Math.Min(Ground(k), flatLevel) - floor) / depth : 0.0);
            if (HasLowerNeighbour(cells[k].Tile, cells[k].Cell, flatLevel))
            {
                distance[k] = 0.0;
                frontier.Enqueue(k, 0.0);
            }
        }
        if (frontier.Count == 0)
        {
            OutletlessFlats++;                      // not expected: drain to the lowest ground, a sink
            distance[lowest] = 0.0;
            frontier.Enqueue(lowest, 0.0);
        }
        while (frontier.TryDequeue(out int k, out double here))
        {
            if (here > distance[k])
            {
                continue;                           // a stale entry
            }
            (TileState state, int cell) = cells[k];
            for (int d = 0; d < D8.NeighbourCount; d++)
            {
                TileState? owner = Step(state, cell, d, out int neighbour, out _);
                int m = owner is null ? -1 : IndexOf(owner, neighbour);
                if (m < 0)
                {
                    continue;
                }
                double step = 0.5 * (cost[k] + cost[m]) * (D8.RowStep[d] != 0 && D8.ColumnStep[d] != 0 ? Sqrt2 : 1.0);
                double reached = here + step;
                if (distance[m] < 0.0 || reached < distance[m])
                {
                    distance[m] = reached;
                    frontier.Enqueue(m, reached);
                }
            }
        }
    }

    /// <summary>The ground height of the flat's <paramref name="k"/>th cell.</summary>
    private double Ground(int k) => cells[k].Tile.Elevation[cells[k].Cell];

    /// <summary>Whether a cell has a neighbour lower than <paramref name="level"/> (all of them are known).</summary>
    private bool HasLowerNeighbour(TileState state, int cell, float level)
    {
        for (int d = 0; d < D8.NeighbourCount; d++)
        {
            TileState? owner = Step(state, cell, d, out int neighbour, out _);
            if (owner is not null && owner.Level[neighbour] < level)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Puts a cell on the current flat.</summary>
    private void Add(TileState state, int cell)
    {
        if (!local.TryGetValue(state, out int[]? marks))
        {
            marks = new int[size * size];
            Array.Fill(marks, -1);
            local[state] = marks;
        }
        marks[cell] = cells.Count;
        cells.Add((state, cell));
        cost.Add(0.0);
        distance.Add(-1.0);
    }

    /// <summary>Marks a cell as on a flat that is waiting, for the rest of the call.</summary>
    private void MarkWaiting(TileState state, int cell)
    {
        if (!waiting.TryGetValue(state, out bool[]? marks))
        {
            marks = new bool[size * size];
            waiting[state] = marks;
        }
        marks[cell] = true;
    }

    /// <summary>Whether a cell is on a flat found this call to be waiting.</summary>
    private bool IsWaiting(TileState state, int cell) => waiting.TryGetValue(state, out bool[]? marks) && marks[cell];

    /// <summary>A cell's index in the current flat, or −1.</summary>
    private int IndexOf(TileState state, int cell) => local.TryGetValue(state, out int[]? marks) ? marks[cell] : -1;

    /// <summary>A tile's distance array, all NaN.</summary>
    private float[] NewDistances()
    {
        var across = new float[size * size];
        Array.Fill(across, float.NaN);
        return across;
    }

    /// <summary>The neighbour of a cell in direction <paramref name="d"/>: its tile's state (null if not
    /// generated), its index there, and the tile's coordinate.</summary>
    private TileState? Step(TileState state, int cell, int d, out int neighbour, out TileCoord ownerTile)
    {
        int row = cell / size + D8.RowStep[d], column = cell % size + D8.ColumnStep[d];
        if ((uint)row < (uint)size && (uint)column < (uint)size)
        {
            neighbour = row * size + column;
            ownerTile = state.Tile;
            return state;
        }
        int tileRow = row < 0 ? -1 : row >= size ? 1 : 0, tileColumn = column < 0 ? -1 : column >= size ? 1 : 0;
        neighbour = (row - tileRow * size) * size + column - tileColumn * size;
        ownerTile = state.Tile.Offset(tileRow, tileColumn);
        return store.Get(ownerTile);
    }
}

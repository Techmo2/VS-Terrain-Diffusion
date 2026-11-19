using System;
using System.Collections.Generic;
using TerrainDiffusion.Water.Grid;

namespace TerrainDiffusion.Water.World;

/// <summary>Per prepared tile, which of its cells are drawn as rivers under a <see cref="RiverPruning"/>.</summary>
internal sealed class RiverCells
{
    /// <summary>Flags for <paramref name="cells"/> cells, none decided.</summary>
    public RiverCells(int cells)
    {
        IsRiver = new bool[cells];
        IsDecided = new bool[cells];
        Stamp = new int[cells];
        Undecided = cells;
    }

    /// <summary>Per cell, whether it is a river (meaningful where <see cref="IsDecided"/>; false elsewhere).</summary>
    public bool[] IsRiver { get; }

    /// <summary>Per cell, whether its verdict is final.</summary>
    public bool[] IsDecided { get; }

    /// <summary>Per cell, the pass that last worked out an undecided verdict for it (a memo within a pass).</summary>
    public int[] Stamp { get; }

    /// <summary>Cells not decided yet (as of the tile's last refresh).</summary>
    public int Undecided { get; set; }

    /// <summary>The tiles the undecided cells wait on: where discharge is not final yet, or directions are
    /// missing (for the demand search).</summary>
    public HashSet<TileCoord> Blockers { get; } = new();

    /// <summary>Approximate memory held, in bytes.</summary>
    public long ByteSize => 6L * IsRiver.Length;
}

/// <summary>
/// Works out <see cref="RiverCells"/> for every prepared tile and keeps them up to date as discharge settles (see
/// <see cref="RiverPruning"/> for the rule). A decided verdict never changes while the pruning stays the same.
/// </summary>
/// <remarks>
/// <para>A cell's verdict follows its path down: a sea cell is not a river; a cell at the root discharge is one
/// as soon as it gets there; a final cell below the head is not one. Any other final cell is a river exactly if
/// the cell it steps into is one and it is kept at that confluence, as the main stem (the inflow with the most
/// discharge, ties to the lowest direction code seen from below) or as a tributary bringing enough of the
/// discharge below. Discharge only grows as tiles arrive, so "a bigger inflow is known" and "the river below is
/// already too big for it" are final as soon as they hold.</para>
/// <para>The walk down is memoised per pass, so each cell is visited once per refresh. Not thread safe.</para>
/// </remarks>
internal sealed class TributaryPruner
{
    /// <summary>The tiles.</summary>
    private readonly TileStore store;
    /// <summary>Tile side in cells.</summary>
    private readonly int size;
    /// <summary>Prepared tiles with undecided cells.</summary>
    private readonly HashSet<TileCoord> pending = new();
    /// <summary>The cells of the current walk down, nearest first.</summary>
    private readonly List<(TileState Tile, int Cell)> path = new();
    /// <summary>Within a pass, the tile each undecided walked cell waits on.</summary>
    private readonly Dictionary<(TileState, int), TileCoord> waitsOn = new();
    /// <summary>The current pass.</summary>
    private int pass;

    /// <summary>A pruner over the tiles of <paramref name="store"/>.</summary>
    public TributaryPruner(TileStore store)
    {
        this.store = store;
        size = store.TileSize;
    }

    /// <summary>The pruning in force, or null for none (no tile has river cells).</summary>
    public RiverPruning? Pruning { get; private set; }

    /// <summary>Changes the pruning: every prepared tile's verdicts are worked out afresh.</summary>
    /// <param name="pruning">The new pruning (validated), or null for none.</param>
    /// <param name="changed">Receives every tile whose verdicts were dropped or worked out.</param>
    public void Reset(RiverPruning? pruning, ISet<TileCoord> changed)
    {
        pruning?.Validate();
        Pruning = pruning;
        pending.Clear();
        foreach (TileState state in store.All)
        {
            if (state.Rivers is not null)
            {
                state.Rivers = null;
                changed.Add(state.Tile);
            }
            if (state.IsRouted)
            {
                pending.Add(state.Tile);
            }
        }
        Refresh(changed);
    }

    /// <summary>Takes in newly prepared tiles.</summary>
    public void Track(IEnumerable<TileState> routed)
    {
        foreach (TileState state in routed)
        {
            pending.Add(state.Tile);
        }
    }

    /// <summary>Forgets a tile (it is being removed from the store).</summary>
    public void Remove(TileCoord tile) => pending.Remove(tile);

    /// <summary>Works out the verdicts still undecided in every pending tile.</summary>
    /// <param name="changed">Receives the tiles any of whose verdicts were decided.</param>
    public void Refresh(ISet<TileCoord> changed)
    {
        if (Pruning is null || pending.Count == 0)
        {
            return;
        }
        pass++;
        waitsOn.Clear();
        var tiles = new List<TileCoord>(pending);
        tiles.Sort();
        foreach (TileCoord tile in tiles)
        {
            TileState? state = store.Get(tile);
            if (state is null || !state.IsRouted)
            {
                pending.Remove(tile);
                continue;
            }
            RiverCells rivers = state.Rivers ??= new RiverCells(size * size);
            rivers.Blockers.Clear();
            int undecided = 0;
            for (int cell = 0; cell < rivers.IsRiver.Length; cell++)
            {
                if (rivers.IsDecided[cell])
                {
                    continue;
                }
                Verdict verdict = Resolve(state, cell, changed);
                if (!verdict.Decided)
                {
                    undecided++;
                    rivers.Blockers.Add(verdict.WaitsOn);
                }
            }
            rivers.Undecided = undecided;
            if (undecided == 0)
            {
                pending.Remove(tile);
            }
        }
    }

    /// <summary>A cell's verdict so far: whether it is a river, whether that is final, and if not, the tile it
    /// waits on.</summary>
    private readonly record struct Verdict(bool IsRiver, bool Decided, TileCoord WaitsOn);

    /// <summary>The verdict of a cell: walks down until a verdict is known, then back up the walk.</summary>
    private Verdict Resolve(TileState state, int cell, ISet<TileCoord> changed)
    {
        RiverPruning pruning = Pruning!;
        path.Clear();
        Verdict below;
        (TileState tile, int at) = (state, cell);
        while (true)
        {
            RiverCells rivers = tile.Rivers ??= new RiverCells(size * size);
            if (rivers.IsDecided[at])
            {
                below = new Verdict(rivers.IsRiver[at], true, default);
                break;
            }
            if (rivers.Stamp[at] == pass)
            {
                below = new Verdict(false, false, waitsOn[(tile, at)]);
                break;
            }
            if (Local(tile, at, pruning) is { } local)
            {
                below = local;
                if (local.Decided)
                {
                    Record(tile, at, local, changed);
                }
                else
                {
                    Remember(tile, at, local.WaitsOn);
                }
                break;
            }
            TileState? next = Downstream(tile, at, out int nextCell, out TileCoord nextTile);
            if (next?.Flow is null)
            {
                below = new Verdict(false, false, nextTile);       // the river below is not prepared yet
                Remember(tile, at, nextTile);
                break;
            }
            path.Add((tile, at));
            (tile, at) = (next, nextCell);
        }
        // Back up the walk: each cell's verdict from the one below it
        for (int k = path.Count - 1; k >= 0; k--)
        {
            (TileState up, int upCell) = path[k];
            (TileState down, int downCell) = k + 1 < path.Count ? path[k + 1] : (tile, at);
            Verdict kept = Kept(up, upCell, down, downCell, pruning);
            Verdict verdict;
            if (below.Decided && !below.IsRiver)
            {
                verdict = new Verdict(false, true, default);
            }
            else if (below.Decided)
            {
                verdict = kept;
            }
            else
            {
                verdict = kept.Decided && !kept.IsRiver ? kept : new Verdict(false, false, below.WaitsOn);
            }
            if (verdict.Decided)
            {
                Record(up, upCell, verdict, changed);
            }
            else
            {
                Remember(up, upCell, verdict.WaitsOn);
            }
            below = verdict;
        }
        return below;
    }

    /// <summary>The verdict that needs nothing below the cell, or null if it does.</summary>
    private static Verdict? Local(TileState state, int cell, RiverPruning pruning)
    {
        if (EndsHere(state.Flow!, cell))
        {
            return new Verdict(false, true, default);               // the sea
        }
        float discharge = state.Discharge[cell];
        if (discharge >= pruning.RootDischarge)
        {
            return new Verdict(true, true, default);                // discharge only grows
        }
        if (!state.IsFinal[cell])
        {
            return new Verdict(false, false, state.Tile);           // more may still come down to it (undecided)
        }
        if (discharge < pruning.HeadDischarge)
        {
            return new Verdict(false, true, default);
        }
        return null;
    }

    /// <summary>Whether final cell <paramref name="upCell"/> is kept at the confluence below it, in
    /// <paramref name="downCell"/>: as the main stem, or as a tributary bringing enough of the discharge.</summary>
    private Verdict Kept(TileState up, int upCell, TileState down, int downCell, RiverPruning pruning)
    {
        double own = up.Discharge[upCell], merged = down.Discharge[downCell];
        bool settled = down.IsFinal[downCell];
        int ownCode = CodeFrom(down, downCell, up, upCell);

        // Main stem: no other inflow has more (ties to the lowest code seen from below)
        bool beaten = false;
        for (int d = 0; d < D8.NeighbourCount && !beaten; d++)
        {
            if (d == ownCode)
            {
                continue;
            }
            TileState? other = Step(down, downCell, d, out int otherCell, out _);
            if (other?.Flow is null || !FlowsInto(other, otherCell, down, downCell))
            {
                continue;
            }
            double theirs = other.Discharge[otherCell];
            beaten = theirs > own || (theirs == own && d < ownCode);
        }
        if (!beaten && settled)
        {
            return new Verdict(true, true, default);
        }
        // Tributary: enough of the discharge below the confluence
        if (pruning.TributaryShare * merged > own)
        {
            return beaten ? new Verdict(false, true, default) : new Verdict(false, false, down.Tile);
        }
        return settled ? new Verdict(true, true, default) : new Verdict(false, false, down.Tile);
    }

    /// <summary>Writes a decided verdict into its tile.</summary>
    private static void Record(TileState state, int cell, Verdict verdict, ISet<TileCoord> changed)
    {
        RiverCells rivers = state.Rivers!;
        rivers.IsRiver[cell] = verdict.IsRiver;
        rivers.IsDecided[cell] = true;
        changed.Add(state.Tile);
    }

    /// <summary>Memoises an undecided verdict for the rest of the pass.</summary>
    private void Remember(TileState state, int cell, TileCoord waits)
    {
        state.Rivers!.Stamp[cell] = pass;
        waitsOn[(state, cell)] = waits;
    }

    /// <summary>Whether a cell's water ends there (the sea, or a sink), decided or not: that does not depend on
    /// its discharge.</summary>
    private static bool EndsHere(TileFlow flow, int cell)
    {
        sbyte code = flow.Directions[cell];
        return code == D8.Undecided ? flow.Inputs!.BaseDirection[cell] == D8.Sink : code == D8.Sink;
    }

    /// <summary>The cell a decided cell steps into (its tile's state, null if not generated).</summary>
    private TileState? Downstream(TileState state, int cell, out int next, out TileCoord nextTile)
    {
        int code = state.Flow!.Directions[cell];
        return Step(state, cell, code, out next, out nextTile);
    }

    /// <summary>Whether cell <paramref name="cell"/> of <paramref name="state"/> steps into the given cell (false
    /// while it is undecided).</summary>
    private bool FlowsInto(TileState state, int cell, TileState target, int targetCell)
    {
        int code = state.Flow!.Directions[cell];
        return D8.IsStep(code) && Step(state, cell, code, out int next, out _) == target && next == targetCell;
    }

    /// <summary>The direction code from one cell to a neighbouring one.</summary>
    private int CodeFrom(TileState from, int fromCell, TileState to, int toCell)
    {
        long dy = ((long)to.Tile.Row - from.Tile.Row) * size + toCell / size - fromCell / size;
        long dx = ((long)to.Tile.Column - from.Tile.Column) * size + toCell % size - fromCell % size;
        return TileGeometry.SlotOf((int)dy, (int)dx);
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

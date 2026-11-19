using System;
using System.Collections.Generic;
using TerrainDiffusion.Water.Grid;
using TerrainDiffusion.Water.Lakes;

namespace TerrainDiffusion.Water.World;

/// <summary>
/// The tiles that must be generated before the water near a point can become final, in the order to generate
/// them: down to the sea first, then up every river that reaches the point until its whole watershed is known.
/// </summary>
/// <remarks>
/// <para>The water near the point waits on three things, and the tiles come in this order:</para>
/// <list type="number">
/// <item><description><b>Toward the sea.</b> An open level (<see cref="OceanFlood"/>) is bounded below by a way
/// out through ground not generated yet. The tiles beyond that way's port come first, lowest port first: from a
/// valley that follows the river down to the sea, from a lake it goes round the shore to the spill, with no limit
/// on how far either goes.</description></item>
/// <item><description><b>The point itself</b>: its tiles not generated yet, nearest first.</description></item>
/// <item><description><b>Around and upstream.</b> Preparing a tile needs its 8 neighbours with final levels, and
/// its lakes known whole; deciding a cell needs every cell that may flow into it decided, so everything upstream.
/// Upstream is followed breadth first from the point: each sweep records, per undecided perimeter cell, the
/// neighbouring tiles it waits on (<see cref="TileFlow.EdgeWaits"/>), and the climb goes from a tile's edge,
/// through the undecided cells upstream of it inside the tile, to the seams they wait on and across, so a river
/// is climbed tile by tile from its mouth to its sources.</description></item>
/// </list>
/// <para>Read only; not thread safe with respect to tile arrivals.</para>
/// </remarks>
internal sealed class WatershedDemand
{
    /// <summary>The tiles.</summary>
    private readonly TileStore store;
    /// <summary>Tile tables.</summary>
    private readonly TileGeometry geometry;
    /// <summary>The stamp of the last search (the tiles' wait memos hold it where valid).</summary>
    private int stamp;

    /// <summary>Demand over <paramref name="store"/>.</summary>
    /// <param name="store">The tiles.</param>
    /// <param name="geometry">Tile tables.</param>
    public WatershedDemand(TileStore store, TileGeometry geometry)
    {
        this.store = store;
        this.geometry = geometry;
    }

    /// <summary>
    /// The ungenerated tiles that the not yet final cells within <paramref name="radius"/> tiles of
    /// (<paramref name="focusRow"/>, <paramref name="focusColumn"/>) are waiting on, first to generate first.
    /// </summary>
    /// <param name="focusRow">Focus row, in tiles (fractional).</param>
    /// <param name="focusColumn">Focus column, in tiles (fractional).</param>
    /// <param name="radius">Radius in tiles; a tile counts if any part of it is within.</param>
    /// <param name="rivers">Whether the cells' river verdicts (<see cref="RiverCells"/>) must be decided too:
    /// then the confluences below them are waited on as well.</param>
    /// <returns>The tiles, in order.</returns>
    public List<TileCoord> Find(double focusRow, double focusColumn, double radius, bool rivers = false)
    {
        var search = new Search(store, geometry, NextStamp());
        foreach (TileCoord tile in FocusTiles(focusRow, focusColumn, radius))
        {
            TileState? state = store.Get(tile);
            if (state is null)
            {
                search.Want(Need.Focus, tile);
            }
            else if (state.Flow is null)
            {
                search.NeedDirections(state.Tile);
            }
            else
            {
                search.ClimbFrom(state.Tile, Search.AllCells);
                if (rivers)
                {
                    search.NeedRiverVerdicts(state);
                }
            }
        }
        search.Climb();
        return search.Ordered();
    }

    /// <summary>A stamp no tile's wait memo holds yet (positive; on the rare wrap every memo is dropped).</summary>
    private int NextStamp()
    {
        if (stamp == int.MaxValue)
        {
            foreach (TileState state in store.All)
            {
                if (state.Flow is { } flow)
                {
                    flow.WaitStamp = null;
                    flow.WaitMask = null;
                }
            }
            stamp = 0;
        }
        return ++stamp;
    }

    /// <summary>The tiles within <paramref name="radius"/> of the focus, nearest first.</summary>
    private static List<TileCoord> FocusTiles(double focusRow, double focusColumn, double radius)
    {
        var tiles = new List<(double Distance, TileCoord Tile)>();
        int reach = (int)Math.Ceiling(radius) + 1;
        int rowCentre = (int)Math.Floor(focusRow), columnCentre = (int)Math.Floor(focusColumn);
        for (int row = rowCentre - reach; row <= rowCentre + reach; row++)
        {
            for (int column = columnCentre - reach; column <= columnCentre + reach; column++)
            {
                double distance = double.Hypot(row + 0.5 - focusRow, column + 0.5 - focusColumn);
                if (distance - 0.5 <= radius)
                {
                    tiles.Add((distance, new TileCoord(row, column)));
                }
            }
        }
        tiles.Sort((a, b) => a.Distance != b.Distance ? a.Distance.CompareTo(b.Distance) : a.Tile.CompareTo(b.Tile));
        return tiles.ConvertAll(entry => entry.Tile);
    }

    /// <summary>Why a tile is wanted, in the order the reasons are served.</summary>
    private enum Need
    {
        /// <summary>Beyond the way out that bounds an open level from below: toward the sea, or round a lake.</summary>
        TowardSea = 0,
        /// <summary>A tile of the focus.</summary>
        Focus = 1,
        /// <summary>Around a tile that needs directions, or upstream of one that has them.</summary>
        Upstream = 2,
    }

    /// <summary>One run of the demand search: the tiles wanted for each reason, and what has been visited.</summary>
    private sealed class Search
    {
        /// <summary>The tiles.</summary>
        private readonly TileStore store;
        /// <summary>Tile tables.</summary>
        private readonly TileGeometry geometry;
        /// <summary>Tiles wanted toward the sea, with the height of the port that wants them.</summary>
        private readonly List<(float Height, int Order, TileCoord Tile)> towardSea = new();
        /// <summary>Tiles wanted for the other reasons, in the order found.</summary>
        private readonly List<TileCoord>[] byNeed = { new(), new(), new() };
        /// <summary>Tiles wanted for any reason.</summary>
        private readonly HashSet<TileCoord> wanted = new();
        /// <summary>Tiles whose open levels have been followed.</summary>
        private readonly HashSet<TileCoord> levelsSeen = new();
        /// <summary>Tiles whose directions' needs have been gathered.</summary>
        private readonly HashSet<TileCoord> directionsSeen = new();
        /// <summary>Prepared tiles to climb from, breadth first, each with the slot of the neighbour the climb came
        /// from (<see cref="AllCells"/> for all its undecided cells).</summary>
        private readonly Queue<(TileCoord Tile, int From)> climb = new();
        /// <summary>The (tile, from) pairs queued so far.</summary>
        private readonly HashSet<(TileCoord, int)> climbed = new();
        /// <summary>Scratch of the depth-first search of <see cref="WaitsOf"/>.</summary>
        private readonly Stack<int> stack = new();
        /// <summary>This search's stamp for the tiles' wait memos.</summary>
        private readonly int stamp;

        /// <summary>A search over <paramref name="store"/>.</summary>
        public Search(TileStore store, TileGeometry geometry, int stamp)
        {
            this.store = store;
            this.geometry = geometry;
            this.stamp = stamp;
        }

        /// <summary>The "from" of a climb seeded by every undecided cell of a tile.</summary>
        public const int AllCells = -1;

        /// <summary>Wants a tile not generated yet, for <paramref name="need"/>.</summary>
        public void Want(Need need, TileCoord tile, float height = 0f)
        {
            if (!wanted.Add(tile))
            {
                return;
            }
            if (need == Need.TowardSea)
            {
                towardSea.Add((height, towardSea.Count, tile));
            }
            else
            {
                byNeed[(int)need].Add(tile);
            }
        }

        /// <summary>The wanted tiles: toward the sea lowest port first, then the focus, then the rest.</summary>
        public List<TileCoord> Ordered()
        {
            towardSea.Sort((a, b) => a.Height != b.Height ? a.Height.CompareTo(b.Height) : a.Order.CompareTo(b.Order));
            var ordered = new List<TileCoord>(wanted.Count);
            foreach ((_, _, TileCoord tile) in towardSea)
            {
                ordered.Add(tile);
            }
            ordered.AddRange(byNeed[(int)Need.Focus]);
            ordered.AddRange(byNeed[(int)Need.Upstream]);
            return ordered;
        }

        /// <summary>What the open levels of a generated tile wait on: the tiles beyond the unexplored ports their
        /// lower bounds come from.</summary>
        public void NeedLevels(TileState state)
        {
            if (state.IsFilled || !levelsSeen.Add(state.Tile) || state.Bounds is not { } bounds)
            {
                return;
            }
            int[] linkStart = geometry.PortLinkStart, linkSlot = geometry.PortLinkSlot;
            var escapes = new HashSet<(TileCoord, int)>();
            for (int p = 0; p < geometry.PortCount; p++)
            {
                if (!float.IsNaN(state.PortLevel[p]) || bounds.EscapePort[p] < 0
                    || !escapes.Add((bounds.EscapeTile[p], bounds.EscapePort[p])))
                {
                    continue;
                }
                TileCoord escapeTile = bounds.EscapeTile[p];
                int escape = bounds.EscapePort[p];
                float height = store.Get(escapeTile)?.PortHeight[escape] ?? 0f;
                for (int k = linkStart[escape]; k < linkStart[escape + 1]; k++)
                {
                    TileCoord beyond = escapeTile.Offset(D8.RowStep[linkSlot[k]], D8.ColumnStep[linkSlot[k]]);
                    if (!store.Contains(beyond))
                    {
                        Want(Need.TowardSea, beyond, height);
                    }
                }
            }
        }

        /// <summary>What the directions of a tile wait on: its 8 neighbours generated with final levels, and its
        /// lakes known whole.</summary>
        public void NeedDirections(TileCoord tile)
        {
            if (!directionsSeen.Add(tile))
            {
                return;
            }
            for (int dr = -1; dr <= 1; dr++)
            {
                for (int dc = -1; dc <= 1; dc++)
                {
                    TileCoord around = tile.Offset(dr, dc);
                    TileState? state = store.Get(around);
                    if (state is null)
                    {
                        Want(Need.Upstream, around);
                    }
                    else
                    {
                        NeedLevels(state);
                    }
                }
            }
            if (store.Get(tile) is { } own)
            {
                foreach (TileCoord blocker in own.FlatBlockers)
                {
                    TileState? state = store.Get(blocker);
                    if (state is null)
                    {
                        Want(Need.Upstream, blocker);
                    }
                    else
                    {
                        NeedLevels(state);
                    }
                }
            }
        }

        /// <summary>What a prepared tile's undecided river verdicts wait on: the decisions of the tiles holding
        /// the confluences below them (climbed like the tile's own), or their preparation.</summary>
        public void NeedRiverVerdicts(TileState state)
        {
            if (state.Rivers is not { Undecided: > 0 } rivers)
            {
                return;
            }
            foreach (TileCoord blocker in rivers.Blockers)
            {
                if (store.Get(blocker) is { Flow: not null } below)
                {
                    ClimbFrom(below.Tile, AllCells);
                }
                else
                {
                    NeedDirections(blocker);
                }
            }
        }

        /// <summary>Queues a prepared tile to climb from: from all its undecided cells
        /// (<paramref name="from"/> = <see cref="AllCells"/>), or from those on its edge beside the neighbour in
        /// slot <paramref name="from"/> (the tile the climb came from).</summary>
        public void ClimbFrom(TileCoord tile, int from)
        {
            if (!climbed.Contains((tile, AllCells)) && climbed.Add((tile, from)))
            {
                climb.Enqueue((tile, from));
            }
        }

        /// <summary>
        /// Climbs breadth first: for each queued tile, the neighbouring tiles its seed cells wait on, through the
        /// undecided cells upstream of them inside the tile. A neighbour not generated is wanted; one not
        /// prepared is wanted with everything its preparation waits on; a prepared one is climbed in turn, from its
        /// edge facing back.
        /// </summary>
        public void Climb()
        {
            while (climb.Count > 0)
            {
                (TileCoord tile, int from) = climb.Dequeue();
                if (store.Get(tile) is not { Flow: { IsDecided: false } } held)
                {
                    continue;
                }
                int waits = from == AllCells ? WaitsOfAll(held) : WaitsOfEdge(held, from);
                for (int slot = 0; slot < D8.NeighbourCount; slot++)
                {
                    if ((waits & (1 << slot)) == 0)
                    {
                        continue;
                    }
                    TileCoord neighbour = tile.Offset(D8.RowStep[slot], D8.ColumnStep[slot]);
                    TileState? state = store.Get(neighbour);
                    if (state is null)
                    {
                        Want(Need.Upstream, neighbour);
                    }
                    else if (state.Flow is null)
                    {
                        NeedDirections(neighbour);
                    }
                    else
                    {
                        ClimbFrom(neighbour, D8.Opposite(slot));
                    }
                }
            }
        }

        /// <summary>The neighbouring tiles (bit per slot) any undecided cell of a tile waits on: every undecided
        /// cell waits, through the cells upstream of it, on what some undecided perimeter cell waits on across its
        /// seam, so this is those perimeter cells' waits together.</summary>
        private int WaitsOfAll(TileState state)
        {
            int[] perimeter = geometry.Perimeter;
            byte[] edgeWaits = state.Flow!.EdgeWaits!;
            int waits = 0;
            for (int port = 0; port < perimeter.Length; port++)
            {
                if (!state.IsFinal[perimeter[port]])
                {
                    waits |= edgeWaits[port];
                }
            }
            return waits;
        }

        /// <summary>The neighbouring tiles (bit per slot) the undecided cells of a tile's edge beside slot
        /// <paramref name="from"/> wait on.</summary>
        private int WaitsOfEdge(TileState state, int from)
        {
            int waits = 0;
            foreach (int cell in geometry.EdgeCellsFacing(from))
            {
                if (!state.IsFinal[cell])
                {
                    waits |= WaitsOf(state, cell);
                }
            }
            return waits;
        }

        /// <summary>
        /// The neighbouring tiles (bit per slot) an undecided cell waits on: those its own seams wait on, if it is
        /// a perimeter cell, and those of every undecided cell inside the tile that steps into it, or may (its
        /// direction not known yet), and so on up. A depth-first search (iterative: the chains run the length of the tile), memoised per search in the
        /// tile's <see cref="TileFlow.WaitMask"/>; the cells that may step into one another never form a cycle.
        /// </summary>
        private int WaitsOf(TileState state, int cell)
        {
            TileFlow flow = state.Flow!;
            bool[] final = state.IsFinal;
            int size = geometry.Size;
            byte[] mask = flow.WaitMask ??= new byte[geometry.CellCount];
            int[] stamps = flow.WaitStamp ??= new int[geometry.CellCount];
            if (stamps[cell] == stamp)
            {
                return mask[cell];
            }
            int[] portOfCell = geometry.PortOfCell;
            byte[] edgeWaits = flow.EdgeWaits!;
            byte[] allowed = flow.Inputs!.Allowed;
            sbyte[] directions = flow.Directions;
            ReadOnlySpan<int> rowStep = D8.RowStep, columnStep = D8.ColumnStep;

            stack.Clear();
            stack.Push(cell);
            while (stack.Count > 0)
            {
                int at = stack.Peek();
                if (stamps[at] == stamp)
                {
                    stack.Pop();                                // reached twice; worked out already
                    continue;
                }
                bool expanding = stamps[at] != -stamp;
                stamps[at] = -stamp;
                int port = portOfCell[at];
                int waits = port >= 0 ? edgeWaits[port] : 0;
                int row = at / size, column = at % size;
                for (int d = 0; d < D8.NeighbourCount; d++)
                {
                    int r = row + rowStep[d], c = column + columnStep[d];
                    if ((uint)r >= (uint)size || (uint)c >= (uint)size)
                    {
                        continue;
                    }
                    int upstream = r * size + c, inbound = D8.Opposite(d);
                    int direction = directions[upstream];
                    bool holdsUp = !final[upstream] && (direction == D8.Undecided
                        ? (allowed[upstream] & (1 << inbound)) != 0
                        : direction == inbound);
                    if (!holdsUp)
                    {
                        continue;                               // decided, or does not step into this cell
                    }
                    if (expanding && stamps[upstream] != stamp)
                    {
                        stack.Push(upstream);
                    }
                    else
                    {
                        waits |= mask[upstream];
                    }
                }
                if (!expanding)
                {
                    stack.Pop();
                    mask[at] = (byte)waits;
                    stamps[at] = stamp;
                }
            }
            return mask[cell];
        }
    }
}

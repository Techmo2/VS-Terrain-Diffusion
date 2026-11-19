using System;
using System.Collections.Generic;
using TerrainDiffusion.Water.Grid;
using TerrainDiffusion.Water.Numerics;
using TerrainDiffusion.Water.World;

namespace TerrainDiffusion.Water.Lakes;

/// <summary>
/// The water level of every port of the generated world, flooded up from the sea over the ports of all the
/// tiles at once, with no limit on how far a lake reaches: a level is final once nothing still to be generated
/// can change it.
/// </summary>
/// <remarks>
/// <para>The graph: each tile's spill edges (<see cref="TileSpillGraph"/>), and across every seam a link between
/// each pair of neighbouring perimeter cells, weighted by the higher of their two heights. A port's level is its
/// minimax distance to the sea over this graph of the whole world. With only part of the world generated, two
/// floods bound it:</para>
/// <list type="bullet">
/// <item><description><b>Upper</b>: from the sea alone, over the generated tiles. A way that is known; more
/// tiles can only add lower ones.</description></item>
/// <item><description><b>Lower</b>: from the sea and from every port beside a tile not generated yet, at the
/// port's own height (a way out through unknown ground rises at least that high). More tiles can only take such
/// ways away.</description></item>
/// </list>
/// <para>Where the two agree the level is exact, and stays so whatever comes later. Final ports are kept and
/// flood their neighbours at their level, so each flood only runs over the ports still open.</para>
/// <para>The lower flood also remembers which unexplored port it came from (preferring the lowest among equal
/// levels): generating the tiles beyond it is what moves that bound. Followed from a valley, that is down the
/// valley toward the sea; from a lake, round its shore to its spill.</para>
/// <para>Not thread safe: one flood at a time, with no tile added or removed meanwhile.</para>
/// </remarks>
internal sealed class OceanFlood
{
    /// <summary>The tiles.</summary>
    private readonly TileStore store;
    /// <summary>Tile tables.</summary>
    private readonly TileGeometry geometry;
    /// <summary>The tiles with open ports.</summary>
    private readonly HashSet<TileCoord> open = new();
    /// <summary>The upper flood's queue: node, level.</summary>
    private readonly PriorityQueue<int, float> upperQueue = new();
    /// <summary>The lower flood's queue: node, (level, then height of the unexplored port it came from).</summary>
    private readonly PriorityQueue<int, ulong> lowerQueue = new();

    /// <summary>A flood over the tiles of <paramref name="store"/>.</summary>
    /// <param name="store">The tiles.</param>
    /// <param name="geometry">Tile tables.</param>
    public OceanFlood(TileStore store, TileGeometry geometry)
    {
        this.store = store;
        this.geometry = geometry;
    }

    /// <summary>Ports whose level is not final, over every tile.</summary>
    public long OpenPorts { get; private set; }

    /// <summary>Takes in a newly arrived tile whose <see cref="TileState.Spill"/> is built: its sea ports and
    /// channel ports (<see cref="ChannelCell"/>, outlets like the sea) are final at once, the rest open.</summary>
    /// <param name="state">The tile.</param>
    public void Add(TileState state)
    {
        TileSpillGraph spill = state.Spill!;
        int ports = geometry.PortCount;
        state.PortHeight = spill.PortHeight;
        state.PortLevel = new float[ports];
        state.Bounds = new PortBounds(ports);
        int openPorts = 0;
        for (int p = 0; p < ports; p++)
        {
            float height = spill.PortHeight[p];
            if (height <= 0.0f || state.IsChannel(geometry.Perimeter[p]))
            {
                state.PortLevel[p] = height;               // the sea, and a channel, is its own level
                state.Bounds.Upper[p] = state.Bounds.Lower[p] = height;
            }
            else
            {
                state.PortLevel[p] = float.NaN;
                state.Bounds.Lower[p] = height;
                openPorts++;
            }
        }
        state.OpenPorts = openPorts;
        OpenPorts += openPorts;
        if (openPorts > 0)
        {
            open.Add(state.Tile);
        }
        else
        {
            state.Bounds = null;
        }
    }

    /// <summary>Forgets a tile (it is being removed from the store).</summary>
    /// <param name="state">The tile.</param>
    public void Remove(TileState state)
    {
        if (open.Remove(state.Tile))
        {
            OpenPorts -= state.OpenPorts;
        }
    }

    /// <summary>
    /// Floods the open ports of every tile: tightens their bounds and makes final those whose bounds meet.
    /// </summary>
    /// <param name="changed">Receives the tiles any of whose ports' bounds or finality changed.</param>
    /// <param name="throwIfCancelled">Called now and then; throws to abandon the work.</param>
    public void Run(ISet<TileCoord> changed, Action throwIfCancelled)
    {
        if (open.Count == 0)
        {
            return;
        }
        var tiles = new List<TileState>(open.Count);
        foreach (TileCoord tile in open)
        {
            tiles.Add(store.Get(tile)!);
        }
        tiles.Sort((x, y) => x.Tile.CompareTo(y.Tile));
        var slotOf = new Dictionary<TileCoord, int>(tiles.Count);
        for (int s = 0; s < tiles.Count; s++)
        {
            slotOf[tiles[s].Tile] = s;
        }
        int ports = geometry.PortCount, nodes = tiles.Count * ports;
        var around = new TileState?[tiles.Count * D8.NeighbourCount];
        for (int s = 0; s < tiles.Count; s++)
        {
            for (int slot = 0; slot < D8.NeighbourCount; slot++)
            {
                around[s * D8.NeighbourCount + slot] =
                    store.Get(tiles[s].Tile.Offset(D8.RowStep[slot], D8.ColumnStep[slot]));
            }
        }
        var graph = new FloodGraph(tiles, slotOf, around, geometry);

        var upper = new float[nodes];
        var lower = new float[nodes];
        var origin = new int[nodes];
        Array.Fill(upper, float.PositiveInfinity);
        Array.Fill(lower, float.PositiveInfinity);
        Array.Fill(origin, -1);
        Seed(graph, upper, lower, origin);
        throwIfCancelled();
        FloodUpper(graph, upper);
        throwIfCancelled();
        FloodLower(graph, lower, origin);
        throwIfCancelled();
        Store(graph, upper, lower, origin, changed);
    }

    /// <summary>Starting levels of the open ports: from the sea and from final ports (both floods), and from
    /// their own height where they face an unexplored tile (the lower flood only).</summary>
    private void Seed(FloodGraph graph, float[] upper, float[] lower, int[] origin)
    {
        int ports = geometry.PortCount;
        int[] linkStart = geometry.PortLinkStart, linkSlot = geometry.PortLinkSlot, linkPort = geometry.PortLinkPort;
        upperQueue.Clear();
        lowerQueue.Clear();
        for (int s = 0; s < graph.Tiles.Count; s++)
        {
            TileState state = graph.Tiles[s];
            TileSpillGraph spill = state.Spill!;
            for (int p = 0; p < ports; p++)
            {
                if (!float.IsNaN(state.PortLevel[p]))
                {
                    continue;
                }
                int node = s * ports + p;
                float height = state.PortHeight[p];
                float known = float.PositiveInfinity;
                for (int e = spill.EdgeStart[p]; e < spill.EdgeStart[p + 1]; e++)
                {
                    int target = spill.EdgeTarget[e];
                    float through = target == TileSpillGraph.Sea ? spill.EdgeHeight[e]
                        : MathF.Max(spill.EdgeHeight[e], state.PortLevel[target]);     // NaN (open) loses in Min
                    known = MinIgnoringNaN(known, through);
                }
                bool faceUnexplored = false;
                for (int k = linkStart[p]; k < linkStart[p + 1]; k++)
                {
                    TileState? beyond = graph.Around[s * D8.NeighbourCount + linkSlot[k]];
                    if (beyond is null)
                    {
                        faceUnexplored = true;
                        continue;
                    }
                    int q = linkPort[k];
                    float level = beyond.PortLevel[q];
                    if (!float.IsNaN(level))
                    {
                        known = MathF.Min(known, MathF.Max(MathF.Max(height, beyond.PortHeight[q]), level));
                    }
                }
                if (known < float.PositiveInfinity)
                {
                    upper[node] = known;
                    upperQueue.Enqueue(node, known);
                }
                // A known way and an unexplored one: the lower flood keeps the lower, the sea's on a tie
                if (faceUnexplored && height < known)
                {
                    lower[node] = height;
                    origin[node] = node;
                    lowerQueue.Enqueue(node, LowerKey(height, height));
                }
                else if (known < float.PositiveInfinity)
                {
                    lower[node] = known;
                    lowerQueue.Enqueue(node, LowerKey(known, float.NegativeInfinity));
                }
            }
        }
    }

    /// <summary>The upper flood: minimax distances from the seeds over the open ports.</summary>
    private void FloodUpper(FloodGraph graph, float[] upper)
    {
        var targets = new int[graph.MaxDegree];
        var weights = new float[graph.MaxDegree];
        while (upperQueue.TryDequeue(out int node, out float level))
        {
            if (level > upper[node])
            {
                continue;                               // a stale entry
            }
            int count = graph.Neighbours(node, targets, weights);
            for (int k = 0; k < count; k++)
            {
                float reached = MathF.Max(level, weights[k]);
                if (reached < upper[targets[k]])
                {
                    upper[targets[k]] = reached;
                    upperQueue.Enqueue(targets[k], reached);
                }
            }
        }
    }

    /// <summary>The lower flood: as the upper, with the unexplored ports as seeds too, carrying where each level
    /// came from.</summary>
    private void FloodLower(FloodGraph graph, float[] lower, int[] origin)
    {
        var targets = new int[graph.MaxDegree];
        var weights = new float[graph.MaxDegree];
        while (lowerQueue.TryDequeue(out int node, out ulong key))
        {
            float level = lower[node];
            float source = origin[node] < 0 ? float.NegativeInfinity : graph.HeightOf(origin[node]);
            if (key != LowerKey(level, source))
            {
                continue;                               // a stale entry
            }
            int count = graph.Neighbours(node, targets, weights);
            for (int k = 0; k < count; k++)
            {
                int target = targets[k];
                float reached = MathF.Max(level, weights[k]);
                ulong reachedKey = LowerKey(reached, source);
                float targetSource = origin[target] < 0 ? float.NegativeInfinity : graph.HeightOf(origin[target]);
                if (reachedKey < LowerKey(lower[target], targetSource))
                {
                    lower[target] = reached;
                    origin[target] = origin[node];
                    lowerQueue.Enqueue(target, reachedKey);
                }
            }
        }
    }

    /// <summary>Writes the bounds back into the tiles, makes final the ports whose bounds meet, and drops what a
    /// tile with no open port no longer needs.</summary>
    private void Store(FloodGraph graph, float[] upper, float[] lower, int[] origin, ISet<TileCoord> changed)
    {
        int ports = geometry.PortCount;
        for (int s = 0; s < graph.Tiles.Count; s++)
        {
            TileState state = graph.Tiles[s];
            PortBounds bounds = state.Bounds!;
            bool moved = false;
            for (int p = 0; p < ports; p++)
            {
                if (!float.IsNaN(state.PortLevel[p]))
                {
                    continue;
                }
                int node = s * ports + p;
                float up = upper[node], low = MathF.Min(lower[node], up);
                if (up != bounds.Upper[p] || low != bounds.Lower[p])
                {
                    moved = true;
                    bounds.Upper[p] = up;
                    bounds.Lower[p] = low;
                }
                if (origin[node] >= 0)
                {
                    bounds.EscapeTile[p] = graph.Tiles[origin[node] / ports].Tile;
                    bounds.EscapePort[p] = origin[node] % ports;
                }
                else
                {
                    bounds.EscapePort[p] = -1;
                }
                if (up < float.PositiveInfinity && low == up)
                {
                    state.PortLevel[p] = up;
                    state.OpenPorts--;
                    OpenPorts--;
                    moved = true;
                }
            }
            if (moved)
            {
                changed.Add(state.Tile);
            }
            if (state.OpenPorts == 0)
            {
                open.Remove(state.Tile);
            }
        }
    }

    /// <summary>The lower flood's priority: its level, then the height of the unexplored port it came from
    /// (−∞ for the sea), both as order-preserving bits.</summary>
    private static ulong LowerKey(float level, float source) =>
        ((ulong)RadixSort.OrderedKey(level) << 32) | RadixSort.OrderedKey(source);

    /// <summary>The smaller of two levels, where NaN (an open port) never wins.</summary>
    private static float MinIgnoringNaN(float a, float b) => float.IsNaN(b) ? a : MathF.Min(a, b);

    /// <summary>
    /// The open ports of one flood as nodes <c>slot · ports + port</c>, with their edges to other open ports:
    /// spill edges inside a tile and links across seams.
    /// </summary>
    private sealed class FloodGraph
    {
        /// <summary>Most edges of a node: its spill edges (a representative port may gather one per other port of
        /// its tile) and at most 5 links across seams.</summary>
        public int MaxDegree => geometry.PortCount + 8;

        /// <summary>Tile tables.</summary>
        private readonly TileGeometry geometry;
        /// <summary>Slot of each open tile.</summary>
        private readonly Dictionary<TileCoord, int> slotOf;

        /// <summary>The graph of <paramref name="tiles"/>.</summary>
        public FloodGraph(List<TileState> tiles, Dictionary<TileCoord, int> slotOf, TileState?[] around,
                          TileGeometry geometry)
        {
            Tiles = tiles;
            this.slotOf = slotOf;
            Around = around;
            this.geometry = geometry;
        }

        /// <summary>The open tiles, by slot.</summary>
        public List<TileState> Tiles { get; }

        /// <summary>Per slot, its 8 neighbours (D8 order), null where not generated.</summary>
        public TileState?[] Around { get; }

        /// <summary>The ground height of a node's port.</summary>
        public float HeightOf(int node) => Tiles[node / geometry.PortCount].PortHeight[node % geometry.PortCount];

        /// <summary>The open nodes joined to <paramref name="node"/>, and the weights of the joins.</summary>
        /// <returns>How many were written.</returns>
        public int Neighbours(int node, Span<int> targets, Span<float> weights)
        {
            int ports = geometry.PortCount, s = node / ports, p = node % ports, count = 0;
            TileState state = Tiles[s];
            TileSpillGraph spill = state.Spill!;
            for (int e = spill.EdgeStart[p]; e < spill.EdgeStart[p + 1]; e++)
            {
                int target = spill.EdgeTarget[e];
                if (target != TileSpillGraph.Sea && float.IsNaN(state.PortLevel[target]))
                {
                    targets[count] = s * ports + target;
                    weights[count++] = spill.EdgeHeight[e];
                }
            }
            float height = state.PortHeight[p];
            int[] linkStart = geometry.PortLinkStart, linkSlot = geometry.PortLinkSlot, linkPort = geometry.PortLinkPort;
            for (int k = linkStart[p]; k < linkStart[p + 1]; k++)
            {
                TileState? beyond = Around[s * D8.NeighbourCount + linkSlot[k]];
                int q = linkPort[k];
                if (beyond is null || !float.IsNaN(beyond.PortLevel[q]))
                {
                    continue;
                }
                targets[count] = slotOf[beyond.Tile] * ports + q;
                weights[count++] = MathF.Max(height, beyond.PortHeight[q]);
            }
            return count;
        }
    }
}

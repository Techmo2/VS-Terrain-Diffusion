using System;
using System.Collections.Generic;
using TerrainDiffusion.Water.Grid;
using TerrainDiffusion.Water.Numerics;

namespace TerrainDiffusion.Water.Lakes;

/// <summary>
/// One tile's terrain reduced to what its water level depends on outside it: its perimeter cells (the
/// <em>ports</em> water can leave or enter by), the heights at which the tile joins them to each other and to the
/// sea, and per cell the port whose level it takes.
/// </summary>
/// <remarks>
/// <para>The water level of a cell is the lowest height <c>w</c> such that some path from the cell to the sea
/// never rises above <c>w</c> (the priority-flood fill, with no limit on a lake's size: every depression fills
/// until it overflows). A path to the sea either reaches sea inside the tile or leaves the tile through a port.
/// Flooding the tile alone in height order, a cell's component of the low ground first touches a port, or the
/// sea, at some height <see cref="Prefill"/>: from then on that port stands for every way out. So the cell's level
/// is <c>max(Prefill, λ)</c>, with λ the level of its <see cref="Port"/> (or −∞ for the sea), and the levels of
/// the ports are the minimax distances to the sea over the graph of <see cref="EdgeTarget"/> edges (inside each
/// tile, weighted by the height at which the flood joined the two ports) and the links across tile seams.</para>
/// <para>Why the first port stands for all: a port q the component reaches later, at height <c>H ≥ Prefill</c>, is
/// joined to the first port p below H, so <c>λ(p) ≤ max(H, λ(q))</c> and the way through q is never lower.</para>
/// <para>The edges are those of a minimum spanning forest (Kruskal's order is the flood's height order), so the
/// minimax distance between any two ports inside the tile is kept exactly, with at most one edge per port.</para>
/// </remarks>
internal sealed class TileSpillGraph
{
    /// <summary>The <see cref="Port"/> and <see cref="EdgeTarget"/> value that stands for the sea.</summary>
    public const int Sea = -1;

    /// <summary>A spill graph from its parts (see <see cref="SpillGraphBuilder"/>).</summary>
    /// <param name="prefill">Per cell, the height its component first reached a port or the sea.</param>
    /// <param name="port">Per cell, that port, or <see cref="Sea"/>.</param>
    /// <param name="portHeight">Per port, its ground height.</param>
    /// <param name="edgeStart">Per port, where its edges start (<c>ports + 1</c> offsets).</param>
    /// <param name="edgeTarget">Per edge, the other port, or <see cref="Sea"/>.</param>
    /// <param name="edgeHeight">Per edge, the height at which the flood joined the two.</param>
    public TileSpillGraph(float[] prefill, short[] port, float[] portHeight, int[] edgeStart, int[] edgeTarget,
                          float[] edgeHeight)
    {
        Prefill = prefill;
        Port = port;
        PortHeight = portHeight;
        EdgeStart = edgeStart;
        EdgeTarget = edgeTarget;
        EdgeHeight = edgeHeight;
    }

    /// <summary>Per cell, row-major: the height at which its component of the low ground first reached a port or
    /// the sea (its own height when it was already joined to one). The sea's own cells hold their height.</summary>
    public float[] Prefill { get; }

    /// <summary>Per cell: the port whose level it takes, or <see cref="Sea"/>.</summary>
    public short[] Port { get; }

    /// <summary>Per port: the ground height of its cell.</summary>
    public float[] PortHeight { get; }

    /// <summary>Per port, where its edges start in <see cref="EdgeTarget"/> and <see cref="EdgeHeight"/>.</summary>
    public int[] EdgeStart { get; }

    /// <summary>Per edge: the port at the other end, or <see cref="Sea"/>. Edges between ports are listed from
    /// both ends; an edge to the sea from its port only.</summary>
    public int[] EdgeTarget { get; }

    /// <summary>Per edge: the highest ground on the lowest way between its two ends inside the tile.</summary>
    public float[] EdgeHeight { get; }

    /// <summary>Approximate memory held, in bytes.</summary>
    public long ByteSize => 6L * Prefill.Length + 4L * PortHeight.Length + 4L * EdgeStart.Length + 8L * EdgeTarget.Length;
}

/// <summary>
/// Builds a tile's <see cref="TileSpillGraph"/>: one pass over its cells in height order, joining each to its
/// visited neighbours with union-find.
/// </summary>
/// <remarks>
/// <para>A component is tagged with its representative port, the sea, or nothing yet. A component with nothing
/// keeps a list of its cells; when it first meets a tagged one, at height h, every cell on the list gets
/// <c>Prefill = h</c> and that tag. Two tagged components that meet add an edge between their tags at h (the sea
/// absorbs a port). Cost is O(n α(n)) after an O(n) radix sort.</para>
/// <para>An instance reuses its buffers between calls and is not thread safe: use one per thread.</para>
/// </remarks>
internal sealed class SpillGraphBuilder
{
    /// <summary>Tag of a component that has reached neither a port nor the sea.</summary>
    private const int Untagged = -2;

    /// <summary>Per component root: its size, its tag, and the list of its untagged cells.</summary>
    private struct Component
    {
        /// <summary>Cells in the component.</summary>
        public int Size;
        /// <summary>Representative port, <see cref="TileSpillGraph.Sea"/>, or <see cref="Untagged"/>.</summary>
        public int Tag;
        /// <summary>First cell on its waiting list (while untagged).</summary>
        public int ListHead;
        /// <summary>Last cell on its waiting list.</summary>
        public int ListTail;
    }

    /// <summary>Tile tables.</summary>
    private readonly TileGeometry geometry;
    /// <summary>Cells as sort keys (height, then index).</summary>
    private readonly ulong[] keys;
    /// <summary>Scratch for the radix sort.</summary>
    private readonly ulong[] sortBuffer;
    /// <summary>Union-find forest; −1 for a cell not visited yet.</summary>
    private readonly int[] parent;
    /// <summary>Per root, its component.</summary>
    private readonly Component[] components;
    /// <summary>Next cell on its component's waiting list, −1 at the end.</summary>
    private readonly int[] listNext;
    /// <summary>The edges found, as (from, to, height) with <c>to</c> possibly the sea.</summary>
    private readonly List<(int From, int To, float Height)> edges = new();

    /// <summary>A builder for tiles described by <paramref name="geometry"/>.</summary>
    /// <param name="geometry">Tile tables.</param>
    public SpillGraphBuilder(TileGeometry geometry)
    {
        this.geometry = geometry;
        int n = geometry.CellCount;
        keys = new ulong[n];
        sortBuffer = new ulong[n];
        parent = new int[n];
        components = new Component[n];
        listNext = new int[n];
    }

    /// <summary>The spill graph of a tile.</summary>
    /// <param name="elevation">The tile's heights in metres, row-major, finite. Cells at or below 0 are sea.</param>
    /// <param name="channel">Per cell, its channel direction (<see cref="ChannelCell"/>) or −1; empty for none.
    /// A channel cell is an outlet, like the sea, at its own height.</param>
    /// <returns>The graph (new arrays).</returns>
    public TileSpillGraph Build(ReadOnlySpan<float> elevation, ReadOnlySpan<sbyte> channel = default)
    {
        int size = geometry.Size, n = geometry.CellCount;
        if (elevation.Length != n)
        {
            throw new ArgumentException("The elevation must be one value per cell.", nameof(elevation));
        }
        var prefill = new float[n];
        var port = new short[n];
        edges.Clear();
        SortByHeight(elevation);
        Array.Fill(parent, -1);

        int[] portOfCell = geometry.PortOfCell;
        ReadOnlySpan<int> rowStep = D8.RowStep, columnStep = D8.ColumnStep;
        ulong indexMask = (1UL << RadixSort.IndexBits(n)) - 1;
        for (int k = 0; k < n; k++)
        {
            int cell = (int)(keys[k] & indexMask);
            float height = elevation[cell];
            int row = cell / size, column = cell - row * size;
            bool outlet = height <= 0.0f || (!channel.IsEmpty && channel[cell] >= 0);
            int tag = outlet ? TileSpillGraph.Sea : portOfCell[cell] >= 0 ? portOfCell[cell] : Untagged;
            parent[cell] = cell;
            listNext[cell] = -1;
            components[cell] = new Component { Size = 1, Tag = tag, ListHead = cell, ListTail = cell };
            if (tag != Untagged)
            {
                prefill[cell] = height;
                port[cell] = (short)tag;
            }

            int root = cell;
            for (int d = 0; d < D8.NeighbourCount; d++)
            {
                int r = row + rowStep[d], c = column + columnStep[d];
                if ((uint)r >= (uint)size || (uint)c >= (uint)size)
                {
                    continue;
                }
                int neighbour = r * size + c;
                if (parent[neighbour] >= 0)
                {
                    root = Join(root, Find(neighbour), height, prefill, port);
                }
            }
        }
        return Assemble(elevation, prefill, port);
    }

    /// <summary>Merges two components (by root) met at <paramref name="height"/>; returns the merged root.</summary>
    private int Join(int a, int b, float height, float[] prefill, short[] port)
    {
        if (a == b)
        {
            return a;
        }
        if (components[a].Size < components[b].Size)
        {
            (a, b) = (b, a);
        }
        ref Component big = ref components[a];
        ref Component small = ref components[b];
        parent[b] = a;
        big.Size += small.Size;
        int tagA = big.Tag, tagB = small.Tag;
        if (tagA == Untagged && tagB == Untagged)
        {
            listNext[big.ListTail] = small.ListHead;       // still untagged: one list
            big.ListTail = small.ListTail;
        }
        else if (tagA == Untagged || tagB == Untagged)
        {
            int tag = tagA == Untagged ? tagB : tagA;
            int head = tagA == Untagged ? big.ListHead : small.ListHead;
            for (int cell = head; cell >= 0; cell = listNext[cell])
            {
                prefill[cell] = height;
                port[cell] = (short)tag;
            }
            big.Tag = tag;
        }
        else if (tagA != tagB)
        {
            // Two ways out meet: the lower ground between them is crossed at this height
            if (tagA == TileSpillGraph.Sea)
            {
                edges.Add((tagB, TileSpillGraph.Sea, height));
            }
            else
            {
                edges.Add((tagA, tagB, height));
            }
            big.Tag = tagA == TileSpillGraph.Sea || tagB == TileSpillGraph.Sea ? TileSpillGraph.Sea : tagA;
        }
        return a;
    }

    /// <summary>The graph from the pass's results: port heights and the edges in CSR form.</summary>
    private TileSpillGraph Assemble(ReadOnlySpan<float> elevation, float[] prefill, short[] port)
    {
        int ports = geometry.PortCount;
        var portHeight = new float[ports];
        for (int p = 0; p < ports; p++)
        {
            portHeight[p] = elevation[geometry.Perimeter[p]];
        }
        var start = new int[ports + 1];
        foreach ((int from, int to, _) in edges)
        {
            start[from + 1]++;
            if (to != TileSpillGraph.Sea)
            {
                start[to + 1]++;
            }
        }
        for (int p = 0; p < ports; p++)
        {
            start[p + 1] += start[p];
        }
        var target = new int[start[ports]];
        var weight = new float[start[ports]];
        var fill = (int[])start.Clone();
        foreach ((int from, int to, float height) in edges)
        {
            target[fill[from]] = to;
            weight[fill[from]++] = height;
            if (to != TileSpillGraph.Sea)
            {
                target[fill[to]] = from;
                weight[fill[to]++] = height;
            }
        }
        return new TileSpillGraph(prefill, port, portHeight, start, target, weight);
    }

    /// <summary>The root of a visited cell's component (with path halving).</summary>
    private int Find(int cell)
    {
        int[] p = parent;
        while (p[cell] != cell)
        {
            p[cell] = p[p[cell]];
            cell = p[cell];
        }
        return cell;
    }

    /// <summary>Fills <see cref="keys"/> with the cells in height order (ties by index).</summary>
    private void SortByHeight(ReadOnlySpan<float> elevation)
    {
        int n = elevation.Length, indexBits = RadixSort.IndexBits(n);
        for (int i = 0; i < n; i++)
        {
            keys[i] = ((ulong)RadixSort.OrderedKey(elevation[i]) << indexBits) | (uint)i;
        }
        RadixSort.Sort(keys, sortBuffer, 32 + indexBits);
    }
}

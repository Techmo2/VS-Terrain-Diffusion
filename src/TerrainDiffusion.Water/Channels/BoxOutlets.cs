using System;
using System.Collections.Generic;
using TerrainDiffusion.Water.Grid;

namespace TerrainDiffusion.Water.Channels;

/// <summary>Where water leaves a routing box across one of its edges.</summary>
/// <param name="Code">The edge, as the direction code of the step out across it (north 1, west 3, east 4,
/// south 6).</param>
/// <param name="Position">Where along the edge it crosses: the column on a north or south edge, the row on a west or
/// east edge.</param>
/// <param name="Area">How much of the box's own ground drains across the edge, in cells.</param>
/// <param name="Level">The water surface where it crosses, metres: the higher of the two cells either side of the
/// edge there (<see cref="TrunkCrossings.Level"/>).</param>
public readonly record struct EdgeOutlet(int Code, int Position, double Area, float Level)
{
    /// <summary>The box row of the cell inside the box where the water crosses.</summary>
    /// <param name="size">Box side.</param>
    public int Row(int size) => Code switch
    {
        1 => 0,
        6 => size - 1,
        _ => Position,
    };

    /// <summary>The box column of the cell inside the box where the water crosses.</summary>
    /// <param name="size">Box side.</param>
    public int Column(int size) => Code switch
    {
        3 => 0,
        4 => size - 1,
        _ => Position,
    };
}

/// <summary>
/// Where a large river crossing a routing box leaves it (<see cref="Exit"/>): by the box's main valley, the edge
/// across which most of its own ground drains, at that edge's lowest gap. Worked out from the box's own terrain
/// alone, so it never depends on where upstream rivers went, however far.
/// </summary>
/// <remarks>
/// <para><b>Drainage.</b> The box is flooded from its outlets (a priority flood: every cell is reached by the
/// lowest way out, and takes that outlet's water, so a closed hollow drains where it would spill). The outlets are
/// the cells along each edge, apart from <c>margin</c> cells at each end (the corners belong to diagonal
/// crossings), each at its crossing level (the higher of it and the cell outside), and the sea cells in the box
/// (height at or below 0).</para>
/// <para><b>Exit.</b> The edge that drains the most, at its lowest gap (where both boxes either side find the same
/// crossing), or the box's sea where more drains into it. Not where along the edge the most water crosses: ground
/// near a corner drains to the nearest outlet on either edge, piling up at the ends of the edges.</para>
/// </remarks>
public sealed class BoxOutlets
{
    /// <summary>The edges in the order they are given and reported: north, west, east, south.</summary>
    public static ReadOnlySpan<int> EdgeCodes => new[] { 1, 3, 4, 6 };

    /// <summary>Per edge (in <see cref="EdgeCodes"/> order), how much of the box drains across it, at its lowest
    /// gap.</summary>
    private readonly EdgeOutlet[] edges;

    /// <summary>Outlets of a box.</summary>
    private BoxOutlets(EdgeOutlet[] edges, double seaArea, EdgeOutlet? exit)
    {
        this.edges = edges;
        SeaArea = seaArea;
        Exit = exit;
    }

    /// <summary>Per edge (north, west, east, south), how much of the box's own ground drains across it, at the
    /// edge's lowest gap; nothing across the closed edge.</summary>
    public IReadOnlyList<EdgeOutlet> Edges => edges;

    /// <summary>How much of the box's own ground drains into sea inside it, cells.</summary>
    public double SeaArea { get; }

    /// <summary>Where a river crossing the box leaves it; null where it ends in the box's sea.</summary>
    public EdgeOutlet? Exit { get; }

    /// <summary>
    /// Works out where a river crossing a box leaves it, from the box's heights and the rows of cells outside its
    /// four edges.
    /// </summary>
    /// <param name="heights">The box's heights, metres, row-major (<c>size²</c>); at or below 0 is sea.</param>
    /// <param name="size">Box side.</param>
    /// <param name="north">The row outside the north edge (row −1), column by column.</param>
    /// <param name="west">The column outside the west edge (column −1), row by row.</param>
    /// <param name="east">The column outside the east edge (column <c>size</c>), row by row.</param>
    /// <param name="south">The row outside the south edge (row <c>size</c>), column by column.</param>
    /// <param name="margin">Cells at each end of an edge that are not outlets.</param>
    /// <param name="closed">An edge (direction code) the river may not leave by, or −1.</param>
    /// <returns>The outlets.</returns>
    /// <exception cref="ArgumentException">A size or row length is wrong.</exception>
    public static BoxOutlets Find(float[] heights, int size, ReadOnlySpan<float> north, ReadOnlySpan<float> west,
                                  ReadOnlySpan<float> east, ReadOnlySpan<float> south, int margin,
                                  int closed = -1)
    {
        if (size < 2 || heights.Length != size * size || margin < 0 || 2 * margin >= size)
        {
            throw new ArgumentException("The heights must be size² values, size more than twice the margin.");
        }
        if (north.Length != size || west.Length != size || east.Length != size || south.Length != size)
        {
            throw new ArgumentException("Each outside row must be size values.");
        }

        // The crossing level of every edge position (+∞ at sea: rivers cross land), and which edges are outlets
        int n = size * size;
        var crossing = new float[4 * size];
        Array.Fill(crossing, float.PositiveInfinity);
        for (int e = 0; e < 4; e++)
        {
            ReadOnlySpan<float> outside = e switch { 0 => north, 1 => west, 2 => east, _ => south };
            for (int p = margin; p < size - margin; p++)
            {
                int cell = CellAt(EdgeCodes[e], p, size);
                if (heights[cell] > 0.0f)
                {
                    crossing[e * size + p] = TrunkCrossings.Level(heights[cell], outside[p]);
                }
            }
        }
        Span<bool> open = stackalloc bool[4];
        for (int e = 0; e < 4; e++)
        {
            open[e] = EdgeCodes[e] != closed;
        }

        // The flood: each cell takes the outlet of its lowest way out (ties to the outlet reached first)
        int seaSeed = 4 * size;                             // seeds: edge e at position p is e·size + p; the sea last
        var level = new float[n];
        Array.Fill(level, float.PositiveInfinity);
        var seedOf = new int[n];
        var settled = new bool[n];
        var queue = new PriorityQueue<int, (float Level, long Order)>();
        long order = 0;
        for (int e = 0; e < 4; e++)
        {
            for (int p = margin; open[e] && p < size - margin; p++)
            {
                int cell = CellAt(EdgeCodes[e], p, size);
                float at = crossing[e * size + p];
                if (at < level[cell])
                {
                    level[cell] = at;
                    seedOf[cell] = e * size + p;
                    queue.Enqueue(cell, (at, order++));
                }
            }
        }
        for (int cell = 0; cell < n; cell++)
        {
            if (heights[cell] <= 0.0f)
            {
                level[cell] = heights[cell];
                seedOf[cell] = seaSeed;
                queue.Enqueue(cell, (heights[cell], order++));
            }
        }
        var area = new double[4 * size + 1];
        ReadOnlySpan<int> rowStep = D8.RowStep, columnStep = D8.ColumnStep;
        while (queue.TryDequeue(out int cell, out _))
        {
            if (settled[cell])
            {
                continue;                                   // a stale entry
            }
            settled[cell] = true;
            area[seedOf[cell]] += 1.0;
            int row = cell / size, column = cell % size;
            for (int d = 0; d < D8.NeighbourCount; d++)
            {
                int r = row + rowStep[d], c = column + columnStep[d];
                if ((uint)r >= (uint)size || (uint)c >= (uint)size)
                {
                    continue;
                }
                int next = r * size + c;
                float reached = MathF.Max(heights[next], level[cell]);
                if (!settled[next] && reached < level[next])
                {
                    level[next] = reached;
                    seedOf[next] = seedOf[cell];
                    queue.Enqueue(next, (reached, order++));
                }
            }
        }

        // Each edge's own drainage, at its lowest gap
        var edges = new EdgeOutlet[4];
        for (int e = 0; e < 4; e++)
        {
            int lowest = LowestGap(crossing.AsSpan(e * size, size), margin);
            double total = 0.0;
            for (int p = margin; open[e] && p < size - margin; p++)
            {
                total += area[e * size + p];
            }
            edges[e] = new EdgeOutlet(EdgeCodes[e], lowest < 0 ? margin : lowest, total,
                                      lowest < 0 ? float.PositiveInfinity : crossing[e * size + lowest]);
        }

        return new BoxOutlets(edges, area[seaSeed], MainValley(edges, area[seaSeed]));
    }

    /// <summary>The edge that drains the most of the box, at its lowest gap (ties to the first); null where more
    /// drains into the box's sea.</summary>
    private static EdgeOutlet? MainValley(EdgeOutlet[] edges, double seaArea)
    {
        EdgeOutlet? best = null;
        foreach (EdgeOutlet edge in edges)
        {
            if (edge.Area > 0.0 && (best is not { } b || edge.Area > b.Area))
            {
                best = edge;
            }
        }
        return best is { } found && found.Area >= seaArea ? found : null;
    }

    /// <summary>The position of an edge's lowest crossing level (ties to the first), or −1 where it is all sea.
    /// Both boxes either side find the same one (<see cref="TrunkCrossings.Choose"/>).</summary>
    private static int LowestGap(ReadOnlySpan<float> crossing, int margin)
    {
        int at = -1;
        for (int p = margin; p < crossing.Length - margin; p++)
        {
            if (float.IsFinite(crossing[p]) && (at < 0 || crossing[p] < crossing[at]))
            {
                at = p;
            }
        }
        return at;
    }

    /// <summary>The box cell at a position along an edge.</summary>
    private static int CellAt(int code, int position, int size) => code switch
    {
        1 => position,
        3 => position * size,
        4 => position * size + size - 1,
        _ => (size - 1) * size + position,
    };
}

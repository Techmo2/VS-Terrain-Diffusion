using System;
using System.Collections.Generic;

namespace TerrainDiffusion.Water.Valleys;

/// <summary>
/// Names the seam between a box and its southern (<see cref="Horizontal"/>) or eastern neighbour.
/// </summary>
/// <param name="Row">Coarse row of the <em>first</em> box: the northern one of a horizontal seam, the western one
/// of a vertical seam.</param>
/// <param name="Column">Coarse column of the first box.</param>
/// <param name="Horizontal">True where the seam runs east-west (the boxes lie north and south of it).</param>
public readonly record struct SeamKey(int Row, int Column, bool Horizontal)
{
    /// <summary>The northern (western) box, whose edge row is gutter row 0.</summary>
    public BoxCoord First => new(Row, Column);

    /// <summary>The southern (eastern) box, whose edge row is gutter row 1.</summary>
    public BoxCoord Second => Horizontal ? new BoxCoord(Row + 1, Column) : new BoxCoord(Row, Column + 1);

    /// <summary>The seam along one side of a box.</summary>
    /// <param name="box">The box.</param>
    /// <param name="side">The side (<see cref="BoxSide"/>).</param>
    /// <returns>The seam.</returns>
    public static SeamKey Along(BoxCoord box, int side) => side switch
    {
        BoxSide.North => new SeamKey(box.Row - 1, box.Column, true),
        BoxSide.South => new SeamKey(box.Row, box.Column, true),
        BoxSide.West => new SeamKey(box.Row, box.Column - 1, false),
        _ => new SeamKey(box.Row, box.Column, false),
    };

    /// <summary>The gutter row that is a box's edge row: 0 for the first box, 1 for the second.</summary>
    /// <param name="box">One of the seam's two boxes.</param>
    /// <returns>The gutter row.</returns>
    public int GutterRow(BoxCoord box) => box == First ? 0 : 1;

    /// <summary>The box whose edge row a gutter row is.</summary>
    /// <param name="gutterRow">0 or 1.</param>
    /// <returns>The box.</returns>
    public BoxCoord Box(int gutterRow) => gutterRow == 0 ? First : Second;

    /// <summary>The side of a box the seam runs along.</summary>
    /// <param name="box">One of the seam's two boxes.</param>
    /// <returns>The side (<see cref="BoxSide"/>).</returns>
    public int SideOf(BoxCoord box)
    {
        bool first = box == First;
        if (Horizontal) return first ? BoxSide.South : BoxSide.North;
        return first ? BoxSide.East : BoxSide.West;
    }

    /// <summary>
    /// A gutter cell, or the cell <paramref name="depth"/> rows behind it in its own box, as a cell of that box
    /// (<see cref="Box"/>).
    /// </summary>
    /// <param name="gutterRow">0 or 1.</param>
    /// <param name="position">Position along the seam.</param>
    /// <param name="size">Box side, cells.</param>
    /// <param name="depth">Rows into the box from the seam.</param>
    /// <returns>The cell, row-major within its box.</returns>
    public int Cell(int gutterRow, int position, int size, int depth = 0) =>
        BoxSide.Cell(SideOf(Box(gutterRow)), position, size, depth);
}

/// <summary>
/// The gutter between two boxes: the strip two cells wide (one edge row of each box) that both boxes pour into
/// when each drains to its own edges as if the world ended there.
/// </summary>
/// <remarks>
/// <para>Water in the gutter is routed on the two boxes' heights together: along the seam while that is the way
/// down, and into whichever box offers lower ground, where it carries on down that box's own flood. Every step
/// from a gutter cell goes strictly down, so water never comes back to a cell it has left. A valley that runs
/// along a seam gets its stream this way, though neither box alone sees one.</para>
/// <para>A gutter depends only on the two boxes' own open floods, so both of them (and nobody else) can work it
/// out.</para>
/// <para>Arrays are indexed <c>gutterRow * Size + position</c>: gutter row 0 is the first box's edge row (the
/// northern or western box), row 1 the second's.</para>
/// </remarks>
public sealed class Seam
{
    /// <summary>The gutter cell has no lower ground to go to: water stands here (<see cref="SeamPit"/>).</summary>
    public const sbyte Pit = 0;

    /// <summary>The water goes on to another gutter cell.</summary>
    public const sbyte Along = 1;

    /// <summary>The water goes into the cell's own box, one row in.</summary>
    public const sbyte Inward = 2;

    /// <summary>The gutter cell is sea.</summary>
    public const sbyte Sea = 3;

    /// <summary>A corner cell: not part of the gutter.</summary>
    public const sbyte Closed = 4;

    /// <summary>√2 as a float: the length of a diagonal step.</summary>
    private const float Diagonal = 1.41421356f;

    /// <summary>Holds a routed gutter.</summary>
    private Seam(int size, float[] height, float[] flow, sbyte[] nextKind, sbyte[] nextRow, int[] nextPosition)
    {
        Size = size;
        Height = height;
        Flow = flow;
        NextKind = nextKind;
        NextRow = nextRow;
        NextPosition = nextPosition;
    }

    /// <summary>Cells along the seam.</summary>
    public int Size { get; }

    /// <summary>Ground height of each gutter cell, metres.</summary>
    public float[] Height { get; }

    /// <summary>
    /// Drainage through each gutter cell: what its own box brings to it, plus everything the gutter carries to it
    /// from higher along the seam.
    /// </summary>
    public float[] Flow { get; }

    /// <summary>What each gutter cell's water does next: <see cref="Along"/>, <see cref="Inward"/>,
    /// <see cref="Pit"/>, <see cref="Sea"/> or <see cref="Closed"/>.</summary>
    public sbyte[] NextKind { get; }

    /// <summary>The gutter row the water goes to (<see cref="Along"/>), or stays in (<see cref="Inward"/>).</summary>
    public sbyte[] NextRow { get; }

    /// <summary>Position along the seam of the cell the water goes to: the gutter cell for <see cref="Along"/>;
    /// for <see cref="Inward"/> the cell one row into its own box.</summary>
    public int[] NextPosition { get; }

    /// <summary>Routes the gutter between two neighbouring boxes.</summary>
    /// <param name="key">The seam.</param>
    /// <param name="first">The northern (western) box's open flood.</param>
    /// <param name="firstHeight">Its heights.</param>
    /// <param name="second">The southern (eastern) box's open flood.</param>
    /// <param name="secondHeight">Its heights.</param>
    /// <returns>The gutter.</returns>
    public static Seam Route(SeamKey key, BoxFlood first, ReadOnlySpan<float> firstHeight, BoxFlood second,
                             ReadOnlySpan<float> secondHeight)
    {
        int size = first.Size;
        var height = new float[2 * size];
        var innerLevel = new float[2 * size];
        var flow = new float[2 * size];
        var isOutlet = new bool[2 * size];
        var isSea = new bool[2 * size];
        for (int row = 0; row < 2; row++)
        {
            BoxFlood flood = row == 0 ? first : second;
            ReadOnlySpan<float> heights = row == 0 ? firstHeight : secondHeight;
            for (int k = 0; k < size; k++)
            {
                int edge = key.Cell(row, k, size), inner = key.Cell(row, k, size, depth: 1);
                height[row * size + k] = heights[edge];
                innerLevel[row * size + k] = flood.Level[inner];
                isOutlet[row * size + k] = flood.Outlet[edge] == BoxFlood.EdgeOutlet;
                isSea[row * size + k] = flood.Outlet[edge] == BoxFlood.SeaOutlet;
                // What the cell's own box brings to it
                if (isOutlet[row * size + k]) flow[row * size + k] = flood.Area[edge];
            }
        }

        var nextKind = new sbyte[2 * size];
        var nextRow = new sbyte[2 * size];
        var nextPosition = new int[2 * size];
        Array.Fill(nextKind, Closed);
        for (int row = 0; row < 2; row++)
        for (int k = 0; k < size; k++)
        {
            int at = row * size + k;
            if (isSea[at])
            {
                nextKind[at] = Sea;
                continue;
            }
            if (!isOutlet[at]) continue;

            // The steepest strictly lower neighbour: among the gutter cells beside and across from it, and the
            // three cells behind it in its own box
            float here = height[at], bestSlope = 0f;
            sbyte kind = Pit;
            for (int step = -1; step <= 1; step++)
            {
                int j = k + step;
                if ((uint)j >= (uint)size) continue;
                float distance = step != 0 ? Diagonal : 1f;

                // Across the seam, and along it on this side: gutter cells (or sea), by their ground height
                for (int pass = 0; pass < 2; pass++)
                {
                    int other = pass == 0 ? 1 - row : row;
                    if (other == row && step == 0) continue;
                    int to = other * size + j;
                    if (!isOutlet[to] && !isSea[to]) continue;
                    float reach = other != row ? distance : 1f;
                    float slope = (here - height[to]) / reach;
                    if (slope > bestSlope)
                    {
                        bestSlope = slope;
                        kind = Along;
                        nextRow[at] = (sbyte)other;
                        nextPosition[at] = j;
                    }
                }

                // Back into this cell's own box, by that box's filled level; never onto its border ring
                if (j >= 1 && j < size - 1)
                {
                    float slope = (here - innerLevel[row * size + j]) / distance;
                    if (slope > bestSlope)
                    {
                        bestSlope = slope;
                        kind = Inward;
                        nextRow[at] = (sbyte)row;
                        nextPosition[at] = j;
                    }
                }
            }
            nextKind[at] = kind;
        }

        // Highest first: every cell is visited after all the gutter cells that drain into it
        var order = new int[2 * size];
        for (int i = 0; i < order.Length; i++) order[i] = i;
        Array.Sort(order, (a, b) => height[a] != height[b] ? height[b].CompareTo(height[a]) : a.CompareTo(b));
        foreach (int at in order)
        {
            if (nextKind[at] == Along) flow[nextRow[at] * size + nextPosition[at]] += flow[at];
        }
        return new Seam(size, height, flow, nextKind, nextRow, nextPosition);
    }
}

/// <summary>
/// A lake that spans a seam (<see cref="SeamLakes.Lake"/>), over the seam's two boxes laid side by side.
/// </summary>
/// <param name="Level">The lake's surface, metres.</param>
/// <param name="ExitBox">The box holding the cell its water leaves by.</param>
/// <param name="ExitCell">That cell, row-major within <paramref name="ExitBox"/>: one whose water goes on (to the
/// sea, another seam, or a lake that does), never back into this one.</param>
/// <param name="OnRing">True where the exit lies on the outer ring of the two boxes (on another seam).</param>
/// <param name="FirstCells">The cells of the seam's first box under the lake.</param>
/// <param name="SecondCells">The cells of its second box under the lake.</param>
/// <param name="Outflow">The stream from under the lake's surface over its rim to the exit, in order downstream
/// (the exit not included): where it runs, where it goes next and its water's surface.</param>
public sealed record SeamPit(float Level, BoxCoord ExitBox, int ExitCell, bool OnRing, List<int> FirstCells,
                             List<int> SecondCells, List<SeamStep> Outflow);

/// <summary>One cell of a stream on a seam (<see cref="SeamPit.Outflow"/>).</summary>
/// <param name="Box">The box the cell is in.</param>
/// <param name="Cell">The cell, row-major within <paramref name="Box"/>.</param>
/// <param name="Next">Where its water goes next (D8 code; across the seam where the next cell is in the other
/// box).</param>
/// <param name="Surface">The water's surface there, metres.</param>
public readonly record struct SeamStep(BoxCoord Box, int Cell, sbyte Next, float Surface);

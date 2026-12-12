using System;
using System.Collections.Generic;
using TerrainDiffusion.Water.Grid;

namespace TerrainDiffusion.Water.Valleys;

/// <summary>How river water levels are set in blocks (<see cref="RiverLevels"/>).</summary>
public sealed record RiverLevelSettings
{
    /// <summary>Blocks a trunk's water stands below the lowest ground its channel and banks cover.</summary>
    public int TrunkBuffer { get; init; } = 2;

    /// <summary>Blocks a valley stream's water stands below the lowest ground its channel and banks cover.</summary>
    public int StreamBuffer { get; init; } = 1;

    /// <summary>Blocks beyond a channel's half-width whose ground the water must stay below: its banks.</summary>
    public double BankMargin { get; init; } = 3.0;

    /// <summary>Blocks over which each block of buffer is given up toward a lake or the sea, so a river meets
    /// their water without a step.</summary>
    public double TaperPerBlock { get; init; } = 8.0;
}

/// <summary>
/// The water level of every river column of a box, in blocks: never above the ground the channel and its banks
/// cover, flat across the channel, and only ever level or falling downstream.
/// </summary>
/// <remarks>
/// <para>Each river column's own level is the lowest block its channel and banks cover (its half-width plus
/// <see cref="RiverLevelSettings.BankMargin"/>; a lake or sea column counts at its water's surface), less a
/// buffer, so the banks hold the water with blocks to spare however the ground dips beside the line. Toward a
/// lake (a pond as much as a lake every box sees) or the sea the buffer is given up, so the river comes out level
/// with their water. It is no higher than the level the solver worked out, and no lower than the sea.</para>
/// <para>A river leaving a lake keeps the lake's level for as long as its channel touches that lake: lower, the
/// channel would cut the lake's rim, and the lake would stand over it.</para>
/// <para>Where a river crosses into the next box, both boxes must give it one level, from what both see: the
/// lower of the two columns' own levels either side of the seam, from the ground alone (lakes are drawn by each
/// box itself), no higher than the solver's level there, the buffer given up only toward lakes both boxes see.
/// Those levels are fixed.</para>
/// <para>Downstream a river takes the lowest level met so far: water cannot climb, so a dip in its way is cut
/// through rather than filled. A river never ends below the water it runs into (a lake, the sea, or the fixed
/// level it leaves its box at): where a hollow on its way lies lower than that, the water stands in it at that
/// level.</para>
/// </remarks>
public static class RiverLevels
{
    /// <summary>Works out a box's river levels.</summary>
    /// <param name="size">Columns per box side.</param>
    /// <param name="around">Ground block Y (the top solid block) of the box's columns and a margin of
    /// <paramref name="margin"/> columns of its neighbours' around it, row-major: a channel along the box's edge
    /// is held by the ground on both sides of it, which both boxes then see alike.</param>
    /// <param name="margin">Columns of neighbouring ground around the box in <paramref name="around"/>.</param>
    /// <param name="lakeTop">Lake water's top block per column of <paramref name="around"/>, 0 where it holds no
    /// lake: the box's own lakes as drawn, and its neighbours' as far as it can tell.</param>
    /// <param name="shared">Lake water's top block per column of <paramref name="around"/> as every box sees it, 0
    /// where none: what the buffer is given up toward, and what levels at seams are worked out over, so both
    /// boxes of a seam agree.</param>
    /// <param name="seaTop">The sea water's top block: ground at or below it is sea.</param>
    /// <param name="kind">River kind per column (<see cref="RiverKind"/>).</param>
    /// <param name="next">Per column, the D8 code of its water's step downstream (none: any other value).</param>
    /// <param name="halfWidth">Per river column, its channel's half-width, blocks.</param>
    /// <param name="solved">Per river column, the water block the solver worked out (an upper bound).</param>
    /// <param name="settings">Buffers and margins.</param>
    /// <param name="trace">Receives each river column's workings, if not null (debugging).</param>
    /// <returns>Water top block per river column; 0 elsewhere.</returns>
    public static int[] Tops(int size, int[] around, int margin, short[] lakeTop, short[] shared, int seaTop, byte[] kind,
                             sbyte[] next, float[] halfWidth, int[] solved, RiverLevelSettings settings,
                             RiverLevelTrace? trace = null)
    {
        int cells = size * size, wide = size + 2 * margin;
        var grid = new Grid(size, margin, around, lakeTop, shared, DistanceToWater(wide, around, shared, seaTop),
                            DistanceToWater(wide, around, Either(lakeTop, shared), seaTop), seaTop);
        int[] downstream = Downstream(size, kind, next);
        int[] across = Across(size, margin, kind, next, downstream);
        var top = new int[cells];
        var fixedTop = new bool[cells];
        for (int cell = 0; cell < cells; cell++)
        {
            if (kind[cell] == RiverKind.None) continue;
            int row = cell / size, column = cell % size, at = (row + margin) * wide + column + margin;
            if (lakeTop[at] != 0)
            {
                top[cell] = lakeTop[at];      // under a lake the river is the lake
                fixedTop[cell] = true;
                continue;
            }
            int buffer = kind[cell] == RiverKind.Trunk ? settings.TrunkBuffer : settings.StreamBuffer;
            double radius = halfWidth[cell] + settings.BankMargin;
            int lowest = grid.Lowest(row, column, radius, shared: false);
            int given = grid.Buffer(row, column, buffer, settings, shared: false);
            int own = Math.Min(solved[cell], lowest - given);
            if (across[cell] >= 0)
            {
                // Where it crosses a seam: from the ground and lakes both boxes see, on both sides
                int otherRow = across[cell] / wide - margin, otherColumn = across[cell] % wide - margin;
                int here = grid.Lowest(row, column, radius, shared: true) - grid.Buffer(row, column, buffer, settings, shared: true);
                int there = grid.Lowest(otherRow, otherColumn, radius, shared: true)
                            - grid.Buffer(otherRow, otherColumn, buffer, settings, shared: true);
                own = Math.Min(solved[cell], Math.Min(here, there));
                fixedTop[cell] = true;
            }
            top[cell] = Math.Max(own, seaTop);
            if (trace != null)
            {
                trace.Lowest[cell] = lowest;
                trace.Buffer[cell] = given;
                trace.Own[cell] = top[cell];
            }
        }

        HoldOutlets(size, margin, lakeTop, kind, downstream, halfWidth, top, fixedTop);

        // Downstream, the lowest level met so far (sources first)
        List<int> order = SourcesFirst(cells, kind, downstream);
        foreach (int cell in order)
        {
            int down = downstream[cell];
            if (down < 0 || kind[down] == RiverKind.None || fixedTop[down]) continue;
            top[down] = Math.Min(top[down], top[cell]);
        }

        // Never below the water it runs into (mouths first)
        for (int k = order.Count - 1; k >= 0; k--)
        {
            int cell = order[k], down = downstream[cell];
            if (down >= 0 && kind[down] != RiverKind.None && !fixedTop[cell]) top[cell] = Math.Max(top[cell], top[down]);
        }
        return top;
    }

    /// <summary>
    /// Keeps each river leaving a lake at the lake's level for as long as its channel (half-width and a block)
    /// touches that lake, and fixes those levels: from the last river column under the lake, down the river until
    /// it is clear of the lake, meets another lake or a fixed level, or leaves the box.
    /// </summary>
    /// <remarks>
    /// The banks right by the outlet are the lake's rim, no lower than its water (it holds there). Ground further
    /// down the river, lower, lies within the reach a column's own level is taken over, and would put the river
    /// below the lake right at its outlet; its channel would then cut the rim, and the lake would stand over it.
    /// </remarks>
    private static void HoldOutlets(int size, int margin, short[] lakeTop, byte[] kind, int[] downstream,
                                    float[] halfWidth, int[] top, bool[] fixedTop)
    {
        int wide = size + 2 * margin;
        for (int cell = 0; cell < size * size; cell++)
        {
            if (kind[cell] == RiverKind.None) continue;
            int lake = lakeTop[(cell / size + margin) * wide + cell % size + margin];
            if (lake == 0) continue;
            for (int at = downstream[cell]; at >= 0 && kind[at] != RiverKind.None && !fixedTop[at]; at = downstream[at])
            {
                int row = at / size, column = at % size;
                if (lakeTop[(row + margin) * wide + column + margin] != 0) break;
                if (!Touches(size, margin, lakeTop, row, column, halfWidth[at] + 1.0, lake)) break;
                top[at] = lake;
                fixedTop[at] = true;
            }
        }
    }

    /// <summary>Whether any column within <paramref name="radius"/> of a column holds lake water at
    /// <paramref name="lake"/>.</summary>
    private static bool Touches(int size, int margin, short[] lakeTop, int row0, int column0, double radius, int lake)
    {
        int wide = size + 2 * margin, span = (int)Math.Ceiling(radius);
        double squared = radius * radius;
        for (int row = Math.Max(row0 - span, -margin); row <= Math.Min(row0 + span, size - 1 + margin); row++)
        {
            int dr = row - row0, half = (int)Math.Sqrt(Math.Max(squared - dr * dr, 0.0));
            for (int column = Math.Max(column0 - half, -margin); column <= Math.Min(column0 + half, size - 1 + margin); column++)
            {
                if (lakeTop[(row + margin) * wide + column + margin] == lake) return true;
            }
        }
        return false;
    }

    /// <summary>Per column, the lake top of either of two grids (the first where both have one).</summary>
    private static short[] Either(short[] first, short[] second)
    {
        var either = new short[first.Length];
        for (int at = 0; at < either.Length; at++) either[at] = first[at] != 0 ? first[at] : second[at];
        return either;
    }

    /// <summary>
    /// Per river column, the column (of the ground around the box) across the seam it exchanges water with: where
    /// its water steps out of the box, or, at the box's edge with no water coming to it in the box, the column
    /// beside it across that edge, where its water comes from. −1 elsewhere.
    /// </summary>
    private static int[] Across(int size, int margin, byte[] kind, sbyte[] next, int[] downstream)
    {
        int cells = size * size;
        var inflows = new int[cells];
        for (int cell = 0; cell < cells; cell++)
        {
            if (kind[cell] != RiverKind.None && downstream[cell] >= 0) inflows[downstream[cell]]++;
        }
        int wide = size + 2 * margin;
        var across = new int[cells];
        Array.Fill(across, -1);
        for (int cell = 0; cell < cells; cell++)
        {
            if (kind[cell] == RiverKind.None) continue;
            int row = cell / size, column = cell % size, code = next[cell];
            if (D8.IsStep(code))
            {
                int r = row + D8.RowStep[code], c = column + D8.ColumnStep[code];
                if ((uint)r >= (uint)size || (uint)c >= (uint)size)
                {
                    across[cell] = (r + margin) * wide + c + margin;
                    continue;
                }
            }
            if (inflows[cell] > 0) continue;
            int outRow = row == 0 ? -1 : row == size - 1 ? size : row;
            int outColumn = outRow != row ? column : column == 0 ? -1 : column == size - 1 ? size : column;
            if (outRow != row || outColumn != column) across[cell] = (outRow + margin) * wide + outColumn + margin;
        }
        return across;
    }

    /// <summary>Per column, the column its water goes to next in the box, or −1.</summary>
    private static int[] Downstream(int size, byte[] kind, sbyte[] next)
    {
        var downstream = new int[size * size];
        for (int cell = 0; cell < downstream.Length; cell++)
        {
            downstream[cell] = -1;
            int code = next[cell];
            if (kind[cell] == RiverKind.None || !D8.IsStep(code)) continue;
            int r = cell / size + D8.RowStep[code], c = cell % size + D8.ColumnStep[code];
            if ((uint)r < (uint)size && (uint)c < (uint)size) downstream[cell] = r * size + c;
        }
        return downstream;
    }

    /// <summary>The ground and water around a box, as the levels are worked out over it.</summary>
    /// <param name="size">Columns per box side.</param>
    /// <param name="margin">Columns of neighbouring ground around the box.</param>
    /// <param name="around">Ground block Y of the box and its margin.</param>
    /// <param name="lakeTop">Lake tops as drawn, 0 where none.</param>
    /// <param name="sharedTop">Lake tops as every box sees them, 0 where none.</param>
    /// <param name="toShared">Per column, distance to the nearest lake every box sees, or the sea, blocks.</param>
    /// <param name="toWater">Per column, distance to the nearest lake of either kind, or the sea, blocks.</param>
    /// <param name="seaTop">The sea water's top block.</param>
    private sealed class Grid(int size, int margin, int[] around, short[] lakeTop, short[] sharedTop, float[] toShared,
                              float[] toWater, int seaTop)
    {
        /// <summary>
        /// The lowest block covered within <paramref name="radius"/> of a column (in box coordinates; it may lie in
        /// the margin): ground (the neighbours' too, as far as the margin goes), the sea's water, and lake water:
        /// the lakes as drawn, or with <paramref name="shared"/> as every box sees them.
        /// </summary>
        public int Lowest(int row0, int column0, double radius, bool shared)
        {
            int wide = size + 2 * margin, span = (int)Math.Ceiling(radius);
            double squared = radius * radius;
            int lowest = int.MaxValue;
            for (int row = Math.Max(row0 - span, -margin); row <= Math.Min(row0 + span, size - 1 + margin); row++)
            {
                int dr = row - row0;
                int half = (int)Math.Sqrt(Math.Max(squared - dr * dr, 0.0));
                for (int column = Math.Max(column0 - half, -margin); column <= Math.Min(column0 + half, size - 1 + margin); column++)
                {
                    int at = (row + margin) * wide + column + margin;
                    int lake = shared ? sharedTop[at] : lakeTop[at];
                    int surface = lake != 0 ? lake : Math.Max(around[at], seaTop);
                    if (surface < lowest) lowest = surface;
                }
            }
            return lowest;
        }

        /// <summary>The buffer kept at a column (box coordinates): all of <paramref name="buffer"/>, given up toward
        /// lake water and the sea; with <paramref name="shared"/> toward lakes every box sees only.</summary>
        public int Buffer(int row, int column, int buffer, RiverLevelSettings settings, bool shared)
        {
            float distance = (shared ? toShared : toWater)[(row + margin) * (size + 2 * margin) + column + margin];
            double taper = Math.Clamp(distance / (settings.TaperPerBlock * Math.Max(buffer, 1)), 0.0, 1.0);
            return (int)Math.Round(buffer * taper);
        }
    }

    /// <summary>River columns ordered so that every one comes after all that flow into it.</summary>
    private static List<int> SourcesFirst(int cells, byte[] kind, int[] downstream)
    {
        var inflows = new int[cells];
        for (int cell = 0; cell < cells; cell++)
        {
            int down = downstream[cell];
            if (kind[cell] != RiverKind.None && down >= 0 && kind[down] != RiverKind.None) inflows[down]++;
        }
        var order = new List<int>();
        var ready = new Queue<int>();
        for (int cell = 0; cell < cells; cell++)
        {
            if (kind[cell] != RiverKind.None && inflows[cell] == 0) ready.Enqueue(cell);
        }
        while (ready.Count > 0)
        {
            int cell = ready.Dequeue();
            order.Add(cell);
            int down = downstream[cell];
            if (down >= 0 && kind[down] != RiverKind.None && --inflows[down] == 0) ready.Enqueue(down);
        }
        return order;
    }

    /// <summary>Per column of a <paramref name="size"/>-square grid, the distance to the nearest lake or sea column,
    /// blocks (a chamfer distance).</summary>
    private static float[] DistanceToWater(int size, int[] ground, short[] water, int seaTop)
    {
        int cells = size * size;
        var distance = new float[cells];
        for (int cell = 0; cell < cells; cell++)
        {
            distance[cell] = water[cell] != 0 || ground[cell] <= seaTop ? 0f : float.PositiveInfinity;
        }
        const float straight = 1f, diagonal = 1.41421356f;
        ReadOnlySpan<int> rowStep = D8.RowStep, columnStep = D8.ColumnStep;
        for (int pass = 0; pass < 2; pass++)
        {
            bool forward = pass == 0;
            for (int k = 0; k < cells; k++)
            {
                int cell = forward ? k : cells - 1 - k, row = cell / size, column = cell % size;
                float best = distance[cell];
                for (int code = 0; code < D8.NeighbourCount; code++)
                {
                    // Only neighbours already passed in this direction
                    bool before = rowStep[code] < 0 || (rowStep[code] == 0 && columnStep[code] < 0);
                    if (before != forward) continue;
                    int r = row + rowStep[code], c = column + columnStep[code];
                    if ((uint)r >= (uint)size || (uint)c >= (uint)size) continue;
                    float step = rowStep[code] != 0 && columnStep[code] != 0 ? diagonal : straight;
                    best = Math.Min(best, distance[r * size + c] + step);
                }
                distance[cell] = best;
            }
        }
        return distance;
    }
}

/// <summary>Each river column's workings in <see cref="RiverLevels.Tops"/>, for debugging; arrays row-major over
/// the box.</summary>
/// <param name="Lowest">The lowest block its channel and banks cover.</param>
/// <param name="Buffer">The buffer kept below that, blocks.</param>
/// <param name="Own">Its own level, before the river up- and downstream is looked at.</param>
public sealed record RiverLevelTrace(int[] Lowest, int[] Buffer, int[] Own)
{
    /// <summary>Empty workings for a box of <paramref name="cells"/> columns.</summary>
    public RiverLevelTrace(int cells) : this(new int[cells], new int[cells], new int[cells]) { }
}

using System;
using System.Collections.Generic;

namespace TerrainDiffusion.Water.Valleys;

/// <summary>
/// Fits a box's lakes to its rivers once the rivers' levels are set (<see cref="RiverLevels"/>): no lake stands
/// above the water of a river channel it touches.
/// </summary>
/// <remarks>
/// <para>Lakes are worked out on the solver's ground, before any channel is cut in blocks. A river running past
/// a pond, or through the middle of one off its own path, is cut to its own level all around the pond, and a
/// pond left higher would stand on a plinth of its old ground with nothing holding it: water hanging over the
/// river. Rivers are settled first; each pond a channel touches (within its half-width and a block) is lowered to
/// that channel's water. Its columns whose ground stands at or above the new level are land again, for the
/// channel to cut; the rest is the pond, joined to the river at one level.</para>
/// <para>A river that runs under a lake takes the lake's level (<see cref="RiverLevels"/>), so lowering such a
/// lake changes those rivers: the caller works the levels out again and fits again until nothing moves.</para>
/// <para>A lake reaching the box's edge is left as it is: the box beyond draws the rest of it, and the two
/// would no longer meet.</para>
/// </remarks>
public static class LakeFit
{
    /// <summary>Blocks beyond a channel's half-width within which a lake counts as touching it.</summary>
    public const double TouchBlocks = 1.0;

    /// <summary>Lowers every lake standing above a river channel it touches to that channel's water.</summary>
    /// <param name="size">Columns per box side.</param>
    /// <param name="ground">Ground block Y per column, row-major.</param>
    /// <param name="lakeTop">Lake water's top block per column, 0 where none; lowered in place.</param>
    /// <param name="kind">River kind per column (<see cref="RiverKind"/>).</param>
    /// <param name="top">River water top block per river column (<see cref="RiverLevels.Tops"/>).</param>
    /// <param name="halfWidth">Per river column, its channel's half-width, blocks.</param>
    /// <param name="lowestLake">The lowest top a lake may have (below it, the water is the sea's): a lake
    /// lowered under it is dropped.</param>
    /// <returns>What was done: lakes lowered, columns of them left dry, and lakes that would have been lowered
    /// but reach the box's edge.</returns>
    public static LakeFitStats Fit(int size, int[] ground, short[] lakeTop, byte[] kind, int[] top, float[] halfWidth,
                                   int lowestLake)
    {
        int cells = size * size;
        (int[] lakeOf, List<Lake> lakes) = Lakes(size, lakeTop);
        if (lakes.Count == 0) return default;

        // The lowest river water each lake touches above which it stands
        for (int cell = 0; cell < cells; cell++)
        {
            if (kind[cell] == RiverKind.None || lakeTop[cell] != 0) continue;   // under a lake, the river is the lake
            int water = top[cell], row0 = cell / size, column0 = cell % size;
            double radius = halfWidth[cell] + TouchBlocks, squared = radius * radius;
            int span = (int)Math.Ceiling(radius);
            for (int row = Math.Max(row0 - span, 0); row <= Math.Min(row0 + span, size - 1); row++)
            {
                int dr = row - row0, half = (int)Math.Sqrt(Math.Max(squared - dr * dr, 0.0));
                for (int column = Math.Max(column0 - half, 0); column <= Math.Min(column0 + half, size - 1); column++)
                {
                    int lake = lakeOf[row * size + column];
                    if (lake < 0 || lakes[lake].Top <= water) continue;
                    lakes[lake].Fit = Math.Min(lakes[lake].Fit, water);
                }
            }
        }

        var stats = new LakeFitStats();
        foreach (Lake lake in lakes)
        {
            if (lake.Fit == int.MaxValue) continue;
            if (lake.AtEdge)
            {
                stats.AtEdge++;
                continue;
            }
            stats.Lowered++;
            foreach (int cell in lake.Cells)
            {
                bool wet = lake.Fit >= lowestLake && ground[cell] < lake.Fit;
                lakeTop[cell] = wet ? (short)lake.Fit : (short)0;
                if (!wet) stats.Dried++;
            }
        }
        return stats;
    }

    /// <summary>One lake: columns of lake water joined side by side at one top.</summary>
    private sealed class Lake(int top)
    {
        /// <summary>Its water's top block.</summary>
        public readonly int Top = top;

        /// <summary>Its columns, row-major.</summary>
        public readonly List<int> Cells = new();

        /// <summary>Whether it reaches the box's edge.</summary>
        public bool AtEdge;

        /// <summary>The lowest river water below <see cref="Top"/> that touches it; <see cref="int.MaxValue"/> for
        /// none.</summary>
        public int Fit = int.MaxValue;
    }

    /// <summary>The box's lakes, and per column the index of its lake (−1 for none).</summary>
    private static (int[] LakeOf, List<Lake> Lakes) Lakes(int size, short[] lakeTop)
    {
        int cells = size * size;
        var lakeOf = new int[cells];
        Array.Fill(lakeOf, -1);
        var lakes = new List<Lake>();
        var stack = new Stack<int>();
        for (int start = 0; start < cells; start++)
        {
            if (lakeTop[start] == 0 || lakeOf[start] >= 0) continue;
            var lake = new Lake(lakeTop[start]);
            int index = lakes.Count;
            lakes.Add(lake);
            lakeOf[start] = index;
            stack.Push(start);
            while (stack.Count > 0)
            {
                int cell = stack.Pop();
                lake.Cells.Add(cell);
                int row = cell / size, column = cell % size;
                lake.AtEdge |= row == 0 || column == 0 || row == size - 1 || column == size - 1;
                for (int side = 0; side < BoxSide.Count; side++)
                {
                    int r = row + BoxSide.RowStep[side], c = column + BoxSide.ColumnStep[side];
                    if ((uint)r >= (uint)size || (uint)c >= (uint)size) continue;
                    int next = r * size + c;
                    if (lakeOf[next] >= 0 || lakeTop[next] != lake.Top) continue;
                    lakeOf[next] = index;
                    stack.Push(next);
                }
            }
        }
        return (lakeOf, lakes);
    }
}

/// <summary>What <see cref="LakeFit.Fit"/> did.</summary>
public struct LakeFitStats
{
    /// <summary>Lakes lowered to a river's water.</summary>
    public int Lowered;

    /// <summary>Columns of those lakes left dry.</summary>
    public int Dried;

    /// <summary>Lakes standing above a river they touch but reaching the box's edge, left as they are.</summary>
    public int AtEdge;

    /// <inheritdoc/>
    public override readonly string ToString() => $"lowered {Lowered}, dried {Dried}, at edge {AtEdge}";
}

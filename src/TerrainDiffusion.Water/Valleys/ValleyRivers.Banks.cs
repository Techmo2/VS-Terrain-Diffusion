using System;
using System.Collections.Generic;
using TerrainDiffusion.Water.Grid;

namespace TerrainDiffusion.Water.Valleys;

/// <summary>
/// The last word on every river of a solved box: water never stands above the ground. Where a river's surface lies
/// above the ground and no lake is there, either the hollow under it holds water and becomes a lake, or the river
/// runs down into it and leaves through a cut.
/// </summary>
/// <remarks>
/// <para>Each way a river is laid out keeps its surface from climbing, but each holds it up somewhere for a reason
/// of its own: a trunk at the level it has to leave its box at, a turned stream at the level of the water it
/// joins, a stream crossing a seam at the gutter's level. Where the ground under such a surface is lower, the
/// terrain pass can only lay the water on the ground, and the river is seen to climb out of the hollow.</para>
/// <para>This pass looks at what has been laid out, cell by cell along each river (<see cref="BoxRivers.Next"/>):
/// <list type="number">
/// <item><b>A lake.</b> The hollow under the cell is flooded as high as it holds water, up to the river's surface:
/// the cells joined to it below that level must not reach the box's edge (the water would run on into the next
/// box) or the sea, and be no more than <see cref="MaxHollowCells"/>.</item>
/// <item><b>Down and out.</b> From that level (the ground, where the hollow holds none) the river's surface never
/// stands higher downstream; the ground along the river is cut to it, until the river reaches ground low enough
/// on its own. Like a basin's lake and canyon, a hollow fills as far as it can and the rest of the way out is
/// cut.</item>
/// </list></para>
/// </remarks>
public sealed partial class ValleyRivers
{
    /// <summary>
    /// How far, metres, a river may stand over its ground before it is dealt with: a trunk's bed is squeezed
    /// <see cref="CarveSettings.Bed"/> below its water on purpose, so a metre beyond that.
    /// </summary>
    private float AboveGroundMetres => _settings.Carve.Bed + 1f;

    /// <summary>The most cells a hollow under a river may cover and still be flooded as a lake.</summary>
    private const int MaxHollowCells = 1 << 15;

    /// <summary>
    /// Makes every river of a box stand in its banks (see the class remarks), changing <paramref name="surface"/>,
    /// <paramref name="level"/> (lakes) and <paramref name="ground"/> (cuts) in place.
    /// </summary>
    /// <returns>What it found and did.</returns>
    private BankStats HoldInBanks(byte[] kind, sbyte[] next, float[] surface, float[] level, float[] ground)
    {
        // Hollows fill as far as they hold water
        var lowered = new List<int>();
        int found = 0, flooded = 0, cut = 0, edge = 0;
        for (int cell = 0; cell < _cells; cell++)
        {
            if (kind[cell] == RiverKind.None || !Above(cell)) continue;
            found++;
            float floor = Math.Max(ground[cell], level[cell]);
            float held = HeldLevel(cell, floor, surface[cell], level, ground);
            if (held > floor && FloodHollow(cell, held, level, ground, apply: true)) flooded++;
            if (Above(cell)) lowered.Add(cell);
        }

        // The rest of the way out of them is cut
        ReadOnlySpan<int> rowStep = D8.RowStep, columnStep = D8.ColumnStep;
        foreach (int start in lowered)
        {
            if (!Above(start)) continue;                // a lake flooded since
            float cap = Math.Max(ground[start], level[start]);
            int at = start;
            for (int steps = 0; steps < _cells; steps++)
            {
                surface[at] = Math.Min(surface[at], cap);
                if (level[at] <= ground[at] && ground[at] > surface[at])
                {
                    ground[at] = level[at] = surface[at];       // the cut, and the water in it
                    cut++;
                }
                cap = surface[at];
                int code = next[at];
                if (!D8.IsStep(code)) break;
                int row = at / _size + rowStep[code], column = at % _size + columnStep[code];
                if ((uint)row >= (uint)_size || (uint)column >= (uint)_size)
                {
                    edge++;                                     // lowered to the box's edge: the next box does not know
                    break;
                }
                int down = row * _size + column;
                if (kind[down] == RiverKind.None || surface[down] <= cap) break;   // already low enough from here
                at = down;
            }
        }

        // What is still above: rivers lowered into water that stands higher than they can reach
        int left = 0;
        for (int cell = 0; cell < _cells; cell++)
        {
            if (kind[cell] != RiverKind.None && Above(cell)) left++;
        }
        return new BankStats(found, flooded, cut, edge, left);

        bool Above(int cell) => surface[cell] > Math.Max(ground[cell], level[cell]) + AboveGroundMetres;
    }

    /// <summary>
    /// Floods the hollow under a river cell to <paramref name="surface"/>: the cells whose ground and standing water
    /// lie below it, joined to the cell (8-neighbour); standing water in it is drowned in the larger lake. Nothing is
    /// flooded where that reaches the box's edge or the sea, or covers more than <see cref="MaxHollowCells"/>
    /// cells: the water would run off rather than stand.
    /// </summary>
    /// <param name="start">The river cell.</param>
    /// <param name="surface">The level to flood to, metres.</param>
    /// <param name="level">Standing water per cell, metres (raised where flooded).</param>
    /// <param name="ground">Ground per cell, metres.</param>
    /// <param name="apply">Whether to flood it, or only to find out whether it would hold.</param>
    /// <returns>Whether the hollow holds water to <paramref name="surface"/> (and, with <paramref name="apply"/>,
    /// was flooded).</returns>
    private bool FloodHollow(int start, float surface, float[] level, float[] ground, bool apply)
    {
        var hollow = new List<int>();
        var seen = new HashSet<int> { start };
        var queue = new Queue<int>();
        queue.Enqueue(start);
        ReadOnlySpan<int> rowStep = D8.RowStep, columnStep = D8.ColumnStep;
        while (queue.Count > 0)
        {
            int cell = queue.Dequeue();
            int row = cell / _size, column = cell % _size;
            if (row == 0 || column == 0 || row == _size - 1 || column == _size - 1) return false;
            if (hollow.Count >= MaxHollowCells || ground[cell] <= 0f) return false;     // too large, or the sea
            hollow.Add(cell);
            for (int code = 0; code < D8.NeighbourCount; code++)
            {
                int neighbour = (row + rowStep[code]) * _size + column + columnStep[code];
                if (Math.Max(ground[neighbour], level[neighbour]) < surface && seen.Add(neighbour)) queue.Enqueue(neighbour);
            }
        }
        if (apply)
        {
            foreach (int cell in hollow) level[cell] = Math.Max(level[cell], surface);
        }
        return true;
    }

    /// <summary>
    /// The highest level between <paramref name="floor"/> and <paramref name="top"/> to which the hollow under a
    /// cell holds water (<see cref="FloodHollow"/>), to within <see cref="HeldPrecisionMetres"/>;
    /// <paramref name="floor"/> where it holds none. A hollow holding water to a level holds it to every level
    /// below, so the level is found by halving.
    /// </summary>
    private float HeldLevel(int cell, float floor, float top, float[] level, float[] ground)
    {
        if (FloodHollow(cell, top, level, ground, apply: false)) return top;
        float low = floor, high = top;
        while (high - low > HeldPrecisionMetres)
        {
            float middle = 0.5f * (low + high);
            if (FloodHollow(cell, middle, level, ground, apply: false)) low = middle;
            else high = middle;
        }
        return low;
    }

    /// <summary>How closely, metres, the level a hollow holds water to is found.</summary>
    private const float HeldPrecisionMetres = 0.25f;
}

/// <summary>What <see cref="ValleyRivers"/> did to hold a box's rivers in their banks.</summary>
/// <param name="Found">River cells found standing over the ground.</param>
/// <param name="Flooded">Of those, cells whose hollow became a lake.</param>
/// <param name="Cut">Cells whose ground was cut to the lowered river.</param>
/// <param name="AtEdge">Lowered rivers that reached the box's edge still lowered.</param>
/// <param name="Left">River cells still standing over the ground: lowered into water that stands higher.</param>
public readonly record struct BankStats(int Found, int Flooded, int Cut, int AtEdge, int Left);

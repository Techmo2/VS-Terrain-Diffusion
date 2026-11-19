using System;
using System.Collections.Generic;
using TerrainDiffusion.Water.Grid;

namespace TerrainDiffusion.Water.Channels;

/// <summary>
/// The cheapest way from one source cell through a box's terrain to a set of target cells, crossing no higher ridge
/// than it must and keeping to the valley floors: every cell's step toward the targets along a shortest-path
/// tree.
/// </summary>
/// <remarks>
/// <para><b>Ridge.</b> First the lowest ridge between the source and the targets is found: the lowest level water
/// at the source would have to rise to before it spilled to a target (<see cref="SpillLevel"/>), the targets each
/// standing at their own water level. The way may then cross no cell higher than that, give or take
/// <see cref="TrunkRequest.RidgeSlackMetres"/>, so a river cuts no deeper than the land makes it, and goes round
/// a hill wherever a valley does.</para>
/// <para><b>Valleys.</b> Within that, crossing a cell costs its step length times <c>1 + ((h − floor) / R)²</c>,
/// where <c>floor</c> is the lowest ground within <see cref="TrunkRequest.ValleyRadiusCells"/> of it and R is
/// <see cref="TrunkRequest.ValleyReliefMetres"/>: a valley floor is nearly free and its sides dear, so the way
/// follows the valleys. That is times the cell's wander (<see cref="ValleyTerrain"/>), smooth noise that winds the
/// way across flat ground, where every cell would otherwise cost the same and the way run straight. The tree is grown from all the targets at once (A* toward the source); ties go to the
/// lower cell index, so the way depends on the request alone.</para>
/// </remarks>
internal sealed class ValleyPaths
{
    /// <summary>Box side.</summary>
    private readonly int size;
    /// <summary>Per cell, the direction code of its step toward the targets; −1 at a target or where unreached.</summary>
    private readonly sbyte[] parent;

    /// <summary>
    /// The shortest-path tree to <paramref name="targets"/> over the box of <paramref name="request"/>, grown until
    /// <paramref name="source"/> is on it.
    /// </summary>
    /// <remarks>The search is A*: a cell's priority is its cost so far plus its straight distance to the source,
    /// which no way there can beat (every step costs at least its length), so each cell is reached by its cheapest
    /// way, as by Dijkstra's, while the search heads for the source and stops once it has it. Cells not reached by
    /// then have no step.</remarks>
    /// <param name="request">The box and its valley settings.</param>
    /// <param name="terrain">The box's valley floor and wander (<see cref="ValleyTerrain"/>).</param>
    /// <param name="targets">Target cells (row-major box indices), each with its water level, metres.</param>
    /// <param name="source">The cell whose way to the targets is wanted.</param>
    /// <exception cref="InvalidOperationException">No target can be reached from the source.</exception>
    public ValleyPaths(TrunkRequest request, ValleyTerrain terrain, IReadOnlyDictionary<int, float> targets, int source)
    {
        size = request.Size;
        int n = size * size;
        float[] heights = request.Heights;
        double relief = request.ValleyReliefMetres;
        float[] floor = terrain.Floor, wander = terrain.Wander;
        Ceiling = SpillLevel(heights, size, targets, source) + (float)request.RidgeSlackMetres;

        parent = new sbyte[n];
        Array.Fill(parent, (sbyte)-1);
        var cost = new double[n];
        Array.Fill(cost, double.PositiveInfinity);
        var settled = new bool[n];
        var queue = new PriorityQueue<int, (double Priority, int Cell)>();
        foreach (int target in targets.Keys)
        {
            cost[target] = 0.0;
            queue.Enqueue(target, (Distance(target, source), target));
        }

        ReadOnlySpan<int> rowStep = D8.RowStep, columnStep = D8.ColumnStep;
        while (queue.TryDequeue(out int cell, out _))
        {
            if (settled[cell])
            {
                continue;                                   // a stale entry
            }
            settled[cell] = true;
            if (cell == source)
            {
                break;
            }
            int row = cell / size, column = cell % size;
            for (int d = 0; d < D8.NeighbourCount; d++)
            {
                int r = row + rowStep[d], c = column + columnStep[d];
                if ((uint)r >= (uint)size || (uint)c >= (uint)size)
                {
                    continue;
                }
                int next = r * size + c;
                if (settled[next] || heights[next] > Ceiling)
                {
                    continue;                               // done, or over a higher ridge than need be
                }
                double above = Math.Max(0.0, heights[next] - floor[next]) / relief;
                double step = rowStep[d] != 0 && columnStep[d] != 0 ? Math.Sqrt(2.0) : 1.0;
                double reached = cost[cell] + step * (1.0 + above * above) * wander[next];
                if (reached < cost[next])
                {
                    cost[next] = reached;
                    parent[next] = (sbyte)D8.Opposite(d);  // from next back to this cell
                    queue.Enqueue(next, (reached + Distance(next, source), next));
                }
            }
        }
    }

    /// <summary>The highest ground the way may cross, metres: the lowest ridge between the source and the targets,
    /// plus the slack.</summary>
    public float Ceiling { get; }

    /// <summary>
    /// The lowest level water at <paramref name="source"/> must rise to before it reaches one of the targets
    /// (standing at their given levels): the height of the lowest ridge between them, or the source's own height
    /// where nothing higher is in the way. A priority flood from the targets, stopped at the source.
    /// </summary>
    /// <exception cref="InvalidOperationException">No target can be reached from the source.</exception>
    internal static float SpillLevel(float[] heights, int size, IReadOnlyDictionary<int, float> targets, int source)
    {
        int n = size * size;
        var level = new float[n];
        Array.Fill(level, float.PositiveInfinity);
        var settled = new bool[n];
        var queue = new PriorityQueue<int, (float Level, int Cell)>();
        foreach ((int target, float targetLevel) in targets)
        {
            level[target] = targetLevel;
            queue.Enqueue(target, (targetLevel, target));
        }
        ReadOnlySpan<int> rowStep = D8.RowStep, columnStep = D8.ColumnStep;
        while (queue.TryDequeue(out int cell, out _))
        {
            if (settled[cell])
            {
                continue;
            }
            settled[cell] = true;
            if (cell == source)
            {
                return MathF.Max(level[cell], heights[cell]);
            }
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
                    queue.Enqueue(next, (reached, next));
                }
            }
        }
        throw new InvalidOperationException($"Box cell {source} has no way to a target.");
    }

    /// <summary>The straight distance between two cells: a lower bound on the cost between them.</summary>
    private double Distance(int cell, int other)
    {
        double dr = other / size - cell / size, dc = other % size - cell % size;
        return Math.Sqrt(dr * dr + dc * dc);
    }

    /// <summary>A cell's step toward the targets (a direction code), or −1 at a target or where unreached.</summary>
    /// <param name="cell">Row-major box index.</param>
    /// <returns>The code or −1.</returns>
    public int StepOf(int cell) => parent[cell];

    /// <summary>
    /// The lowest value within <paramref name="radius"/> cells (a square window) of each cell: a separable running
    /// minimum, rows then columns.
    /// </summary>
    internal static float[] MinimumFilter(float[] values, int size, int radius)
    {
        var rows = new float[values.Length];
        var result = new float[values.Length];
        var deque = new int[size];
        for (int row = 0; row < size; row++)
        {
            RunningMinimum(values, row * size, 1, size, radius, rows, deque);
        }
        for (int column = 0; column < size; column++)
        {
            RunningMinimum(rows, column, size, size, radius, result, deque);
        }
        return result;
    }

    /// <summary>The minimum over a sliding window of ±<paramref name="radius"/> along one line (a monotone
    /// deque), from <paramref name="source"/> into <paramref name="target"/>.</summary>
    private static void RunningMinimum(float[] source, int start, int stride, int count, int radius, float[] target,
                                       int[] deque)
    {
        int head = 0, tail = 0, next = 0;
        for (int k = 0; k < count; k++)
        {
            // Bring in everything up to k + radius
            for (; next < count && next <= k + radius; next++)
            {
                float value = source[start + next * stride];
                while (tail > head && source[start + deque[tail - 1] * stride] >= value)
                {
                    tail--;
                }
                deque[tail++] = next;
            }
            while (deque[head] < k - radius)
            {
                head++;
            }
            target[start + k * stride] = source[start + deque[head] * stride];
        }
    }
}

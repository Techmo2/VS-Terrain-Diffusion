using System;
using System.Collections.Generic;
using TerrainDiffusion.Water.Grid;

namespace TerrainDiffusion.Water.Channels;

/// <summary>
/// Routes the trunk rivers of one box (a coarse cell of the world's drainage) through its fine terrain, from where
/// they enter to where they leave: the fine half of progressive refinement.
/// </summary>
/// <remarks>
/// <para>A coarse model of the world's drainage says which coarse cells carry large rivers, where each goes and how
/// much it carries. Within a coarse cell this router finds the river's actual course on the fine terrain. It reads
/// nothing but the request (the box's terrain, its crossings and flows), so a box is routed alike whenever and by
/// whomever it is asked, and the river is continuous from box to box: neighbouring boxes agree on each crossing
/// (<see cref="TrunkCrossings"/>).</para>
/// <list type="number">
/// <item><description><b>Course.</b> The largest entry first, along the cheapest way to the exit that crosses no
/// higher ridge than it must and keeps to the valley floors (<see cref="ValleyPaths"/>); with no exit, to the
/// nearest sea in the box. Each smaller entry then along the cheapest way to the exit or any course already routed
/// (at that course's water level), so it joins the river where its valley meets it: a confluence. A course ends at
/// the first sea cell it reaches (the river's mouth).</description></item>
/// <item><description><b>Bends.</b> Each stretch between two meeting points is bent within its valley
/// (<see cref="TrunkMeander"/>), unless the bend would run into another stretch or the sea.</description></item>
/// <item><description><b>Water surface.</b> Never higher than upstream, never lower than the exit's level (the
/// water the river runs into): the lowest ground on the way so far, raised to the exit level. Where the ground rises
/// on the way (a ridge no way round avoids) the river cuts down through it; where the ground dips below the exit
/// level, the river stands at that level (a lake on the river, which the graph fills around it).</description></item>
/// <item><description><b>Discharge.</b> Each entry brings its own drainage, and the box's own (the exit's less the
/// entries') joins along the way in proportion to the distance covered, shared among the entries by size: it only
/// grows downstream, and is exactly the exit's at the exit.</description></item>
/// </list>
/// </remarks>
public static class TrunkRouter
{
    /// <summary>The lowest water surface given to a river cell, metres: above the sea's 0, so it stays land.</summary>
    public const float MinimumLevel = 0.01f;

    /// <summary>Routes the trunk rivers of one box.</summary>
    /// <param name="request">The box, its crossings and flows.</param>
    /// <returns>The river cells, upstream before downstream (in no other order); empty when no entry has a way
    /// out.</returns>
    /// <exception cref="ArgumentException">The request is invalid.</exception>
    public static List<RoutedCell> Route(TrunkRequest request)
    {
        request.Validate();
        int size = request.Size;
        float[] heights = request.Heights;
        var routed = new List<RoutedCell>();

        // Where the courses go: the exit, or the sea in the box
        var targets = new List<int>();
        if (request.Exit is { } exit)
        {
            targets.Add(exit.Row * size + exit.Column);
        }
        else
        {
            for (int cell = 0; cell < heights.Length; cell++)
            {
                if (heights[cell] <= 0.0f)
                {
                    targets.Add(cell);
                }
            }
        }
        if (targets.Count == 0 || request.Entries.Count == 0)
        {
            return routed;
        }

        RiverTree tree = RiverTree.Trace(request, targets);
        if (tree.Entries.Count == 0)
        {
            return routed;
        }
        if (request.Meander is { } meander)
        {
            tree.Bend(request, meander);
        }
        return tree.Cells(request);
    }

    /// <summary>
    /// The courses of a box's rivers as a tree: per cell, the next cell downstream (or an end), built stretch by
    /// stretch between the cells where courses start, meet or end.
    /// </summary>
    private sealed class RiverTree
    {
        /// <summary>Marks a cell whose next step leaves the course: across the exit, or into the sea.</summary>
        private const int End = -2;

        /// <summary>Box side.</summary>
        private readonly int size;
        /// <summary>Per course cell, the next cell (or <see cref="End"/>).</summary>
        private readonly Dictionary<int, int> next = new();
        /// <summary>Per end cell, the direction code of its last step (out of the box or into the sea).</summary>
        private readonly Dictionary<int, int> endStep = new();
        /// <summary>The stretches: runs of cells from a start or meeting cell to the next meeting or end cell.</summary>
        private readonly List<List<int>> stretches = new();

        /// <summary>A tree over a box of side <paramref name="size"/>.</summary>
        private RiverTree(int size)
        {
            this.size = size;
        }

        /// <summary>The entries that have a course, with their index into the request's entries.</summary>
        public List<(int Cell, int Entry)> Entries { get; } = new();

        /// <summary>
        /// Routes the entries one at a time, the largest first: the first down the valley paths to the exit (or the
        /// sea), each later one to wherever it first meets a course already routed (or the exit), so tributaries
        /// join the main river where their valleys meet it rather than running beside it to the exit.
        /// </summary>
        public static RiverTree Trace(TrunkRequest request, List<int> exits)
        {
            int size = request.Size;
            float[] heights = request.Heights;
            var tree = new RiverTree(size);
            var order = new List<int>(request.Entries.Count);
            for (int e = 0; e < request.Entries.Count; e++)
            {
                order.Add(e);
            }
            order.Sort((a, b) => request.Entries[b].Area.CompareTo(request.Entries[a].Area) is var byArea and not 0
                ? byArea
                : a.CompareTo(b));

            // Where a course may end, at its water level: the exit at its crossing level or the sea, then the courses
            var terrain = new ValleyTerrain(request);
            var targets = new Dictionary<int, float>();
            foreach (int exit in exits)
            {
                targets[exit] = IsExitCell(request, exit) ? MathF.Max(heights[exit], request.ExitLevel) : heights[exit];
            }
            foreach (int e in order)
            {
                BoxCrossing crossing = request.Entries[e].Crossing;
                int cell = crossing.Row * size + crossing.Column;
                if (heights[cell] <= 0.0f || tree.IsEntry(cell))
                {
                    continue;                               // enters straight into the sea, or twice
                }
                tree.Entries.Add((cell, e));
                if (tree.next.ContainsKey(cell))
                {
                    continue;                               // enters onto a course already routed: joins it there
                }

                var paths = new ValleyPaths(request, terrain, targets, cell);
                var course = new List<int>();
                while (true)
                {
                    course.Add(cell);
                    int step = paths.StepOf(cell);
                    if (step < 0)
                    {
                        // Only the exit is a target on land: every cell of the box is reached
                        if (!IsExitCell(request, cell))
                        {
                            throw new InvalidOperationException($"Box cell {cell} has no way to the exit.");
                        }
                        tree.next[cell] = End;
                        tree.endStep[cell] = request.Exit!.Value.Code;
                        break;
                    }
                    int row = cell / size + D8.RowStep[step], column = cell % size + D8.ColumnStep[step];
                    int following = row * size + column;
                    if (heights[following] <= 0.0f)
                    {
                        tree.next[cell] = End;              // the river's mouth
                        tree.endStep[cell] = step;
                        break;
                    }
                    tree.next[cell] = following;
                    if (tree.next.ContainsKey(following))
                    {
                        break;                              // a confluence: the course goes on as the other's
                    }
                    cell = following;
                }
                float surface = request.Entries[e].Level;
                foreach (int on in course)
                {
                    surface = MathF.Min(surface, heights[on]);  // the lowest ground so far (see Cells)
                    targets[on] = targets.TryGetValue(on, out float known) ? MathF.Min(known, surface) : surface;
                }
            }
            tree.SplitStretches();
            return tree;
        }

        /// <summary>Whether <paramref name="cell"/> is the request's exit cell.</summary>
        private static bool IsExitCell(TrunkRequest request, int cell) =>
            request.Exit is { } exit && cell == exit.Row * request.Size + exit.Column;

        /// <summary>Whether a cell is the start of an entry already traced.</summary>
        private bool IsEntry(int cell)
        {
            foreach ((int entryCell, _) in Entries)
            {
                if (entryCell == cell)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>Splits the courses into stretches at the cells where they start, meet or end.</summary>
        private void SplitStretches()
        {
            stretches.Clear();
            var inflows = new Dictionary<int, int>();
            foreach ((int cell, int following) in next)
            {
                if (following >= 0)
                {
                    inflows[following] = inflows.GetValueOrDefault(following) + 1;
                }
            }
            var starts = new SortedSet<int>();
            foreach ((int cell, _) in Entries)
            {
                starts.Add(cell);
            }
            foreach ((int cell, int count) in inflows)
            {
                if (count >= 2)
                {
                    starts.Add(cell);                       // a confluence
                }
            }
            foreach (int start in starts)
            {
                var stretch = new List<int> { start };
                int cell = start;
                while (next[cell] is var following and >= 0)
                {
                    stretch.Add(following);
                    if (starts.Contains(following))
                    {
                        break;
                    }
                    cell = following;
                }
                stretches.Add(stretch);
            }
        }

        /// <summary>
        /// Bends every stretch long enough within its valley, keeping each bend off the other stretches and the
        /// sea; a stretch whose bend cannot stay clear keeps its course.
        /// </summary>
        public void Bend(TrunkRequest request, TrunkMeanderSettings meander)
        {
            float[] heights = request.Heights;
            Dictionary<int, double> area = AreaAlong(request);
            var used = new Dictionary<int, int>();          // cell → stretches through it
            foreach (List<int> stretch in stretches)
            {
                foreach (int cell in stretch)
                {
                    used[cell] = used.GetValueOrDefault(cell) + 1;
                }
            }
            for (int s = 0; s < stretches.Count; s++)
            {
                List<int> stretch = stretches[s];
                List<int>? bent = TrunkMeander.Bend(stretch, request, meander, area[stretch[0]]);
                if (bent is null)
                {
                    continue;
                }
                var own = new HashSet<int>(stretch);
                bool clear = true;
                for (int k = 1; k < bent.Count - 1 && clear; k++)
                {
                    int cell = bent[k];
                    clear = heights[cell] > 0.0f && (!used.ContainsKey(cell) || own.Contains(cell) && used[cell] == 1);
                }
                if (!clear)
                {
                    continue;
                }
                for (int k = 1; k < stretch.Count - 1; k++)
                {
                    if (--used[stretch[k]] == 0)
                    {
                        used.Remove(stretch[k]);
                        next.Remove(stretch[k]);
                    }
                }
                for (int k = 1; k < bent.Count - 1; k++)
                {
                    used[bent[k]] = used.GetValueOrDefault(bent[k]) + 1;
                }
                for (int k = 0; k < bent.Count - 1; k++)
                {
                    next[bent[k]] = bent[k + 1];
                }
                stretches[s] = bent;
            }
        }

        /// <summary>The drainage area entering each stretch's first cell: the sum of the entries upstream of it.</summary>
        private Dictionary<int, double> AreaAlong(TrunkRequest request)
        {
            var area = new Dictionary<int, double>();
            foreach ((int cell, int entry) in Entries)
            {
                double a = request.Entries[entry].Area;
                for (int at = cell; at >= 0; at = next[at])
                {
                    area[at] = area.GetValueOrDefault(at) + a;
                }
            }
            return area;
        }

        /// <summary>
        /// The river cells with their steps, water surface and discharge (see <see cref="TrunkRouter"/>).
        /// </summary>
        public List<RoutedCell> Cells(TrunkRequest request)
        {
            float[] heights = request.Heights;
            float exitLevel = request.Exit is null ? 0.0f : request.ExitLevel;

            // Downstream order (Kahn's algorithm over the tree)
            var inflows = new Dictionary<int, int>();
            foreach ((int cell, int following) in next)
            {
                inflows.TryAdd(cell, 0);
                if (following >= 0)
                {
                    inflows[following] = inflows.GetValueOrDefault(following) + 1;
                }
            }
            var order = new List<int>(next.Count);
            var ready = new Stack<int>();
            foreach ((int cell, int count) in inflows)
            {
                if (count == 0)
                {
                    ready.Push(cell);
                }
            }
            while (ready.Count > 0)
            {
                int cell = ready.Pop();
                order.Add(cell);
                if (next[cell] is var following and >= 0 && --inflows[following] == 0)
                {
                    ready.Push(following);
                }
            }

            // The lowest ground so far, the entries each cell carries, and the distance to the end
            var lowest = new Dictionary<int, float>(order.Count);
            var carried = new Dictionary<int, int>(order.Count);
            for (int k = 0; k < Entries.Count; k++)
            {
                int cell = Entries[k].Cell;
                lowest[cell] = MathF.Min(heights[cell], request.Entries[Entries[k].Entry].Level);
                carried[cell] = carried.GetValueOrDefault(cell) | (1 << k);
            }
            foreach (int cell in order)
            {
                float here = MathF.Min(lowest.GetValueOrDefault(cell, float.PositiveInfinity), heights[cell]);
                lowest[cell] = here;
                if (next[cell] is var following and >= 0)
                {
                    lowest[following] = MathF.Min(lowest.GetValueOrDefault(following, float.PositiveInfinity), here);
                    carried[following] = carried.GetValueOrDefault(following) | carried.GetValueOrDefault(cell);
                }
            }
            var toEnd = new Dictionary<int, double>(order.Count);
            for (int k = order.Count - 1; k >= 0; k--)
            {
                int cell = order[k];
                int following = next[cell];
                toEnd[cell] = following < 0 ? 0.0 : toEnd[following] + StepLength(cell, following);
            }

            // The box's own drainage, shared among the entries by size
            double entryArea = 0.0, entryFlow = 0.0;
            foreach ((_, int entry) in Entries)
            {
                entryArea += request.Entries[entry].Area;
                entryFlow += request.Entries[entry].Flow;
            }
            double ownArea = Math.Max(0.0, request.ExitArea - entryArea), ownFlow = Math.Max(0.0, request.ExitFlow - entryFlow);

            var cells = new List<RoutedCell>(order.Count);
            foreach (int cell in order)
            {
                double area = 0.0, flow = 0.0;
                int mask = carried[cell];
                for (int k = 0; k < Entries.Count; k++)
                {
                    if ((mask & (1 << k)) == 0)
                    {
                        continue;
                    }
                    TrunkEntry entry = request.Entries[Entries[k].Entry];
                    double span = toEnd[Entries[k].Cell];
                    double covered = span > 0.0 ? 1.0 - toEnd[cell] / span : 1.0;
                    double areaShare = entryArea > 0.0 ? entry.Area / entryArea : 1.0 / Entries.Count;
                    double flowShare = entryFlow > 0.0 ? entry.Flow / entryFlow : 1.0 / Entries.Count;
                    area += entry.Area + ownArea * areaShare * covered;
                    flow += entry.Flow + ownFlow * flowShare * covered;
                }
                int following = next[cell];
                int code = following >= 0 ? CodeBetween(cell, following) : endStep[cell];
                float level = MathF.Max(MinimumLevel, MathF.Max(exitLevel, lowest[cell]));
                cells.Add(new RoutedCell(cell / size, cell % size, (sbyte)code, level, area, flow));
            }
            return cells;
        }

        /// <summary>The direction code of the step between two neighbouring cells.</summary>
        private int CodeBetween(int from, int to)
        {
            int dr = to / size - from / size, dc = to % size - from % size;
            for (int d = 0; d < D8.NeighbourCount; d++)
            {
                if (D8.RowStep[d] == dr && D8.ColumnStep[d] == dc)
                {
                    return d;
                }
            }
            throw new InvalidOperationException($"Cells {from} and {to} are not neighbours.");
        }

        /// <summary>Length of the step between two neighbouring cells: 1, or √2 on a diagonal.</summary>
        private double StepLength(int from, int to) =>
            from / size != to / size && from % size != to % size ? Math.Sqrt(2.0) : 1.0;
    }
}

using System;
using TerrainDiffusion.Water.Grid;

namespace TerrainDiffusion.Water.Valleys;

/// <summary>
/// One box flooded toward its outlets: a pure function of the box's own terrain and of where water may leave it.
/// </summary>
/// <remarks>
/// <para>A priority flood (Barnes, Lehman and Mulla 2014) from the outlets gives every cell the lowest level at
/// which it has a way to an outlet inside the box: its ground, or the surface of the lake over it. Each cell then
/// steps to its steepest strictly lower neighbour, or across a flat to the cell it was flooded from, and local
/// drainage is summed down those steps.</para>
/// <para>What the outlets are decides what the flood means. With every side open (<see cref="OpenOutlets"/>) it
/// shows the box's natural valleys; with rivers inside the box as outlets (<see cref="RiverOutlets"/>) it brings
/// water to a river it would not naturally reach.</para>
/// <para>Arrays are row-major, <see cref="Size"/> cells a side. Directions are <see cref="D8"/> codes.</para>
/// </remarks>
public sealed class BoxFlood
{
    /// <summary>Marks a cell water does not leave the box by.</summary>
    public const sbyte NotOutlet = 0;

    /// <summary>An outlet because it is sea (at or below 0 m).</summary>
    public const sbyte SeaOutlet = 1;

    /// <summary>An outlet because it is on the box's edge.</summary>
    public const sbyte EdgeOutlet = 2;

    /// <summary>An outlet because a river inside the box takes the water on there.</summary>
    public const sbyte RiverOutlet = 3;

    /// <summary>√2 as a float: the length of a diagonal step.</summary>
    private const float Diagonal = 1.41421356f;

    /// <summary>Holds a finished flood.</summary>
    private BoxFlood(int size, float[] level, sbyte[] direction, float[] area, sbyte[] outlet)
    {
        Size = size;
        Level = level;
        Direction = direction;
        Area = area;
        Outlet = outlet;
    }

    /// <summary>Box side, cells.</summary>
    public int Size { get; }

    /// <summary>
    /// Water surface, metres: the ground, or the surface of the lake over it. Never rises along
    /// <see cref="Direction"/>. Infinite where no outlet can be reached.
    /// </summary>
    public float[] Level { get; }

    /// <summary>D8 code of the neighbour each cell drains to; <see cref="D8.Sink"/> at an outlet.</summary>
    public sbyte[] Direction { get; }

    /// <summary>Drainage: the number of the box's cells draining through each cell, itself included.</summary>
    public float[] Area { get; }

    /// <summary>Why each cell is an outlet (<see cref="SeaOutlet"/> ...), or <see cref="NotOutlet"/>.</summary>
    public sbyte[] Outlet { get; }

    /// <summary>
    /// Outlets of a box left to drain as its own terrain would have it: its sea cells and every edge cell but
    /// the corners (a corner touches three other boxes; any other edge cell exactly one).
    /// </summary>
    /// <param name="height">Fine heights, metres; at or below 0 is sea.</param>
    /// <param name="size">Box side, cells.</param>
    /// <returns>The outlets.</returns>
    public static sbyte[] OpenOutlets(ReadOnlySpan<float> height, int size)
    {
        var outlet = new sbyte[size * size];
        for (int k = 1; k < size - 1; k++)
        {
            for (int side = 0; side < BoxSide.Count; side++) outlet[BoxSide.Cell(side, k, size)] = EdgeOutlet;
        }
        MarkSea(height, outlet);
        return outlet;
    }

    /// <summary>
    /// Outlets of a box drained toward rivers inside it: those cells, its sea cells and, with
    /// <paramref name="edges"/>, its edge cells as in <see cref="OpenOutlets"/>.
    /// </summary>
    /// <param name="height">Fine heights, metres.</param>
    /// <param name="river">The cells that take water on.</param>
    /// <param name="edges">Whether water may also leave by the box's sides.</param>
    /// <param name="size">Box side, cells.</param>
    /// <returns>The outlets.</returns>
    public static sbyte[] RiverOutlets(ReadOnlySpan<float> height, ReadOnlySpan<bool> river, bool edges, int size)
    {
        sbyte[] outlet = edges ? OpenOutlets(height, size) : new sbyte[size * size];
        for (int cell = 0; cell < outlet.Length; cell++)
        {
            if (river[cell] && outlet[cell] == NotOutlet) outlet[cell] = RiverOutlet;
        }
        MarkSea(height, outlet);
        return outlet;
    }

    /// <summary>Makes every cell at or below 0 m a sea outlet.</summary>
    private static void MarkSea(ReadOnlySpan<float> height, sbyte[] outlet)
    {
        for (int cell = 0; cell < outlet.Length; cell++)
        {
            if (height[cell] <= 0f) outlet[cell] = SeaOutlet;
        }
    }

    /// <summary>Floods a box toward its outlets.</summary>
    /// <param name="height">Fine heights, metres, row-major.</param>
    /// <param name="outlet">Its outlets (<see cref="OpenOutlets"/>, <see cref="RiverOutlets"/>); kept, not copied.</param>
    /// <param name="size">Box side, cells.</param>
    /// <param name="bed">The ground under the surface flooded, where standing water has been laid over it
    /// (basin lakes): breaks ties across a flat surface, so the way across follows the valley under it. Null for
    /// <paramref name="height"/> itself.</param>
    /// <returns>The box's levels, directions and drainage.</returns>
    public static BoxFlood Flood(ReadOnlySpan<float> height, sbyte[] outlet, int size, float[]? bed = null)
    {
        int cells = size * size;
        var level = new float[cells];
        var floodedFrom = new int[cells];
        var order = new int[cells];
        int flooded = Raise(height, bed ?? height, outlet, size, level, floodedFrom, order);

        var direction = new sbyte[cells];
        var area = new float[cells];
        Route(level, floodedFrom, order.AsSpan(0, flooded), size, direction, area);
        return new BoxFlood(size, level, direction, area, outlet);
    }

    /// <summary>
    /// The priority flood: fills <paramref name="level"/>, the cell each cell was flooded from (−1 at outlets and
    /// where the flood never came) and the order cells were flooded in. Returns how many were.
    /// </summary>
    private static int Raise(ReadOnlySpan<float> height, ReadOnlySpan<float> bed, sbyte[] outlet, int size,
                             float[] level, int[] floodedFrom, int[] order)
    {
        int cells = size * size;
        Array.Fill(level, float.PositiveInfinity);
        Array.Fill(floodedFrom, -1);
        var queued = new bool[cells];
        var heap = new FloodHeap(4 * size);
        ReadOnlySpan<int> rowStep = D8.RowStep, columnStep = D8.ColumnStep;

        for (int cell = 0; cell < cells; cell++)
        {
            if (outlet[cell] == NotOutlet) continue;
            queued[cell] = true;
            heap.Push(height[cell], bed[cell], cell);
        }

        int popped = 0;
        while (heap.Count > 0)
        {
            int cell = heap.Pop(out float cellLevel);
            level[cell] = cellLevel;
            order[popped++] = cell;
            int row = cell / size, column = cell % size;
            for (int code = 0; code < D8.NeighbourCount; code++)
            {
                int r = row + rowStep[code], c = column + columnStep[code];
                if ((uint)r >= (uint)size || (uint)c >= (uint)size) continue;
                int neighbour = r * size + c;
                if (queued[neighbour]) continue;
                queued[neighbour] = true;
                floodedFrom[neighbour] = cell;
                heap.Push(Math.Max(height[neighbour], cellLevel), bed[neighbour], neighbour);
            }
        }
        return popped;
    }

    /// <summary>
    /// Directions and local drainage from a flood. A cell steps to its steepest strictly lower neighbour (by
    /// filled level); on a flat (a lake's surface, or level ground) it steps to the cell it was flooded from,
    /// which leads across the flat to its outlet. Either way the step goes to a cell flooded earlier, so summing
    /// in reverse flood order visits every cell after all the cells that drain into it.
    /// </summary>
    private static void Route(float[] level, int[] floodedFrom, ReadOnlySpan<int> order, int size, sbyte[] direction,
                              float[] area)
    {
        int cells = size * size;
        var target = new int[cells];
        Array.Fill(target, -1);
        Array.Fill(direction, D8.Sink);
        Array.Fill(area, 1f);
        ReadOnlySpan<int> rowStep = D8.RowStep, columnStep = D8.ColumnStep;

        for (int cell = 0; cell < cells; cell++)
        {
            if (floodedFrom[cell] < 0) continue;            // an outlet, or a cell no flood reached
            int row = cell / size, column = cell % size;
            int bestCode = -1, parentCode = -1;
            float bestSlope = 0f;
            for (int code = 0; code < D8.NeighbourCount; code++)
            {
                int r = row + rowStep[code], c = column + columnStep[code];
                if ((uint)r >= (uint)size || (uint)c >= (uint)size) continue;
                int neighbour = r * size + c;
                if (neighbour == floodedFrom[cell]) parentCode = code;
                float drop = level[cell] - level[neighbour];
                if (!(drop > 0f)) continue;
                float slope = rowStep[code] != 0 && columnStep[code] != 0 ? drop / Diagonal : drop;
                if (slope > bestSlope)
                {
                    bestCode = code;
                    bestSlope = slope;
                }
            }
            int step = bestCode >= 0 ? bestCode : parentCode;
            direction[cell] = (sbyte)step;
            target[cell] = (row + rowStep[step]) * size + column + columnStep[step];
        }

        for (int k = order.Length - 1; k >= 0; k--)
        {
            int cell = order[k];
            if (target[cell] >= 0) area[target[cell]] += area[cell];
        }
    }

    /// <summary>Drainage leaving across one side at a position along it; 0 where that cell is no edge outlet.</summary>
    /// <param name="side">The side (<see cref="BoxSide"/>).</param>
    /// <param name="position">Position along it.</param>
    /// <returns>The drainage, cells.</returns>
    public float Crossing(int side, int position)
    {
        int cell = BoxSide.Cell(side, position, Size);
        return Outlet[cell] == EdgeOutlet ? Area[cell] : 0f;
    }

    /// <summary>The cells water passes from a cell down to the outlet it leaves by, both included.</summary>
    /// <param name="cell">The starting cell.</param>
    /// <returns>The cells, in order downstream.</returns>
    public int[] PathDown(int cell) => Follow(Direction, Size, cell);

    /// <summary>
    /// The cells from a cell along a direction field to the sink it ends at, both included.
    /// </summary>
    /// <param name="direction">D8 codes; <see cref="D8.Sink"/> where a path ends.</param>
    /// <param name="size">Box side, cells.</param>
    /// <param name="cell">The starting cell.</param>
    /// <returns>The cells, in order.</returns>
    public static int[] Follow(ReadOnlySpan<sbyte> direction, int size, int cell)
    {
        ReadOnlySpan<int> rowStep = D8.RowStep, columnStep = D8.ColumnStep;
        int limit = direction.Length, count = 0;
        int[] path = new int[64];
        while (true)
        {
            if (count == path.Length) Array.Resize(ref path, count * 2);
            path[count++] = cell;
            int code = direction[cell];
            if (!D8.IsStep(code) || count == limit) break;
            cell += rowStep[code] * size + columnStep[code];
        }
        Array.Resize(ref path, count);
        return path;
    }

    /// <summary>The cells whose water passes through a cell, itself included: its catchment in the box.</summary>
    /// <param name="cell">The cell.</param>
    /// <returns>A mask over the box.</returns>
    public bool[] DrainsTo(int cell)
    {
        int size = Size;
        var mask = new bool[size * size];
        var stack = new int[size * size];
        ReadOnlySpan<int> rowStep = D8.RowStep, columnStep = D8.ColumnStep;
        stack[0] = cell;
        mask[cell] = true;
        int count = 1;
        while (count > 0)
        {
            int at = stack[--count], row = at / size, column = at % size;
            for (int code = 0; code < D8.NeighbourCount; code++)
            {
                int r = row + rowStep[code], c = column + columnStep[code];
                if ((uint)r >= (uint)size || (uint)c >= (uint)size) continue;
                int neighbour = r * size + c;
                // The neighbour at `code` drains here when it points back along the opposite code
                if (mask[neighbour] || Direction[neighbour] != D8.Opposite(code)) continue;
                mask[neighbour] = true;
                stack[count++] = neighbour;
            }
        }
        return mask;
    }

    /// <summary>
    /// The main stem above a cell: the cell itself, then at every step the largest of the cells that drain into
    /// it, for as long as that drains at least <paramref name="minimum"/> cells.
    /// </summary>
    /// <param name="cell">The cell the stem ends at.</param>
    /// <param name="minimum">Drainage below which the stem stops, cells.</param>
    /// <returns>The stem's cells, downstream first.</returns>
    public int[] MainStem(int cell, float minimum)
    {
        int size = Size, count = 0;
        int[] stem = new int[64];
        ReadOnlySpan<int> rowStep = D8.RowStep, columnStep = D8.ColumnStep;
        while (true)
        {
            if (count == stem.Length) Array.Resize(ref stem, count * 2);
            stem[count++] = cell;
            int row = cell / size, column = cell % size, bestCell = -1;
            float best = minimum;
            for (int code = 0; code < D8.NeighbourCount; code++)
            {
                int r = row + rowStep[code], c = column + columnStep[code];
                if ((uint)r >= (uint)size || (uint)c >= (uint)size) continue;
                int neighbour = r * size + c;
                if (Direction[neighbour] == D8.Opposite(code) && Area[neighbour] >= best)
                {
                    best = Area[neighbour];
                    bestCell = neighbour;
                }
            }
            if (bestCell < 0) break;
            cell = bestCell;
        }
        Array.Resize(ref stem, count);
        return stem;
    }
}

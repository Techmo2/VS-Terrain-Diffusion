using System;
using TerrainDiffusion.Water.Grid;

namespace TerrainDiffusion.Water.Valleys;

/// <summary>
/// The way of least effort from every cell of a box to the nearest of some target cells.
/// </summary>
/// <remarks>
/// Effort is distance travelled, in cells, plus a set number of cells for every metre climbed on the way. Going
/// down costs only the distance, so water already in a valley that leads to a target follows it; water that is
/// not takes the shortest way over the least rise. Unlike a flood toward the targets, which only minimises the
/// highest point crossed, this does not wander along a box's edge to save a few centimetres.
/// </remarks>
public static class LeastEffort
{
    /// <summary>√2 as a float: the length of a diagonal step.</summary>
    private const float Diagonal = 1.41421356f;

    /// <summary>
    /// Dijkstra from the targets outward. Water moving from a cell to a neighbour pays the distance times the
    /// roughness of the cell it leaves, plus <paramref name="climbCost"/> for every metre the neighbour stands
    /// higher, both times the shyness of the cell it leaves (where given).
    /// </summary>
    /// <param name="level">Water surface to travel over (ground, or the lake over it), metres.</param>
    /// <param name="target">The cells to reach.</param>
    /// <param name="climbCost">Cells of distance one metre of climb is worth.</param>
    /// <param name="roughness">Factor on the distance paid for leaving each cell. Uneven roughness makes ways
    /// over flat ground wander instead of running straight.</param>
    /// <param name="size">Box side, cells.</param>
    /// <param name="effort">Receives the effort of each cell's way, if not null.</param>
    /// <param name="shyness">Factor on all the effort paid for leaving each cell, distance and climb; empty for
    /// none. Ways keep clear of where it is high, even where that costs a climb.</param>
    /// <returns>D8 code of each cell's next step, <see cref="D8.Sink"/> at the targets (and where no target can
    /// be reached); follow with <see cref="BoxFlood.Follow"/>.</returns>
    public static sbyte[] Route(ReadOnlySpan<float> level, ReadOnlySpan<bool> target, float climbCost,
                                ReadOnlySpan<float> roughness, int size, float[]? effort = null,
                                ReadOnlySpan<float> shyness = default)
    {
        int cells = size * size;
        float[] cost = effort ?? new float[cells];
        Array.Fill(cost, float.PositiveInfinity);
        var direction = new sbyte[cells];
        Array.Fill(direction, D8.Sink);
        var settled = new bool[cells];
        // A cell is pushed again whenever a cheaper way to it turns up; stale entries are skipped when popped
        var heap = new FloodHeap(cells);
        ReadOnlySpan<int> rowStep = D8.RowStep, columnStep = D8.ColumnStep;

        for (int cell = 0; cell < cells; cell++)
        {
            if (!target[cell]) continue;
            cost[cell] = 0f;
            heap.Push(0f, 0f, cell);
        }

        while (heap.Count > 0)
        {
            int cell = heap.Pop(out float cellCost);
            if (settled[cell]) continue;
            settled[cell] = true;
            int row = cell / size, column = cell % size;
            for (int code = 0; code < D8.NeighbourCount; code++)
            {
                int r = row + rowStep[code], c = column + columnStep[code];
                if ((uint)r >= (uint)size || (uint)c >= (uint)size) continue;
                int neighbour = r * size + c;
                if (settled[neighbour]) continue;
                float distance = rowStep[code] != 0 && columnStep[code] != 0 ? Diagonal : 1f;
                // The water would move from the neighbour to this cell
                float climb = Math.Max(level[cell] - level[neighbour], 0f);
                float shy = shyness.IsEmpty ? 1f : shyness[neighbour];
                float through = cellCost + shy * (distance * roughness[neighbour] + climbCost * climb);
                if (through < cost[neighbour])
                {
                    cost[neighbour] = through;
                    direction[neighbour] = (sbyte)D8.Opposite(code);     // from the neighbour, this cell lies the opposite way
                    heap.Push(through, 0f, neighbour);
                }
            }
        }
        return direction;
    }
}

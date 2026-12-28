using System;
using System.Collections.Generic;
using TerrainDiffusion.Water.Grid;

namespace TerrainDiffusion.Water.Valleys;

/// <summary>
/// A rectangle of terrain filled to where each hollow spills, with every cell of its outer ring and every sea cell
/// an outlet: the lakes it holds on its own. <see cref="BoxLakes"/> fills boxes, and boxes joined in pairs, with it.
/// </summary>
/// <remarks>
/// <para><b>The fill.</b> A priority flood (Barnes, Lehman and Mulla 2014) from the outlets gives each cell the
/// lowest level at which it has a way out: the highest ground on its lowest path to an outlet. That is a minimax
/// of the heights themselves, with no arithmetic on them, so it is exact and does not depend on the order cells
/// are taken in. Cells that the flood reaches below its current level lie in a hollow and take that level; they
/// are taken from a plain queue before the next lowest cell is taken from the heap (Barnes et al.'s Algorithm 3),
/// which leaves most cells out of the heap altogether.</para>
/// <para><b>What a filled surface promises.</b> A lake cell's eight neighbours all stand at least as high as it
/// does (the ground or water level of each): water never stands against lower ground or lower water, or it would
/// have drained that way.</para>
/// <para><b>Memory.</b> The level (one float per cell), which the caller lends, and the heap's frontier and the
/// hollow queue, which an instance keeps from one fill to the next so that filling allocates nothing once they
/// have grown.</para>
/// <para><b>Threads.</b> An instance fills one rectangle at a time.</para>
/// </remarks>
public sealed class LakeFill
{
    /// <summary>The flood's frontier: cells above the level that reached them, lowest first. Empty between fills.</summary>
    private readonly FloodHeap _heap = new(4096);

    /// <summary>Cells in a hollow the flood has reached but not yet spread from. Empty between fills.</summary>
    private readonly Queue<int> _hollow = new();

    /// <summary>
    /// The water level of every cell of a rectangle: its ground, or the surface of the lake over it.
    /// </summary>
    /// <param name="height">The heights, metres, row-major; at or below 0 is sea.</param>
    /// <param name="columns">Cells along each row.</param>
    /// <param name="rows">Rows.</param>
    /// <param name="level">Receives the levels, metres, row-major: <paramref name="height"/>'s length; overwritten.
    /// A lake stands wherever a level is above its height.</param>
    public void Fill(ReadOnlySpan<float> height, int columns, int rows, Span<float> level)
    {
        if (columns < 1 || rows < 1) throw new ArgumentOutOfRangeException(nameof(columns), "A rectangle has at least one cell.");
        int cells = columns * rows;
        if (height.Length != cells || level.Length != cells) throw new ArgumentException("The arrays hold the rectangle's cells.");

        // +∞ marks a cell the flood has not reached; every height is finite
        level.Fill(float.PositiveInfinity);
        FloodHeap heap = _heap;
        Queue<int> hollow = _hollow;

        // Outlets stand at their own height: the outer ring, then every sea cell
        for (int column = 0; column < columns; column++)
        {
            Seed(height, level, heap, column);
            Seed(height, level, heap, cells - columns + column);
        }
        for (int row = 0; row < rows; row++)
        {
            Seed(height, level, heap, row * columns);
            Seed(height, level, heap, row * columns + columns - 1);
        }
        for (int cell = 0; cell < cells; cell++)
        {
            if (height[cell] <= 0f) Seed(height, level, heap, cell);
        }

        ReadOnlySpan<int> rowStep = D8.RowStep, columnStep = D8.ColumnStep;
        while (hollow.Count > 0 || heap.Count > 0)
        {
            int cell = hollow.Count > 0 ? hollow.Dequeue() : heap.Pop(out _);
            float cellLevel = level[cell];
            int row = cell / columns, column = cell % columns;
            for (int code = 0; code < D8.NeighbourCount; code++)
            {
                int r = row + rowStep[code], c = column + columnStep[code];
                if ((uint)r >= (uint)rows || (uint)c >= (uint)columns) continue;
                int neighbour = r * columns + c;
                if (!float.IsPositiveInfinity(level[neighbour])) continue;
                float ground = height[neighbour];
                if (ground <= cellLevel)
                {
                    // In a hollow: it fills to the level the flood stands at
                    level[neighbour] = cellLevel;
                    hollow.Enqueue(neighbour);
                }
                else
                {
                    level[neighbour] = ground;
                    heap.Push(ground, ground, neighbour);
                }
            }
        }
    }

    /// <summary>Makes a cell an outlet at its own height, unless it already is one.</summary>
    private static void Seed(ReadOnlySpan<float> height, Span<float> level, FloodHeap heap, int cell)
    {
        if (!float.IsPositiveInfinity(level[cell])) return;
        level[cell] = height[cell];
        heap.Push(height[cell], height[cell], cell);
    }
}

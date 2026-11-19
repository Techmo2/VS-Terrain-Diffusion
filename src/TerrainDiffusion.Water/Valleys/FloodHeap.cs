using System;

namespace TerrainDiffusion.Water.Valleys;

/// <summary>
/// A binary min-heap of cells ordered by water level and then by the cell's ground height, in three parallel
/// arrays.
/// </summary>
/// <remarks>
/// The second key matters on the flat surface of a lake: a flood spreads over the lowest drowned ground first, so
/// the way across a lake follows the valley under it instead of an arbitrary line. Entries that tie on both keys
/// come out in an order fixed by the sequence of pushes and pops alone, so the same flood always gives the same
/// result. Grows as needed.
/// </remarks>
internal sealed class FloodHeap
{
    /// <summary>First key of each entry: the level (or cost) it is ordered by.</summary>
    private float[] _levels;

    /// <summary>Second key of each entry: breaks ties in <see cref="_levels"/>.</summary>
    private float[] _grounds;

    /// <summary>The cell each entry names.</summary>
    private int[] _cells;

    /// <summary>An empty heap with room for <paramref name="capacity"/> entries before it grows.</summary>
    /// <param name="capacity">Entries to make room for.</param>
    public FloodHeap(int capacity)
    {
        capacity = Math.Max(16, capacity);
        _levels = new float[capacity];
        _grounds = new float[capacity];
        _cells = new int[capacity];
    }

    /// <summary>Entries in the heap.</summary>
    public int Count { get; private set; }

    /// <summary>Adds a cell.</summary>
    /// <param name="level">Its first key.</param>
    /// <param name="ground">Its second key.</param>
    /// <param name="cell">The cell.</param>
    public void Push(float level, float ground, int cell)
    {
        if (Count == _cells.Length)
        {
            int capacity = Count * 2;
            Array.Resize(ref _levels, capacity);
            Array.Resize(ref _grounds, capacity);
            Array.Resize(ref _cells, capacity);
        }

        // Sift the new entry up from the end
        int i = Count++;
        while (i > 0)
        {
            int up = (i - 1) / 2;
            if (!Before(level, ground, _levels[up], _grounds[up])) break;
            _levels[i] = _levels[up];
            _grounds[i] = _grounds[up];
            _cells[i] = _cells[up];
            i = up;
        }
        _levels[i] = level;
        _grounds[i] = ground;
        _cells[i] = cell;
    }

    /// <summary>Removes the entry that comes out first.</summary>
    /// <param name="level">Its first key.</param>
    /// <returns>Its cell.</returns>
    public int Pop(out float level)
    {
        level = _levels[0];
        int cell = _cells[0];
        Count--;

        // Sift the last entry down from the root
        float lastLevel = _levels[Count], lastGround = _grounds[Count];
        int lastCell = _cells[Count];
        int i = 0;
        while (true)
        {
            int left = 2 * i + 1, right = left + 1, low = -1;
            float lowLevel = lastLevel, lowGround = lastGround;
            if (left < Count && Before(_levels[left], _grounds[left], lowLevel, lowGround))
            {
                low = left;
                lowLevel = _levels[left];
                lowGround = _grounds[left];
            }
            if (right < Count && Before(_levels[right], _grounds[right], lowLevel, lowGround)) low = right;
            if (low < 0) break;
            _levels[i] = _levels[low];
            _grounds[i] = _grounds[low];
            _cells[i] = _cells[low];
            i = low;
        }
        _levels[i] = lastLevel;
        _grounds[i] = lastGround;
        _cells[i] = lastCell;
        return cell;
    }

    /// <summary>Whether an entry comes out before another: the lower level, and at equal levels the lower ground.</summary>
    private static bool Before(float level, float ground, float otherLevel, float otherGround) =>
        level < otherLevel || (level == otherLevel && ground < otherGround);
}

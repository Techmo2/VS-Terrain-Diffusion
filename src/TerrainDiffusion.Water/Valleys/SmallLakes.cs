using System;

namespace TerrainDiffusion.Water.Valleys;

/// <summary>
/// Dries the lakes of a filled rectangle that would hold water over fewer than a minimum of columns: puddles in the
/// ground's small hollows, which a lake fill finds in great numbers and which other mods' rivers cut through.
/// </summary>
/// <remarks>
/// <para><b>What is a lake here.</b> A body of water: the columns that hold water (<see cref="LakeWater"/>), joined
/// to each other through any of their eight neighbours. That is the water as it stands in the world, so a lake whose
/// level leaves a few puddles apart from its main body (where its floor rises to the surface) loses the puddles and
/// keeps the body. A body is dried by putting every one of its cells' levels back at the ground; the fill's other
/// cells are left alone.</para>
/// <para><b>Why drying bodies in each fill is enough.</b> <see cref="BoxLakes"/> takes each cell's level from the
/// highest of its seam fills, and a body of water in the result is a body of one of those fills, whole (two
/// neighbouring cells are never raised by different seams, and every lake cell's neighbours stand at least as high).
/// Drying a body in its fill can bring another fill's lower level to light under it. That level can only be the
/// box's own fill's, whose water there lies inside the dried body (a column holding no water at a level holds none
/// at a lower one), so it is a body of fewer columns still, dried in that fill as well. So the result is the water
/// without the minimum less its bodies of fewer columns, and a body crossing a seam, filled whole by that seam
/// alone, is kept or dried on both sides alike.</para>
/// <para><b>Cost.</b> One pass over the rectangle that tests the water of each cell under a lake once, and a flood
/// over each body that reads only those flags. Memory: a byte per cell and the cells of the largest body, kept from
/// one rectangle to the next.</para>
/// <para><b>Threads.</b> An instance works on one rectangle at a time.</para>
/// </remarks>
public sealed class SmallLakes
{
    /// <summary>The fewest columns a body of water keeps.</summary>
    private readonly int _minColumns;

    /// <summary>Which cells under a lake hold water.</summary>
    private readonly LakeWater _holdsWater;

    /// <summary>Per cell of the rectangle: <see cref="DryCell"/>, <see cref="WetCell"/> or <see cref="TakenCell"/> into a body
    /// already; grown to the largest rectangle.</summary>
    private byte[] _state = Array.Empty<byte>();

    /// <summary>A cell holding no water.</summary>
    private const byte DryCell = 0;

    /// <summary>A cell holding water, not yet taken into a body.</summary>
    private const byte WetCell = 1;

    /// <summary>A cell holding water, taken into a body already.</summary>
    private const byte TakenCell = 2;

    /// <summary>The cells of the body being flooded, in the order reached; grown to the largest body.</summary>
    private int[] _body = new int[256];

    /// <summary>Drops bodies of water over fewer than <paramref name="minColumns"/> columns.</summary>
    /// <param name="minColumns">The fewest columns a body of water keeps; 1 or less keeps every one.</param>
    /// <param name="holdsWater">Which cells under a lake hold water: the rule that turns levels into water.</param>
    public SmallLakes(int minColumns, LakeWater holdsWater)
    {
        _minColumns = minColumns;
        _holdsWater = holdsWater ?? throw new ArgumentNullException(nameof(holdsWater));
    }

    /// <summary>The fewest columns a body of water keeps.</summary>
    public int MinColumns => _minColumns;

    /// <summary>Bodies of water dried, over every rectangle so far.</summary>
    public long BodiesDried { get; private set; }

    /// <summary>Columns of water dried, over every rectangle so far.</summary>
    public long ColumnsDried { get; private set; }

    /// <summary>
    /// Puts the levels of every body of water over fewer than <see cref="MinColumns"/> columns back at the ground.
    /// </summary>
    /// <param name="height">The rectangle's heights, metres, row-major.</param>
    /// <param name="columns">Cells along each row.</param>
    /// <param name="rows">Rows.</param>
    /// <param name="level">The rectangle's filled levels, metres, row-major (<see cref="LakeFill"/>); the small
    /// bodies' cells are set to their heights.</param>
    /// <returns>Whether any body was dried.</returns>
    public bool Dry(ReadOnlySpan<float> height, int columns, int rows, Span<float> level)
    {
        if (_minColumns <= 1) return false;
        int cells = columns * rows;
        if (height.Length != cells || level.Length != cells) throw new ArgumentException("The arrays hold the rectangle's cells.");
        if (_state.Length < cells) _state = new byte[cells];

        // Each cell's water tested once, so the floods below only read flags
        byte[] state = _state;
        for (int cell = 0; cell < cells; cell++)
        {
            float cellLevel = level[cell], cellHeight = height[cell];
            state[cell] = cellLevel > cellHeight && _holdsWater(cellLevel, cellHeight) ? WetCell : DryCell;
        }

        bool any = false;
        for (int seed = 0; seed < cells; seed++)
        {
            if (state[seed] != WetCell) continue;
            int count = Flood(columns, rows, seed);
            if (count >= _minColumns) continue;

            for (int k = 0; k < count; k++) level[_body[k]] = height[_body[k]];
            BodiesDried++;
            ColumnsDried += count;
            any = true;
        }
        return any;
    }

    /// <summary>Takes the body of water holding <paramref name="seed"/> into <see cref="_body"/>, 8-connected; returns
    /// its columns.</summary>
    private int Flood(int columns, int rows, int seed)
    {
        byte[] state = _state;
        int count = 0;
        _body[count++] = seed;
        state[seed] = TakenCell;
        for (int head = 0; head < count; head++)
        {
            int cell = _body[head];
            int row = cell / columns, column = cell - row * columns;
            for (int r = Math.Max(0, row - 1); r <= Math.Min(rows - 1, row + 1); r++)
            for (int c = Math.Max(0, column - 1); c <= Math.Min(columns - 1, column + 1); c++)
            {
                int next = r * columns + c;
                if (state[next] != WetCell) continue;
                state[next] = TakenCell;
                if (count == _body.Length) Array.Resize(ref _body, 2 * count);
                _body[count++] = next;
            }
        }
        return count;
    }
}

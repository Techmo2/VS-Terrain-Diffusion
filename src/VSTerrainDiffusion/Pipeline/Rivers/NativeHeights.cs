using System;

namespace VSTerrainDiffusion.Pipeline.Rivers;

/// <summary>
/// The model's heights over a window of native pixels, read between pixels the way a tile is upsampled to blocks:
/// bilinearly between pixel centres, a pixel's centre lying at (row + ½, column + ½). Read at a block's centre, it
/// gives the block's height before any shaping.
/// </summary>
internal readonly struct NativeHeights
{
    /// <summary>Heights, metres, row-major.</summary>
    private readonly float[] _heights;

    /// <summary>The window: its first row and column (native pixels of the world) and its size.</summary>
    private readonly int _row0, _col0, _rows, _cols;

    /// <summary>A window of heights.</summary>
    /// <param name="heights">Heights, metres, row-major, <paramref name="rows"/> x <paramref name="cols"/>.</param>
    /// <param name="row0">The window's first native row.</param>
    /// <param name="col0">Its first native column.</param>
    /// <param name="rows">Its rows, at least 2.</param>
    /// <param name="cols">Its columns, at least 2.</param>
    public NativeHeights(float[] heights, int row0, int col0, int rows, int cols)
    {
        if (rows < 2 || cols < 2 || heights.Length < rows * cols)
            throw new ArgumentException("a window of at least 2 x 2 heights is needed", nameof(heights));
        _heights = heights;
        _row0 = row0;
        _col0 = col0;
        _rows = rows;
        _cols = cols;
    }

    /// <summary>
    /// The height at (y, x), native pixels of the world, metres; held at the window's edge pixels beyond them
    /// (callers ask for windows that hold every point they read, so it never is).
    /// </summary>
    public double At(double y, double x)
    {
        double fy = Math.Clamp(y - 0.5 - _row0, 0.0, _rows - 1.0);
        double fx = Math.Clamp(x - 0.5 - _col0, 0.0, _cols - 1.0);
        int r = Math.Min((int)fy, _rows - 2), c = Math.Min((int)fx, _cols - 2);
        double ty = fy - r, tx = fx - c;
        int at = r * _cols + c;
        double top = _heights[at] + tx * (_heights[at + 1] - _heights[at]);
        double bottom = _heights[at + _cols] + tx * (_heights[at + _cols + 1] - _heights[at + _cols]);
        return top + ty * (bottom - top);
    }
}

using VSTerrainDiffusion.Core;

namespace VSTerrainDiffusion.Pipeline;

/// <summary>
/// A raster of floats stored row-major in one array: the value at (row, column) is
/// <c>Values[row * Width + column]</c>. One allocation where an array of rows would take one per row, and one
/// array to borrow from a <see cref="Scratch"/>.
/// </summary>
/// <param name="Values">The values, row-major; at least <paramref name="Height"/> x <paramref name="Width"/>.</param>
/// <param name="Height">Rows.</param>
/// <param name="Width">Columns.</param>
public readonly record struct Grid(float[] Values, int Height, int Width)
{
    /// <summary>A zeroed grid whose values come from <paramref name="scratch"/>.</summary>
    public static Grid Create(int height, int width, Scratch scratch) => new(scratch.Floats(height * width), height, width);

    /// <summary>The value at (<paramref name="row"/>, <paramref name="column"/>), writable.</summary>
    public ref float this[int row, int column] => ref Values[row * Width + column];

    /// <summary>The grid as an array of rows, for code that still wants one (tools).</summary>
    public float[][] ToRows()
    {
        var rows = new float[Height][];
        for (int r = 0; r < Height; r++)
        {
            rows[r] = new float[Width];
            System.Array.Copy(Values, r * Width, rows[r], 0, Width);
        }
        return rows;
    }

    /// <summary>A grid holding a copy of an array of rows, all of one length.</summary>
    public static Grid FromRows(float[][] rows, Scratch scratch)
    {
        Grid grid = Create(rows.Length, rows[0].Length, scratch);
        for (int r = 0; r < rows.Length; r++) System.Array.Copy(rows[r], 0, grid.Values, r * grid.Width, grid.Width);
        return grid;
    }
}

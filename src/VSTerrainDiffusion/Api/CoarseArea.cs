using System;

namespace VSTerrainDiffusion.Api;

/// <summary>
/// A rectangle of coarse cells (<see cref="CoarseCell"/>): <see cref="Rows"/> rows from
/// <see cref="FirstRow"/> and <see cref="Columns"/> columns from <see cref="FirstColumn"/>.
/// </summary>
/// <param name="FirstRow">The first row, along Z.</param>
/// <param name="FirstColumn">The first column, along X.</param>
/// <param name="Rows">Rows in it.</param>
/// <param name="Columns">Columns in it.</param>
public readonly record struct CoarseArea(int FirstRow, int FirstColumn, int Rows, int Columns)
{
    /// <summary>The square of cells within <paramref name="radius"/> cells of one, both ways along each axis.</summary>
    /// <param name="centre">The middle cell.</param>
    /// <param name="radius">Cells either side; at least 0.</param>
    public static CoarseArea Around(CoarseCell centre, int radius)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(radius);
        return new CoarseArea(centre.Row - radius, centre.Column - radius, 2 * radius + 1, 2 * radius + 1);
    }

    /// <summary>The first cell.</summary>
    public CoarseCell First => new(FirstRow, FirstColumn);

    /// <summary>Whether it holds no cell.</summary>
    public bool IsEmpty => Rows <= 0 || Columns <= 0;

    /// <summary>Whether it holds a cell.</summary>
    /// <param name="cell">The cell.</param>
    public bool Contains(CoarseCell cell) =>
        cell.Row >= FirstRow && cell.Row < FirstRow + Rows && cell.Column >= FirstColumn && cell.Column < FirstColumn + Columns;

    /// <summary>
    /// The area with <paramref name="cells"/> more cells on every side: what sampling between cell centres
    /// (<see cref="CoarseTile.Sample"/>) anywhere in this area's cells needs, at one.
    /// </summary>
    /// <param name="cells">Cells to add on each side.</param>
    public CoarseArea Grow(int cells) => new(FirstRow - cells, FirstColumn - cells, Rows + 2 * cells, Columns + 2 * cells);
}

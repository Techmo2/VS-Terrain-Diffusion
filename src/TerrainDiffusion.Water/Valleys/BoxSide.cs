using System;

namespace TerrainDiffusion.Water.Valleys;

/// <summary>
/// The four sides of a box (one coarse cell's square of fine cells), and the steps across them.
/// </summary>
/// <remarks>
/// Sides are numbered so that <c>side ^ 1</c> is the opposite side: north (row 0) and south, west (column 0) and
/// east. Rows grow along world Z and columns along world X, as everywhere in this library.
/// </remarks>
public static class BoxSide
{
    /// <summary>The side along row 0.</summary>
    public const int North = 0;

    /// <summary>The side along the last row.</summary>
    public const int South = 1;

    /// <summary>The side along column 0.</summary>
    public const int West = 2;

    /// <summary>The side along the last column.</summary>
    public const int East = 3;

    /// <summary>Number of sides.</summary>
    public const int Count = 4;

    /// <summary>Marks "no side": a box with no way out of its own (sea by the coarse map).</summary>
    public const int None = -1;

    /// <summary>Row step to the neighbouring box across each side (backing <see cref="RowStep"/>).</summary>
    private static readonly int[] RowSteps = { -1, 1, 0, 0 };

    /// <summary>Column step to the neighbouring box across each side (backing <see cref="ColumnStep"/>).</summary>
    private static readonly int[] ColumnSteps = { 0, 0, -1, 1 };

    /// <summary>D8 code of the step straight across each side (backing <see cref="StepCode"/>).</summary>
    private static readonly sbyte[] StepCodes = { 1, 6, 3, 4 };

    /// <summary>Row step (box rows, or cell rows) across each side.</summary>
    public static ReadOnlySpan<int> RowStep => RowSteps;

    /// <summary>Column step across each side.</summary>
    public static ReadOnlySpan<int> ColumnStep => ColumnSteps;

    /// <summary>The D8 direction code (<see cref="Grid.D8"/>) of the step straight out across each side.</summary>
    public static ReadOnlySpan<sbyte> StepCode => StepCodes;

    /// <summary>The side facing <paramref name="side"/>.</summary>
    /// <param name="side">A side.</param>
    /// <returns>The opposite side.</returns>
    public static int Opposite(int side) => side ^ 1;

    /// <summary>Whether a side runs east-west (north or south), so positions along it are columns.</summary>
    /// <param name="side">A side.</param>
    /// <returns>True for north and south.</returns>
    public static bool RunsAlongColumns(int side) => side < West;

    /// <summary>The cell on a side at a position along it.</summary>
    /// <param name="side">The side.</param>
    /// <param name="position">Position along the side: the column (north, south) or the row (west, east).</param>
    /// <param name="size">Box side, cells.</param>
    /// <param name="depth">Rows into the box from the side: 0 for the edge cell itself.</param>
    /// <returns>The cell, row-major.</returns>
    public static int Cell(int side, int position, int size, int depth = 0) => side switch
    {
        North => depth * size + position,
        South => (size - 1 - depth) * size + position,
        West => position * size + depth,
        _ => position * size + size - 1 - depth,
    };

    /// <summary>The side an edge cell lies on (a corner counts to its north or south side).</summary>
    /// <param name="cell">An edge cell, row-major.</param>
    /// <param name="size">Box side, cells.</param>
    /// <returns>The side.</returns>
    public static int Of(int cell, int size)
    {
        int row = cell / size, column = cell % size;
        if (row == 0) return North;
        if (row == size - 1) return South;
        return column == 0 ? West : East;
    }

    /// <summary>How many cells in from a side a cell lies: 0 on the side itself.</summary>
    /// <param name="side">The side.</param>
    /// <param name="cell">A cell of the box, row-major.</param>
    /// <param name="size">Box side, cells.</param>
    /// <returns>Its row (north), column (west), or the count from the last row or column (south, east).</returns>
    public static int DistanceFrom(int side, int cell, int size) => side switch
    {
        North => cell / size,
        South => size - 1 - cell / size,
        West => cell % size,
        _ => size - 1 - cell % size,
    };

    /// <summary>An edge cell's position along the side it lies on (<see cref="Of"/>).</summary>
    /// <param name="cell">An edge cell, row-major.</param>
    /// <param name="size">Box side, cells.</param>
    /// <returns>Its column on the north and south sides, its row on the west and east.</returns>
    public static int PositionOf(int cell, int size) =>
        RunsAlongColumns(Of(cell, size)) ? cell % size : cell / size;
}

/// <summary>Names a box by its coarse cell: row along world Z, column along world X.</summary>
/// <param name="Row">Coarse row.</param>
/// <param name="Column">Coarse column.</param>
public readonly record struct BoxCoord(int Row, int Column)
{
    /// <summary>The box across one side of this one.</summary>
    /// <param name="side">The side (<see cref="BoxSide"/>).</param>
    /// <returns>The neighbour.</returns>
    public BoxCoord Neighbour(int side) => new(Row + BoxSide.RowStep[side], Column + BoxSide.ColumnStep[side]);

    /// <summary>Steps between two boxes, counting rows and columns (the "city block" distance).</summary>
    /// <param name="other">The other box.</param>
    /// <returns>The distance, boxes.</returns>
    public int DistanceTo(BoxCoord other) => Math.Abs(Row - other.Row) + Math.Abs(Column - other.Column);
}

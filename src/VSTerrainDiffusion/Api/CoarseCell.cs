namespace VSTerrainDiffusion.Api;

/// <summary>
/// One cell of the coarse map: the model's first stage, whose cells are 7.68 km of terrain across (512
/// blocks at the default scale; <see cref="WorldGrid.CoarseCellBlocks"/>). Rows run along Z and columns
/// along X; <see cref="WorldGrid"/> converts between cells and blocks.
/// </summary>
/// <param name="Row">The cell's row, along Z.</param>
/// <param name="Column">The cell's column, along X.</param>
public readonly record struct CoarseCell(int Row, int Column);

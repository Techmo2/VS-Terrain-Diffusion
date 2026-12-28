using System;
using VSTerrainDiffusion.Tensors;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// The coarse model's sea: where the coarse elevation, blended between the cell centres around a point, is
/// below sea level. The same test as <see cref="TerrainDiffusionProvider.IsCoarseSea"/>, read in bulk. This
/// is the sea the base model's coast follows, so in worlds that pin it
/// (<see cref="Core.DiffusionWorldSettings.ModelSea"/>), and wherever streams are drawn into the model, it is
/// the one sea every river ends at: Watersheds drains its streams to it (<see cref="CoarseSeaOceanLayer"/>),
/// and Rivers routes to it as it always has (<see cref="TerrainDiffusionProvider.IsCoarseSea"/>).
/// </summary>
/// <remarks>
/// <para><b>Why not the ocean map.</b> The world's ocean map has a pixel every 32 blocks, and the coarse
/// model is conditioned on it, but only at its own 7.68 km cells: within a cell the coast is the base
/// model's. Measured in the game on 2026-12-19 (seed 424242, land cover 0.5, a 1,536-block square on a
/// coast), the model's coast lay a median 614 blocks from the ocean map's (90th percentile 1,103), and 128
/// from this sea's (90th percentile 590, most of it a Rivers channel the model laid at sea level, as Rivers'
/// water is). Watersheds drained to the ocean map, so its streams ended on dry land short of the model's
/// shore, or ran on into the model's sea.</para>
///
/// <para><b>Neither sea is drawn for the model.</b> The river base models have a sea channel, and drawing
/// the ocean map into it was tried the same day: `riveraware-fp16` deepened the sea where it was drawn
/// (6.7 blocks on average) but hardly moved its shore. Of the drawn sea it had left as land, 9 % became
/// sea, and on the land side of the drawn coast it made more sea, not less. Its river convolution's sea
/// weights are a fifth of its stream weights; its notes say "sea detection never moved". Drawing this sea
/// instead, with no stream drawn on it, did harm: a channel Rivers runs on past this coast, no longer
/// drawn, was left to Rivers' valley to cut 15 blocks and more into the land the model made there, with a
/// 10-block step in the model's ground where the drawing stopped. What works is drawing rivers on over
/// it at its seabed (<see cref="SeabedLevels"/>, which reads this class in every world).</para>
///
/// <para><b>Coordinates.</b> A coarse coordinate counts cells, with cell (i, j)'s centre at (i, j): a
/// native pixel p's centre is at (p + 0.5) / cell - 0.5, as <see cref="TerrainDiffusionProvider.IsCoarseSea"/>
/// reads a block's. Each read fetches the cells it spans once, so a grid of points costs one coarse slice
/// and a bilinear blend per point.</para>
///
/// <para>Thread safe, and never waits on the inference device: the coarse stage has a lock of its own
/// (<see cref="TerrainDiffusionProvider.CoarseSlice"/>), which is what lets Watersheds' worker threads ask
/// it while a tile waits on them.</para>
/// </remarks>
public sealed class CoarseSea
{
    /// <summary>Below this blend weight a cell has no coarse value; read as 0, as the provider does.</summary>
    private const float NoWeight = 1e-6f;

    /// <summary>The coarse map over cells [i0, i1) x [j0, j1): its channels, then the blend weight last.</summary>
    private readonly Func<int, int, int, int, FloatTensor> _coarseSlice;

    /// <summary>Native pixels along a coarse cell's side.</summary>
    private readonly int _cellPixels;

    /// <summary>The coarse model's sea.</summary>
    /// <param name="coarseSlice">The coarse map over a range of cells (<see cref="TerrainDiffusionProvider.CoarseSlice"/>).</param>
    /// <param name="cellPixels">Native pixels along a coarse cell's side.</param>
    public CoarseSea(Func<int, int, int, int, FloatTensor> coarseSlice, int cellPixels)
    {
        _coarseSlice = coarseSlice ?? throw new ArgumentNullException(nameof(coarseSlice));
        _cellPixels = cellPixels > 0 ? cellPixels : throw new ArgumentOutOfRangeException(nameof(cellPixels));
    }

    /// <summary>Native pixels along a coarse cell's side.</summary>
    public int CellPixels => _cellPixels;

    /// <summary>
    /// The coarse elevation over a regular grid of points, in the model's signed-square-root metres (below 0
    /// is sea), blended bilinearly between the cell centres around each.
    /// </summary>
    /// <param name="firstI">The first row's coarse coordinate.</param>
    /// <param name="firstJ">The first column's coarse coordinate.</param>
    /// <param name="step">Coarse cells between neighbouring points, along both axes.</param>
    /// <param name="rows">Rows of points.</param>
    /// <param name="columns">Columns of points.</param>
    /// <returns>rows * columns values, row-major.</returns>
    public float[] ElevationRoots(double firstI, double firstJ, double step, int rows, int columns)
    {
        var rowCoordinates = new double[rows];
        var columnCoordinates = new double[columns];
        for (int k = 0; k < rows; k++) rowCoordinates[k] = firstI + step * k;
        for (int k = 0; k < columns; k++) columnCoordinates[k] = firstJ + step * k;
        var roots = new float[rows * columns];
        ElevationRoots(rowCoordinates, columnCoordinates, roots);
        return roots;
    }

    /// <summary>
    /// The coarse elevation over a grid of points given by their coordinates along each axis, in the model's
    /// signed-square-root metres (below 0 is sea), blended bilinearly between the cell centres around each.
    /// </summary>
    /// <remarks>
    /// A point's value depends on its own two coordinates alone, never on the grid it is read in, so a caller
    /// that works each coordinate out from the point itself (as <see cref="OpenSea"/> does, from its block) gets
    /// the same answer for a point whichever grid holds it.
    /// </remarks>
    /// <param name="rowCoordinates">Each row's coarse coordinate, ascending.</param>
    /// <param name="columnCoordinates">Each column's coarse coordinate, ascending.</param>
    /// <param name="roots">Receives rows * columns values, row-major.</param>
    public void ElevationRoots(ReadOnlySpan<double> rowCoordinates, ReadOnlySpan<double> columnCoordinates,
                               Span<float> roots)
    {
        int rows = rowCoordinates.Length, columns = columnCoordinates.Length;
        if (roots.Length < rows * columns) throw new ArgumentException("Too few values for the grid.", nameof(roots));

        // Every point's cell and the one after it, along each axis.
        AxisCells(rowCoordinates, out int cellI0, out int[] rowCells, out float[] rowFractions);
        AxisCells(columnCoordinates, out int cellJ0, out int[] columnCells, out float[] columnFractions);
        int sliceRows = rowCells[rows - 1] + 2, sliceColumns = columnCells[columns - 1] + 2;

        float[] cells = CellElevations(cellI0, cellJ0, sliceRows, sliceColumns);
        for (int r = 0; r < rows; r++)
        {
            int above = rowCells[r] * sliceColumns, below = above + sliceColumns;
            float fi = rowFractions[r];
            int offset = r * columns;
            for (int c = 0; c < columns; c++)
            {
                int left = columnCells[c];
                float fj = columnFractions[c];
                float top = cells[above + left] + fj * (cells[above + left + 1] - cells[above + left]);
                float bottom = cells[below + left] + fj * (cells[below + left + 1] - cells[below + left]);
                roots[offset + c] = top + fi * (bottom - top);
            }
        }
    }

    /// <summary>
    /// Along one axis: the first cell read, and per point its cell (counted from that first) and how far
    /// towards the next it lies.
    /// </summary>
    private static void AxisCells(ReadOnlySpan<double> coordinates, out int firstCell, out int[] cells,
                                  out float[] fractions)
    {
        int count = coordinates.Length;
        firstCell = (int)Math.Floor(coordinates[0]);
        cells = new int[count];
        fractions = new float[count];
        for (int k = 0; k < count; k++)
        {
            double coordinate = coordinates[k];
            int cell = (int)Math.Floor(coordinate);
            cells[k] = cell - firstCell;
            fractions[k] = (float)(coordinate - cell);
        }
    }

    /// <summary>Each cell's elevation: its blended sum over its blend weight, row-major.</summary>
    private float[] CellElevations(int i0, int j0, int rows, int columns)
    {
        FloatTensor slice = _coarseSlice(i0, j0, i0 + rows, j0 + columns);
        int plane = rows * columns;
        int weightOffset = (slice.Shape[0] - 1) * plane;
        float[] data = slice.Data;
        var cells = new float[plane];
        for (int k = 0; k < plane; k++)
        {
            float weight = data[weightOffset + k];
            cells[k] = weight > NoWeight ? data[k] / weight : 0f;
        }
        return cells;
    }
}

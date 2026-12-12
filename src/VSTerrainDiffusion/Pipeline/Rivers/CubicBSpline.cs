using System;

namespace VSTerrainDiffusion.Pipeline.Rivers;

/// <summary>
/// Cubic B-spline interpolation of a grid of values, computed as
/// <c>scipy.ndimage.map_coordinates(values, coordinates, order=3, mode='nearest')</c> computes it, so
/// the mod's ports of terrain-diffusion's interpolated maps (<see cref="CoarseRoutingTerrain"/>)
/// agree with the Python to rounding.
///
/// <b>Prefiltering.</b> A cubic B-spline only passes through the grid's values if it is built on
/// coefficients rather than on the values themselves. scipy finds them with the recursive filter of
/// Unser, Aldroubi and Eden (1991): a gain of 6, then one causal and one anticausal first-order
/// filter with the pole sqrt(3) - 2, along each axis in turn. For mode 'nearest' scipy first pads
/// the grid with <see cref="Pad"/> copies of its edge values on every side and filters that with
/// reflecting boundaries (<c>_prepad_for_spline_filter</c>, scipy 1.6 on), which this repeats.
///
/// <b>Evaluation.</b> A value at a fractional grid position is the sum of 4 x 4 coefficients around
/// it, weighted by the cubic B-spline's four pieces along each axis (scipy's
/// <c>get_spline_interpolation_weights</c>). This sums them one axis at a time, scipy all sixteen at
/// once, so the two differ by rounding only (about 1e-16 of the value).
///
/// The filter reaches across the whole grid, decaying by |pole| = 0.268 per cell, so a value depends
/// on which grid it was interpolated from by about 0.268^d of the grid's values d cells beyond the
/// nearer edge. Ports read the same grid the Python reads.
/// </summary>
public sealed class CubicBSpline
{
    /// <summary>Edge values scipy pads the grid with before filtering, for mode 'nearest'.</summary>
    private const int Pad = 12;

    /// <summary>The pole of the cubic B-spline's recursive prefilter.</summary>
    private static readonly double Pole = Math.Sqrt(3.0) - 2.0;

    /// <summary>The spline's coefficients over the padded grid, row-major.</summary>
    private readonly double[] _coefficients;

    /// <summary>The padded grid's rows.</summary>
    private readonly int _rows;

    /// <summary>The padded grid's columns.</summary>
    private readonly int _cols;

    /// <summary>The spline through a grid of values.</summary>
    /// <param name="values">The grid, row-major.</param>
    /// <param name="rows">Its rows.</param>
    /// <param name="cols">Its columns.</param>
    /// <exception cref="ArgumentException">The grid is empty or not rows x cols.</exception>
    public CubicBSpline(double[] values, int rows, int cols)
    {
        if (rows < 1 || cols < 1 || values.Length != rows * cols)
            throw new ArgumentException($"A grid of {rows} x {cols} values was expected, not {values.Length}");

        _rows = rows + 2 * Pad;
        _cols = cols + 2 * Pad;
        _coefficients = new double[_rows * _cols];

        // Pad with the edge values (numpy's 'edge' mode).
        for (int r = 0; r < _rows; r++)
        {
            int source = Math.Clamp(r - Pad, 0, rows - 1) * cols;
            for (int c = 0; c < _cols; c++)
                _coefficients[r * _cols + c] = values[source + Math.Clamp(c - Pad, 0, cols - 1)];
        }

        // Filter down every column, then along every row: scipy's spline_filter, axis 0 then axis 1.
        var line = new double[_rows];
        for (int c = 0; c < _cols; c++)
        {
            for (int r = 0; r < _rows; r++) line[r] = _coefficients[r * _cols + c];
            Filter(line, _rows);
            for (int r = 0; r < _rows; r++) _coefficients[r * _cols + c] = line[r];
        }
        for (int r = 0; r < _rows; r++) Filter(_coefficients.AsSpan(r * _cols, _cols), _cols);
    }

    /// <summary>
    /// The spline over the grid of positions <paramref name="ys"/> x <paramref name="xs"/> (rows and
    /// columns of the unpadded grid, fractional, within it): what scipy's <c>map_coordinates</c>
    /// gives for their meshgrid, row-major. Computed one axis at a time: across the coefficient rows
    /// the positions read, then down them.
    /// </summary>
    /// <param name="ys">Row positions.</param>
    /// <param name="xs">Column positions.</param>
    /// <returns>ys.Length x xs.Length values.</returns>
    public double[] Resample(double[] ys, double[] xs)
    {
        int rows = ys.Length, cols = xs.Length;
        var colFirst = new int[cols];
        var colWeights = new double[4 * cols];
        for (int c = 0; c < cols; c++)
        {
            Weights(xs[c] + Pad, out colFirst[c], out colWeights[4 * c], out colWeights[4 * c + 1],
                    out colWeights[4 * c + 2], out colWeights[4 * c + 3]);
        }
        var rowFirst = new int[rows];
        var rowWeights = new double[4 * rows];
        int lowest = int.MaxValue, highest = int.MinValue;
        for (int r = 0; r < rows; r++)
        {
            Weights(ys[r] + Pad, out rowFirst[r], out rowWeights[4 * r], out rowWeights[4 * r + 1],
                    out rowWeights[4 * r + 2], out rowWeights[4 * r + 3]);
            lowest = Math.Min(lowest, rowFirst[r]);
            highest = Math.Max(highest, rowFirst[r] + 3);
        }
        if (rows == 0 || cols == 0) return new double[rows * cols];

        // Across: every coefficient row the positions read, at every column position. A position
        // beyond the padded grid reads its outermost coefficients (never, for positions within the grid).
        int span = highest - lowest + 1;
        var across = new double[span * cols];
        for (int a = 0; a < span; a++)
        {
            int offset = Math.Clamp(lowest + a, 0, _rows - 1) * _cols;
            for (int c = 0; c < cols; c++)
            {
                int first = colFirst[c];
                double sum = 0.0;
                for (int k = 0; k < 4; k++)
                    sum += colWeights[4 * c + k] * _coefficients[offset + Math.Clamp(first + k, 0, _cols - 1)];
                across[a * cols + c] = sum;
            }
        }

        // Down: each row position from the four rows around it.
        var output = new double[rows * cols];
        for (int r = 0; r < rows; r++)
        {
            int a0 = (rowFirst[r] - lowest) * cols;
            double w0 = rowWeights[4 * r], w1 = rowWeights[4 * r + 1], w2 = rowWeights[4 * r + 2], w3 = rowWeights[4 * r + 3];
            for (int c = 0; c < cols; c++)
            {
                output[r * cols + c] = w0 * across[a0 + c] + w1 * across[a0 + cols + c] +
                                       w2 * across[a0 + 2 * cols + c] + w3 * across[a0 + 3 * cols + c];
            }
        }
        return output;
    }

    /// <summary>
    /// The first of the four coefficients a padded coordinate reads, and their weights: the cubic
    /// B-spline's pieces at the coordinate's offset from its knot.
    /// </summary>
    private static void Weights(double coordinate, out int first, out double w0, out double w1, out double w2,
                                out double w3)
    {
        double knot = Math.Floor(coordinate);
        first = (int)knot - 1;
        double y = coordinate - knot, z = 1.0 - y;
        w0 = z * z * z / 6.0;
        w1 = (y * y * (y - 2.0) * 3.0 + 4.0) / 6.0;
        w2 = (z * z * (z - 2.0) * 3.0 + 4.0) / 6.0;
        w3 = y * y * y / 6.0;
    }

    /// <summary>
    /// Turns one line of values into the cubic B-spline's coefficients in place, with reflecting
    /// boundaries (scipy's <c>apply_filter</c> for mode 'nearest').
    /// </summary>
    private static void Filter(Span<double> line, int n)
    {
        if (n == 1) return;
        double z = Pole;
        double gain = (1.0 - z) * (1.0 - 1.0 / z);
        for (int i = 0; i < n; i++) line[i] *= gain;

        // The causal filter's first value, as if the line went on mirrored beyond both ends.
        double zN = Math.Pow(z, n), zI = z, first = line[0];
        line[0] += zN * line[n - 1];
        for (int i = 1; i < n; i++)
        {
            line[0] += zI * (line[i] + zN * line[n - 1 - i]);
            zI *= z;
        }
        line[0] *= z / (1.0 - zN * zN);
        line[0] += first;
        for (int i = 1; i < n; i++) line[i] += z * line[i - 1];

        // The anticausal filter, from its last value.
        line[n - 1] *= z / (z - 1.0);
        for (int i = n - 2; i >= 0; i--) line[i] = z * (line[i + 1] - line[i]);
    }
}

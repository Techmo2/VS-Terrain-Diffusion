using System;
using System.Collections.Generic;
using TerrainDiffusion.Water.Grid;
using TerrainDiffusion.Water.Meander;

namespace TerrainDiffusion.Water.Channels;

/// <summary>
/// Bends one stretch of a trunk river between two fixed cells: the stretch's own course, smoothed, swung from side
/// to side by a sine of its own phase, as far as its valley allows, and laid back onto the grid.
/// </summary>
/// <remarks>
/// <para><b>Shape.</b> The centreline is the stretch's cells averaged along it (over an eighth of the wavelength),
/// pinned at both ends. Each point moves square to the centreline by <c>e(s) · A · sin(φ₀ + 2π s / L)</c>: L the
/// wavelength for the river's drainage area, A the amplitude that makes a sine of that wavelength as long as the
/// sinuosity asks, and <c>e</c> rising from 0 to 1 over half a wavelength from each end, so the stretch still runs
/// through its fixed cells. φ₀ comes from the stretch's first cell and the seed, so each river bends on its own.</para>
/// <para><b>Valley.</b> A bend stops where the ground rises more than
/// <see cref="TrunkMeanderSettings.ReliefMetres"/> above the valley floor on that side: rivers swing widely on
/// open floodplains and little in narrow valleys.</para>
/// <para><b>Grid.</b> The swung line is walked in half-cell steps, each new cell joined to the last by single
/// steps (8-connected), and any loop it makes is cut out.</para>
/// </remarks>
internal static class TrunkMeander
{
    /// <summary>
    /// The bent course of a stretch, from its first to its last cell, or null where it is too short to bend.
    /// </summary>
    /// <param name="cells">The stretch's cells, row-major box indices, each a step from the last.</param>
    /// <param name="request">The box.</param>
    /// <param name="settings">The bends.</param>
    /// <param name="area">The river's drainage area along the stretch, cells (its wavelength).</param>
    /// <returns>The new cells (same ends), or null.</returns>
    public static List<int>? Bend(IReadOnlyList<int> cells, TrunkRequest request, TrunkMeanderSettings settings,
                                  double area)
    {
        int size = request.Size, count = cells.Count;
        double wavelength = settings.WavelengthCells(area);
        double amplitude = AmplitudeFor(settings.Sinuosity) * wavelength / (2.0 * Math.PI);
        if (count < 8 || !(wavelength >= 4.0) || !(amplitude >= 1.0))
        {
            return null;
        }

        // The stretch's points and the distance along it
        var x = new double[count];
        var y = new double[count];
        var along = new double[count];
        for (int k = 0; k < count; k++)
        {
            x[k] = cells[k] % size;
            y[k] = cells[k] / size;
            if (k > 0)
            {
                along[k] = along[k - 1] + Math.Sqrt(Square(x[k] - x[k - 1]) + Square(y[k] - y[k - 1]));
            }
        }
        double length = along[count - 1];
        if (length < wavelength)
        {
            return null;                                   // too short for a whole bend
        }

        // The centreline: averaged along the stretch, the window shrinking to nothing at the ends
        int window = Math.Clamp((int)(wavelength / 8.0), 2, 64);
        var cx = new double[count];
        var cy = new double[count];
        for (int k = 0; k < count; k++)
        {
            int w = Math.Min(window, Math.Min(k, count - 1 - k));
            double sx = 0.0, sy = 0.0;
            for (int j = k - w; j <= k + w; j++)
            {
                sx += x[j];
                sy += y[j];
            }
            cx[k] = sx / (2 * w + 1);
            cy[k] = sy / (2 * w + 1);
        }

        // Each point's swing, held in by the valley on either side
        uint seed = settings.Seed;
        long worldRow = request.OriginRow + cells[0] / size, worldColumn = request.OriginColumn + cells[0] % size;
        double phase0 = 2.0 * Math.PI * CellHash.UnitInterval(worldRow, worldColumn, seed ^ 0x5EED_7A1Bu);
        float[] heights = request.Heights;
        var offset = new double[count];
        var normalX = new double[count];
        var normalY = new double[count];
        int reach = (int)Math.Ceiling(amplitude);
        for (int k = 0; k < count; k++)
        {
            int before = Math.Max(0, k - 2), after = Math.Min(count - 1, k + 2);
            double tx = cx[after] - cx[before], ty = cy[after] - cy[before];
            double norm = Math.Sqrt(tx * tx + ty * ty);
            if (!(norm > 0.0))
            {
                continue;
            }
            normalX[k] = -ty / norm;
            normalY[k] = tx / norm;
            double ramp = Math.Min(along[k], length - along[k]) / (0.5 * wavelength);
            double envelope = ramp >= 1.0 ? 1.0 : ramp * ramp * (3.0 - 2.0 * ramp);
            double swing = envelope * amplitude * Math.Sin(phase0 + 2.0 * Math.PI * along[k] / wavelength);
            float floor = heights[cells[k]];
            double limit = Room(heights, size, cx[k], cy[k], normalX[k], normalY[k], Math.Sign(swing), reach,
                                floor + (float)settings.ReliefMetres);
            offset[k] = Math.Sign(swing) * Math.Min(Math.Abs(swing), limit);
        }
        Smooth(offset, window);

        // The swung line, laid onto the grid
        var bent = new List<int>(count * 2);
        var index = new Dictionary<int, int>();
        Append(bent, index, cells[0], size);
        for (int k = 1; k < count; k++)
        {
            double px = cx[k] + offset[k] * normalX[k], py = cy[k] + offset[k] * normalY[k];
            double qx = cx[k - 1] + offset[k - 1] * normalX[k - 1], qy = cy[k - 1] + offset[k - 1] * normalY[k - 1];
            int steps = Math.Max(1, (int)Math.Ceiling(2.0 * Math.Sqrt(Square(px - qx) + Square(py - qy))));
            for (int s = 1; s <= steps; s++)
            {
                double t = s / (double)steps;
                int column = Math.Clamp((int)Math.Round(qx + t * (px - qx)), 0, size - 1);
                int row = Math.Clamp((int)Math.Round(qy + t * (py - qy)), 0, size - 1);
                Append(bent, index, row * size + column, size);
            }
        }
        Append(bent, index, cells[count - 1], size);
        return bent;
    }

    /// <summary>
    /// The swing amplitude, as a share of the wavelength over 2π (<c>a = 2πA / L</c>), at which a sine is
    /// <paramref name="sinuosity"/> times as long as its wavelength: the arc length of <c>a sin t</c> over a
    /// period, solved by bisection.
    /// </summary>
    public static double AmplitudeFor(double sinuosity)
    {
        if (!(sinuosity > 1.0))
        {
            return 0.0;
        }
        double low = 0.0, high = 4.0 * sinuosity;
        for (int i = 0; i < 50; i++)
        {
            double mid = 0.5 * (low + high);
            if (SineSinuosity(mid) < sinuosity)
            {
                low = mid;
            }
            else
            {
                high = mid;
            }
        }
        return 0.5 * (low + high);
    }

    /// <summary>How many times longer than its wavelength a sine of amplitude <c>a · L / 2π</c> is:
    /// <c>(1/2π) ∫ √(1 + a² cos² t) dt</c> over a period (midpoint rule).</summary>
    private static double SineSinuosity(double a)
    {
        const int samples = 256;
        double sum = 0.0;
        for (int i = 0; i < samples; i++)
        {
            double c = Math.Cos(2.0 * Math.PI * (i + 0.5) / samples);
            sum += Math.Sqrt(1.0 + a * a * c * c);
        }
        return sum / samples;
    }

    /// <summary>How far, up to <paramref name="reach"/> cells, a point may move along ±normal before the ground
    /// rises above <paramref name="ceiling"/> or the box ends.</summary>
    private static double Room(float[] heights, int size, double x, double y, double nx, double ny, int side, int reach,
                               float ceiling)
    {
        if (side == 0)
        {
            return 0.0;
        }
        for (int d = 1; d <= reach; d++)
        {
            int column = (int)Math.Round(x + side * d * nx), row = (int)Math.Round(y + side * d * ny);
            if ((uint)row >= (uint)size || (uint)column >= (uint)size || heights[row * size + column] > ceiling)
            {
                return d - 1;
            }
        }
        return reach;
    }

    /// <summary>Averages values along a line over ±<paramref name="window"/>, the window shrinking at the ends so
    /// they stay put.</summary>
    private static void Smooth(double[] values, int window)
    {
        var copy = (double[])values.Clone();
        int count = values.Length;
        for (int k = 0; k < count; k++)
        {
            int w = Math.Min(window, Math.Min(k, count - 1 - k));
            double sum = 0.0;
            for (int j = k - w; j <= k + w; j++)
            {
                sum += copy[j];
            }
            values[k] = sum / (2 * w + 1);
        }
    }

    /// <summary>
    /// Appends a cell to a course: joined to the last by single steps if it is not beside it, and cutting out the
    /// loop if the course has been there before.
    /// </summary>
    private static void Append(List<int> course, Dictionary<int, int> index, int cell, int size)
    {
        if (course.Count == 0)
        {
            course.Add(cell);
            index[cell] = 0;
            return;
        }
        int last = course[^1];
        if (last == cell)
        {
            return;
        }
        int row = last / size, column = last % size, targetRow = cell / size, targetColumn = cell % size;
        while (Math.Max(Math.Abs(targetRow - row), Math.Abs(targetColumn - column)) > 1)
        {
            row += Math.Sign(targetRow - row);
            column += Math.Sign(targetColumn - column);
            Add(course, index, row * size + column);
        }
        Add(course, index, cell);
    }

    /// <summary>Adds a cell beside the last, cutting the loop back to its earlier visit if any.</summary>
    private static void Add(List<int> course, Dictionary<int, int> index, int cell)
    {
        if (index.TryGetValue(cell, out int earlier))
        {
            for (int k = course.Count - 1; k > earlier; k--)
            {
                index.Remove(course[k]);
            }
            course.RemoveRange(earlier + 1, course.Count - earlier - 1);
            return;
        }
        index[cell] = course.Count;
        course.Add(cell);
    }

    /// <summary>x².</summary>
    private static double Square(double value) => value * value;
}

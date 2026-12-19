using System;
using System.Globalization;
using VSTerrainDiffusion.Tensors;
using static VSTerrainDiffusion.Core.IntMath;

namespace VSTerrainDiffusion.Pipeline.Rivers;

/// <summary>
/// The ground Watersheds' streams are routed over (<see cref="WorldGen.RoutingSurface"/>): the coarse map,
/// made rough enough to drain like terrain. A port of terrain-diffusion's <c>inference/stream_field.py</c> (<c>CoarseElevation</c>),
/// computed the same way, to rounding.
///
/// <b>Why rough.</b> The coarse map holds, per 7.7 km cell, the mean elevation and its fifth
/// percentile. Its mean, interpolated to the ~90 m routing grid, is far too smooth to route: water
/// runs straight down its slopes in parallel lines, and the adapter carves them as straight trenches
/// (lab, 2026-12-05). So fractal noise is added, as rough as the cell says its terrain is.
///
/// <b>The surface</b>, per routing cell:
/// <list type="bullet">
/// <item>the coarse mean, interpolated by a cubic B-spline (<see cref="CubicBSpline"/>) between the
/// cells' centres;</item>
/// <item>plus <see cref="Roughness"/> x sigma x unit noise, where sigma is the cell's spread
/// (mean - p5) / 1.645 (the standard deviation of a normal distribution with that fifth percentile),
/// interpolated linearly, and at least <see cref="MinSigmaMetres"/>;</item>
/// <item>the noise: <see cref="Octaves"/> octaves of lattice noise (the world's tile-seeded Gaussian
/// noise, <see cref="GaussianNoisePatch"/>, at lattice points 4 routing cells apart for the finest
/// octave, twice that for each next), each interpolated by a cubic B-spline, with amplitudes rising
/// as wavelength^<see cref="Hurst"/> (fractional Brownian terrain), scaled to unit variance in all.</item>
/// </list>
/// Each routing cell's value is given to all its native pixels, as the lab does.
///
/// <b>Hurst 0.5</b> (lab, 2026-12-05, seed 7): at 0.8 the fine octaves are too weak, and rivers run
/// in long straight lines down the coarse slopes; at 0.3 the surface is pitted and rivers zigzag; 0.5
/// drains in branching networks.
///
/// The surface at a pixel depends slightly (by 0.268 per coarse cell, through the splines'
/// prefilters) on the window asked for, exactly as in the lab, so a window is always read with the
/// lab's margins: 2 coarse cells, and 1 lattice point before and 3 after.
/// </summary>
public sealed class CoarseRoutingTerrain
{
    /// <summary>How rough the noise is, as a multiple of each coarse cell's own relief (the lab's default).</summary>
    public const double Roughness = 1.0;

    /// <summary>How the noise's amplitude grows with its wavelength (fractional Brownian terrain).</summary>
    public const double Hurst = 0.5;

    /// <summary>The least noise, metres, so flat cells still drain in networks.</summary>
    public const double MinSigmaMetres = 5.0;

    /// <summary>
    /// The routing grid's cell, metres: Hydrography90m's 3 arc-seconds (MERIT Hydro's nominal 90 m), the grid
    /// the river models learned their rivers on.
    /// </summary>
    public const double HydroCellM = 90.0;

    /// <summary>Native pixels per routing cell: 3 at 30 m, 1 at 90 m.</summary>
    /// <param name="nativeM">The world's native pixel size, metres.</param>
    public static int HydroFactor(double nativeM) =>
        Math.Max(1, (int)Math.Round(HydroCellM / nativeM, MidpointRounding.ToEven));

    /// <summary>Octaves of noise, from 4 routing cells (360 m at 30 m) to 32 times that.</summary>
    public const int Octaves = 6;

    /// <summary>Separates the noise's seeds from the world's other noise; octave k uses this plus k.</summary>
    public const ulong SeedOffset = 7919;

    /// <summary>The standard normal distribution's fifth percentile below its mean, in standard deviations.</summary>
    private const double P5Deviations = 1.645;

    /// <summary>Lattice points per routing cell side at the finest octave.</summary>
    private const int FinestLatticeCells = 4;

    /// <summary>Coarse cells read beyond the window on every side.</summary>
    private const int CoarseMargin = 2;

    /// <summary>Tile side of the noise lattice's seeding.</summary>
    private const int LatticeTile = 64;

    /// <summary>These settings, for the tile database's fingerprint (through <see cref="WorldGen.RoutingSurface"/>).</summary>
    public static string Identity => string.Create(CultureInfo.InvariantCulture,
        $"coarse(rough{Roughness:R},H{Hurst:R},sigma{MinSigmaMetres:R},octaves{Octaves},seed+{SeedOffset})");

    /// <summary>
    /// The coarse map over cells [ci0, ci1) x [cj0, cj1): its channels each multiplied by the blend
    /// weight, then the weight (<see cref="WorldPipeline.GetCoarseSlice"/>).
    /// </summary>
    public delegate FloatTensor CoarseSlice(int ci0, int cj0, int ci1, int cj1);

    /// <summary>Reads the coarse map.</summary>
    private readonly CoarseSlice _coarse;

    /// <summary>The coarse map's blend weight channel.</summary>
    private readonly int _weightChannel;

    /// <summary>The world's seed, read on every window: a world can change its seed.</summary>
    private readonly Func<ulong> _seed;

    /// <summary>Native pixels per routing cell.</summary>
    private readonly int _f;

    /// <summary>Native pixels per coarse cell.</summary>
    private readonly int _coarseCell;

    /// <summary>Each octave's amplitude, finest first; their squares sum to 1.</summary>
    private readonly double[] _amplitudes;

    /// <summary>The roughened coarse map of a world.</summary>
    /// <param name="coarse">Reads the coarse map.</param>
    /// <param name="weightChannel">The coarse map's blend weight channel.</param>
    /// <param name="seed">The world's seed.</param>
    /// <param name="nativeM">The world's native pixel size, metres.</param>
    /// <param name="coarseCellPixels">Native pixels per coarse cell (256: 32 latent pixels of 8).</param>
    public CoarseRoutingTerrain(CoarseSlice coarse, int weightChannel, Func<ulong> seed, double nativeM,
                                int coarseCellPixels)
    {
        _coarse = coarse;
        _weightChannel = weightChannel;
        _seed = seed;
        _f = HydroFactor(nativeM);
        _coarseCell = coarseCellPixels;

        _amplitudes = new double[Octaves];
        double squares = 0.0;
        for (int k = 0; k < Octaves; k++)
        {
            _amplitudes[k] = Math.Pow(Math.Pow(2.0, k), Hurst);
            squares += _amplitudes[k] * _amplitudes[k];
        }
        double norm = Math.Sqrt(squares);
        for (int k = 0; k < Octaves; k++) _amplitudes[k] /= norm;
    }

    /// <summary>The surface's elevation over native pixels [i0, i1) x [j0, j1), metres, row-major.</summary>
    public float[] Window(int i0, int j0, int i1, int j1)
    {
        int f = _f, c = _coarseCell;
        int rows = CeilDiv(i1 - i0, f), cols = CeilDiv(j1 - j0, f);

        // The coarse cells under the window and two more on every side. Cell ci's value sits at
        // native position (ci + 0.5) * c, as the pipeline samples the coarse map elsewhere.
        int ci0 = FloorDiv(i0, c) - CoarseMargin, cj0 = FloorDiv(j0, c) - CoarseMargin;
        int ci1 = CeilDiv(i1, c) + CoarseMargin, cj1 = CeilDiv(j1, c) + CoarseMargin;
        CoarseCells(ci0, cj0, ci1, cj1, out double[] mean, out double[] sigma);
        int coarseRows = ci1 - ci0, coarseCols = cj1 - cj0;

        double[] u = CellCentres(i0, rows, c, ci0, 0.5), v = CellCentres(j0, cols, c, cj0, 0.5);
        double[] smooth = new CubicBSpline(mean, coarseRows, coarseCols).Resample(u, v);
        double[] spread = Bilinear(sigma, coarseRows, coarseCols, u, v);
        double[] noise = Noise(i0, j0, rows, cols);

        // Back on the native grid, each routing cell's value over its f x f pixels.
        int h = i1 - i0, w = j1 - j0;
        var elevation = new float[h * w];
        var cellElevation = new float[rows * cols];
        for (int k = 0; k < cellElevation.Length; k++)
        {
            double sigmaHere = Math.Max(spread[k], MinSigmaMetres);
            cellElevation[k] = (float)(smooth[k] + Roughness * sigmaHere * noise[k]);
        }
        for (int y = 0; y < h; y++)
        {
            int cellRow = y / f * cols;
            for (int x = 0; x < w; x++)
            {
                elevation[y * w + x] = cellElevation[cellRow + x / f];
            }
        }
        return elevation;
    }

    /// <summary>
    /// The mean elevation and the relief's standard deviation, metres, of coarse cells
    /// [ci0, ci1) x [cj0, cj1). The map holds signed square roots of metres, times the blend weight.
    /// </summary>
    private void CoarseCells(int ci0, int cj0, int ci1, int cj1, out double[] mean, out double[] sigma)
    {
        float[] data = _coarse(ci0, cj0, ci1, cj1).Data;
        int plane = (ci1 - ci0) * (cj1 - cj0);
        mean = new double[plane];
        sigma = new double[plane];
        for (int k = 0; k < plane; k++)
        {
            // Divided in single precision, as the lab divides the map's float32 tensor.
            float weight = data[_weightChannel * plane + k];
            double meanRoot = weight > 0f ? data[CoarseChannel.Elevation * plane + k] / weight : 0f;
            double p5Root = weight > 0f ? data[CoarseChannel.ElevationP5 * plane + k] / weight : 0f;
            double meanM = Math.Sign(meanRoot) * (meanRoot * meanRoot);
            double p5M = Math.Sign(p5Root) * (p5Root * p5Root);
            mean[k] = meanM;
            sigma[k] = Math.Max(meanM - p5M, 0.0) / P5Deviations;
        }
    }

    /// <summary>
    /// Unit fractal noise on the routing grid whose first cell starts at native pixel (i0, j0), rows x
    /// cols cells.
    /// </summary>
    private double[] Noise(int i0, int j0, int rows, int cols)
    {
        int f = _f;
        var total = new double[rows * cols];
        ulong seed = _seed();
        for (int k = 0; k < Octaves; k++)
        {
            int spacing = FinestLatticeCells * f << k;                      // native pixels between lattice points
            int li0 = FloorDiv(i0, spacing) - 1, lj0 = FloorDiv(j0, spacing) - 1;
            int lh = FloorDiv(i0 + rows * f, spacing) - li0 + 3;
            int lw = FloorDiv(j0 + cols * f, spacing) - lj0 + 3;
            float[] lattice = GaussianNoisePatch.Generate(seed + SeedOffset + (ulong)k, li0, lj0, lh, lw, 1,
                                                          LatticeTile, LatticeTile);
            var values = new double[lattice.Length];
            for (int n = 0; n < values.Length; n++) values[n] = lattice[n];

            double[] u = CellCentres(i0, rows, spacing, li0, 0.0), v = CellCentres(j0, cols, spacing, lj0, 0.0);
            double[] octave = new CubicBSpline(values, lh, lw).Resample(u, v);
            double amplitude = _amplitudes[k];
            for (int n = 0; n < total.Length; n++) total[n] += amplitude * octave[n];
        }
        return total;
    }

    /// <summary>
    /// The routing cells' centres along one axis, in units of a grid of <paramref name="spacing"/>
    /// native pixels whose first point is <paramref name="first"/>, less <paramref name="shift"/>:
    /// the lab's <c>(start + (n + 0.5) * f) / spacing - shift - first</c>, in its float order.
    /// </summary>
    private double[] CellCentres(int start, int count, int spacing, int first, double shift)
    {
        var centres = new double[count];
        for (int n = 0; n < count; n++) centres[n] = (start + (n + 0.5) * _f) / spacing - shift - first;
        return centres;
    }

    /// <summary>
    /// Linear interpolation of a grid at the positions <paramref name="ys"/> x <paramref name="xs"/>,
    /// within it (scipy's <c>map_coordinates</c> with <c>order=1</c>), row-major.
    /// </summary>
    private static double[] Bilinear(double[] grid, int gridRows, int gridCols, double[] ys, double[] xs)
    {
        var output = new double[ys.Length * xs.Length];
        for (int r = 0; r < ys.Length; r++)
        {
            int y0 = Math.Clamp((int)Math.Floor(ys[r]), 0, gridRows - 1), y1 = Math.Min(y0 + 1, gridRows - 1);
            double ty = ys[r] - Math.Floor(ys[r]);
            for (int c = 0; c < xs.Length; c++)
            {
                int x0 = Math.Clamp((int)Math.Floor(xs[c]), 0, gridCols - 1), x1 = Math.Min(x0 + 1, gridCols - 1);
                double tx = xs[c] - Math.Floor(xs[c]);
                output[r * xs.Length + c] =
                    (1.0 - ty) * ((1.0 - tx) * grid[y0 * gridCols + x0] + tx * grid[y0 * gridCols + x1]) +
                    ty * ((1.0 - tx) * grid[y1 * gridCols + x0] + tx * grid[y1 * gridCols + x1]);
            }
        }
        return output;
    }

    /// <summary>The ceiling of a / b, for b &gt; 0.</summary>
    private static int CeilDiv(int a, int b) => -FloorDiv(-a, b);
}

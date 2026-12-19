using System;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// An undecimated Laplacian pyramid (the "à trous" or starlet transform): a raster split into bands of detail,
/// one per octave of feature size, plus the smooth trend left under them all.
/// </summary>
/// <remarks>
/// <para><b>Levels.</b> Trend 0 is the raster itself. Trend <c>j</c> is trend <c>j - 1</c> smoothed by the
/// cubic B-spline kernel <c>[1 4 6 4 1] / 16</c> with its taps spread <c>2^(j-1)</c> pixels apart, so each
/// level halves the smallest wavelength it keeps (about 5.5 x 2^(j-1) pixels). Band <c>j</c> is
/// <c>trend[j-1] - trend[j]</c>: features about <c>2^(j+1)</c> pixels from one crest to the next (between
/// 2.75 and 5.5 x 2^(j-1)). The bands and the last trend add back up to the raster exactly.</para>
/// <para><b>Why undecimated.</b> A classic pyramid halves the resolution at each level, so its coarse levels
/// depend on where the grid it was built on starts: two tiles would disagree about the same ground and meet
/// with a seam. Kept at full resolution, every level is the same function of the ground around a pixel
/// wherever the window starts, at the cost of more arithmetic, which a spaced-out five-tap kernel keeps
/// small: two passes of five taps per pixel per level, whatever the level's size.</para>
/// <para><b>Edges.</b> Rasters are extended by repeating their edge, so a pixel is exact only when it is at
/// least <see cref="TrendReach"/> (or <see cref="SmoothReach"/> for a single smoothing) from every edge.
/// Callers fetch that much more than they keep.</para>
/// </remarks>
public static class UndecimatedLaplacianPyramid
{
    /// <summary>Weight of the kernel's centre tap.</summary>
    private const float Centre = 6f / 16f;

    /// <summary>Weight of the two taps one spacing out.</summary>
    private const float Inner = 4f / 16f;

    /// <summary>Weight of the two taps two spacings out.</summary>
    private const float Outer = 1f / 16f;

    /// <summary>The spacing of the kernel's taps, pixels, that makes trend <paramref name="level"/> from the one before it.</summary>
    /// <param name="level">The trend being made, 1 or more.</param>
    public static int Spacing(int level) => 1 << (level - 1);

    /// <summary>
    /// The typical wavelength of band <paramref name="level"/>, pixels: the distance from one crest of its
    /// detail to the next.
    /// </summary>
    /// <param name="level">The band, 1 or more.</param>
    public static int BandWavelength(int level) => 1 << (level + 1);

    /// <summary>How far one smoothing with taps <paramref name="spacing"/> apart reaches either side, pixels.</summary>
    /// <param name="spacing">The spacing of the kernel's taps.</param>
    public static int SmoothReach(int spacing) => 2 * spacing;

    /// <summary>How far trend <paramref name="level"/> (and band <paramref name="level"/>) reaches either side, pixels.</summary>
    /// <param name="level">The level.</param>
    public static int TrendReach(int level) => 2 * ((1 << level) - 1);

    /// <summary>
    /// Fills <paramref name="trends"/>[1..] with the pyramid's trends of <paramref name="trends"/>[0].
    /// </summary>
    /// <param name="trends">
    /// The raster at index 0, and one raster of at least <paramref name="height"/> x <paramref name="width"/>
    /// for every level after it, to be overwritten.
    /// </param>
    /// <param name="scratch">A raster of the same size to work in.</param>
    /// <param name="height">Rows.</param>
    /// <param name="width">Columns.</param>
    public static void BuildTrends(float[][] trends, float[] scratch, int height, int width)
    {
        for (int level = 1; level < trends.Length; level++)
            Smooth(trends[level - 1], trends[level], scratch, height, width, Spacing(level));
    }

    /// <summary>
    /// Smooths a row-major raster with the cubic B-spline kernel, its taps <paramref name="spacing"/> pixels
    /// apart: a Gaussian-like blur of standard deviation <paramref name="spacing"/>. Edges are extended.
    /// </summary>
    /// <param name="source">The raster.</param>
    /// <param name="target">Where the result goes; not <paramref name="source"/>.</param>
    /// <param name="scratch">A raster to work in; neither of the others.</param>
    /// <param name="height">Rows.</param>
    /// <param name="width">Columns.</param>
    /// <param name="spacing">Pixels between the kernel's taps, 1 or more.</param>
    public static void Smooth(float[] source, float[] target, float[] scratch, int height, int width, int spacing)
    {
        int near = spacing, far = 2 * spacing;

        // Along rows. Columns within reach of either end read clamped neighbours; the rest read directly.
        int leftEnd = Math.Min(far, width), rightStart = Math.Max(leftEnd, width - far);
        for (int r = 0; r < height; r++)
        {
            int row = r * width;
            for (int c = 0; c < leftEnd; c++) scratch[row + c] = ClampedTaps(source, row, width, c, near, far);
            for (int i = row + leftEnd, end = row + rightStart; i < end; i++)
            {
                scratch[i] = Centre * source[i]
                             + Inner * (source[i - near] + source[i + near])
                             + Outer * (source[i - far] + source[i + far]);
            }
            for (int c = rightStart; c < width; c++) scratch[row + c] = ClampedTaps(source, row, width, c, near, far);
        }

        // Down columns, a whole row at a time, with the rows clamped at the ends
        int last = height - 1;
        for (int r = 0; r < height; r++)
        {
            int middle = r * width;
            int above2 = Math.Max(r - far, 0) * width, above = Math.Max(r - near, 0) * width;
            int below = Math.Min(r + near, last) * width, below2 = Math.Min(r + far, last) * width;
            for (int c = 0; c < width; c++)
            {
                target[middle + c] = Centre * scratch[middle + c]
                                     + Inner * (scratch[above + c] + scratch[below + c])
                                     + Outer * (scratch[above2 + c] + scratch[below2 + c]);
            }
        }
    }

    /// <summary>The kernel along a row at column <paramref name="c"/>, with columns past either end clamped.</summary>
    private static float ClampedTaps(float[] source, int row, int width, int c, int near, int far)
    {
        int last = width - 1;
        return Centre * source[row + c]
               + Inner * (source[row + Math.Max(c - near, 0)] + source[row + Math.Min(c + near, last)])
               + Outer * (source[row + Math.Max(c - far, 0)] + source[row + Math.Min(c + far, last)]);
    }
}

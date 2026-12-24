using System;
using VSTerrainDiffusion.Core;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Brings the model's native elevation (30 m pixels) to block resolution: interpolated in the model's own
/// units with a Mitchell-Netravali cubic.
/// </summary>
/// <remarks>
/// <para><b>Why the model's units.</b> The model generates and blends heights as the signed square root of metres
/// (<see cref="DiffusionWorldSettings.ModelUnits"/>) and squares them on the way out. The shore detail spaces its
/// block rows evenly in those units (near the waterline a column stands about <c>k r</c> rows up, <c>r</c> its
/// height in units). The coarse map's lookups already interpolate in them too. Interpolating metres instead puts
/// the blocks between two pixels much nearer the waterline than the model's own blend would. A crossing from
/// −4 m to +4 m gives ±1.3 m at the blocks between, right where the rows are densest: about 2.9 rows either side,
/// a wall of six blocks. In the model's units the same blocks get ±0.67 units, ±1.8 rows, an even slope. Away
/// from the shore the two agree to well under a block: within a pixel whose height changes by <c>Δ</c> units,
/// they differ by at most <c>Δ² / 4</c> metres.</para>
///
/// <para><b>Why a cubic.</b> Bilinear interpolation is piecewise linear between pixel centres, so all of the
/// ground's curvature sits on the centres themselves. Once the shore detail or the detail amplification turns
/// pixel-scale differences into whole blocks, each 30 m pixel shows as its own facet, three blocks across at
/// 10 m a block, with creases where the facets meet. A cubic keeps the slope continuous. Of the cubics:</para>
/// <list type="bullet">
/// <item>Catmull-Rom passes through every sample and kept the most detail, but it rings at steep coasts: twice
/// Mitchell-Netravali's share of tall shore walls.</item>
/// <item>The cubic B-spline was smoothest, but it halved the fine detail and left more ground level.</item>
/// <item>Mitchell-Netravali (B = C = 1/3), the standard compromise for resampling, kept as much detail as bilinear
/// interpolation in the model's units, left as much ground level as the old upsampling, and had the fewest tall
/// shore walls of the three that keep the detail.</item>
/// </list>
///
/// <para>Measured with <c>tools/CoastlineCheck</c> on eight coastal windows (riveraware-fp16, shore detail 3,
/// amplification 12×, 10 m a block; 2026-12-19). "Walls" is the drop from a shoreline land column to the water
/// beside it. "Lattice" is the second difference at pixel centres over that between them (1 = none), in the model's
/// units and in the game's whole-block heights.</para>
/// <code>
///                            lattice u  lattice Y  wall mean  walls ≥ 4  flat land
///   bilinear, metres (old)      4.51       1.13       2.40       26 %       77 %
///   bilinear, model units      16.32       1.14       1.60        6 %       77 %
///   Catmull-Rom, model units    1.78       1.01       1.69        8 %       76 %
///   Mitchell, model units       1.67       1.02       1.46        4 %       77 %
///   B-spline, model units       1.22       1.01       1.23        0 %       79 %
/// </code>
///
/// <para><b>Cost of the smoothing.</b> Mitchell-Netravali does not pass exactly through the samples: a pixel's own
/// value weighs 8/9 at its centre along each axis, and its neighbours 1/18 each. A pixel barely above the water
/// among sea can therefore dip just under it, so one-pixel islets a few centimetres high are lost.</para>
///
/// <para><b>Sampling.</b> Upsampled row or column <c>c</c> samples native position <c>(c + 0.5) / scale − 0.5</c>,
/// as the bilinear resize did, so every block keeps its place on the native grid. That depends only on the block's
/// position, never on the window, so tiles meet without seams. Positions repeat every <c>scale</c> blocks, so the
/// four tap weights are worked out once per phase. Taps reach <see cref="PaddingPixels"/> pixels either side. The
/// window's edges are clamped, but a window padded by that much never uses a clamped tap for any block inside the
/// padding.</para>
/// </remarks>
public static class ElevationUpsampler
{
    /// <summary>Native pixels the four-tap kernel reads beyond the blocks it fills, on each side.</summary>
    public const int PaddingPixels = 2;

    /// <summary>
    /// Upsamples a native elevation window, metres, row-major, by <paramref name="scale"/> in both directions.
    /// </summary>
    /// <param name="nativeMeters">The window's elevation, metres, <paramref name="height"/> × <paramref name="width"/>.</param>
    /// <param name="height">Native rows.</param>
    /// <param name="width">Native columns.</param>
    /// <param name="scale">Blocks per native pixel.</param>
    /// <param name="scratch">Where the result comes from; null for an ordinary array.</param>
    /// <returns>Elevation, metres, row-major, <c>height · scale</c> × <c>width · scale</c>.</returns>
    public static float[] Upsample(float[] nativeMeters, int height, int width, int scale, Scratch scratch = null)
    {
        scratch ??= Scratch.Unpooled;
        if (scale <= 1) return scratch.Copy(nativeMeters);

        // The intermediate rasters are borrowed for the call
        using var work = new Scratch();
        float[] units = work.Floats(nativeMeters.Length);
        for (int i = 0; i < units.Length; i++) units[i] = DiffusionWorldSettings.ModelUnits(nativeMeters[i]);

        PhaseTaps taps = PhaseTaps.For(scale);
        int upHeight = height * scale, upWidth = width * scale;

        // Along the rows first: native rows, upsampled columns
        float[] across = work.Floats(height * upWidth);
        for (int r = 0; r < height; r++)
        {
            ReadOnlySpan<float> row = units.AsSpan(r * width, width);
            Span<float> output = across.AsSpan(r * upWidth, upWidth);
            for (int c = 0; c < upWidth; c++)
            {
                int phase = c % scale, first = c / scale + taps.Offset[phase];
                float value = 0f;
                for (int k = 0; k < 4; k++) value += taps.Weights[phase, k] * row[Math.Clamp(first + k, 0, width - 1)];
                output[c] = value;
            }
        }

        // Then down the columns, back to metres
        float[] meters = scratch.Floats(upHeight * upWidth);
        for (int r = 0; r < upHeight; r++)
        {
            int phase = r % scale, first = r / scale + taps.Offset[phase];
            int r0 = Math.Clamp(first, 0, height - 1) * upWidth, r1 = Math.Clamp(first + 1, 0, height - 1) * upWidth;
            int r2 = Math.Clamp(first + 2, 0, height - 1) * upWidth, r3 = Math.Clamp(first + 3, 0, height - 1) * upWidth;
            float w0 = taps.Weights[phase, 0], w1 = taps.Weights[phase, 1], w2 = taps.Weights[phase, 2], w3 = taps.Weights[phase, 3];
            Span<float> output = meters.AsSpan(r * upWidth, upWidth);
            for (int c = 0; c < upWidth; c++)
            {
                float value = w0 * across[r0 + c] + w1 * across[r1 + c] + w2 * across[r2 + c] + w3 * across[r3 + c];
                output[c] = DiffusionWorldSettings.MetersOfModelUnits(value);
            }
        }

        return meters;
    }

    /// <summary>
    /// The Mitchell-Netravali cubic with B = C = 1/3: continuous slope, a partition of unity, and small negative
    /// lobes (−3.5 % at most).
    /// </summary>
    /// <param name="x">Distance from the sample, in native pixels.</param>
    public static float Kernel(float x)
    {
        x = Math.Abs(x);
        if (x < 1f) return (7f * x * x * x - 12f * x * x + 16f / 3f) / 6f;
        if (x < 2f) return (-7f / 3f * x * x * x + 12f * x * x - 20f * x + 32f / 3f) / 6f;
        return 0f;
    }

    /// <summary>The four tap weights, and the first tap's offset in native pixels, for each phase of one scale.</summary>
    private sealed class PhaseTaps
    {
        /// <summary>Weights by phase and tap, each phase's summing to exactly one.</summary>
        public readonly float[,] Weights;

        /// <summary>First tap, in native pixels, relative to <c>c / scale</c>, by phase.</summary>
        public readonly int[] Offset;

        /// <summary>One table per scale, built once; worlds have one scale, so this rarely holds more than one.</summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, PhaseTaps> ByScale = new();

        public static PhaseTaps For(int scale) => ByScale.GetOrAdd(scale, s => new PhaseTaps(s));

        private PhaseTaps(int scale)
        {
            Weights = new float[scale, 4];
            Offset = new int[scale];
            for (int phase = 0; phase < scale; phase++)
            {
                // Position within the pixel grid relative to c / scale, and the tap pixel just at or before it
                float position = (phase + 0.5f) / scale - 0.5f;
                int before = (int)MathF.Floor(position);
                float t = position - before;
                Offset[phase] = before - 1;

                float sum = 0f;
                for (int k = 0; k < 4; k++) sum += Weights[phase, k] = Kernel(t - (k - 1));
                for (int k = 0; k < 4; k++) Weights[phase, k] /= sum;
            }
        }
    }
}

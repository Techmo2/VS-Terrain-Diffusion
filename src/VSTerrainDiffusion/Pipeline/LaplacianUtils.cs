using System;
using VSTerrainDiffusion.Core;

namespace VSTerrainDiffusion.Pipeline;

/// <summary>
/// Port of terrain_diffusion/data/laplacian_encoder.py: the decode/denoise steps used by
/// <see cref="WorldPipeline"/> when turning latents plus residual into elevation, plus the
/// windowed lapse-rate regression from postprocessing.py.
///
/// <para>Rasters are <see cref="Grid"/>s. Each step takes the <see cref="Scratch"/> its result is borrowed from
/// and keeps its own intermediate rasters in a scratch of its own, given back when it returns. The arithmetic is
/// that of the Python original, expression for expression, so the results are bit for bit those of the array-of-rows
/// version this replaced.</para>
/// </summary>
public static class LaplacianUtils
{
    /// <summary>laplacian_decode: bilinearly upsample lowres to the residual size and add it.</summary>
    /// <param name="residual">The high-frequency residual.</param>
    /// <param name="lowres">The low-frequency image, coarser.</param>
    /// <param name="scratch">Where the result's values come from.</param>
    public static Grid LaplacianDecode(Grid residual, Grid lowres, Scratch scratch)
    {
        using var work = new Scratch();
        Grid lowresUp = BilinearResize(lowres, residual.Height, residual.Width, work);
        Grid result = Grid.Create(residual.Height, residual.Width, scratch);
        Add(residual, lowresUp, result);
        return result;
    }

    /// <summary>
    /// laplacian_denoise(residual, lowres, sigma) with extrapolate=True: decode with linear edge
    /// extrapolation, then re-encode by downsampling and blurring. Returns the new lowres.
    /// </summary>
    /// <param name="residual">The high-frequency residual.</param>
    /// <param name="lowres">The low-frequency image, coarser.</param>
    /// <param name="sigma">The blur, in low-resolution pixels.</param>
    /// <param name="scratch">Where the result's values come from.</param>
    public static Grid LaplacianDenoise(Grid residual, Grid lowres, float sigma, Scratch scratch)
    {
        using var work = new Scratch();
        Grid lowresUpEx = BilinearResizeExtrapolated(lowres, residual.Height, residual.Width, work);
        Grid decoded = Grid.Create(residual.Height, residual.Width, work);
        Add(residual, lowresUpEx, decoded);

        Grid downsampled = BilinearResize(decoded, lowres.Height, lowres.Width, work);
        return SeparableGaussianBlur(downsampled, GaussianKernel1D(sigma), scratch);
    }

    /// <summary>Element-wise <paramref name="a"/> + <paramref name="b"/> into <paramref name="sum"/>, all the same size.</summary>
    private static void Add(Grid a, Grid b, Grid sum)
    {
        float[] av = a.Values, bv = b.Values, sv = sum.Values;
        for (int i = 0, n = sum.Height * sum.Width; i < n; i++) sv[i] = av[i] + bv[i];
    }

    /// <summary>Bilinear resize with align_corners=False, matching PyTorch's interpolate.</summary>
    /// <param name="src">The image.</param>
    /// <param name="dstH">Rows of the result.</param>
    /// <param name="dstW">Columns of the result.</param>
    /// <param name="scratch">Where the result's values come from.</param>
    public static Grid BilinearResize(Grid src, int dstH, int dstW, Scratch scratch)
    {
        int srcH = src.Height, srcW = src.Width;
        float[] sv = src.Values;
        Grid dst = Grid.Create(dstH, dstW, scratch);
        float[] dv = dst.Values;
        for (int r = 0; r < dstH; r++)
        {
            float srcR = ((r + 0.5f) * srcH / dstH) - 0.5f;
            int r0 = (int)Math.Floor(srcR);
            int r1 = r0 + 1;
            float wr = srcR - r0;
            r0 = Math.Clamp(r0, 0, srcH - 1);
            r1 = Math.Clamp(r1, 0, srcH - 1);
            int row0 = r0 * srcW, row1 = r1 * srcW, row = r * dstW;

            for (int c = 0; c < dstW; c++)
            {
                float srcC = ((c + 0.5f) * srcW / dstW) - 0.5f;
                int c0 = (int)Math.Floor(srcC);
                int c1 = c0 + 1;
                float wc = srcC - c0;
                c0 = Math.Clamp(c0, 0, srcW - 1);
                c1 = Math.Clamp(c1, 0, srcW - 1);
                dv[row + c] = (1 - wr) * (1 - wc) * sv[row0 + c0]
                            + (1 - wr) * wc * sv[row0 + c1]
                            + wr * (1 - wc) * sv[row1 + c0]
                            + wr * wc * sv[row1 + c1];
            }
        }
        return dst;
    }

    /// <summary><see cref="BilinearResize(Grid, int, int, Scratch)"/> for an array of rows, for tools.</summary>
    public static float[][] BilinearResize(float[][] src, int dstH, int dstW)
    {
        using var work = new Scratch();
        return BilinearResize(Grid.FromRows(src, work), dstH, dstW, work).ToRows();
    }

    /// <summary>
    /// Bilinear resize with a one-pixel linearly extrapolated border, used by
    /// <see cref="LaplacianDenoise"/> (extrapolate=True).
    /// </summary>
    /// <param name="src">The image.</param>
    /// <param name="dstH">Rows of the result.</param>
    /// <param name="dstW">Columns of the result.</param>
    /// <param name="scratch">Where the result's values come from.</param>
    internal static Grid BilinearResizeExtrapolated(Grid src, int dstH, int dstW, Scratch scratch)
    {
        int sH = src.Height, sW = src.Width;
        using var work = new Scratch();
        Grid padded = Grid.Create(sH + 2, sW + 2, work);

        for (int r = 0; r < sH; r++)
            Array.Copy(src.Values, r * sW, padded.Values, (r + 1) * padded.Width + 1, sW);

        for (int c = 1; c <= sW; c++)
        {
            padded[0, c] = sH > 1 ? 2 * src[0, c - 1] - src[1, c - 1] : src[0, c - 1];
            padded[sH + 1, c] = sH > 1 ? 2 * src[sH - 1, c - 1] - src[sH - 2, c - 1] : src[sH - 1, c - 1];
        }
        for (int r = 0; r < sH + 2; r++)
        {
            padded[r, 0] = sW > 1 ? 2 * padded[r, 1] - padded[r, 2] : padded[r, 1];
            padded[r, sW + 1] = sW > 1 ? 2 * padded[r, sW] - padded[r, sW - 1] : padded[r, sW];
        }

        int newH = (int)Math.Round(dstH + 2.0 * dstH / sH, MidpointRounding.AwayFromZero);
        int newW = (int)Math.Round(dstW + 2.0 * dstW / sW, MidpointRounding.AwayFromZero);
        Grid resized = BilinearResize(padded, newH, newW, work);

        int padH = (int)Math.Round((double)dstH / sH, MidpointRounding.AwayFromZero);
        int padW = (int)Math.Round((double)dstW / sW, MidpointRounding.AwayFromZero);
        Grid cropped = Grid.Create(dstH, dstW, scratch);
        for (int r = 0; r < dstH; r++)
            Array.Copy(resized.Values, (r + padH) * newW + padW, cropped.Values, r * dstW, dstW);
        return cropped;
    }

    /// <summary>Builds the 1D Gaussian kernel used for the separable blur.</summary>
    public static float[] GaussianKernel1D(float sigma)
    {
        int ks = ((int)(sigma * 2) / 2) * 2 + 1; // matches PyTorch gaussian_blur
        var k = new float[ks];
        float sum = 0;
        int half = ks / 2;
        for (int i = 0; i < ks; i++)
        {
            float x = i - half;
            k[i] = (float)Math.Exp(-0.5 * x * x / (sigma * sigma));
            sum += k[i];
        }
        for (int i = 0; i < ks; i++) k[i] /= sum;
        return k;
    }

    /// <summary>Separable Gaussian blur with clamped (replicate) edges.</summary>
    /// <param name="src">The image.</param>
    /// <param name="kernel1D">The kernel, odd length, applied along rows then columns.</param>
    /// <param name="scratch">Where the result's values come from.</param>
    public static Grid SeparableGaussianBlur(Grid src, float[] kernel1D, Scratch scratch)
    {
        int ks = kernel1D.Length;
        int pad = ks / 2;
        int h = src.Height, w = src.Width;
        float[] sv = src.Values;

        using var work = new Scratch();
        float[] tmp = work.Floats(h * w);
        for (int r = 0; r < h; r++)
        {
            int row = r * w;
            for (int c = 0; c < w; c++)
            {
                float sum = 0;
                for (int ki = 0; ki < ks; ki++) sum += sv[row + Math.Clamp(c + ki - pad, 0, w - 1)] * kernel1D[ki];
                tmp[row + c] = sum;
            }
        }

        Grid result = Grid.Create(h, w, scratch);
        float[] rv = result.Values;
        for (int r = 0; r < h; r++)
        {
            for (int c = 0; c < w; c++)
            {
                float sum = 0;
                for (int ki = 0; ki < ks; ki++) sum += tmp[Math.Clamp(r + ki - pad, 0, h - 1) * w + c] * kernel1D[ki];
                rv[r * w + c] = sum;
            }
        }
        return result;
    }

    /// <summary>
    /// Windowed weighted linear regression of temperature on elevation to estimate the local lapse
    /// rate. Port of postprocessing.local_baseline_temperature_torch.
    /// </summary>
    /// <returns>[0] = sea-level baseline temperature, [1] = beta (K per metre), each (H-win+1, W-win+1).</returns>
    public static float[][][] LocalBaselineTemperature(float[][] t, float[][] e, int win, float fallbackThreshold)
    {
        int h = t.Length, w = t[0].Length;
        int outH = h - win + 1, outW = w - win + 1;
        var result = new float[2][][];
        result[0] = new float[outH][];
        result[1] = new float[outH][];

        const float fallbackBeta = -0.0065f;
        const float betaMin = -0.012f, betaMax = 0.0f;
        const float eps = 1e-6f;
        int n = win * win;
        int pad = (win - 1) / 2;

        for (int r = 0; r < outH; r++)
        {
            result[0][r] = new float[outW];
            result[1][r] = new float[outW];
            for (int c = 0; c < outW; c++)
            {
                double muT = 0, muE = 0, muE2 = 0, muEt = 0, sumW = 0;
                for (int dr = 0; dr < win; dr++)
                {
                    float[] tRow = t[r + dr];
                    float[] eRow = e[r + dr];
                    for (int dc = 0; dc < win; dc++)
                    {
                        float ev = eRow[c + dc];
                        float land = ev > 0 ? 1.0f : 0.0f;
                        float tv = tRow[c + dc];
                        muT += tv * land;
                        muE += ev * land;
                        muE2 += ev * ev * land;
                        muEt += ev * tv * land;
                        sumW += land;
                    }
                }

                double den = sumW + eps;
                muT /= den; muE /= den; muE2 /= den; muEt /= den;
                double varE = muE2 - muE * muE;
                double covEt = muEt - muE * muT;
                double beta = (varE < 1.0 || sumW < fallbackThreshold * n) ? fallbackBeta : covEt / (varE + eps);
                beta = Math.Clamp(beta, betaMin, betaMax);

                float tc = t[r + pad][c + pad];
                float ec = e[r + pad][c + pad];
                result[0][r][c] = (float)(tc - beta * ec);
                result[1][r][c] = (float)beta;
            }
        }
        return result;
    }
}

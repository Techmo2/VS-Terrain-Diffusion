using System;
using System.Collections.Generic;
using VSTerrainDiffusion.Core;
using VSTerrainDiffusion.Tensors;
using static VSTerrainDiffusion.Core.IntMath;
using static VSTerrainDiffusion.Pipeline.Raster;

namespace VSTerrainDiffusion.Pipeline;

/// <summary>
/// What the rest of the mod asks of the pipeline: elevation and climate over a window of native
/// pixels, and the coarse map itself.
/// </summary>
public sealed partial class WorldPipeline
{
    /// <summary>Structure sites' basin depth over a factory window (x along J, y along I).</summary>
    private float[] SiteBasins(int x1, int y1, int x2, int y2) => CoarseConditioningSite.BasinDepths(_sites, x1, y1, x2, y2);

    /// <summary>
    /// The conditioning the coarse stage is handed at one cell, in real units and before it is
    /// normalised and stirred into noise: [elevation m, temperature C, BIO4, precipitation mm,
    /// BIO15]. For the debug map, so what the model was asked for can be read against what it
    /// produced.
    ///
    /// Coordinates are swapped on the way in, the same way <see cref="CoarseTile"/> swaps them.
    /// </summary>
    public float[] CoarseConditioningAt(int i, int j)
    {
        // The conditioning is in the coarse model's own grid, n times finer than the world's coarse
        // cells under pooling; read the pixel at the middle of this cell.
        int n = _pooling.Factor;
        int ci = i * n + n / 2, cj = j * n + n / 2;
        float[] synthetic;
        using (_coarseStore.Enter()) synthetic = _syntheticMapFactory.Sample(cj, ci, cj + 1, ci + 1);

        // Channel 0 arrives in signed square-root space, which is not a number anyone can read.
        float e = synthetic[0];
        synthetic[0] = Math.Sign(e) * e * e;
        return synthetic;
    }

    /// <summary>How much of one coarse cell the world's ocean map calls sea, or null without one.</summary>
    public float? SeaFractionAt(int i, int j)
    {
        int n = _pooling.Factor;
        float[] sea = _landmask?.SeaFraction(j * n, i * n, (j + 1) * n, (i + 1) * n);
        if (sea is not { Length: > 0 }) return null;

        float sum = 0f;
        foreach (float v in sea) sum += v;
        return sum / sea.Length;
    }

    /// <summary>
    /// The coarse map over [ci0, ci1) x [cj0, cj1): <see cref="CoarseSpec"/>'s channels, each
    /// multiplied by the blend weight, then the weight itself at <see cref="CoarseModelSpec.WeightChannel"/>.
    /// Thread safe, from any thread, whatever else the pipeline is doing (see the class remarks).
    /// </summary>
    public FloatTensor GetCoarseSlice(int ci0, int cj0, int ci1, int cj1)
    {
        FloatTensor slice = _coarse.GetSlice(new[] { 0, ci0, cj0 }, new[] { _coarseChannels + 1, ci1, cj1 });
        CoarseConditioningSite.ApplyClimateToSlice(_sites, slice.Data, _coarseChannels, ci0, cj0, ci1 - ci0, cj1 - cj0, _pooling.Factor);
        return slice;
    }

    /// <summary>Result of sampling the pipeline over a native-pixel window.</summary>
    public readonly struct Sample
    {
        /// <summary>Elevation in metres, row-major (H * W).</summary>
        public readonly float[] Elevation;

        /// <summary>
        /// Climate channels, row-major (planes * H * W), indexed by <see cref="ClimatePlane"/>: mean
        /// temperature (C), temperature seasonality, annual precipitation (mm), precipitation
        /// seasonality, the local lapse rate (K/m), and for a seasonal coarse model the six cycle
        /// channels and the diurnal range. Null when climate was not requested.
        /// </summary>
        public readonly float[] Climate;

        /// <summary>Creates a sample.</summary>
        /// <param name="elevation">Elevation, metres, row-major.</param>
        /// <param name="climate">Climate channels, or null.</param>
        public Sample(float[] elevation, float[] climate)
        {
            Elevation = elevation;
            Climate = climate;
        }
    }

    /// <summary>Samples elevation (and optionally climate) over the half-open window [i1,i2) x [j1,j2).</summary>
    public Sample Get(int i1, int j1, int i2, int j2, bool withClimate) => Get(i1, j1, i2, j2, withClimate, Scratch.Unpooled);

    /// <summary>
    /// <see cref="Get(int, int, int, int, bool)"/> with the sample's arrays borrowed from <paramref name="scratch"/>,
    /// so they live only as long as the caller's work.
    /// </summary>
    public Sample Get(int i1, int j1, int i2, int j2, bool withClimate, Scratch scratch)
    {
        float[] elevation = ComputeElevation(_residual, _latents, i1, j1, i2, j2, scratch);
        int h = i2 - i1, w = j2 - j1;
        float[] climate = withClimate ? ComputeClimate(i1, j1, i2, j2, elevation, h, w, scratch) : null;
        return new Sample(elevation, climate);
    }

    /// <summary>
    /// Elevation alone, metres, over the half-open window [i1,i2) x [j1,j2): <see cref="Get(int, int, int, int, bool)"/> without the
    /// climate. For a caller that needs the elevation of a wider window than its climate, and passes a crop of
    /// it to <see cref="GetClimate(int, int, int, int, float[])"/> so it is worked out once.
    /// </summary>
    public float[] GetElevation(int i1, int j1, int i2, int j2) => GetElevation(i1, j1, i2, j2, Scratch.Unpooled);

    /// <summary><see cref="GetElevation(int, int, int, int)"/>, borrowed from <paramref name="scratch"/>.</summary>
    public float[] GetElevation(int i1, int j1, int i2, int j2, Scratch scratch) =>
        ComputeElevation(_residual, _latents, i1, j1, i2, j2, scratch);

    /// <summary>
    /// The climate <see cref="Get(int, int, int, int, bool)"/> returns, over [i1,i2) x [j1,j2), for that window's elevation as
    /// <see cref="GetElevation(int, int, int, int)"/> gave it (directly or as a crop of a wider window).
    /// </summary>
    /// <param name="i1">First row.</param>
    /// <param name="j1">First column.</param>
    /// <param name="i2">Row after the last.</param>
    /// <param name="j2">Column after the last.</param>
    /// <param name="elevation">The window's elevation, metres, row-major.</param>
    public float[] GetClimate(int i1, int j1, int i2, int j2, float[] elevation) =>
        GetClimate(i1, j1, i2, j2, elevation, Scratch.Unpooled);

    /// <summary><see cref="GetClimate(int, int, int, int, float[])"/>, borrowed from <paramref name="scratch"/>.</summary>
    public float[] GetClimate(int i1, int j1, int i2, int j2, float[] elevation, Scratch scratch) =>
        ComputeClimate(i1, j1, i2, j2, elevation, i2 - i1, j2 - j1, scratch);

    /// <summary>The blur, in latent pixels, the low-frequency channel is denoised against the residual with.</summary>
    private const float LowFrequencySigma = 5.0f;

    /// <summary>
    /// The native pixels <see cref="ComputeElevation"/> reads for the window [i1,i2) x [j1,j2): the window padded
    /// by the low-frequency smoothing's reach and widened to whole latent pixels.
    /// </summary>
    /// <returns>First row, first column, row after the last, column after the last.</returns>
    private (int I1, int J1, int I2, int J2) ElevationReadRange(int i1, int j1, int i2, int j2)
    {
        int lc = _latentCompression;
        int kernelSize = ((int)(LowFrequencySigma * 2) / 2) * 2 + 1;
        int padLowRes = kernelSize / 2 + 1;
        int padHighRes = padLowRes * lc;

        return (FloorDiv(i1 - padHighRes, lc) * lc, FloorDiv(j1 - padHighRes, lc) * lc,
                -FloorDiv(-(i2 + padHighRes), lc) * lc, -FloorDiv(-(j2 + padHighRes), lc) * lc);
    }

    /// <summary>
    /// The river windows (<see cref="Rivers.IRiverControlSource.Window"/>'s first row, first column and side) that
    /// reading the elevation of [i1,i2) x [j1,j2) would ask to be drawn: those of the steered latent windows it
    /// would compute, which are not cached yet. Computes nothing. Empty when the latent steps are not steered.
    ///
    /// <para>For drawing them before the read starts, away from the device (the provider's tile preparation).
    /// The answer holds while the caches do, so the caller holds the scheduler, as for any read.</para>
    /// </summary>
    /// <param name="i1">First row.</param>
    /// <param name="j1">First column.</param>
    /// <param name="i2">Row after the last.</param>
    /// <param name="j2">Column after the last.</param>
    internal IReadOnlyList<(int Row, int Column, int Size)> RiverWindowsToDraw(int i1, int j1, int i2, int j2)
    {
        if (!RiverControlOn || RiverInputs == null) return Array.Empty<(int, int, int)>();

        int lc = _latentCompression;
        (int pi1, int pj1, int pi2, int pj2) = ElevationReadRange(i1, j1, i2, j2);

        // Both steps read the same windows, so a window is drawn once whichever step wants it.
        var windows = new HashSet<(int Row, int Column, int Size)>();
        void Found(string id, int[] windowIndex) => windows.Add(RiverWindowOf(windowIndex));

        _residual.CollectUncomputed(new[] { new[] { new[] { 0, 2 }, new[] { pi1, pi2 }, new[] { pj1, pj2 } } },
                                    SteeredLatentIds, Found);
        _latents.CollectUncomputed(new[] { new[] { new[] { 0, 6 }, new[] { pi1 / lc, pi2 / lc }, new[] { pj1 / lc, pj2 / lc } } },
                                   SteeredLatentIds, Found);
        return new List<(int, int, int)>(windows);
    }

    /// <summary>
    /// Elevation over a window: the decoder's residual plus the latents' low-frequency channel, smoothed and
    /// upsampled, then decoded from the model's signed square-root scale to metres. The window is
    /// padded by the smoothing's reach and cropped, so a pixel's value hardly depends on the window
    /// (the edge extrapolation still reaches it, with a weight of about 0.002).
    /// </summary>
    /// <param name="residualMap">The residual map.</param>
    /// <param name="latentMap">The latent map it was decoded from.</param>
    /// <param name="i1">First row.</param>
    /// <param name="j1">First column.</param>
    /// <param name="i2">Row after the last.</param>
    /// <param name="j2">Column after the last.</param>
    /// <param name="scratch">Where the result comes from; the rasters in between come from a scratch of its own.</param>
    /// <returns>Metres, row-major.</returns>
    private float[] ComputeElevation(InfiniteTensor residualMap, InfiniteTensor latentMap, int i1, int j1, int i2, int j2,
                                     Scratch scratch)
    {
        int lc = _latentCompression;
        (int pi1, int pj1, int pi2, int pj2) = ElevationReadRange(i1, j1, i2, j2);
        int ph = pi2 - pi1, pw = pj2 - pj1;
        using var work = new Scratch();

        FloatTensor residualSlice = residualMap.GetSlice(new[] { 0, pi1, pj1 }, new[] { 2, pi2, pj2 }, work);
        Grid residual = Grid.Create(ph, pw, work);
        for (int idx = 0; idx < ph * pw; idx++)
        {
            float w = residualSlice.Data[ph * pw + idx];
            float v = w > 1e-6f ? residualSlice.Data[idx] / w : 0f;
            residual.Values[idx] = v * _residualStd + _residualMean;
        }

        int lh = ph / lc, lw = pw / lc;
        FloatTensor latentSlice = latentMap.GetSlice(
            new[] { 0, pi1 / lc, pj1 / lc }, new[] { 6, pi2 / lc, pj2 / lc }, work);
        Grid lowFrequency = Grid.Create(lh, lw, work);
        for (int idx = 0; idx < lh * lw; idx++)
        {
            float w = latentSlice.Data[5 * lh * lw + idx];
            float v = w > 1e-6f ? latentSlice.Data[4 * lh * lw + idx] / w : 0f;
            lowFrequency.Values[idx] = v * LowFreqStd + LowFreqMean;
        }

        Grid newLowRes = LaplacianUtils.LaplacianDenoise(residual, lowFrequency, LowFrequencySigma, work);
        Grid elevationPadded = LaplacianUtils.LaplacianDecode(residual, newLowRes, work);

        int oi = i1 - pi1, oj = j1 - pj1, h = i2 - i1, w2 = j2 - j1;
        float[] flat = scratch.Floats(h * w2);
        for (int r = 0; r < h; r++)
        {
            int row = (oi + r) * pw + oj;
            for (int c = 0; c < w2; c++)
            {
                // Elevation is modelled as a signed square root; undo it here.
                float es = elevationPadded.Values[row + c];
                flat[r * w2 + c] = Math.Sign(es) * es * es;
            }
        }
        return flat;
    }

    /// <summary>
    /// Climate over a window, from the coarse map: temperature corrected to the window's own elevation with a
    /// locally fitted lapse rate, the other channels interpolated.
    /// </summary>
    /// <param name="i1">First row.</param>
    /// <param name="j1">First column.</param>
    /// <param name="i2">Row after the last.</param>
    /// <param name="j2">Column after the last.</param>
    /// <param name="elevation">The window's elevation, from <see cref="ComputeElevation"/>.</param>
    /// <param name="h">Rows.</param>
    /// <param name="w">Columns.</param>
    /// <param name="scratch">Where the result comes from.</param>
    /// <returns>The climate channels, channel-major.</returns>
    private float[] ComputeClimate(int i1, int j1, int i2, int j2, float[] elevation, int h, int w, Scratch scratch)
    {
        int s = 32 * _latentCompression; // native pixels covered by one coarse pixel

        int ci1 = FloorDiv(i1, s);
        int cj1 = FloorDiv(j1, s);
        int ci2 = -FloorDiv(-i2, s);
        int cj2 = -FloorDiv(-j2, s);

        const int window = 15;
        const int pad = (window - 1) / 2 + 1;

        int channels = _coarseChannels;

        // Fetched wider by the coast fill's reach, so every cell kept below sees all the land the
        // fill looks at whichever tile asks, and then cropped back.
        const int margin = CoastFill.Radius;
        using var work = new Scratch();
        FloatTensor coarseSlice = _coarse.GetSlice(
            new[] { 0, ci1 - pad - margin, cj1 - pad - margin },
            new[] { channels + 1, ci2 + pad + margin, cj2 + pad + margin }, work);
        int fh = ci2 - ci1 + 2 * (pad + margin), fw = cj2 - cj1 + 2 * (pad + margin);
        int fetchedPlane = fh * fw;
        var fetched = new float[channels][];
        for (int ch = 0; ch < channels; ch++)
        {
            fetched[ch] = new float[fetchedPlane];
            for (int px = 0; px < fetchedPlane; px++)
            {
                float weight = coarseSlice.Data[channels * fetchedPlane + px];
                fetched[ch][px] = weight > 1e-6f ? coarseSlice.Data[ch * fetchedPlane + px] / weight : 0f;
            }
        }

        // The model's climate over the sea is filler; give the sea its shore's climate before any
        // of it is spread onto land (see CoastFill).
        if (_coastFill) CoastFill.Apply(fetched, fh, fw);

        int ch2 = ci2 + pad - (ci1 - pad);
        int cw = cj2 + pad - (cj1 - pad);
        int coarsePlane = ch2 * cw;
        var coarseMap = new float[channels][];
        for (int ch = 0; ch < channels; ch++)
        {
            coarseMap[ch] = new float[coarsePlane];
            for (int r = 0; r < ch2; r++)
                Array.Copy(fetched[ch], (r + margin) * fw + margin, coarseMap[ch], r * cw, cw);
        }

        // Coarse elevation with the sqrt undone; ocean pixels clamp to zero as in Python.
        var coarseElevation = new float[coarsePlane];
        for (int px = 0; px < coarsePlane; px++)
        {
            float v = Math.Max(0f, coarseMap[0][px]);
            coarseElevation[px] = v * v;
        }

        float[][][] lapse = LaplacianUtils.LocalBaselineTemperature(
            To2D(coarseMap[2], ch2, cw), To2D(coarseElevation, ch2, cw), window, 0.02f);
        int lh = lapse[0].Length, lw = lapse[0][0].Length;

        const int centralPad = window / 2;
        int cenH = ch2 - 2 * centralPad, cenW = cw - 2 * centralPad;
        var centralCoarse = new float[channels][][];
        for (int ch = 0; ch < channels; ch++)
        {
            centralCoarse[ch] = CropArray(To2D(coarseMap[ch], ch2, cw), centralPad, centralPad, cenH, cenW);
        }

        int planes = ClimatePlane.CountFor(_coarseSpec);
        float[] climate = scratch.Floats(planes * h * w);

        // Story structure climates, per column; in coarse model pixels, a native pixel is n / s.
        float toModel = (float)_pooling.Factor / s;
        List<CoarseConditioningSite> sites = CoarseConditioningSite.ClimateSitesNear(
            _sites, i1 * toModel, j1 * toModel, (i1 + h) * toModel, (j1 + w) * toModel);
        int plane = h * w;
        for (int r = 0; r < h; r++)
        {
            float gridY = (i1 + r + 0.5f) / s - ci1 + 0.5f;
            for (int c = 0; c < w; c++)
            {
                float gridX = (j1 + c + 0.5f) / s - cj1 + 0.5f;
                int idx = r * w + c;

                float tBase = BilinearSample2D(lapse[0], lh, lw, gridY, gridX);
                // Altitude cooling adds to the model's own fitted rate rather than scaling it: that
                // rate is often shallow, a few degrees a kilometre, and tripling it barely showed,
                // while the air above the ground cooled at the game-side reference rate times the
                // setting. Extra cooling at the reference rate keeps the two the same.
                float beta = BilinearSample2D(lapse[1], lh, lw, gridY, gridX)
                             - (_altitudeCooling - 1f) * ClimateScale.ReferenceLapseCPerKm / 1000f;

                climate[idx] = tBase + beta * Math.Max(0f, elevation[idx]);
                climate[plane + idx] = BilinearSample2D(centralCoarse[3], cenH, cenW, gridY, gridX);
                climate[2 * plane + idx] = BilinearSample2D(centralCoarse[4], cenH, cenW, gridY, gridX);
                climate[3 * plane + idx] = BilinearSample2D(centralCoarse[5], cenH, cenW, gridY, gridX);
                climate[4 * plane + idx] = beta;
                if (sites != null)
                {
                    float coarseTemperature = BilinearSample2D(centralCoarse[2], cenH, cenW, gridY, gridX);
                    CoarseConditioningSite.BlendColumn(sites, (i1 + r + 0.5f) * toModel, (j1 + c + 0.5f) * toModel,
                        coarseTemperature, climate, plane, idx);
                }

                // The cycle channels and the diurnal range are as smooth as the coarse map; only
                // temperature has detail at this resolution.
                for (int k = ClimatePlane.TemperatureShapeCos; k < planes; k++)
                {
                    int coarseChannel = k - ClimatePlane.TemperatureShapeCos + CoarseChannel.TemperatureShapeCos;
                    climate[k * plane + idx] = BilinearSample2D(centralCoarse[coarseChannel], cenH, cenW, gridY, gridX);
                }
            }
        }
        return climate;
    }
}

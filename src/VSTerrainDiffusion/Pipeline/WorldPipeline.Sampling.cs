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
        float[] elevation = ComputeElevation(i1, j1, i2, j2, scratch);
        float[] climate = withClimate ? ComputeClimate(i1, j1, i2, j2, elevation, scratch) : null;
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
        ComputeElevation(i1, j1, i2, j2, scratch);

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
        ComputeClimate(i1, j1, i2, j2, elevation, scratch);

    /// <summary>
    /// The climate of the coarse map alone, over [i1,i2) x [j1,j2): as <see cref="GetClimate(int, int, int, int, float[])"/>,
    /// but with each column's temperature the coarse map's own, interpolated between cells (the temperature at a
    /// cell's mean elevation), rather than brought to any ground with the lapse rate. The other channels and the
    /// story locations are as there. Needs no terrain, so a caller that may not wait on the inference device (a river
    /// drawing) can read it: it reads only the coarse map, on the calling thread.
    /// </summary>
    /// <param name="i1">First row.</param>
    /// <param name="j1">First column.</param>
    /// <param name="i2">Row after the last.</param>
    /// <param name="j2">Column after the last.</param>
    public float[] GetCoarseClimate(int i1, int j1, int i2, int j2) =>
        ComputeClimate(i1, j1, i2, j2, elevation: null, Scratch.Unpooled);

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
    /// <para>For drawing them before the read starts, away from the device (the tile line's inputs). The answer holds
    /// while the caches do: the latent and decoder stages' thread only (the device thread).</para>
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
    /// upsampled, then decoded from the model's signed square-root scale to metres (<see cref="ReadElevationInputs"/>
    /// then <see cref="DecodeElevation"/>).
    /// </summary>
    /// <param name="i1">First row.</param>
    /// <param name="j1">First column.</param>
    /// <param name="i2">Row after the last.</param>
    /// <param name="j2">Column after the last.</param>
    /// <param name="scratch">Where the result comes from; the rasters in between come from a scratch of its own.</param>
    /// <returns>Metres, row-major.</returns>
    private float[] ComputeElevation(int i1, int j1, int i2, int j2, Scratch scratch)
    {
        using var work = new Scratch();
        return DecodeElevation(ReadElevationInputs(i1, j1, i2, j2, work), scratch);
    }

    /// <summary>
    /// What the elevation of one window is decoded from, copied out of the latent and decoder stages: the residual
    /// and the latents over the window's read range (<see cref="ElevationReadRange"/>). Holding these, the decoding
    /// (<see cref="DecodeElevation"/>) needs nothing more from the stages, so it can run on any thread while they
    /// move on.
    /// </summary>
    internal sealed class ElevationInputs
    {
        /// <summary>The window asked for: first row, first column, row and column after the last.</summary>
        public required (int I1, int J1, int I2, int J2) Window { get; init; }

        /// <summary>The native pixels read for it (<see cref="ElevationReadRange"/>).</summary>
        public required (int I1, int J1, int I2, int J2) Read { get; init; }

        /// <summary>The decoder's residual over <see cref="Read"/>: [2, rows, columns], the residual then its blend weight.</summary>
        public required FloatTensor Residual { get; init; }

        /// <summary>The final latents over <see cref="Read"/> in latent pixels: [6, rows, columns].</summary>
        public required FloatTensor Latents { get; init; }
    }

    /// <summary>
    /// Copies out what the elevation of [i1,i2) x [j1,j2) is decoded from, computing the windows not cached. The
    /// latent and decoder stages' thread only (the device thread).
    /// </summary>
    /// <param name="i1">First row.</param>
    /// <param name="j1">First column.</param>
    /// <param name="i2">Row after the last.</param>
    /// <param name="j2">Column after the last.</param>
    /// <param name="scratch">Where the copies come from; they live as long as it does.</param>
    internal ElevationInputs ReadElevationInputs(int i1, int j1, int i2, int j2, Scratch scratch)
    {
        int lc = _latentCompression;
        (int pi1, int pj1, int pi2, int pj2) = ElevationReadRange(i1, j1, i2, j2);
        return new ElevationInputs
        {
            Window = (i1, j1, i2, j2),
            Read = (pi1, pj1, pi2, pj2),
            Residual = _residual.GetSlice(new[] { 0, pi1, pj1 }, new[] { 2, pi2, pj2 }, scratch),
            Latents = _latents.GetSlice(new[] { 0, pi1 / lc, pj1 / lc }, new[] { 6, pi2 / lc, pj2 / lc }, scratch),
        };
    }

    /// <summary>
    /// Decodes a window's elevation from what <see cref="ReadElevationInputs"/> copied out: the low-frequency channel
    /// denoised against the residual, the two recombined, the read range cropped back to the window, and the signed
    /// square root undone. The read range pads the window by the smoothing's reach, so a pixel's value hardly depends
    /// on the window (the edge extrapolation still reaches it, with a weight of about 0.002). Any thread: reads only
    /// the pipeline's fixed constants.
    /// </summary>
    /// <param name="inputs">The window's inputs.</param>
    /// <param name="scratch">Where the result comes from; the rasters in between come from a scratch of its own.</param>
    /// <returns>Metres, row-major.</returns>
    internal float[] DecodeElevation(ElevationInputs inputs, Scratch scratch)
    {
        int lc = _latentCompression;
        (int pi1, int pj1, int pi2, int pj2) = inputs.Read;
        (int i1, int j1, int i2, int j2) = inputs.Window;
        int ph = pi2 - pi1, pw = pj2 - pj1;
        using var work = new Scratch();

        float[] residualData = inputs.Residual.Data;
        Grid residual = Grid.Create(ph, pw, work);
        for (int idx = 0; idx < ph * pw; idx++)
        {
            float w = residualData[ph * pw + idx];
            float v = w > 1e-6f ? residualData[idx] / w : 0f;
            residual.Values[idx] = v * _residualStd + _residualMean;
        }

        int lh = ph / lc, lw = pw / lc;
        float[] latentData = inputs.Latents.Data;
        Grid lowFrequency = Grid.Create(lh, lw, work);
        for (int idx = 0; idx < lh * lw; idx++)
        {
            float w = latentData[5 * lh * lw + idx];
            float v = w > 1e-6f ? latentData[4 * lh * lw + idx] / w : 0f;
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
    /// Computes, in one pass, every latent and decoder window the elevation reads of <paramref name="windows"/> need,
    /// so the latent stage runs its batches across all of them (a batch's windows may come from different reads;
    /// <see cref="InfiniteTensor"/> always runs full batches, so the result does not depend on how they are grouped).
    /// The reads then find their windows cached, unless the cache is too small to hold them all, when they compute
    /// again what was dropped. The latent and decoder stages' thread only (the device thread).
    /// </summary>
    /// <param name="windows">The windows to be read (first row, first column, row and column after the last).</param>
    internal void EnsureElevation(IReadOnlyList<(int I1, int J1, int I2, int J2)> windows)
    {
        (List<int[][]> residualRanges, List<int[][]> latentRanges) = ElevationReadRanges(windows);
        _residual.EnsureComputed(residualRanges);
        _latents.EnsureComputed(latentRanges);
    }

    /// <summary>
    /// Pins, until disposed, every cached window the elevation reads of <paramref name="windows"/> would use, down to
    /// what the uncached ones are computed from (<see cref="InfiniteTensor.PinFrontier"/>): reading them then asks for
    /// exactly the river drawings <see cref="RiverWindowsToDraw"/> finds now, however much else is computed meanwhile.
    /// The latent and decoder stages' thread only (the device thread).
    /// </summary>
    internal IDisposable PinElevation(IReadOnlyList<(int I1, int J1, int I2, int J2)> windows)
    {
        (List<int[][]> residualRanges, List<int[][]> latentRanges) = ElevationReadRanges(windows);
        IDisposable residual = _residual.PinFrontier(residualRanges);
        try
        {
            return new Pins(residual, _latents.PinFrontier(latentRanges));
        }
        catch
        {
            residual.Dispose();
            throw;
        }
    }

    /// <summary>Two pins released together.</summary>
    private sealed class Pins : IDisposable
    {
        private readonly IDisposable _first, _second;
        public Pins(IDisposable first, IDisposable second) => (_first, _second) = (first, second);

        public void Dispose()
        {
            _second.Dispose();
            _first.Dispose();
        }
    }

    /// <summary>The residual and latent slices the elevation reads of <paramref name="windows"/> copy.</summary>
    private (List<int[][]> Residual, List<int[][]> Latent) ElevationReadRanges(IReadOnlyList<(int I1, int J1, int I2, int J2)> windows)
    {
        int lc = _latentCompression;
        var residualRanges = new List<int[][]>(windows.Count);
        var latentRanges = new List<int[][]>(windows.Count);
        foreach ((int i1, int j1, int i2, int j2) in windows)
        {
            (int pi1, int pj1, int pi2, int pj2) = ElevationReadRange(i1, j1, i2, j2);
            residualRanges.Add(new[] { new[] { 0, 2 }, new[] { pi1, pi2 }, new[] { pj1, pj2 } });
            latentRanges.Add(new[] { new[] { 0, 6 }, new[] { pi1 / lc, pi2 / lc }, new[] { pj1 / lc, pj2 / lc } });
        }
        return (residualRanges, latentRanges);
    }

    /// <summary>
    /// The device time, in milliseconds, that reading the elevation of [i1,i2) x [j1,j2) would cost: the latent and
    /// decoder windows it would compute, each at its model's measured time per window, leaving out those already in
    /// <paramref name="planned"/> (windows other reads of the same round compute). Computes nothing. The latent and
    /// decoder stages' thread only (the device thread).
    /// </summary>
    /// <param name="i1">First row.</param>
    /// <param name="j1">First column.</param>
    /// <param name="i2">Row after the last.</param>
    /// <param name="j2">Column after the last.</param>
    /// <param name="planned">Windows already counted this round, by <see cref="WindowKey"/>.</param>
    /// <param name="plan">Whether to add this read's windows to <paramref name="planned"/>: it joins the round.</param>
    internal double ElevationCost(int i1, int j1, int i2, int j2, ISet<string> planned, bool plan)
    {
        int lc = _latentCompression;
        (int pi1, int pj1, int pi2, int pj2) = ElevationReadRange(i1, j1, i2, j2);
        double cost = 0;
        void Found(string id, int[] windowIndex)
        {
            string key = WindowKey(id, windowIndex);
            if (plan ? !planned.Add(key) : planned.Contains(key)) return;
            cost += WindowCost(id);
        }

        _residual.CollectUncomputed(new[] { new[] { new[] { 0, 2 }, new[] { pi1, pi2 }, new[] { pj1, pj2 } } },
                                    TileStoreIds, Found);
        _latents.CollectUncomputed(new[] { new[] { new[] { 0, 6 }, new[] { pi1 / lc, pi2 / lc }, new[] { pj1 / lc, pj2 / lc } } },
                                   TileStoreIds, Found);
        return cost;
    }

    /// <summary>Names one window of one stage, for sets of windows planned.</summary>
    private static string WindowKey(string tensorId, int[] windowIndex) => tensorId + ":" + string.Join(",", windowIndex);

    /// <summary>The latent and decoder stages' tensors, whose windows a read's cost counts.</summary>
    private static readonly IReadOnlySet<string> TileStoreIds =
        new HashSet<string> { InitialLatentId, DraftLatentId, SteppedLatentId, ResidualId };

    /// <summary>
    /// Measured milliseconds per window of the stage <paramref name="tensorId"/>: its model's time over the items it
    /// has run (a padded batch counts all its items, so this errs high); 1 before the model has run.
    /// </summary>
    private double WindowCost(string tensorId)
    {
        IModelRunner model = tensorId == ResidualId ? _decoderModel
            : RiverControlOn && SteeredLatentIds.Contains(tensorId) ? _controlledModel
            : tensorId == DraftLatentId && RiverControlOn ? _controlledModel
            : _baseModel;
        long items = model.RunItems;
        return items == 0 ? 1.0 : Math.Max(0.01, (double)model.RunMilliseconds / items);
    }

    /// <summary>
    /// Climate over a window, from the coarse map (<see cref="ReadClimateInputs"/> then <see cref="DecodeClimate"/>).
    /// </summary>
    /// <param name="i1">First row.</param>
    /// <param name="j1">First column.</param>
    /// <param name="i2">Row after the last.</param>
    /// <param name="j2">Column after the last.</param>
    /// <param name="elevation">
    /// The window's elevation, from <see cref="ComputeElevation"/>; null for the coarse map's own temperature
    /// (<see cref="GetCoarseClimate"/>).
    /// </param>
    /// <param name="scratch">Where the result comes from.</param>
    /// <returns>The climate channels, channel-major.</returns>
    private float[] ComputeClimate(int i1, int j1, int i2, int j2, float[] elevation, Scratch scratch)
    {
        using var work = new Scratch();
        return DecodeClimate(ReadClimateInputs(i1, j1, i2, j2, work), elevation, scratch);
    }

    /// <summary>Rows and columns of coarse cells the lapse-rate fit reads around a window (its 15-cell window's reach).</summary>
    private const int ClimateFitPad = (15 - 1) / 2 + 1;

    /// <summary>
    /// What the climate of one window is worked out from: the coarse map around it, copied out, so the working out
    /// (<see cref="DecodeClimate"/>) needs nothing more from the pipeline.
    /// </summary>
    internal sealed class ClimateInputs
    {
        /// <summary>The window: first row, first column, row and column after the last, in native pixels.</summary>
        public required (int I1, int J1, int I2, int J2) Window { get; init; }

        /// <summary>The coarse cells covering it: first row, first column, row and column after the last.</summary>
        public required (int I1, int J1, int I2, int J2) Cells { get; init; }

        /// <summary>
        /// The coarse map over <see cref="Cells"/> widened by the fit's reach and the coast fill's
        /// (<see cref="ClimateFitPad"/>, <see cref="CoastFill.Radius"/>): its channels then the blend weight.
        /// </summary>
        public required FloatTensor Coarse { get; init; }
    }

    /// <summary>
    /// Copies out the coarse map a window's climate is worked out from, computing the coarse windows not cached. Any
    /// thread, like every coarse read.
    /// </summary>
    /// <param name="i1">First row.</param>
    /// <param name="j1">First column.</param>
    /// <param name="i2">Row after the last.</param>
    /// <param name="j2">Column after the last.</param>
    /// <param name="scratch">Where the copy comes from; it lives as long as it does.</param>
    internal ClimateInputs ReadClimateInputs(int i1, int j1, int i2, int j2, Scratch scratch)
    {
        int s = 32 * _latentCompression; // native pixels covered by one coarse pixel
        int ci1 = FloorDiv(i1, s), cj1 = FloorDiv(j1, s);
        int ci2 = -FloorDiv(-i2, s), cj2 = -FloorDiv(-j2, s);

        // Fetched wider by the coast fill's reach, so every cell kept sees all the land the fill looks at whichever
        // tile asks, and then cropped back (DecodeClimate).
        const int reach = ClimateFitPad + CoastFill.Radius;
        FloatTensor coarse = _coarse.GetSlice(
            new[] { 0, ci1 - reach, cj1 - reach },
            new[] { _coarseChannels + 1, ci2 + reach, cj2 + reach }, scratch);
        return new ClimateInputs { Window = (i1, j1, i2, j2), Cells = (ci1, cj1, ci2, cj2), Coarse = coarse };
    }

    /// <summary>
    /// Works out a window's climate from its coarse map: temperature corrected to the window's own elevation with a
    /// locally fitted lapse rate, the other channels interpolated. Any thread: reads only the pipeline's fixed
    /// settings.
    /// </summary>
    /// <param name="inputs">The window's coarse map (<see cref="ReadClimateInputs"/>).</param>
    /// <param name="elevation">
    /// The window's elevation, metres, row-major; null to leave temperature at the coarse map's own, interpolated
    /// between cells, with no lapse correction (<see cref="GetCoarseClimate"/>).
    /// </param>
    /// <param name="scratch">Where the result comes from.</param>
    /// <returns>The climate channels, channel-major.</returns>
    internal float[] DecodeClimate(ClimateInputs inputs, float[] elevation, Scratch scratch)
    {
        int s = 32 * _latentCompression; // native pixels covered by one coarse pixel
        (int i1, int j1, int i2, int j2) = inputs.Window;
        (int ci1, int cj1, int ci2, int cj2) = inputs.Cells;
        int h = i2 - i1, w = j2 - j1;

        const int window = 15;
        const int pad = ClimateFitPad;

        int channels = _coarseChannels;
        const int margin = CoastFill.Radius;
        FloatTensor coarseSlice = inputs.Coarse;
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

                // Altitude cooling adds to the model's own fitted rate rather than scaling it: that
                // rate is often shallow, a few degrees a kilometre, and tripling it barely showed,
                // while the air above the ground cooled at the game-side reference rate times the
                // setting. Extra cooling at the reference rate keeps the two the same.
                float beta = BilinearSample2D(lapse[1], lh, lw, gridY, gridX)
                             - (_altitudeCooling - 1f) * ClimateScale.ReferenceLapseCPerKm / 1000f;

                // The coarse map's temperature: the temperature at the cell's mean elevation. It is the
                // column's own without a ground to correct it to, and what story sites move from.
                float coarseTemperature = elevation == null || sites != null
                    ? BilinearSample2D(centralCoarse[2], cenH, cenW, gridY, gridX)
                    : 0f;
                climate[idx] = elevation == null
                    ? coarseTemperature
                    : BilinearSample2D(lapse[0], lh, lw, gridY, gridX) + beta * Math.Max(0f, elevation[idx]);
                climate[plane + idx] = BilinearSample2D(centralCoarse[3], cenH, cenW, gridY, gridX);
                climate[2 * plane + idx] = BilinearSample2D(centralCoarse[4], cenH, cenW, gridY, gridX);
                climate[3 * plane + idx] = BilinearSample2D(centralCoarse[5], cenH, cenW, gridY, gridX);
                climate[4 * plane + idx] = beta;
                if (sites != null)
                {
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

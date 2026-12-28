using System;
using VSTerrainDiffusion.Core;
using VSTerrainDiffusion.Pipeline;
using VSTerrainDiffusion.Tensors;
using static VSTerrainDiffusion.Core.IntMath;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>Queries answered by the coarse model alone, without generating a tile.</summary>
public sealed partial class TerrainDiffusionProvider
{
    /// <summary>
    /// Converts a place in world blocks to coarse model pixels: I along Z, J along X, the grid
    /// <see cref="CoarseConditioningSite"/> works in. Pooling makes the model's grid finer than the map's.
    /// </summary>
    public static (float I, float J, float PerBlock) CoarseModelPixel(DiffusionWorldSettings settings, double blockX, double blockZ)
    {
        float perBlock = settings.CoarsePooling.Factor / (float)(Math.Max(1, settings.Scale) * CoarseCellNativePixels);
        return ((float)((blockZ - settings.OriginBlockZ) * perBlock), (float)((blockX - settings.OriginBlockX) * perBlock), perBlock);
    }

    /// <summary>
    /// Everything the coarse stage was told and everything it answered at one world position, for
    /// the debug map.
    ///
    /// Read once per terrain tile, because a coarse cell - 512 blocks at the default scale - is wider
    /// than a tile, so there is no detail below this to lose.
    /// </summary>
    public readonly struct CoarseProbe
    {
        /// <summary>What the model was asked for: elevation m, temperature C, BIO4, mm, BIO15.</summary>
        public readonly float[] Conditioning;

        /// <summary>What it produced, in the same order and units.</summary>
        public readonly float[] Output;

        /// <summary>How much of the cell the world's ocean map calls sea, or -1 without one.</summary>
        public readonly float SeaFraction;

        /// <summary>Bundles one probe's readings.</summary>
        /// <param name="conditioning">What the model was asked for.</param>
        /// <param name="output">What it produced.</param>
        /// <param name="seaFraction">Sea share of the cell, or -1.</param>
        public CoarseProbe(float[] conditioning, float[] output, float seaFraction)
        {
            Conditioning = conditioning;
            Output = output;
            SeaFraction = seaFraction;
        }
    }

    /// <summary>
    /// What the coarse stage was told and what it answered in the cell containing a block column.
    /// </summary>
    /// <param name="blockX">Column X.</param>
    /// <param name="blockZ">Column Z.</param>
    /// <returns>The probe, or null where the cell has no weight or the coarse stage failed.</returns>
    public CoarseProbe? ProbeCoarseAt(int blockX, int blockZ)
    {
        int coarseToNative = CoarseCellNativePixels;
        int scale = Math.Max(1, _settings.Scale);
        int i = FloorDiv((blockZ - _settings.OriginBlockZ) / scale, coarseToNative);
        int j = FloorDiv((blockX - _settings.OriginBlockX) / scale, coarseToNative);

        try
        {
            FloatTensor coarse = CoarseSlice(i, j, i + 1, j + 1);

            // The last channel is the blend weight every other channel has to be divided by.
            float weight = coarse.Data[_pipeline.CoarseSpec.WeightChannel];
            if (weight <= 1e-6f) return null;

            float elevation = coarse.Data[0] / weight;
            var output = new[]
            {
                Math.Sign(elevation) * elevation * elevation,   // signed square-root space
                coarse.Data[2] / weight,                        // BIO1 mean annual temperature
                coarse.Data[3] / weight,                        // BIO4 temperature seasonality
                coarse.Data[4] / weight,                        // BIO12 annual precipitation
                coarse.Data[5] / weight                         // BIO15 precipitation CV
            };

            return new CoarseProbe(
                _pipeline.CoarseConditioningAt(i, j), output, _pipeline.SeaFractionAt(i, j) ?? -1f);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The coarse model this world runs, and so which channels <see cref="CoarseChannelsAt"/> fills.</summary>
    public CoarseModelSpec CoarseSpec => _pipeline.CoarseSpec;

    /// <summary>
    /// Every channel of the coarse model at a block column, in the units of <see cref="CoarseChannel"/>
    /// except that elevation and its fifth percentile are metres. Bilinear between coarse cell
    /// centres, as the pipeline samples its climate. The coarse map is the model's raw output: none
    /// of the world's climate settings are in it (<see cref="TerrainTile"/> has those for the four
    /// annual channels). False on failure.
    /// </summary>
    public bool CoarseChannelsAt(double blockX, double blockZ, Span<float> channels)
    {
        CoarseCellAt(blockX, blockZ, out int i0, out int j0, out float fi, out float fj);
        int count = _pipeline.CoarseSpec.Channels;
        Span<float> corners = stackalloc float[4 * count];
        if (!CoarseCorners(i0, j0, corners)) return false;
        InterpolateCorners(corners, count, fi, fj, channels);
        return true;
    }

    /// <summary>
    /// The coarse cell whose centre is at or before a block column on both axes, and how far the
    /// column lies towards the next centres (0 to 1): the 2x2 cells <see cref="CoarseCorners"/>
    /// reads, and the weights to blend them with.
    /// </summary>
    public void CoarseCellAt(double blockX, double blockZ, out int i0, out int j0, out float fi, out float fj)
    {
        int scale = Math.Max(1, _settings.Scale);
        int cells = CoarseCellNativePixels;
        double ci = ((blockZ - _settings.OriginBlockZ) / scale + 0.5) / cells - 0.5;
        double cj = ((blockX - _settings.OriginBlockX) / scale + 0.5) / cells - 0.5;
        i0 = (int)Math.Floor(ci);
        j0 = (int)Math.Floor(cj);
        fi = (float)(ci - i0);
        fj = (float)(cj - j0);
    }

    /// <summary>
    /// The coarse channels of the 2x2 cells from (i0, j0), decoded to real units: corner k (0..3,
    /// row-major) of channel c at <c>c * 4 + k</c>. False if the coarse stage failed or a cell is
    /// missing.
    /// </summary>
    public bool CoarseCorners(int i0, int j0, Span<float> corners)
    {
        float[] data;
        try
        {
            data = CoarseSlice(i0, j0, i0 + 2, j0 + 2).Data;
        }
        catch (Exception)
        {
            return false;
        }
        return DecodeCoarse(data, 4, _pipeline.CoarseSpec, corners);
    }

    /// <summary>
    /// Decodes a coarse slice (<see cref="WorldPipeline.GetCoarseSlice"/>: each channel times the blend
    /// weight, then the weight) into real units, channel-major: channel c of cell k at
    /// <c>c * cells + k</c>, as far as <paramref name="values"/> reaches. Elevation and its fifth
    /// percentile are signed square roots of metres in the map and come out in metres; the rest are in
    /// their own units already (<see cref="CoarseChannel"/>). A cell with no weight - nothing the model
    /// made covers it - comes out NaN in every channel.
    /// </summary>
    /// <param name="slice">The slice's data.</param>
    /// <param name="cells">Cells in the slice.</param>
    /// <param name="spec">The coarse model that made it.</param>
    /// <param name="values">Receives the decoded channels.</param>
    /// <returns>False if any cell had no weight.</returns>
    private static bool DecodeCoarse(float[] slice, int cells, CoarseModelSpec spec, Span<float> values)
    {
        int channels = Math.Min(spec.Channels, values.Length / cells), weightBase = spec.WeightChannel * cells;
        bool complete = true;
        for (int k = 0; k < cells; k++)
        {
            float weight = slice[weightBase + k];
            if (weight <= 1e-6f)
            {
                complete = false;
                for (int ch = 0; ch < channels; ch++) values[ch * cells + k] = float.NaN;
                continue;
            }
            for (int ch = 0; ch < channels; ch++)
            {
                float value = slice[ch * cells + k] / weight;
                // Both elevations are signed square roots; the fifth percentile is fed to the base model
                // as it stands (WorldPipeline.Latent), so it is a root of its own, not a difference.
                if (ch is CoarseChannel.Elevation or CoarseChannel.ElevationP5) value = Math.Sign(value) * value * value;
                values[ch * cells + k] = value;
            }
        }
        return complete;
    }

    /// <summary>
    /// The coarse map over <paramref name="rows"/> x <paramref name="columns"/> cells from
    /// (<paramref name="i0"/>, <paramref name="j0"/>), decoded (<see cref="DecodeCoarse"/>): channel c of
    /// the cell at (row r, column q) at <c>c * rows * columns + r * columns + q</c>, NaN where the map has
    /// nothing. Never waits on the scheduler (<see cref="CoarseSlice"/>). Throws whatever the coarse stage
    /// throws.
    /// </summary>
    /// <param name="i0">First row (along Z).</param>
    /// <param name="j0">First column (along X).</param>
    /// <param name="rows">Rows.</param>
    /// <param name="columns">Columns.</param>
    internal float[] ReadCoarse(int i0, int j0, int rows, int columns)
    {
        FloatTensor slice = CoarseSlice(i0, j0, i0 + rows, j0 + columns);
        int cells = rows * columns;
        var values = new float[_pipeline.CoarseSpec.Channels * cells];
        DecodeCoarse(slice.Data, cells, _pipeline.CoarseSpec, values);
        return values;
    }

    /// <summary>Native pixels along one edge of a coarse cell, for the API's grid.</summary>
    internal static int CoarseCellPixels => CoarseCellNativePixels;

    /// <summary>Blends <see cref="CoarseCorners"/> output at fractions (fi, fj) into one value per channel.</summary>
    public static void InterpolateCorners(ReadOnlySpan<float> corners, int count, float fi, float fj, Span<float> channels)
    {
        for (int ch = 0; ch < count && ch < channels.Length; ch++)
        {
            int c = ch * 4;
            channels[ch] = (1 - fi) * ((1 - fj) * corners[c] + fj * corners[c + 1])
                           + fi * ((1 - fj) * corners[c + 2] + fj * corners[c + 3]);
        }
    }

    /// <summary>
    /// The coarse cell a block column lies in (the one whose centre is nearest on both axes): row
    /// <paramref name="i"/> along Z, column <paramref name="j"/> along X, as <see cref="CoarseCellAt"/> and
    /// <see cref="CoarseRegion"/> index them.
    /// </summary>
    public void CoarseIndexAt(double blockX, double blockZ, out int i, out int j)
    {
        CoarseCellAt(blockX, blockZ, out int i0, out int j0, out float fi, out float fj);
        i = fi < 0.5f ? i0 : i0 + 1;
        j = fj < 0.5f ? j0 : j0 + 1;
    }

    /// <summary>The block column at the centre of coarse cell (<paramref name="i"/>, <paramref name="j"/>).</summary>
    public (double X, double Z) CoarseCellCentre(int i, int j)
    {
        int scale = Math.Max(1, _settings.Scale), cells = CoarseCellNativePixels;
        return (_settings.OriginBlockX + scale * ((j + 0.5) * cells - 0.5),
                _settings.OriginBlockZ + scale * ((i + 0.5) * cells - 0.5));
    }

    /// <summary>
    /// The first block (west, north) of coarse cell (<paramref name="i"/>, <paramref name="j"/>)'s box: the
    /// blocks nearer its centre than any other's, <see cref="CoarseCellBlocks"/> square. The boxes tile the
    /// world, each <see cref="CoarseCellBlocks"/> on from the last.
    /// </summary>
    public (int X, int Z) CoarseCellBox(int i, int j)
    {
        double half = 0.5 * Math.Max(1, _settings.Scale);
        return ((int)Math.Ceiling(_settings.OriginBlockX + (double)CoarseCellBlocks * j - half),
                (int)Math.Ceiling(_settings.OriginBlockZ + (double)CoarseCellBlocks * i - half));
    }

    /// <summary>The coarse cell whose box (<see cref="CoarseCellBox"/>) holds a block column.</summary>
    public (int I, int J) CoarseCellOfBlock(int blockX, int blockZ)
    {
        double half = 0.5 * Math.Max(1, _settings.Scale), size = CoarseCellBlocks;
        return ((int)Math.Floor((blockZ - _settings.OriginBlockZ + half) / size),
                (int)Math.Floor((blockX - _settings.OriginBlockX + half) / size));
    }

    /// <summary>
    /// The coarse model over a square of <paramref name="size"/>² coarse cells from (<paramref name="i0"/>,
    /// <paramref name="j0"/>), row-major, in real units: elevation in metres (sea at or below 0), annual
    /// precipitation in mm and mean annual temperature in °C. Computes the coarse windows it needs. False if
    /// the coarse stage failed or a cell came out empty.
    /// </summary>
    /// <param name="i0">First coarse row.</param>
    /// <param name="j0">First coarse column.</param>
    /// <param name="size">Cells per side of the square.</param>
    /// <param name="elevationM">Receives each cell's mean elevation, metres.</param>
    /// <param name="precipitationMm">Receives each cell's annual precipitation, mm.</param>
    /// <param name="temperatureC">Receives each cell's mean annual temperature, °C.</param>
    /// <param name="lowElevationM">Receives each cell's fifth percentile of elevation, metres (its valley
    /// floors), if not null.</param>
    public bool CoarseRegion(int i0, int j0, int size, float[] elevationM, float[] precipitationMm, float[] temperatureC,
                             float[] lowElevationM = null)
    {
        int cells = size * size, weightBase = _pipeline.CoarseSpec.WeightChannel * cells;
        float[] data;
        try
        {
            data = CoarseSlice(i0, j0, i0 + size, j0 + size).Data;
        }
        catch (Exception)
        {
            return false;
        }
        for (int k = 0; k < cells; k++)
        {
            float weight = data[weightBase + k];
            if (weight <= 1e-6f) return false;
            float root = data[CoarseChannel.Elevation * cells + k] / weight;
            elevationM[k] = Math.Sign(root) * root * root;
            if (lowElevationM != null)
            {
                // A signed square root, like the elevation
                float low = data[CoarseChannel.ElevationP5 * cells + k] / weight;
                lowElevationM[k] = Math.Sign(low) * low * low;
            }
            precipitationMm[k] = data[CoarseChannel.Precipitation * cells + k] / weight;
            temperatureC[k] = data[CoarseChannel.Temperature * cells + k] / weight;
        }
        return true;
    }

    /// <summary>Edge of one coarse cell in blocks: 512 at the default scale.</summary>
    public int CoarseCellBlocks => Math.Max(1, _settings.Scale) * CoarseCellNativePixels;

    /// <summary>Native pixels along one edge of a coarse cell.</summary>
    private static int CoarseCellNativePixels => 32 * WorldPipelineModelConfig.Instance.LatentCompression;

    /// <summary>
    /// Whether the coarse model puts sea at a block position, for Rivers to route from in place of
    /// the world's ocean map. The model follows that map only to within a coarse cell and sometimes
    /// overrides it outright, so rivers routed from the map end on the model's dry land. Never waits on
    /// the scheduler (<see cref="CoarseSlice"/>), since Rivers asks while building a region, which a river
    /// drawing can be waiting on.
    ///
    /// The coarse elevation is interpolated between the four cells around the position, in the
    /// model's own square-root units, so each Rivers zone - half a cell - gets its own answer.
    /// </summary>
    public bool IsCoarseSea(int blockX, int blockZ) => CoarseElevationRoot(blockX, blockZ) < 0.0;

    /// <summary>
    /// The coarse map over cells [ci0, ci1) x [cj0, cj1) (<see cref="WorldPipeline.GetCoarseSlice"/>): what
    /// every coarse question in this class reads.
    ///
    /// Read on the calling thread, never through the device. Some questions are asked by the threads tiles wait
    /// on - other mods' river drawing (<see cref="Api.IRiverInputSource"/>), the draft line's routing - and the
    /// device itself reads the coarse map while it makes tiles. The coarse stage has a lock of its own instead
    /// (<see cref="WorldPipeline"/>'s remarks), held only while coarse windows are computed or copied, and nothing
    /// waits on anything while holding it, so a coarse read never waits for longer than the coarse windows it
    /// computes.
    /// </summary>
    /// <param name="ci0">First cell row.</param>
    /// <param name="cj0">First cell column.</param>
    /// <param name="ci1">Row past the last.</param>
    /// <param name="cj1">Column past the last.</param>
    internal FloatTensor CoarseSlice(int ci0, int cj0, int ci1, int cj1)
    {
        return _pipeline.GetCoarseSlice(ci0, cj0, ci1, cj1);
    }

    /// <summary>
    /// A block's coarse coordinate along Z, as <see cref="CoarseSea"/> counts: cell rows, cell i's centre at i.
    /// </summary>
    /// <param name="blockZ">The block's Z.</param>
    internal double CoarseRowOf(int blockZ) =>
        (double)(blockZ - _settings.OriginBlockZ) / Math.Max(1, _settings.Scale) / CoarseCellNativePixels - 0.5;

    /// <summary>A block's coarse coordinate along X (<see cref="CoarseRowOf"/>).</summary>
    /// <param name="blockX">The block's X.</param>
    internal double CoarseColumnOf(int blockX) =>
        (double)(blockX - _settings.OriginBlockX) / Math.Max(1, _settings.Scale) / CoarseCellNativePixels - 0.5;

    /// <summary>
    /// The model's own sea, from the coarse map alone: where every river ends in a world that pins it
    /// (<see cref="DiffusionWorldSettings.ModelSea"/>), and in any world where rivers are routed before the
    /// terrain exists, since it never waits on the inference device.
    /// </summary>
    internal CoarseSea CoarseSea { get; }

    /// <summary>
    /// The ground Watersheds routes its streams over while they are drawn into the model: the coarse map
    /// roughened (<see cref="WorldGen.RoutingSurface"/>), built on first use.
    /// </summary>
    internal RoutingSurface RoutingSurface => _routingSurface.Value;

    /// <summary>Backing field of <see cref="RoutingSurface"/>.</summary>
    private readonly Lazy<RoutingSurface> _routingSurface;

    /// <summary>
    /// The rainfall rivers are routed by, from the coarse map alone (<see cref="WorldGen.RoutingClimate"/>), for
    /// mods that route rivers by rainfall while they are drawn into the model; built on first use.
    /// </summary>
    internal RoutingClimate RoutingClimate => _routingClimate.Value;

    /// <summary>Backing field of <see cref="RoutingClimate"/>.</summary>
    private readonly Lazy<RoutingClimate> _routingClimate;

    /// <summary>
    /// The coarse elevation at a block position, in the model's own signed-square-root units,
    /// interpolated between the four cells around it.
    /// </summary>
    private double CoarseElevationRoot(int blockX, int blockZ)
    {
        double ci = CoarseRowOf(blockZ), cj = CoarseColumnOf(blockX);
        int i0 = (int)Math.Floor(ci), j0 = (int)Math.Floor(cj);
        double fi = ci - i0, fj = cj - j0;

        // Channel 0 is the blended elevation and the last channel the blend weight it is divided by.
        float[] data = CoarseSlice(i0, j0, i0 + 2, j0 + 2).Data;
        int weight = 4 * _pipeline.CoarseSpec.WeightChannel;
        double Cell(int r, int c)
        {
            int k = r * 2 + c;
            return data[weight + k] > 1e-6f ? data[k] / data[weight + k] : 0.0;
        }
        return (1 - fi) * ((1 - fj) * Cell(0, 0) + fj * Cell(0, 1)) +
               fi * ((1 - fj) * Cell(1, 0) + fj * Cell(1, 1));
    }
}

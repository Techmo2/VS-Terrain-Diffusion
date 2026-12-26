using System;
using System.Collections.Generic;
using VSTerrainDiffusion.Core;
using VSTerrainDiffusion.Pipeline;
using static VSTerrainDiffusion.Core.IntMath;

namespace VSTerrainDiffusion.WorldGen.Device;

/// <summary>
/// How one terrain tile is made from the pipeline, in two halves that run on different threads:
/// <list type="number">
/// <item><b>On the device thread</b>, what the tile needs from the pipeline's stages is computed and copied out
/// (<see cref="ReadInputs"/>): the residual and latents over its native window, and the coarse map its climate comes
/// from. That is all the stages are needed for.</item>
/// <item><b>On a finishing worker</b>, the copies become the tile (<see cref="Finish"/>): the elevation decoded, the
/// detail amplified, upsampled to blocks at scales above 1, slope and slope detail added, and elevation and climate
/// converted to the world's blocks and settings. Nothing there touches the stages, so the device moves on to the
/// next round meanwhile.</item>
/// </list>
///
/// <para>Together they compute exactly what the provider's single-threaded tile build did: the same windows of the
/// same stages, decoded the same way. A tile is the same whichever thread finishes it and whatever else was in its
/// round.</para>
/// </summary>
internal sealed class TileBuilder
{
    /// <summary>The pipeline; its latent and decoder stages are the device thread's.</summary>
    private readonly WorldPipeline _pipeline;

    /// <summary>The world's grid, height mapping and climate corrections.</summary>
    private readonly DiffusionWorldSettings _settings;

    /// <summary>Amplifies the model's detail on flat ground; null when off.</summary>
    private readonly DetailAmplification _amplification;

    /// <summary>Edge of a tile, in blocks.</summary>
    private readonly int _tileSize;

    /// <summary>A builder for <paramref name="tileSize"/>-block tiles of one world.</summary>
    public TileBuilder(WorldPipeline pipeline, DiffusionWorldSettings settings, DetailAmplification amplification, int tileSize)
    {
        _pipeline = pipeline;
        _settings = settings;
        _amplification = amplification;
        _tileSize = tileSize;
    }

    /// <summary>What a finishing worker needs to make one tile, and the scratch its copies live in.</summary>
    internal sealed class TileInputs : IDisposable
    {
        /// <summary>The tile's coordinates among tiles.</summary>
        public required int TileX { get; init; }

        /// <summary>The tile's coordinates among tiles.</summary>
        public required int TileZ { get; init; }

        /// <summary>The model's elevation over <see cref="Geometry.ElevationRead"/>.</summary>
        public required WorldPipeline.ElevationInputs Elevation { get; init; }

        /// <summary>The coarse map over <see cref="Geometry.ClimateWindow"/>.</summary>
        public required WorldPipeline.ClimateInputs Climate { get; init; }

        /// <summary>
        /// Where the copies come from, and every raster of the tile's finishing after them: made on the device thread,
        /// owned by the finishing worker once handed over, disposed when the tile is built.
        /// </summary>
        public required Scratch Scratch { get; init; }

        /// <summary>Gives the scratch back.</summary>
        public void Dispose() => Scratch.Dispose();
    }

    /// <summary>Where one tile reads the model, in native pixels (rows along Z, columns along X).</summary>
    /// <param name="Native">The window the tile is built from: the tile and the border its kernels read.</param>
    /// <param name="ElevationRead">
    /// <see cref="Native"/> widened by the detail amplification's reach (<see cref="DetailAmplification.MarginPixels"/>):
    /// the elevation read, and so the window whose rivers must be drawn first.
    /// </param>
    /// <param name="ClimateWindow">The window the climate is worked out over.</param>
    private readonly record struct Geometry((int I1, int J1, int I2, int J2) Native, (int I1, int J1, int I2, int J2) ElevationRead,
                                            (int I1, int J1, int I2, int J2) ClimateWindow);

    /// <summary>The tile's windows; see <see cref="Geometry"/>.</summary>
    private Geometry GeometryOf(int tileX, int tileZ)
    {
        int size = _tileSize, scale = _settings.Scale;

        // The model is sampled relative to its own origin, which sits at the centre of the world.
        int blockX = tileX * size - _settings.OriginBlockX;
        int blockZ = tileZ * size - _settings.OriginBlockZ;

        (int, int, int, int) native, climate;
        if (scale <= 1)
        {
            // Native pixels are blocks: the tile with a one-pixel border for the slope kernel; the climate over the tile.
            native = (blockZ - 1, blockX - 1, blockZ + size + 1, blockX + size + 1);
            climate = (blockZ, blockX, blockZ + size, blockX + size);
        }
        else
        {
            // The native pixels under the tile, padded by the upsampling kernel's reach (which also covers the slope
            // kernel's one block); the climate over the same window, upsampled with the elevation.
            const int pad = ElevationUpsampler.PaddingPixels;
            native = (FloorDiv(blockZ, scale) - pad, FloorDiv(blockX, scale) - pad,
                      -FloorDiv(-(blockZ + size), scale) + pad, -FloorDiv(-(blockX + size), scale) + pad);
            climate = native;
        }

        int margin = _amplification?.MarginPixels ?? 0;
        (int i1, int j1, int i2, int j2) = native;
        return new Geometry(native, (i1 - margin, j1 - margin, i2 + margin, j2 + margin), climate);
    }

    // ---------------------------------------------------------------- the device thread

    /// <summary>The window a tile's elevation is read over. Any thread.</summary>
    public (int I1, int J1, int I2, int J2) ElevationWindow(int tileX, int tileZ) => GeometryOf(tileX, tileZ).ElevationRead;

    /// <summary>
    /// The river windows reading the tile would ask to be drawn: those of the steered latent windows it would compute
    /// that are not cached (<see cref="WorldPipeline.RiverWindowsToDraw"/>). Device thread only.
    /// </summary>
    public IReadOnlyList<(int Row, int Column, int Size)> RiverWindowsFor(int tileX, int tileZ)
    {
        (int i1, int j1, int i2, int j2) = GeometryOf(tileX, tileZ).ElevationRead;
        return _pipeline.RiverWindowsToDraw(i1, j1, i2, j2);
    }

    /// <summary>
    /// The device time reading the tile would cost beyond what is cached and what <paramref name="planned"/> holds
    /// (<see cref="WorldPipeline.ElevationCost"/>). Device thread only.
    /// </summary>
    public double CostOf(int tileX, int tileZ, ISet<string> planned, bool plan)
    {
        (int i1, int j1, int i2, int j2) = GeometryOf(tileX, tileZ).ElevationRead;
        return _pipeline.ElevationCost(i1, j1, i2, j2, planned, plan);
    }

    /// <summary>
    /// Pins what the elevation reads of a round's tiles would use (<see cref="WorldPipeline.PinElevation"/>), so they
    /// need no river drawing beyond those claimed when the pin was taken. Device thread only.
    /// </summary>
    public IDisposable Pin(IReadOnlyList<(int I1, int J1, int I2, int J2)> elevationWindows) =>
        _pipeline.PinElevation(elevationWindows);

    /// <summary>Computes every window a round of tiles reads, in one pass (<see cref="WorldPipeline.EnsureElevation"/>). Device thread only.</summary>
    public void EnsureComputed(IReadOnlyList<(int I1, int J1, int I2, int J2)> elevationWindows) =>
        _pipeline.EnsureElevation(elevationWindows);

    /// <summary>
    /// Copies out of the pipeline what the tile is made from, computing what is not cached. Device thread only; the
    /// result is the caller's to hand to a finishing worker, which disposes it.
    /// </summary>
    public TileInputs ReadInputs(int tileX, int tileZ)
    {
        Geometry geometry = GeometryOf(tileX, tileZ);
        var scratch = new Scratch();
        try
        {
            (int ei1, int ej1, int ei2, int ej2) = geometry.ElevationRead;
            (int ci1, int cj1, int ci2, int cj2) = geometry.ClimateWindow;
            return new TileInputs
            {
                TileX = tileX,
                TileZ = tileZ,
                Elevation = _pipeline.ReadElevationInputs(ei1, ej1, ei2, ej2, scratch),
                Climate = _pipeline.ReadClimateInputs(ci1, cj1, ci2, cj2, scratch),
                Scratch = scratch,
            };
        }
        catch
        {
            scratch.Dispose();
            throw;
        }
    }

    // ---------------------------------------------------------------- a finishing worker

    /// <summary>
    /// Makes the tile from its inputs. Any thread: touches nothing of the pipeline but its fixed constants. Every
    /// raster on the way is borrowed from the inputs' scratch, given back by the caller when it disposes them; only the
    /// tile's own planes are new.
    /// </summary>
    public TerrainTile Finish(TileInputs inputs)
    {
        int size = _tileSize, scale = _settings.Scale;
        Scratch scratch = inputs.Scratch;
        Geometry geometry = GeometryOf(inputs.TileX, inputs.TileZ);
        var tile = new TerrainTile(inputs.TileX * size, inputs.TileZ * size, size);
        int blockX = tile.BlockX - _settings.OriginBlockX;
        int blockZ = tile.BlockZ - _settings.OriginBlockZ;
        float pixelSizeMeters = _settings.MetersPerBlock;

        (float[] nativeElevation, float[] amplified) = DecodeNative(inputs, geometry, scratch);
        (int ni1, int nj1, int ni2, int nj2) = geometry.Native;
        int nh = ni2 - ni1, nw = nj2 - nj1;

        float[] elevation, elevationPadded, climate;

        // The model's own ground, which its temperature is for: the detail amplification and the slope detail move it.
        float[] modelElevation;

        if (scale <= 1)
        {
            // Native pixels are blocks: the window is the tile with a one-pixel border.
            elevationPadded = amplified;
            elevation = TileRaster.Crop(elevationPadded, size + 2, 1, 1, size, size, scratch);
            modelElevation = TileRaster.Crop(nativeElevation, size + 2, 1, 1, size, size, scratch);
            climate = _pipeline.DecodeClimate(inputs.Climate, modelElevation, scratch);
        }
        else
        {
            // Upsampled to block resolution in the model's own units (ElevationUpsampler), then cropped to the tile.
            const int pad = ElevationUpsampler.PaddingPixels;
            int padUp = pad * scale;
            int cropI = padUp + (blockZ - (ni1 + pad) * scale);
            int cropJ = padUp + (blockX - (nj1 + pad) * scale);
            int upW = nw * scale;

            float[] nativeClimate = _pipeline.DecodeClimate(inputs.Climate, nativeElevation, scratch);
            float[] elevationUp = ElevationUpsampler.Upsample(amplified, nh, nw, scale, scratch);
            elevation = TileRaster.Crop(elevationUp, upW, cropI, cropJ, size, size, scratch);
            elevationPadded = TileRaster.Crop(elevationUp, upW, cropI - 1, cropJ - 1, size + 2, size + 2, scratch);
            climate = TileRaster.UpsampleClimate(nativeClimate, nh, nw, cropI, cropJ, size, size, nh * scale, nw * scale,
                scratch);

            // Unamplified, the model's ground is the same upsampling of the same pixels.
            modelElevation = ReferenceEquals(amplified, nativeElevation)
                ? scratch.Copy(elevation)
                : TileRaster.Crop(ElevationUpsampler.Upsample(nativeElevation, nh, nw, scale, scratch), upW, cropI, cropJ,
                    size, size, scratch);
        }

        float[] slope = TileRaster.SobelSlope(elevationPadded, size, size, pixelSizeMeters, scratch);
        TileRaster.AddSlopeNoise(elevation, slope, blockX, blockZ, size, pixelSizeMeters,
            WorldPipelineModelConfig.Instance.NativeResolution, _settings.SlopeDetailStrength);

        int plane = size * size;
        for (int index = 0; index < plane; index++)
        {
            float meters = elevation[index];
            tile.ElevationMeters[index] = meters;
            tile.SurfaceY[index] = _settings.ElevationToBlockY(meters);
            tile.Slope[index] = slope[index];

            if (climate == null) continue;

            // Whatever the world's global climate settings and its latitude bands did not get from the model is
            // applied here rather than at the climate map, so that everything reading a tile - the map, the freeze
            // line, the surface rules, the seasons - sees one consistent climate. Rows run along Z, which is the axis
            // latitude is measured on.
            //
            // The model's temperature is for its own ground, sea-level baseline plus the local lapse rate times
            // elevation; the detail amplification and the slope detail moved the ground since, so it moves with it.
            int columnZ = tile.BlockZ + index / size;
            float temperature = climate[index]
                + climate[4 * plane + index] * (Math.Max(0f, meters) - Math.Max(0f, modelElevation[index]));
            tile.TemperatureC[index] = _settings.WorldTemperature(temperature, columnZ);
            tile.TemperatureSeasonality[index] = climate[plane + index];
            tile.PrecipitationMm[index] =
                Math.Max(0f, _settings.WorldPrecipitation(climate[2 * plane + index], columnZ));
            tile.PrecipitationCv[index] = Math.Max(0f, climate[3 * plane + index]);
        }

        return tile;
    }

    /// <summary>
    /// The model's elevation over the tile's native window, and the same as the detail amplification shapes it (the
    /// very same array where nothing is amplified). The amplification reads its margin around the window, which is
    /// why the elevation was read that much wider; it is cropped back here.
    /// </summary>
    private (float[] Elevation, float[] Amplified) DecodeNative(TileInputs inputs, Geometry geometry, Scratch scratch)
    {
        float[] wide = _pipeline.DecodeElevation(inputs.Elevation, scratch);
        if (_amplification == null) return (wide, wide);

        (int i1, int j1, int i2, int j2) = geometry.Native;
        int margin = _amplification.MarginPixels;
        int height = i2 - i1, width = j2 - j1, wideWidth = width + 2 * margin;
        float[] elevation = TileRaster.Crop(wide, wideWidth, margin, margin, height, width, scratch);

        float[] lift = _amplification.Lift(wide, height + 2 * margin, wideWidth, scratch);
        if (lift == null) return (elevation, elevation);

        float[] amplified = scratch.Floats(elevation.Length);
        for (int i = 0; i < amplified.Length; i++) amplified[i] = elevation[i] + lift[i];
        return (elevation, amplified);
    }
}

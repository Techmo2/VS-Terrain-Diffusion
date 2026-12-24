using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using VSTerrainDiffusion.Core;
using VSTerrainDiffusion.Pipeline;
using VSTerrainDiffusion.Pipeline.Rivers;
using static VSTerrainDiffusion.Core.IntMath;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>Building one tile from the pipeline, and reporting what that cost.</summary>
public sealed partial class TerrainDiffusionProvider
{
    /// <summary>
    /// Generates a tile through the scheduler, at the urgency of its distance to the nearest player. The
    /// river windows it is steered by are claimed for it until it is done, across every attempt, so the ones
    /// drawn while it stepped aside are still there when it runs (<see cref="DrawRiversAhead"/>).
    /// </summary>
    private TerrainTile GenerateTile(int tileX, int tileZ)
    {
        long urgency = UrgencyOf(tileX, tileZ);
        using RiverInputDrawing.Claim rivers = _riverInputs?.ClaimFor(urgency);
        return _scheduler.Run(urgency, () => GenerateTileMeasured(tileX, tileZ, rivers));
    }

    /// <summary>
    /// One attempt at a tile. May be abandoned part way through for something closer to a player,
    /// in which case the scheduler calls it again; nothing is published until a window is whole, so
    /// an abandoned attempt leaves only work to redo.
    /// </summary>
    /// <param name="tileX">Tile X.</param>
    /// <param name="tileZ">Tile Z.</param>
    /// <param name="rivers">The tile's claim on its river windows, or null when the model reads no rivers.</param>
    private TerrainTile GenerateTileMeasured(int tileX, int tileZ, RiverInputDrawing.Claim rivers)
    {
        {
            var stopwatch = Stopwatch.StartNew();
            TerrainTile tile = GenerateTileUnsynchronized(tileX, tileZ, rivers);
            stopwatch.Stop();

            long elapsed = stopwatch.ElapsedMilliseconds;

            // Read the running totals before this tile joins them, so a tile is never compared
            // against a mean it is itself part of.
            long priorTiles = Interlocked.Read(ref _tilesGenerated);
            long priorMillis = Interlocked.Read(ref _totalInferenceMillis);

            Interlocked.Increment(ref _tilesGenerated);
            Interlocked.Add(ref _totalInferenceMillis, elapsed);

            string message = "[{0}] Generated terrain tile ({1}, {2}) covering blocks ({3}, {4})-({5}, {6}) in {7} ms";
            object[] fields =
            {
                DiffusionPaths.ModId, tileX, tileZ,
                tileX * _tileSize, tileZ * _tileSize,
                (tileX + 1) * _tileSize, (tileZ + 1) * _tileSize,
                elapsed
            };

            if (DiffusionConfig.Instance.VerboseInference || IsWorthReporting(elapsed, priorTiles, priorMillis))
            {
                _logger.Notification(message, fields);
            }
            else
            {
                _logger.VerboseDebug(message, fields);
            }

            WarnIfThrashing(tileX, tileZ);
            TileGenerated?.Invoke(tile);
            return tile;
        }
    }

    /// <summary>A tile below this is never worth a line, however far out of step it is.</summary>
    private const long ReportFloorMillis = 1000;

    /// <summary>How many times the running mean a tile has to cost before it counts as a stall.</summary>
    private const long ReportRatio = 4;

    /// <summary>Tiles needed before the mean means anything.</summary>
    private const long ReportMinSamples = 8;

    /// <summary>
    /// Whether one tile's time is worth interrupting the log for when verbose logging is off.
    ///
    /// This used to be a flat 100 ms, on the reasoning that a fast tile had been absorbed by a
    /// cache and a slow one had really run the model. That bar stopped separating anything: a tile
    /// that runs the model costs 140-180 ms on the hardware this has been measured on, so every
    /// real tile cleared it and exploring a world wrote a line per tile no matter how the mod was
    /// configured. Doing the work it exists to do is not news.
    ///
    /// What is worth a line is a tile far out of step with the rest of this session's - a stall
    /// that wants explaining rather than the model doing its job. Measuring that against the
    /// running mean also makes it self-damping: if generation degrades across the board the mean
    /// follows it up and this goes quiet again, leaving the thrash warning to say so once, in
    /// terms that are actually actionable.
    /// </summary>
    private static bool IsWorthReporting(long millis, long priorTiles, long priorMillis)
    {
        if (millis < ReportFloorMillis) return false;

        // No baseline yet. The first tiles of a session pay for cold caches and first-touch
        // allocation, and one line saying how much is worth having.
        if (priorTiles < ReportMinSamples) return true;

        return millis * priorTiles >= ReportRatio * priorMillis;
    }

    /// <summary>
    /// Ring buffer of the most recently generated tiles. Regenerating the same tile several times
    /// in a row means it is being evicted while still in use, which quietly multiplies the cost of
    /// world generation, so say so loudly rather than letting it hide in the timings.
    /// </summary>
    private readonly long[] _recentlyGenerated = new long[32];

    /// <summary>Next slot to write in <see cref="_recentlyGenerated"/>.</summary>
    private int _recentlyGeneratedCursor;

    /// <summary>Set once the thrash warning has been logged, so it is said only once per world.</summary>
    private bool _thrashWarned;

    /// <summary>Records a generated tile and warns, once, if the same tile keeps being regenerated.</summary>
    private void WarnIfThrashing(int tileX, int tileZ)
    {
        if (_thrashWarned) return;

        // A chunk peek generates terrain nowhere near the player and throws it away. Counting that
        // as thrashing would tell them to raise a cache size that is not the problem.
        if (ChunkPeekScope.Active || _pregenerating) return;

        long key = TileKey(tileX, tileZ);
        int repeats = 0;
        lock (_recentlyGenerated)
        {
            _recentlyGenerated[_recentlyGeneratedCursor] = key;
            _recentlyGeneratedCursor = (_recentlyGeneratedCursor + 1) % _recentlyGenerated.Length;
            foreach (long recent in _recentlyGenerated) if (recent == key) repeats++;
        }

        if (repeats < 8) return;
        _thrashWarned = true;
        _logger.Warning(
            "[{0}] Terrain tile ({1}, {2}) has been regenerated {3} times in the last {4} generations. " +
            "The tile cache is too small for the area being generated; raise terrainTileCacheMegabytes or " +
            "report this. World generation will be much slower than it should be.",
            DiffusionPaths.ModId, tileX, tileZ, repeats, _recentlyGenerated.Length);
    }

    /// <summary>
    /// Builds one tile: samples the pipeline over it (upsampling at scales above 1), adds slope and slope detail, and converts elevation and climate to the world's blocks and
    /// settings. The caller holds the scheduler.
    ///
    /// <para>Every raster on the way is borrowed from one <see cref="Scratch"/> and given back when the tile is
    /// built, for the next tile to reuse; only the tile's own planes are new.</para>
    /// </summary>
    /// <param name="tileX">Tile X.</param>
    /// <param name="tileZ">Tile Z.</param>
    /// <param name="rivers">The tile's claim on its river windows, or null when the model reads no rivers.</param>
    private TerrainTile GenerateTileUnsynchronized(int tileX, int tileZ, RiverInputDrawing.Claim rivers)
    {
        int size = _tileSize;
        int worldBlockX = tileX * size;
        int worldBlockZ = tileZ * size;
        int scale = _settings.Scale;
        var tile = new TerrainTile(worldBlockX, worldBlockZ, size);
        using var scratch = new Scratch();

        // The model is sampled relative to its own origin, which sits at the centre of the world.
        // Pipeline coordinates: i runs along Z, j along X, in native model pixels.
        int blockX = worldBlockX - _settings.OriginBlockX;
        int blockZ = worldBlockZ - _settings.OriginBlockZ;
        float pixelSizeMeters = _settings.MetersPerBlock;

        float[] elevation;
        float[] elevationPadded;
        float[] climate;

        // The model's own ground, which its temperature is for: the detail amplification, the valleys and the
        // slope detail move it
        float[] modelElevation;

        if (scale <= 1)
        {
            // Native pixels are blocks: the tile with a one-pixel border for the slope kernel
            NativeWindow native = SampleNative(blockZ - 1, blockX - 1, blockZ + size + 1, blockX + size + 1,
                withClimate: false, rivers, scratch);
            elevationPadded = native.Amplified;
            elevation = TileRaster.Crop(elevationPadded, size + 2, 1, 1, size, size, scratch);
            modelElevation = TileRaster.Crop(native.Elevation, size + 2, 1, 1, size, size, scratch);
            climate = _pipeline.GetClimate(blockZ, blockX, blockZ + size, blockX + size, modelElevation, scratch);
        }
        else
        {
            // Sample at native resolution, padded by the upsampling kernel's reach (which also covers the slope
            // kernel's one block), then upsample to block resolution in the model's own units (ElevationUpsampler).
            const int pad = ElevationUpsampler.PaddingPixels;
            int i1n = FloorDiv(blockZ, scale);
            int j1n = FloorDiv(blockX, scale);
            int i2n = -FloorDiv(-(blockZ + size), scale);
            int j2n = -FloorDiv(-(blockX + size), scale);

            int i1p = i1n - pad, j1p = j1n - pad;
            int i2p = i2n + pad, j2p = j2n + pad;
            int nh = i2p - i1p, nw = j2p - j1p;

            NativeWindow native = SampleNative(i1p, j1p, i2p, j2p, withClimate: true, rivers, scratch);

            int padUp = pad * scale;
            int cropI = padUp + (blockZ - i1n * scale);
            int cropJ = padUp + (blockX - j1n * scale);
            int upW = nw * scale;

            float[] elevationUp = ElevationUpsampler.Upsample(native.Amplified, nh, nw, scale, scratch);
            elevation = TileRaster.Crop(elevationUp, upW, cropI, cropJ, size, size, scratch);
            elevationPadded = TileRaster.Crop(elevationUp, upW, cropI - 1, cropJ - 1, size + 2, size + 2, scratch);
            climate = TileRaster.UpsampleClimate(native.Climate, nh, nw, cropI, cropJ, size, size, nh * scale, nw * scale,
                scratch);

            // Unamplified, the model's ground is the same upsampling of the same pixels
            modelElevation = ReferenceEquals(native.Amplified, native.Elevation)
                ? scratch.Copy(elevation)
                : TileRaster.Crop(ElevationUpsampler.Upsample(native.Elevation, nh, nw, scale, scratch), upW, cropI, cropJ,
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

            // Whatever the world's global climate settings and its latitude bands did not get from
            // the model is applied here rather than at the climate map, so that everything reading
            // a tile - the map, the freeze line, the surface rules, the seasons - sees one
            // consistent climate. Rows run along Z, which is the axis latitude is measured on.
            //
            // The model's temperature is for its own ground, sea-level baseline plus the local lapse
            // rate times elevation; the detail amplification and the slope detail moved the ground since,
            // so it moves with it.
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
    /// <summary>A window of the model's native pixels, as <see cref="SampleNative"/> reads it.</summary>
    /// <param name="Elevation">The model's elevation, metres, row-major.</param>
    /// <param name="Amplified">
    /// The same with the detail amplification's lift added; the very same array where nothing is amplified.
    /// </param>
    /// <param name="Climate">The model's climate for the window, or null when not asked for.</param>
    private readonly record struct NativeWindow(float[] Elevation, float[] Amplified, float[] Climate);

    /// <summary>
    /// The model's elevation over the native window [i1, i2) x [j1, j2), with the climate if asked for, and the
    /// elevation as <see cref="DetailAmplification"/> shapes it. The amplification reads
    /// <see cref="DetailAmplification.MarginPixels"/> around the window, so with it on, the elevation is fetched
    /// that much wider and cropped, and the climate is worked out on the model's own ground. The rivers the
    /// read is steered by are drawn first, with the device given back meanwhile (<see cref="DrawRiversAhead"/>).
    /// </summary>
    /// <param name="i1">First row.</param>
    /// <param name="j1">First column.</param>
    /// <param name="i2">Row after the last.</param>
    /// <param name="j2">Column after the last.</param>
    /// <param name="withClimate">Whether to work out the climate too.</param>
    /// <param name="rivers">The tile's claim on its river windows, or null when the model reads no rivers.</param>
    /// <param name="scratch">The tile's scratch, which the window's rasters are borrowed from.</param>
    private NativeWindow SampleNative(int i1, int j1, int i2, int j2, bool withClimate, RiverInputDrawing.Claim rivers,
                                      Scratch scratch)
    {
        if (_detailAmplification == null)
        {
            DrawRiversAhead(rivers, i1, j1, i2, j2);
            WorldPipeline.Sample sample = _pipeline.Get(i1, j1, i2, j2, withClimate, scratch);
            return new NativeWindow(sample.Elevation, sample.Elevation, sample.Climate);
        }

        int margin = _detailAmplification.MarginPixels;
        DrawRiversAhead(rivers, i1 - margin, j1 - margin, i2 + margin, j2 + margin);
        int height = i2 - i1, width = j2 - j1, wideWidth = width + 2 * margin;
        float[] wide = _pipeline.GetElevation(i1 - margin, j1 - margin, i2 + margin, j2 + margin, scratch);
        float[] elevation = TileRaster.Crop(wide, wideWidth, margin, margin, height, width, scratch);
        float[] climate = withClimate ? _pipeline.GetClimate(i1, j1, i2, j2, elevation, scratch) : null;

        float[] lift = _detailAmplification.Lift(wide, height + 2 * margin, wideWidth, scratch);
        if (lift == null) return new NativeWindow(elevation, elevation, climate);

        float[] amplified = scratch.Floats(elevation.Length);
        for (int i = 0; i < amplified.Length; i++) amplified[i] = elevation[i] + lift[i];
        return new NativeWindow(elevation, amplified, climate);
    }

    /// <summary>
    /// Has the river windows a read of native pixels [i1,i2) x [j1,j2) is steered by drawn before the read
    /// starts, so the device is not held while other mods draw them: claims them for the tile, has those not
    /// drawn yet drawn ahead, and steps aside until they are, letting other tiles use the device meanwhile.
    /// The scheduler then runs this attempt again, and finds them drawn. Does nothing when the model reads no
    /// rivers, when they are all drawn, or when the attempt may not step aside (it has done so a few times
    /// already, or it runs outside the scheduler's queue) - the windows are then drawn as the read reaches
    /// them, on this thread.
    /// </summary>
    /// <param name="rivers">The tile's claim on its river windows, or null.</param>
    /// <param name="i1">First row.</param>
    /// <param name="j1">First column.</param>
    /// <param name="i2">Row after the last.</param>
    /// <param name="j2">Column after the last.</param>
    private void DrawRiversAhead(RiverInputDrawing.Claim rivers, int i1, int j1, int i2, int j2)
    {
        if (rivers == null || !InferencePreemption.CanStepAside) return;

        IReadOnlyList<(int Row, int Column, int Size)> windows = _pipeline.RiverWindowsToDraw(i1, j1, i2, j2);
        if (windows.Count == 0) return;

        Task drawn = rivers.Prepare(windows);
        if (!drawn.IsCompleted) InferencePreemption.StepAsideUntil(drawn);
    }
}

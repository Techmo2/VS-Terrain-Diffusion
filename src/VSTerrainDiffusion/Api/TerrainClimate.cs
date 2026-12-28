using System;
using VSTerrainDiffusion.Core;
using VSTerrainDiffusion.Pipeline;
using VSTerrainDiffusion.WorldGen;
using static VSTerrainDiffusion.Core.IntMath;

namespace VSTerrainDiffusion.Api;

/// <summary>
/// The climate Terrain Diffusion generated, for other mods. Server side only, from
/// <see cref="DiffusionWorld.Climate"/> (or <c>api.ModLoader.GetModSystem&lt;TerrainDiffusionModSystem&gt;().Climate</c>,
/// the same object), which is null on a world the mod is not generating.
///
/// Queries are answered from the same tiles and coarse map the terrain is built from, so they
/// agree with what the world holds. A column whose tile has not been generated yet is generated on
/// the spot (model inference, or a read from the world's tile database), so call from world
/// generation or another background thread, never the main thread.
///
/// Like the rest of the terrain as built (<see cref="DiffusionWorld"/>), <see cref="TryGetClimate"/> may
/// not be asked while drawing rivers for the model, which throws <see cref="InvalidOperationException"/>.
/// <see cref="TryGetCoarseChannels"/> reads only the coarse map, which may. Before the world is ready
/// (<see cref="DiffusionWorld.Ready"/>), and once it has ended, <see cref="TryGetClimate"/> returns false.
/// </summary>
public sealed class TerrainClimate
{
    /// <summary>
    /// Names of the coarse model's channels, in order, for <see cref="TryGetCoarseChannels"/>. The
    /// annual model has the first six. The same as <see cref="CoarseChannels.Names"/>.
    /// </summary>
    public static readonly string[] ChannelNames = CoarseChannels.Names;

    /// <summary>The world's terrain, which owns the tiles and the coarse model output read here.</summary>
    private readonly TerrainDiffusionProvider _provider;

    /// <summary>The world this is the climate of, which says when it can be asked.</summary>
    private readonly DiffusionWorld _world;

    /// <summary>
    /// The 2x2 coarse cells around the last column asked about, per thread, decoded. They span
    /// the model's 7.68 km cells, so one read serves many chunks, and each column blends them for
    /// itself. (Reading one value at each chunk's centre instead made the seasonal cycle and the
    /// diurnal range step at every chunk border, and with them anything chosen by Köppen class.)
    /// </summary>
    [ThreadStatic] private static CoarseCache _coarseCache;

    /// <summary>One thread's decoded coarse corners, with the provider and cells they came from.</summary>
    private sealed class CoarseCache
    {
        /// <summary>Weak, so a thread that outlives a world does not keep that world's provider alive.</summary>
        public readonly WeakReference<TerrainDiffusionProvider> Provider = new(null);

        /// <summary>
        /// The cell pair the corners belong to, packed (i0 in the high half); long.MinValue when empty.
        /// </summary>
        public long Cells = long.MinValue;

        /// <summary>The four corner cells' channels, corner-major.</summary>
        public readonly float[] Corners = new float[4 * CoarseChannel.SeasonalCount];

        /// <summary>
        /// The corners blended for the last column asked about; reused, so callers must copy.
        /// </summary>
        public readonly float[] Channels = new float[CoarseChannel.SeasonalCount];
    }

    /// <summary>Wraps a world's provider.</summary>
    /// <param name="provider">The world's terrain.</param>
    /// <param name="world">The world, which says when the climate can be asked.</param>
    internal TerrainClimate(TerrainDiffusionProvider provider, DiffusionWorld world)
    {
        _provider = provider;
        _world = world;
    }

    /// <summary>"seasonal" or "annual": the coarse model this world was generated with.</summary>
    public string ClimateModel => _provider.CoarseSpec.Code;

    /// <summary>Whether the model predicts the seasonal cycle and diurnal range (see <see cref="ClimateRecord.HasSeasonalCycle"/>).</summary>
    public bool HasSeasonalCycle => _provider.CoarseSpec.HasSeasonalCycle;

    /// <summary>How many channels <see cref="TryGetCoarseChannels"/> fills: 13 for the seasonal model, 6 for the annual one.</summary>
    public int ChannelCount => _provider.CoarseSpec.Channels;

    /// <summary>
    /// The climate of one block column. False if it could not be computed (the pipeline failed), before the
    /// world is ready, and once it has ended.
    /// </summary>
    /// <exception cref="InvalidOperationException">Asked while drawing rivers.</exception>
    public bool TryGetClimate(int blockX, int blockZ, out ClimateRecord record)
    {
        record = default;
        if (!_world.CanAnswer(QueryNeeds.BuiltTerrain | QueryNeeds.ReadyWorld, "The climate")) return false;
        TerrainTile tile;
        try
        {
            tile = _provider.GetTileAt(blockX, blockZ);
        }
        catch (Exception)
        {
            return false;
        }
        if (tile == null) return false;

        int index = tile.Index(FloorMod(blockX - tile.BlockX, tile.Size), FloorMod(blockZ - tile.BlockZ, tile.Size));
        float precipitationMm = tile.PrecipitationMm[index], precipitationCv = tile.PrecipitationCv[index];

        Span<float> cycle = stackalloc float[6];
        float diurnalRange = float.NaN;
        if (HasSeasonalCycle)
        {
            float[] channels = ChunkCoarseChannels(blockX, blockZ);
            if (channels == null) return false;
            channels.AsSpan(CoarseChannel.TemperatureShapeCos, 6).CopyTo(cycle);
            diurnalRange = channels[CoarseChannel.DiurnalRange];
        }
        else
        {
            ClimateRecord.ApproximateCycle(precipitationMm, precipitationCv, cycle);
        }

        record = new ClimateRecord(tile.TemperatureC[index], tile.TemperatureSeasonality[index], precipitationMm,
            precipitationCv, tile.ElevationMeters[index], HasSeasonalCycle, cycle, diurnalRange);
        return true;
    }

    /// <summary>
    /// Where the middle of month <paramref name="month"/> of <see cref="ClimateRecord.Months"/> falls in the game's
    /// calendar year, as <c>Calendar.YearRel</c> counts it (0 at the start of the year): the model's year begins
    /// at midsummer, which the world's seasons put half a year apart in the two hemispheres (or not, when the
    /// world's seasons ignore them). For mods that pair the months with the sun's path, such as a slope's
    /// radiation. A calendar season override is not followed.
    /// </summary>
    /// <param name="month">The month, 0 to 11.</param>
    /// <param name="latitude">The column's latitude as <c>Calendar.OnGetLatitude</c> gives it, -1 to 1.</param>
    /// <exception cref="ArgumentOutOfRangeException">The month is not 0 to 11.</exception>
    public double MonthMidpointYearRel(int month, double latitude)
    {
        if ((uint)month >= 12) throw new ArgumentOutOfRangeException(nameof(month), "months are 0 to 11");
        bool southern = DiffusionConfig.Instance.WorldGen.SeasonHemispheres && !(latitude > 0.0);
        return (DiffusionSeasons.MidsummerMonth(southern) + month + 0.5) / 12.0 % 1.0;
    }

    /// <summary>
    /// The forest and shrub cover a climate supports, by the same curves the world's forest and shrub maps
    /// are drawn with, but without their noise: neither the local variation nor the clearings taken from
    /// vanilla's maps, nor the bare-slope rule. For mods that place vegetation column by column from a
    /// climate of their own, such as a slope's microclimate.
    /// </summary>
    /// <param name="record">The column's climate (<see cref="TryGetClimate"/>); under the sea, no cover.</param>
    /// <param name="evaporativeDemandFactor">
    /// Multiplies the potential evapotranspiration the cover's moisture is judged by: 1 for open level ground,
    /// above 1 where the sun heats the ground harder (a slope facing the equator), below where it heats it
    /// less. Must be positive.
    /// </param>
    /// <param name="temperatureShiftC">Added to the annual mean temperature, °C: a warmer or cooler microclimate.</param>
    /// <exception cref="ArgumentOutOfRangeException">The factor is not positive and finite.</exception>
    public VegetationCover Cover(in ClimateRecord record, float evaporativeDemandFactor = 1f, float temperatureShiftC = 0f)
    {
        if (!(evaporativeDemandFactor > 0f) || float.IsInfinity(evaporativeDemandFactor))
            throw new ArgumentOutOfRangeException(nameof(evaporativeDemandFactor), "must be positive and finite");
        if (record.IsWater) return default;

        var climate = new Bioclim(record.TemperatureC + temperatureShiftC, record.TemperatureSeasonality,
            record.PrecipitationMm, record.PrecipitationCv, evaporativeDemandFactor);
        DiffusionWorldSettings settings = _provider.Settings;
        return new VegetationCover(
            Math.Clamp(climate.ForestDensity * settings.ForestDensity, 0f, 1f),
            Math.Clamp(climate.ShrubDensity * settings.ShrubDensity * DiffusionForestMapLayer.ShrubMapGain, 0f, 1f));
    }

    /// <summary>
    /// The coarse model's raw output at a block column, one value per <see cref="ChannelNames"/>
    /// entry up to <see cref="ChannelCount"/>: smooth at the model's 7.68 km cells, and without the
    /// world's climate settings. <paramref name="channels"/> must hold at least
    /// <see cref="ChannelCount"/> values. False if the pipeline failed or the world has ended.
    /// <see cref="CoarseMap.Sample"/> answers the same, and <see cref="CoarseMap.Read(CoarseArea, System.Threading.CancellationToken)"/>
    /// whole areas at once. May be asked from anywhere, a river drawing included.
    /// </summary>
    public bool TryGetCoarseChannels(double blockX, double blockZ, Span<float> channels)
    {
        if (channels.Length < ChannelCount) throw new ArgumentException($"needs room for {ChannelCount} channels", nameof(channels));
        if (!_world.CanAnswer(QueryNeeds.Nothing, "The coarse map")) return false;
        return _provider.CoarseChannelsAt(blockX, blockZ, channels);
    }

    /// <summary>The coarse channels at the centre of the chunk holding this column, or null on failure.</summary>
    private float[] ChunkCoarseChannels(int blockX, int blockZ)
    {
        CoarseCache cache = _coarseCache ??= new CoarseCache();
        _provider.CoarseCellAt(blockX + 0.5, blockZ + 0.5, out int i0, out int j0, out float fi, out float fj);
        long cells = ((long)i0 << 32) | (uint)j0;
        if (cache.Cells != cells || !cache.Provider.TryGetTarget(out TerrainDiffusionProvider cached) || cached != _provider)
        {
            cache.Cells = long.MinValue;
            if (!_provider.CoarseCorners(i0, j0, cache.Corners)) return null;
            cache.Cells = cells;
            cache.Provider.SetTarget(_provider);
        }
        TerrainDiffusionProvider.InterpolateCorners(cache.Corners, _provider.CoarseSpec.Channels, fi, fj, cache.Channels);
        return cache.Channels;
    }
}

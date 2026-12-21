using VSTerrainDiffusion.Pipeline;

namespace VSTerrainDiffusion.Api;

/// <summary>
/// The coarse map's channels (<see cref="CoarseTile"/>, <see cref="CoarseMap.Sample"/>), in real units. A
/// world's coarse model fills the first <see cref="CoarseMap.ChannelCount"/>: all 13 for the seasonal
/// model, the first 6 for the annual one. The map is the model's own output: none of the world's climate
/// settings (temperature or rainfall scale, latitude bands) are in it; <see cref="TerrainClimate"/> has
/// the climate the world uses.
/// </summary>
public static class CoarseChannels
{
    /// <summary>Mean elevation, metres; below 0 is sea.</summary>
    public const int Elevation = CoarseChannel.Elevation;

    /// <summary>Fifth percentile of elevation, metres: the cell's valley floors. Its spread below <see cref="Elevation"/> is how rough the cell's terrain is.</summary>
    public const int ElevationP5 = CoarseChannel.ElevationP5;

    /// <summary>Mean annual temperature at the cell's elevation, °C (BIO1).</summary>
    public const int Temperature = CoarseChannel.Temperature;

    /// <summary>Standard deviation of the monthly mean temperatures times 100 (BIO4).</summary>
    public const int TemperatureSeasonality = CoarseChannel.TemperatureSeasonality;

    /// <summary>Annual precipitation, mm (BIO12).</summary>
    public const int Precipitation = CoarseChannel.Precipitation;

    /// <summary>Coefficient of variation of monthly precipitation, % (BIO15).</summary>
    public const int PrecipitationCv = CoarseChannel.PrecipitationCv;

    /// <summary>Second harmonic of the temperature cycle, cosine term, °C (seasonal model only).</summary>
    public const int TemperatureShapeCos = CoarseChannel.TemperatureShapeCos;

    /// <summary>Second harmonic of the temperature cycle, sine term, °C (seasonal model only).</summary>
    public const int TemperatureShapeSin = CoarseChannel.TemperatureShapeSin;

    /// <summary>When the wet season falls: first harmonic of precipitation over its monthly mean, cosine term (seasonal model only).</summary>
    public const int WetSeasonCos = CoarseChannel.WetSeasonCos;

    /// <summary>First harmonic of precipitation over its monthly mean, sine term (seasonal model only).</summary>
    public const int WetSeasonSin = CoarseChannel.WetSeasonSin;

    /// <summary>A second rainy season: second harmonic of precipitation over its monthly mean, cosine term (seasonal model only).</summary>
    public const int SecondRainyCos = CoarseChannel.SecondRainyCos;

    /// <summary>Second harmonic of precipitation over its monthly mean, sine term (seasonal model only).</summary>
    public const int SecondRainySin = CoarseChannel.SecondRainySin;

    /// <summary>Mean diurnal temperature range, °C (BIO2; seasonal model only).</summary>
    public const int DiurnalRange = CoarseChannel.DiurnalRange;

    /// <summary>Every channel's name, with its unit, in order.</summary>
    public static readonly string[] Names =
    {
        "elevation_m", "elevation_p5_m", "temperature_c", "temperature_seasonality", "precipitation_mm",
        "precipitation_cv", "temperature_shape_cos", "temperature_shape_sin", "wet_season_cos", "wet_season_sin",
        "second_rainy_cos", "second_rainy_sin", "diurnal_range_c"
    };
}

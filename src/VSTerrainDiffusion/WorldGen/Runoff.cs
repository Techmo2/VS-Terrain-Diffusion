using System;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>The water a column's climate leaves to run off, which the lake solver fills basins with.</summary>
public static class Runoff
{
    /// <summary>
    /// Mean annual runoff, mm/yr, from precipitation (mm/yr) and temperature (°C), by Turc's (1954) water
    /// balance: what the year's evaporation leaves of the precipitation.
    /// </summary>
    /// <remarks>
    /// Turc's evaporation is P / √(0.9 + (P / L)²), L = 300 + 25 T + 0.05 T³ the evaporating power of the air;
    /// it never exceeds the precipitation. L is held at 1 or more so frozen climates do not divide by nothing.
    /// </remarks>
    /// <param name="precipitationMm">Annual precipitation, mm.</param>
    /// <param name="temperatureC">Mean annual temperature, °C.</param>
    /// <returns>The runoff, mm/yr; 0 where nothing falls.</returns>
    public static float Turc(float precipitationMm, float temperatureC)
    {
        double p = precipitationMm, t = temperatureC;
        if (!(p > 0.0)) return 0f;
        double capacity = Math.Max(1.0, 300.0 + 25.0 * t + 0.05 * t * t * t);
        double ratio = p / capacity;
        double evaporation = Math.Min(p, p / Math.Sqrt(0.9 + ratio * ratio));
        return (float)Math.Max(0.0, p - evaporation);
    }
}

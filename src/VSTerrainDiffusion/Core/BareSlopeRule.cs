using System;

namespace VSTerrainDiffusion.Core;

/// <summary>
/// How steep ground can be and still hold soil, by climate. Above the limit the surface pass strips
/// a column's soil, gravel and sand down to rock, and no tree or shrub takes root there.
///
/// <para>Roots bind soil, so a rainforest gorge stays green at an angle that would leave a desert
/// canyon bare rock. The limit runs from <see cref="DryDegrees"/> where nothing grows to
/// <see cref="HumidDegrees"/> where everything does, by the climate's tree moisture
/// (<see cref="Bioclim.TreeMoisture"/>): dry at or below <see cref="DryMoisture"/>, humid at or above
/// <see cref="HumidMoisture"/>. Between them it is blended in rise over run, the unit slopes are
/// measured in, so the halfway point is a little under the mean of the two angles.</para>
///
/// <para>Slopes are real ones: the model's metres of rise over metres of run, whatever the world's
/// vertical scale. In a world as tall as it is wide (one block up per block across is 45°) that is
/// the slope the blocks show; in a vertically exaggerated one the blocks look steeper than this.</para>
///
/// <para>Immutable, so world generation threads can share one while the settings screen swaps in a
/// new one (<see cref="WorldGenConfig.BareSlopeRule"/>).</para>
/// </summary>
public sealed class BareSlopeRule
{
    /// <summary>The steepest ground that holds soil where nothing grows, by default.</summary>
    public const float DefaultDryDegrees = 35f;

    /// <summary>The steepest ground that holds soil where everything grows, by default.</summary>
    public const float DefaultHumidDegrees = 50f;

    /// <summary>The gentlest limit either angle may be set to.</summary>
    public const float MinDegrees = 5f;

    /// <summary>The steepest limit either angle may be set to: anything steeper is a cliff face.</summary>
    public const float MaxDegrees = 85f;

    /// <summary>Tree moisture at and below which the dry limit holds: steppe and desert.</summary>
    private const float DryMoisture = 0.35f;

    /// <summary>Tree moisture at and above which the humid limit holds: closed forest.</summary>
    private const float HumidMoisture = 0.80f;

    /// <summary>The rule with the default angles.</summary>
    public static BareSlopeRule Default { get; } = new(DefaultDryDegrees, DefaultHumidDegrees);

    /// <summary>The dry limit as rise over run.</summary>
    private readonly float _dryTangent;

    /// <summary>The humid limit as rise over run.</summary>
    private readonly float _humidTangent;

    /// <summary>A rule with the given limits, each clamped to <see cref="MinDegrees"/> – <see cref="MaxDegrees"/>.</summary>
    /// <param name="dryDegrees">The steepest ground that holds soil where nothing grows.</param>
    /// <param name="humidDegrees">The steepest ground that holds soil where everything grows.</param>
    public BareSlopeRule(float dryDegrees, float humidDegrees)
    {
        DryDegrees = Math.Clamp(dryDegrees, MinDegrees, MaxDegrees);
        HumidDegrees = Math.Clamp(humidDegrees, MinDegrees, MaxDegrees);
        _dryTangent = Tangent(DryDegrees);
        _humidTangent = Tangent(HumidDegrees);
    }

    /// <summary>The steepest ground that holds soil where nothing grows, degrees.</summary>
    public float DryDegrees { get; }

    /// <summary>The steepest ground that holds soil where everything grows, degrees.</summary>
    public float HumidDegrees { get; }

    /// <summary>
    /// The gentlest threshold any climate has, as rise over run: ground below it holds soil everywhere, so a
    /// caller can skip working out the climate.
    /// </summary>
    public float LowestThreshold => Math.Min(_dryTangent, _humidTangent);

    /// <summary>The steepest threshold any climate has, as rise over run: ground at or above it is bare everywhere.</summary>
    public float HighestThreshold => Math.Max(_dryTangent, _humidTangent);

    /// <summary>
    /// The slope, as rise over run, at and above which ground in this climate is bare rock.
    /// Compare it with <see cref="WorldGen.TerrainTile.Slope"/>.
    /// </summary>
    /// <param name="climate">The column's climate.</param>
    public float ThresholdFor(in Bioclim climate)
    {
        float wetness = Math.Clamp((climate.TreeMoisture - DryMoisture) / (HumidMoisture - DryMoisture), 0f, 1f);
        return _dryTangent + (_humidTangent - _dryTangent) * wetness;
    }

    /// <summary>A slope given as rise over run, in degrees, for readouts.</summary>
    /// <param name="slope">Rise over run.</param>
    public static float Degrees(float slope) => (float)(Math.Atan(slope) * 180.0 / Math.PI);

    /// <summary>The limits, for logs.</summary>
    public override string ToString() => $"{DryDegrees:0.#}° dry to {HumidDegrees:0.#}° humid";

    /// <summary>An angle in degrees as rise over run.</summary>
    private static float Tangent(float degrees) => (float)Math.Tan(degrees * Math.PI / 180.0);
}

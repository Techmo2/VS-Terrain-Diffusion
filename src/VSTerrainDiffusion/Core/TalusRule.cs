using System;

namespace VSTerrainDiffusion.Core;

/// <summary>
/// How rock that weathers off bare faces collects below them: the slopes a talus apron (scree) rests on, how
/// far it runs, and how many stones and boulders lie on it. Read by <see cref="WorldGen.TalusMap"/>.
/// </summary>
/// <remarks>
/// <para><b>Real talus.</b> Rock loosened from a cliff falls to its foot and rolls on while the ground is steep
/// enough to keep it moving. Over time the debris builds an apron of uniform slope running away from the face,
/// straight in its upper part at about the angle of repose of angular rubble (near 35 degrees; Statham measured
/// 35-37 degrees on the upper Wasdale Screes, easing to 31-34 lower down) and concave at the base, where it
/// gives way to the valley floor. Fragments also sort by size as they fall: the biggest roll furthest, so the
/// coarsest blocks gather at the toe, and a scatter of outlying boulders lies beyond it.</para>
/// <para><b>Runout.</b> How far rockfall travels past the talus is commonly bounded by the <em>shadow
/// angle</em>, the dip of the line from the top of the talus to the furthest boulder: Evans and Hungr (1993)
/// proposed a minimum of 27.5 degrees, and reported values run from about 22 to 37 degrees. Debris keeps moving
/// on ground steeper than this, which is <see cref="RunoutDegrees"/>.</para>
/// <para>Slopes are real ones, rise over run in metres, like <see cref="BareSlopeRule"/>'s. Immutable, so world
/// generation threads can share one while the settings screen swaps in a new one.</para>
/// </remarks>
public sealed class TalusRule
{
    /// <summary>The steepest slope loose rubble rests on, by default: its angle of repose.</summary>
    public const float DefaultReposeDegrees = 35f;

    /// <summary>The gentlest slope falling rock keeps moving on, by default: Evans and Hungr's minimum shadow angle.</summary>
    public const float DefaultRunoutDegrees = 27.5f;

    /// <summary>The longest a talus apron runs from the face that feeds it, by default, metres.</summary>
    public const float DefaultLengthMeters = 500f;

    /// <summary>How many loose stones and boulders lie on talus, as a multiple of the default.</summary>
    public const float DefaultStoneDensity = 1f;

    /// <summary>The rule with the default values.</summary>
    public static TalusRule Default { get; } = new(DefaultReposeDegrees, DefaultRunoutDegrees, DefaultLengthMeters, DefaultStoneDensity);

    /// <summary>A rule, each value clamped to a sensible range; the runout angle never above the repose angle.</summary>
    /// <param name="reposeDegrees">The steepest slope rubble rests on.</param>
    /// <param name="runoutDegrees">The gentlest slope falling rock keeps moving on.</param>
    /// <param name="lengthMeters">The longest a talus apron runs, metres.</param>
    /// <param name="stoneDensity">Loose stones and boulders, as a multiple of the default.</param>
    public TalusRule(float reposeDegrees, float runoutDegrees, float lengthMeters, float stoneDensity)
    {
        ReposeDegrees = Math.Clamp(reposeDegrees, 15f, 60f);
        RunoutDegrees = Math.Clamp(runoutDegrees, 5f, ReposeDegrees);
        LengthMeters = Math.Clamp(lengthMeters, 20f, 5000f);
        StoneDensity = Math.Clamp(stoneDensity, 0f, 5f);
        ReposeTangent = Tangent(ReposeDegrees);
        RunoutTangent = Tangent(RunoutDegrees);
    }

    /// <summary>The steepest slope loose rubble rests on, degrees: talus forms only on gentler ground.</summary>
    public float ReposeDegrees { get; }

    /// <summary>The gentlest slope falling rock keeps moving on, degrees: where the ground eases below it, talus ends.</summary>
    public float RunoutDegrees { get; }

    /// <summary>The longest a talus apron runs from the face that feeds it, metres.</summary>
    public float LengthMeters { get; }

    /// <summary>Loose stones and boulders on talus, as a multiple of the default; 0 for none.</summary>
    public float StoneDensity { get; }

    /// <summary><see cref="ReposeDegrees"/> as rise over run.</summary>
    public float ReposeTangent { get; }

    /// <summary><see cref="RunoutDegrees"/> as rise over run.</summary>
    public float RunoutTangent { get; }

    /// <summary>The values, for logs.</summary>
    public override string ToString() =>
        $"rests below {ReposeDegrees:0.#}°, runs to {RunoutDegrees:0.#}°, up to {LengthMeters:0} m, stones x{StoneDensity:0.##}";

    /// <summary>An angle in degrees as rise over run.</summary>
    private static float Tangent(float degrees) => (float)Math.Tan(degrees * Math.PI / 180.0);
}

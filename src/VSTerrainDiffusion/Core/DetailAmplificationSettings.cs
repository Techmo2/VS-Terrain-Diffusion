using System;
using System.Globalization;

namespace VSTerrainDiffusion.Core;

/// <summary>
/// The settings of Slope Dependent Detail Amplification (<see cref="WorldGen.DetailAmplification"/>): how
/// much the model's fine detail may be multiplied on ground that would otherwise come out as wide, dead-level
/// plates of blocks, and what counts as such ground.
/// </summary>
/// <param name="Factor">
/// The most the detail is ever multiplied by; 1 turns the amplification off. Reached on ground whose detail
/// is too faint to reach the target even at this gain.
/// </param>
/// <param name="Percentile">
/// Which share of the detail, by size, is brought up to one block, as a percentage: at 90, the largest
/// tenth of the detail on a flat stands a block or more proud of its surroundings once amplified, and the
/// rest less. Larger detail is multiplied by the same gain, so it ends up more than a block tall.
/// </param>
/// <param name="AreaBlocks">
/// The smallest flat worth amplifying, blocks across. Ground whose tilt already steps it into terraces
/// narrower than this (a block of rise across this width) is left alone; detail wider than this is judged
/// across its own width instead.
/// </param>
/// <param name="LargestBlocks">
/// The widest detail amplified, in blocks from one crest to the next: swells of about this size and every
/// octave finer. Each doubling adds a level to the pyramid the detail is split by, and doubles how far around
/// a tile the ground is read.
/// </param>
public readonly record struct DetailAmplificationSettings(float Factor, float Percentile, int AreaBlocks, int LargestBlocks)
{
    /// <summary>No amplification.</summary>
    public static readonly DetailAmplificationSettings Off = new(1f, 90f, 24, 192);

    /// <summary>Whether the amplification does anything.</summary>
    public bool Enabled => Factor > 1f;

    /// <summary>A phrase for the log and the status command.</summary>
    public string Describe() => Enabled
        ? string.Format(CultureInfo.InvariantCulture,
            "detail amplification up to {0:0.##}x (the {1:0.#}th percentile of the detail on flats {2}+ blocks " +
            "wide brought up to a block, detail up to {3} blocks wide)", Factor, Percentile, AreaBlocks, LargestBlocks)
        : "detail amplification off";

    /// <summary>The settings from the config's world generation section.</summary>
    /// <param name="config">The sanitised config.</param>
    public static DetailAmplificationSettings From(WorldGenConfig config) => new(
        config.DetailAmplification, config.DetailAmplificationPercentile,
        config.DetailAmplificationAreaBlocks, config.DetailAmplificationLargestBlocks);
}

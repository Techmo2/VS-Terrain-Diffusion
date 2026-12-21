using System;

namespace VSTerrainDiffusion.Pipeline.Rivers;

/// <summary>
/// The control adapter's condition image: a port of terrain-diffusion's
/// <c>data/control_channels.encode_maps</c> for the rivers drawn by the world's river input sources
/// (<see cref="IRiverControlSource"/>), kept to give the same floats bit for bit.
///
/// Each condition is encoded as its value times its mask, plus the mask, so "drawn as nothing" (mask
/// 1, value 0: no stream here) is distinct from "not drawn" (mask 0). Channels, in order:
/// <list type="table">
/// <item><term>0-1 streams</term><description>Strahler order / 10, capped at 1; given everywhere.</description></item>
/// <item><term>2-3 sea</term><description>not drawn (zeros): the adapter decides the sea from the coarse map.</description></item>
/// <item><term>4-5 river height</term><description>the water level h in the base model's low-frequency
/// units, x = sign(h) sqrt(|h|) on a 1/256 grid, then (x - LowFreqMean) / LowFreqStd * 0.5; its mask
/// marks where a level is given.</description></item>
/// </list>
/// The levels are absolute: the exported graph converts them to heights above the coarse map itself
/// (the adapter's <c>river_height_reference: coarse</c>), from the conditioning vector it is given.
/// </summary>
public static class ControlImage
{
    /// <summary>Channels of the image.</summary>
    public const int Channels = 6;

    /// <summary>The streams value is order / this, capped at 1.</summary>
    private const float StreamOrderScale = 10f;

    /// <summary>Codes per unit of x = sign(h) sqrt(|h|) for a river height.</summary>
    private const float HeightCodesPerUnit = 256f;

    /// <summary>The low-frequency elevation channel's mean, in x.</summary>
    private const float LowFreqMean = -31.4f;

    /// <summary>The low-frequency elevation channel's standard deviation, in x.</summary>
    private const float LowFreqStd = 38.6f;

    /// <summary>The river height channel's scale (the models' sigma_data).</summary>
    private const float HeightSigmaData = 0.5f;

    /// <summary>
    /// Writes the image of one window into <paramref name="destination"/> at <paramref name="offset"/>:
    /// <see cref="Channels"/> planes of size * size, channel-major.
    /// </summary>
    /// <param name="streams">Orders, 0 for no stream, size * size, row-major.</param>
    /// <param name="levels">Water levels in metres, NaN where none; or null for none at all.</param>
    /// <param name="cover">
    /// Where the streams are drawn at all (1) and where nothing is said (0), size * size; null for everywhere.
    /// A level is only given where the streams are drawn, as in training (the river height's mask is
    /// multiplied by the streams').
    /// </param>
    /// <param name="size">The window's side.</param>
    /// <param name="destination">The batch buffer.</param>
    /// <param name="offset">Where this window's first channel starts.</param>
    public static void Encode(byte[] streams, float[] levels, byte[] cover, int size, float[] destination, int offset)
    {
        int plane = size * size;
        Span<float> image = destination.AsSpan(offset, Channels * plane);
        image.Clear();
        Span<float> streamValue = image.Slice(0, plane), streamMask = image.Slice(plane, plane);
        Span<float> heightValue = image.Slice(4 * plane, plane), heightMask = image.Slice(5 * plane, plane);

        for (int k = 0; k < plane; k++)
        {
            if (cover != null && cover[k] == 0) continue;
            streamValue[k] = Math.Min(streams[k] / StreamOrderScale, 1f);
            streamMask[k] = 1f;
        }

        if (levels == null) return;
        for (int k = 0; k < plane; k++)
        {
            float level = levels[k];
            if (!float.IsFinite(level) || (cover != null && cover[k] == 0)) continue;
            heightValue[k] = HeightValue(level);
            heightMask[k] = 1f;
        }
    }

    /// <summary>
    /// A water level as the river height channel holds it: its height code (round(x * 256), ties to
    /// even, as torch rounds) back in x, normalised like the low-frequency channel.
    /// </summary>
    /// <param name="levelM">The level, metres.</param>
    public static float HeightValue(float levelM)
    {
        float x = MathF.Sign(levelM) * MathF.Sqrt(MathF.Abs(levelM));
        float code = MathF.Round(x * HeightCodesPerUnit, MidpointRounding.ToEven);
        return (code / HeightCodesPerUnit - LowFreqMean) / LowFreqStd * HeightSigmaData;
    }
}

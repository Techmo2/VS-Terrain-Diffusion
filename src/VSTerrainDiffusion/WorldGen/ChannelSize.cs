using System;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// How big a river's channel is at one cell, in blocks, and how fast its water moves.
/// </summary>
/// <param name="WidthBlocks">Channel width, at least 1.</param>
/// <param name="DepthBlocks">Depth on the centreline, 1 to <see cref="RiverGeometry.MaxDepthBlocks"/>.</param>
/// <param name="Speed">Mean velocity, m/s.</param>
/// <param name="Dry">Too little runoff for water: a dry bed.</param>
public readonly record struct ChannelSize(double WidthBlocks, int DepthBlocks, double Speed, bool Dry)
{
    /// <summary>
    /// The same water through a channel of another size: the speed changes so the discharge stays
    /// whole, slower where it is wider or deeper, faster where it is narrower or shallower.
    /// </summary>
    /// <param name="widthBlocks">The new width.</param>
    /// <param name="depthBlocks">The new depth.</param>
    /// <returns>The resized channel.</returns>
    public ChannelSize Resized(double widthBlocks, int depthBlocks)
    {
        double before = WidthBlocks * DepthBlocks, after = widthBlocks * depthBlocks;
        double speed = after > 0.0 ? Speed * before / after : Speed;
        return this with { WidthBlocks = widthBlocks, DepthBlocks = depthBlocks, Speed = speed };
    }
}

using System;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>A chunk's final water: its lake tops.</summary>
public sealed class SettledWater
{
    /// <summary>No lakes.</summary>
    public static readonly SettledWater Dry = new(null);

    /// <summary>Top lake water block per column (lz * 32 + lx), 0 where none; null without lakes.</summary>
    public readonly short[] LakeTop;

    /// <summary>
    /// DEAD CODE, to be removed in a future version: always null. The lakes no longer move the ground, so nothing
    /// in this mod sets or reads it.
    /// </summary>
    /// <remarks>
    /// Kept only because River Atlas (1.22.806) looks it up by reflection (<c>DiffusionWater.Bind</c>) and throws
    /// when it is missing. River Atlas should treat it as optional: missing and null both mean no column's
    /// ground is moved.
    /// </remarks>
    [Obsolete("Dead code: always null, and will be removed in a future version. Treat a missing GroundShift as no shift.")]
    public readonly short[] GroundShift;

    /// <summary>Creates the water of one chunk.</summary>
    /// <param name="lakeTop">Top lake water block per column, or null.</param>
    public SettledWater(short[] lakeTop)
    {
        LakeTop = lakeTop;
    }
}

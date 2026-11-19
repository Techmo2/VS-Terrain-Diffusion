using System;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>A chunk's final water: its lake tops, the river cells within reach of it, and the ground moved to
/// fit its trunk rivers.</summary>
public sealed class SettledWater
{
    /// <summary>No lakes or rivers.</summary>
    public static readonly SettledWater Dry = new(null, Array.Empty<RiverCell>(), null);

    /// <summary>Top lake water block per column (lz * 32 + lx), 0 where none; null without lakes.</summary>
    public readonly short[] LakeTop;

    /// <summary>River cells of the chunk and its neighbours, world coordinates.</summary>
    public readonly RiverCell[] Rivers;

    /// <summary>
    /// Blocks each column's ground is moved by to fit the trunk rivers that cross it (lz * 32 + lx; negative:
    /// cut down), 0 where it stays; null where no column moves.
    /// </summary>
    public readonly short[] GroundShift;

    /// <summary>Creates the water of one chunk.</summary>
    /// <param name="lakeTop">Top lake water block per column, or null.</param>
    /// <param name="rivers">River cells within reach of the chunk.</param>
    /// <param name="groundShift">Blocks each column's ground is moved by, or null.</param>
    public SettledWater(short[] lakeTop, RiverCell[] rivers, short[] groundShift)
    {
        LakeTop = lakeTop;
        Rivers = rivers;
        GroundShift = groundShift;
    }
}

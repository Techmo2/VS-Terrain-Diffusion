namespace VSTerrainDiffusion.WorldGen;

/// <summary>A chunk's final water: its lake tops, and the ground the water solver moved.</summary>
public sealed class SettledWater
{
    /// <summary>No lakes.</summary>
    public static readonly SettledWater Dry = new(null, null);

    /// <summary>Top lake water block per column (lz * 32 + lx), 0 where none; null without lakes.</summary>
    public readonly short[] LakeTop;

    /// <summary>
    /// Blocks each column's ground is moved by where the water solver reshaped it (lz * 32 + lx; negative: cut
    /// down), 0 where it stays; null where no column moves.
    /// </summary>
    public readonly short[] GroundShift;

    /// <summary>Creates the water of one chunk.</summary>
    /// <param name="lakeTop">Top lake water block per column, or null.</param>
    /// <param name="groundShift">Blocks each column's ground is moved by, or null.</param>
    public SettledWater(short[] lakeTop, short[] groundShift)
    {
        LakeTop = lakeTop;
        GroundShift = groundShift;
    }
}

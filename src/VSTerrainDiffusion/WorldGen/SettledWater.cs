namespace VSTerrainDiffusion.WorldGen;

/// <summary>A chunk's final water: its lake tops.</summary>
public sealed class SettledWater
{
    /// <summary>No lakes.</summary>
    public static readonly SettledWater Dry = new(null);

    /// <summary>Top lake water block per column (lz * 32 + lx), 0 where none; null without lakes.</summary>
    public readonly short[] LakeTop;

    /// <summary>Creates the water of one chunk.</summary>
    /// <param name="lakeTop">Top lake water block per column, or null.</param>
    public SettledWater(short[] lakeTop)
    {
        LakeTop = lakeTop;
    }
}

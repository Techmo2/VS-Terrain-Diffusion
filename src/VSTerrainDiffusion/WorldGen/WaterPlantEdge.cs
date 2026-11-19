using System;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Where water plants give way to a river's current: a ragged, thinning edge instead of a line.
/// </summary>
/// <remarks>
/// <para>Plants grow freely in still water and not at all in a river's fast core. Cutting them off at one
/// current would draw that current's contour in the plants, which grow densely enough to show it as a hard
/// line. So between the two each column is let through by chance, less often the faster the water:
/// <see cref="Share"/> of the columns at each current tier.</para>
/// <para>The chance is a mix of coherent noise (clumps <see cref="ClumpBlocks"/> across, so the plants reach
/// into the current in tongues and leave bays) and a per-column hash (so the edge of each clump is ragged).
/// Both depend on the column's world position and the world seed alone: a chunk generated again gets the same
/// plants.</para>
/// </remarks>
public static class WaterPlantEdge
{
    /// <summary>Size of the clumps the plants thin out in, blocks.</summary>
    private const int ClumpBlocks = 7;

    /// <summary>How much of the chance comes from the clumps; the rest is per column.</summary>
    private const double ClumpWeight = 0.65;

    /// <summary>
    /// The share of columns plants may grow in at each current tier
    /// (<see cref="RiverCurrentPalette.Tier"/>): all in still water, most in slack water, few in a moderate
    /// current, none in fast water.
    /// </summary>
    private static readonly double[] Share = { 1.0, 0.75, 0.3, 0.0, 0.0 };

    /// <summary>Whether a column's water runs too fast for a water plant there.</summary>
    /// <param name="tier">The current tier of the column's surface water, 0 (still) to 4.</param>
    /// <param name="x">Block X of the column.</param>
    /// <param name="z">Block Z of the column.</param>
    /// <param name="seed">The world seed.</param>
    /// <returns>True where no plant should grow.</returns>
    public static bool TooFast(int tier, int x, int z, long seed)
    {
        double share = Share[Math.Clamp(tier, 0, Share.Length - 1)];
        if (share >= 1.0) return false;
        if (share <= 0.0) return true;
        return Chance(x, z, seed) >= share;
    }

    /// <summary>A column's chance value in [0, 1): spread evenly, so a share of s lets through s of the columns.</summary>
    private static double Chance(int x, int z, long seed)
    {
        // Bilinear value noise over a lattice of clumps
        int cx = Math.DivRem(x, ClumpBlocks, out int rx), cz = Math.DivRem(z, ClumpBlocks, out int rz);
        if (rx < 0) { rx += ClumpBlocks; cx--; }
        if (rz < 0) { rz += ClumpBlocks; cz--; }
        double fx = Smooth(rx / (double)ClumpBlocks), fz = Smooth(rz / (double)ClumpBlocks);
        double clump = (1.0 - fz) * ((1.0 - fx) * Unit(cx, cz, seed) + fx * Unit(cx + 1, cz, seed))
                       + fz * ((1.0 - fx) * Unit(cx, cz + 1, seed) + fx * Unit(cx + 1, cz + 1, seed));
        // Blending pulls values toward the middle; stretch them back out so the shares hold roughly
        clump = Math.Clamp(0.5 + (clump - 0.5) * 1.8, 0.0, 1.0);
        double mixed = ClumpWeight * clump + (1.0 - ClumpWeight) * Unit(x, z, seed ^ 0x5DEECE66DL);
        return Math.Min(mixed, 0.999999);
    }

    /// <summary>Smoothstep: eases a 0-to-1 fraction at both ends.</summary>
    private static double Smooth(double t) => t * t * (3.0 - 2.0 * t);

    /// <summary>A hash of a position and seed as a number in [0, 1) (SplitMix64's finaliser).</summary>
    private static double Unit(int x, int z, long seed)
    {
        ulong h = (ulong)seed + 0x9E3779B97F4A7C15UL * (uint)x + 0xC2B2AE3D27D4EB4FUL * (uint)z;
        h = (h ^ (h >> 30)) * 0xBF58476D1CE4E5B9UL;
        h = (h ^ (h >> 27)) * 0x94D049BB133111EBUL;
        h ^= h >> 31;
        return (h >> 11) * (1.0 / (1UL << 53));
    }
}

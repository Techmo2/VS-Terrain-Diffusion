namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Deterministic per-column dice: the same world column, seed and purpose always roll the same number,
/// whichever chunk asks and in whatever order chunks generate. Scattering things with it instead of a
/// running random generator is what lets a feature that straddles a chunk edge (a boulder, say) be
/// placed half by one chunk and half by the other and still line up.
/// </summary>
public static class PositionHash
{
    /// <summary>
    /// A well-mixed 32-bit hash of a column, a seed and a salt that names the purpose, so independent
    /// decisions at one column (is there gravel? a boulder? how big?) do not correlate.
    /// </summary>
    /// <param name="x">World block X.</param>
    /// <param name="z">World block Z.</param>
    /// <param name="seed">The world seed.</param>
    /// <param name="salt">Any constant naming what the roll decides.</param>
    public static uint Hash(int x, int z, int seed, uint salt)
    {
        // Combine with distinct odd multipliers, then finish with MurmurHash3's avalanche (fmix32), so
        // neighbouring columns give unrelated values.
        uint h = (uint)x * 0x9E3779B1u ^ (uint)z * 0x85EBCA77u ^ (uint)seed * 0xC2B2AE3Du ^ salt * 0x27D4EB2Fu;
        h ^= h >> 16;
        h *= 0x85EBCA6Bu;
        h ^= h >> 13;
        h *= 0xC2B2AE35u;
        h ^= h >> 16;
        return h;
    }

    /// <summary>A uniform number in [0, 1) for a column: <see cref="Hash"/>'s top 24 bits.</summary>
    /// <inheritdoc cref="Hash" path="/param"/>
    public static float Unit(int x, int z, int seed, uint salt) => (Hash(x, z, seed, salt) >> 8) * (1f / (1 << 24));
}

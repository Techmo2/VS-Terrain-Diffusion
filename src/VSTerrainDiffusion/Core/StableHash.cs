using System.Numerics;

namespace VSTerrainDiffusion.Core;

/// <summary>
/// <see cref="System.HashCode.Combine{T1, T2}"/> for whole numbers, the same in every process.
/// </summary>
/// <remarks>
/// <para><see cref="System.HashCode"/> mixes in a seed it draws at random when the process starts, so its
/// hashes differ from one server start to the next. That is deliberate (it defends hash tables against
/// crafted collisions), and fine for a table, but anything that seeds a random generator or picks positions
/// from it changes with every restart. This is the same algorithm, xxHash32 as <see cref="System.HashCode"/>
/// runs it, with the seed fixed at zero: equally well mixed, and the same everywhere and always.</para>
///
/// <para>Each value enters as its own bits, as <c>int.GetHashCode</c> gives them to
/// <see cref="System.HashCode"/>. The overloads match <see cref="System.HashCode"/>'s generic ones by arity, so
/// a call to one can be swapped for a call to the other in compiled code (see
/// <c>WatershedsStableHash</c> in VSTDWatershedsCompat).</para>
/// </remarks>
public static class StableHash
{
    // xxHash32's primes, as System.HashCode names them.
    private const uint Prime1 = 2654435761U;
    private const uint Prime2 = 2246822519U;
    private const uint Prime3 = 3266489917U;
    private const uint Prime4 = 668265263U;
    private const uint Prime5 = 374761393U;

    /// <summary>The seed <see cref="System.HashCode"/> would have drawn at random.</summary>
    private const uint Seed = 0;

    /// <summary>Two values combined, as <c>HashCode.Combine(a, b)</c> with a zero seed.</summary>
    public static int Combine(int a, int b) => Combine(Seed, a, b);

    /// <summary>Three values combined, as <c>HashCode.Combine(a, b, c)</c> with a zero seed.</summary>
    public static int Combine(int a, int b, int c) => Combine(Seed, a, b, c);

    /// <summary>Four values combined, as <c>HashCode.Combine(a, b, c, d)</c> with a zero seed.</summary>
    public static int Combine(int a, int b, int c, int d) => Combine(Seed, a, b, c, d);

    // ---------------------------------------------------------------- the algorithm, for any seed

    // Seeded so a test can check these against System.HashCode under its own seed. Under four values the
    // values are queued into one lane; at four they fill all four lanes, as System.HashCode does.

    private static int Combine(uint seed, int a, int b)
    {
        uint hash = seed + Prime5 + 8;
        hash = QueueRound(hash, (uint)a);
        hash = QueueRound(hash, (uint)b);
        return (int)MixFinal(hash);
    }

    private static int Combine(uint seed, int a, int b, int c)
    {
        uint hash = seed + Prime5 + 12;
        hash = QueueRound(hash, (uint)a);
        hash = QueueRound(hash, (uint)b);
        hash = QueueRound(hash, (uint)c);
        return (int)MixFinal(hash);
    }

    private static int Combine(uint seed, int a, int b, int c, int d)
    {
        uint v1 = Round(seed + Prime1 + Prime2, (uint)a);
        uint v2 = Round(seed + Prime2, (uint)b);
        uint v3 = Round(seed, (uint)c);
        uint v4 = Round(seed - Prime1, (uint)d);
        uint hash = BitOperations.RotateLeft(v1, 1) + BitOperations.RotateLeft(v2, 7)
                  + BitOperations.RotateLeft(v3, 12) + BitOperations.RotateLeft(v4, 18);
        return (int)MixFinal(hash + 16);
    }

    /// <summary>One lane's round over a full value.</summary>
    private static uint Round(uint hash, uint input) => BitOperations.RotateLeft(hash + input * Prime2, 13) * Prime1;

    /// <summary>A queued value's round, for the values that do not fill all four lanes.</summary>
    private static uint QueueRound(uint hash, uint queued) => BitOperations.RotateLeft(hash + queued * Prime3, 17) * Prime4;

    /// <summary>The avalanche that spreads every input bit over the whole hash.</summary>
    private static uint MixFinal(uint hash)
    {
        hash ^= hash >> 15;
        hash *= Prime2;
        hash ^= hash >> 13;
        hash *= Prime3;
        hash ^= hash >> 16;
        return hash;
    }
}

using System;
using VSTerrainDiffusion.Pipeline;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Irregular river banks: a few octaves of coherent noise, fixed in world space, that pull a channel's
/// edge in by up to a share of its half-width, so a wide river's banks wander instead of tracing the
/// smooth arcs of its stretches.
/// </summary>
/// <remarks>
/// <para>The noise only ever narrows a channel. Its reach therefore stays within
/// <see cref="RiverGeometry.MaxWidthBlocks"/> and the halo every chunk is built from, and a chunk cuts
/// the same banks as its neighbours: a column's indent depends on its world position and the channel's
/// size alone.</para>
/// <para>The whole cross-section is squeezed with the bank (<see cref="Squeeze"/>), not clipped, so the
/// bed stays a smooth bowl down to the indented edge. Channels narrower than
/// <see cref="MinReachBlocks"/> either side keep their width, so a creek is never broken.</para>
/// </remarks>
public sealed class RiverBankNoise
{
    /// <summary>Most a bank is pulled in, as a share of the channel's half-width.</summary>
    public const double MaxIndentShare = 0.2;

    /// <summary>Most a bank is pulled in, blocks, however wide the river.</summary>
    public const double MaxIndentBlocks = 6.0;

    /// <summary>Half-width, blocks, below which a channel's banks are left smooth.</summary>
    public const double MinReachBlocks = 2.0;

    /// <summary>Wavelength of the coarsest octave, blocks.</summary>
    private const float BaseWavelengthBlocks = 24f;

    /// <summary>Octaves summed: features from about 24 blocks down to 6.</summary>
    private const int Octaves = 3;

    /// <summary>The noise, from the world seed.</summary>
    private readonly FastNoiseLite _noise;

    /// <summary>Bank noise for one world.</summary>
    /// <param name="worldSeed">The world seed.</param>
    public RiverBankNoise(long worldSeed)
    {
        _noise = new FastNoiseLite(unchecked((int)worldSeed ^ 0x5B4E1C3));
        _noise.SetNoiseType(FastNoiseLite.NoiseType.OpenSimplex2);
        _noise.SetFrequency(1f / BaseWavelengthBlocks);
        _noise.SetFractalType(FastNoiseLite.FractalType.FBm);
        _noise.SetFractalOctaves(Octaves);
        _noise.SetFractalLacunarity(2f);
        _noise.SetFractalGain(0.5f);
    }

    /// <summary>
    /// The noise over a chunk's columns, each in [0, 1]: how far towards its most each column's bank is
    /// pulled in.
    /// </summary>
    /// <param name="x0">Block X of the chunk's first column.</param>
    /// <param name="z0">Block Z of the chunk's first column.</param>
    /// <param name="size">Columns along the chunk's edge.</param>
    /// <returns>Per column (index lz * size + lx), the share of the indent.</returns>
    public float[] Sample(int x0, int z0, int size)
    {
        var shares = new float[size * size];
        for (int lz = 0; lz < size; lz++)
        for (int lx = 0; lx < size; lx++)
        {
            float n = _noise.GetNoise(x0 + lx, z0 + lz);
            shares[lz * size + lx] = Math.Clamp(0.5f * (n + 1f), 0f, 1f);
        }
        return shares;
    }

    /// <summary>
    /// How much farther from the centreline a column counts as being, so that the channel's edge comes in
    /// by its indent: the factor its distance is multiplied by, 1 for no indent.
    /// </summary>
    /// <param name="reach">The channel's reach there, blocks (<see cref="RiverCell.ReachOf"/>).</param>
    /// <param name="share">The column's noise (<see cref="Sample"/>).</param>
    /// <returns>The factor, at least 1.</returns>
    public static double Squeeze(double reach, float share)
    {
        if (reach < MinReachBlocks) return 1.0;
        double indent = share * Math.Min(MaxIndentShare * reach, MaxIndentBlocks);
        return reach / (reach - indent);
    }
}

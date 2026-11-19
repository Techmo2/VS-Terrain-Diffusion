using System;
using VSTerrainDiffusion.Pipeline;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// The unevenness of a river's bed and banks: coherent noise fixed in world space, so a channel is not the same
/// smooth bowl from source to sea.
/// </summary>
/// <remarks>
/// <para>Four fields, each a function of the column's world position alone, so every chunk shapes a column the
/// same whichever river stretch reaches it:</para>
/// <list type="bullet">
/// <item><see cref="Fields.Relief"/>: pools and riffles, tens of blocks long. The bed is deeper in the pools and
/// shallower over the riffles.</item>
/// <item><see cref="Fields.Grain"/>: bumps a few blocks across, which break up the level steps of the bed.</item>
/// <item><see cref="Fields.Wander"/>: where across the channel its deepest line (the thalweg) lies on a straight
/// reach; on a bend it is pushed to the outside (<see cref="Depth"/>).</item>
/// <item><see cref="Fields.Bank"/>: how steeply the banks rise from the water, from a gentle shelf to a cut
/// bank.</item>
/// </list>
/// <para>Nothing here moves a channel's edge or raises its water, so a river is as wide and as connected as
/// before, and the deepest a bed is cut stays within <see cref="RiverGeometry.MaxDepthBlocks"/> and
/// <see cref="MaxExtraDepth"/>.</para>
/// </remarks>
public sealed class RiverBedNoise
{
    /// <summary>Length of the pools and riffles, blocks.</summary>
    private const float ReliefWavelength = 44f;

    /// <summary>Size of the bed's bumps, blocks.</summary>
    private const float GrainWavelength = 6f;

    /// <summary>Length over which the deepest line drifts across a straight reach, blocks.</summary>
    private const float WanderWavelength = 70f;

    /// <summary>Length over which the banks change from gentle to steep, blocks.</summary>
    private const float BankWavelength = 28f;

    /// <summary>How much deeper a pool, and shallower a riffle, is than the channel's own depth, as a share.</summary>
    private const double ReliefShare = 0.35;

    /// <summary>Furthest the deepest line lies from the centreline, as a share of the half-width.</summary>
    private const double MaxApex = 0.55;

    /// <summary>How far a sharp bend pushes the deepest line to its outside, as a share of the half-width.</summary>
    private const double BendApex = 0.45;

    /// <summary>How far the deepest line drifts on a straight reach, as a share of the half-width.</summary>
    private const double WanderApex = 0.3;

    /// <summary>The bend, radians, at which the deepest line is pushed out fully.</summary>
    private const double SharpBend = Math.PI / 4.0;

    /// <summary>Half-width, blocks, below which a channel keeps a plain symmetric bed: too narrow to shape.</summary>
    private const double MinShapedHalfWidth = 2.5;

    /// <summary>Blocks a pool may be cut below the channel's own centreline depth.</summary>
    public const int MaxExtraDepth = 2;

    /// <summary>Gentlest and steepest a bank rises, blocks per block from the water's edge.</summary>
    private const double GentleBank = 0.7, SteepBank = 1.8;

    /// <summary>How much gentler the inside of a sharp bend is (the point bar), and how much steeper the outside
    /// (the cut bank), as factors on the slope.</summary>
    private const double InnerBank = 0.7, OuterBank = 1.35;

    /// <summary>The four noises, from the world seed.</summary>
    private readonly FastNoiseLite _relief, _grain, _wander, _bank;

    /// <summary>Bed and bank noise for one world.</summary>
    /// <param name="worldSeed">The world seed.</param>
    public RiverBedNoise(long worldSeed)
    {
        _relief = Noise(worldSeed, 0x2C1B3A7, ReliefWavelength, octaves: 2);
        _grain = Noise(worldSeed, 0x61F0D4B, GrainWavelength, octaves: 1);
        _wander = Noise(worldSeed, 0x0E3A995, WanderWavelength, octaves: 1);
        _bank = Noise(worldSeed, 0x7D52C11, BankWavelength, octaves: 2);
    }

    /// <summary>A coherent noise of a given wavelength.</summary>
    private static FastNoiseLite Noise(long worldSeed, int salt, float wavelength, int octaves)
    {
        var noise = new FastNoiseLite(unchecked((int)worldSeed ^ salt));
        noise.SetNoiseType(FastNoiseLite.NoiseType.OpenSimplex2);
        noise.SetFrequency(1f / wavelength);
        noise.SetFractalType(octaves > 1 ? FastNoiseLite.FractalType.FBm : FastNoiseLite.FractalType.None);
        noise.SetFractalOctaves(octaves);
        noise.SetFractalLacunarity(2f);
        noise.SetFractalGain(0.5f);
        return noise;
    }

    /// <summary>The noise over one chunk's columns (index lz * size + lx), each value in [−1, 1].</summary>
    /// <param name="Relief">Pools (positive) and riffles (negative).</param>
    /// <param name="Grain">Small bumps of the bed.</param>
    /// <param name="Wander">Which side of the centreline the deepest line lies on a straight reach.</param>
    /// <param name="Bank">How steep the banks are: −1 the gentlest, 1 the steepest.</param>
    public readonly record struct Fields(float[] Relief, float[] Grain, float[] Wander, float[] Bank);

    /// <summary>Samples the noise over a chunk's columns.</summary>
    /// <param name="x0">Block X of the chunk's first column.</param>
    /// <param name="z0">Block Z of the chunk's first column.</param>
    /// <param name="size">Columns along the chunk's edge.</param>
    /// <returns>The fields.</returns>
    public Fields Sample(int x0, int z0, int size)
    {
        var fields = new Fields(new float[size * size], new float[size * size], new float[size * size], new float[size * size]);
        for (int lz = 0; lz < size; lz++)
        for (int lx = 0; lx < size; lx++)
        {
            int i = lz * size + lx, x = x0 + lx, z = z0 + lz;
            fields.Relief[i] = Math.Clamp(_relief.GetNoise(x, z) * 1.4f, -1f, 1f);
            fields.Grain[i] = Math.Clamp(_grain.GetNoise(x, z), -1f, 1f);
            fields.Wander[i] = Math.Clamp(_wander.GetNoise(x, z) * 1.4f, -1f, 1f);
            fields.Bank[i] = Math.Clamp(_bank.GetNoise(x, z) * 1.4f, -1f, 1f);
        }
        return fields;
    }

    /// <summary>
    /// Blocks of water below the surface at a column of a channel.
    /// </summary>
    /// <remarks>
    /// <para>Across the channel the bed is a lopsided bowl: deepest along a line that lies off the centre, toward
    /// the outside of a bend (where a river scours a pool against its cut bank and leaves a gentle point bar
    /// inside) and drifting from side to side on a straight reach. Either side of that line the bed rises as a
    /// parabola to the water's edge, so it is steep on the near bank and shelving on the far one.</para>
    /// <para>Along the channel the whole bowl deepens in pools and shallows over riffles, and small bumps break
    /// up what would be level terraces. Every column in the channel keeps at least a block of water.</para>
    /// </remarks>
    /// <param name="across">The column's place across the channel: its distance from the centreline over the
    /// half-width, positive on the side the heading turns toward when it grows (+Z of +X), −1 to 1.</param>
    /// <param name="halfWidth">Half the channel's width there, blocks.</param>
    /// <param name="centreDepth">The channel's own centreline depth there, blocks.</param>
    /// <param name="turn">How the river bends there, radians: positive toward the positive side.</param>
    /// <param name="relief">The column's <see cref="Fields.Relief"/>.</param>
    /// <param name="grain">The column's <see cref="Fields.Grain"/>.</param>
    /// <param name="wander">The column's <see cref="Fields.Wander"/>.</param>
    /// <returns>The depth, blocks, at least 1.</returns>
    public static int Depth(double across, double halfWidth, double centreDepth, double turn, float relief, float grain,
                            float wander)
    {
        across = Math.Clamp(across, -1.0, 1.0);
        if (halfWidth < MinShapedHalfWidth) return Math.Max(1, (int)Math.Round(centreDepth * (1.0 - across * across)));

        // The deepest line: pushed to the outside of a bend (away from the side the river turns toward), and
        // drifting on a straight reach
        double bend = Math.Clamp(turn / SharpBend, -1.0, 1.0);
        double apex = Math.Clamp(-BendApex * bend + WanderApex * wander * (1.0 - Math.Abs(bend)), -MaxApex, MaxApex);
        double fromApex = across >= apex ? (across - apex) / (1.0 - apex) : (across - apex) / (1.0 + apex);
        double bowl = 1.0 - fromApex * fromApex;

        // Pools and riffles scale the whole bowl; the bumps move it by under a block, and fade out at the banks
        double depth = centreDepth * bowl * (1.0 + ReliefShare * relief) + 0.6 * grain * bowl;
        return (int)Math.Clamp(Math.Round(depth), 1.0, centreDepth + MaxExtraDepth);
    }

    /// <summary>
    /// How steeply a bank rises from the water's edge at a column, blocks per block: gentle shelves and steep
    /// cut banks by turns along a river, gentler on the inside of a bend and steeper on its outside.
    /// </summary>
    /// <param name="bank">The column's <see cref="Fields.Bank"/>.</param>
    /// <param name="side">Which side of the centreline the column is on: positive on the side the heading turns
    /// toward when it grows.</param>
    /// <param name="turn">How the river bends there, radians: positive toward the positive side.</param>
    /// <returns>The slope, blocks of rise per block from the edge.</returns>
    public static double BankSlope(float bank, double side, double turn)
    {
        double slope = GentleBank + (SteepBank - GentleBank) * 0.5 * (bank + 1.0);
        double bend = Math.Clamp(Math.Abs(turn) / SharpBend, 0.0, 1.0);
        bool inner = side * turn > 0.0;
        return slope * (1.0 + bend * ((inner ? InnerBank : OuterBank) - 1.0));
    }
}

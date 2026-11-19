using System;
using TerrainDiffusion.Water.Numerics;

namespace TerrainDiffusion.Water.Meander;

/// <summary>
/// The swing of a river that bends on its own (<see cref="MeanderSettings.FollowsRiver"/>): a sine of the
/// distance along the river from its source, the sine-generated curve of Langbein and Leopold.
/// </summary>
/// <remarks>
/// <para>A river whose heading swings as <c>θ = ω sin φ</c> about the way down, with the phase φ advancing
/// <c>2π</c> per wavelength of path, has sinuosity <c>1 / J₀(ω)</c>. The amplitude for a target sinuosity is
/// read from that relation (<see cref="SwingFor"/>).</para>
/// <para>The phase is carried down the river: a cell takes the phase of its main inflow (the one with the most
/// discharge) and advances it by the step between them over the wavelength there, which grows with the river
/// (<see cref="MeanderField.WavelengthScale"/>), so bends lengthen smoothly as the river grows. A source (a cell
/// nothing flows into) starts at a phase drawn from its position, so rivers next to each other bend
/// independently. The advance is slightly irregular, <c>1 + J sin(κ φ)</c> times the even one with κ the
/// golden-ratio conjugate, so the bends are not all alike.</para>
/// <para>Stateless and thread safe.</para>
/// </remarks>
public static class RiverPhase
{
    /// <summary>How irregular the spacing of the bends is: the advance of the phase varies by this share.</summary>
    public const double Irregularity = 0.3;

    /// <summary>How slowly the irregularity varies, in phase: the golden-ratio conjugate, so it never repeats with
    /// the bends.</summary>
    private const double IrregularityRate = 0.3819660112501051;

    /// <summary>Mixed into the seed for the phase of a source, so it does not repeat the cells' dither.</summary>
    private const uint Salt = 0x5BD1_E995;

    /// <summary>Largest amplitude in the table, just short of the first zero of J₀ (2.405), where the sinuosity
    /// goes to infinity.</summary>
    private const double MaxSwing = 2.35;

    /// <summary>Entries of the amplitude table.</summary>
    private const int TableSteps = 236;

    /// <summary>Amplitudes, radians, increasing (backing <see cref="SwingFor"/>).</summary>
    private static readonly double[] Swings;

    /// <summary>The sinuosity <c>1 / J₀(ω)</c> at each amplitude, increasing.</summary>
    private static readonly double[] Sinuosities;

    static RiverPhase()
    {
        Swings = new double[TableSteps];
        Sinuosities = new double[TableSteps];
        for (int i = 0; i < TableSteps; i++)
        {
            double omega = MaxSwing * i / (TableSteps - 1);
            Swings[i] = omega;
            Sinuosities[i] = 1.0 / BesselJ0(omega);
        }
    }

    /// <summary>The swing amplitude, radians, whose sine-generated curve has the target sinuosity (clamped to
    /// the table: about 1 to 11).</summary>
    /// <param name="targetSinuosity">Path length over straight distance, at least 1.</param>
    /// <returns>The amplitude ω.</returns>
    public static double SwingFor(double targetSinuosity) => PythonMath.Interpolate(targetSinuosity, Sinuosities, Swings);

    /// <summary>The phase a source starts at: uniform in [0, 2π), from its world cell and the seed.</summary>
    /// <param name="worldRow">World row of the source.</param>
    /// <param name="worldColumn">World column of the source.</param>
    /// <param name="seed">World seed.</param>
    /// <returns>The phase, radians.</returns>
    public static double SourcePhase(long worldRow, long worldColumn, uint seed) =>
        2.0 * Math.PI * CellHash.UnitInterval(worldRow, worldColumn, seed ^ Salt);

    /// <summary>
    /// The phase of a cell from that of its main inflow: advanced by the step between them over the wavelength,
    /// slightly irregularly.
    /// </summary>
    /// <param name="inflowPhase">The main inflow's phase, radians.</param>
    /// <param name="stepCells">Length of the step from the inflow, cells (1, or √2 on a diagonal).</param>
    /// <param name="wavelengthCells">The wavelength at the cell, cells.</param>
    /// <returns>The cell's phase, radians.</returns>
    public static double Advance(double inflowPhase, double stepCells, double wavelengthCells)
    {
        double even = 2.0 * Math.PI * stepCells / wavelengthCells;
        return inflowPhase + even * (1.0 + Irregularity * Math.Sin(IrregularityRate * inflowPhase));
    }

    /// <summary>J₀(x) by the trapezoid rule on <c>(1/π) ∫₀^π cos(x sin t) dt</c> (exact to rounding for the
    /// small x of the table: the integrand is periodic and smooth).</summary>
    private static double BesselJ0(double x)
    {
        const int Steps = 256;
        double sum = 0.0;
        for (int k = 0; k < Steps; k++)
        {
            sum += Math.Cos(x * Math.Sin(Math.PI * k / Steps));
        }
        return sum / Steps;
    }
}

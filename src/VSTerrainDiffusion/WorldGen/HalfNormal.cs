using System;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// The half-normal distribution: the size |Z| of a standard normal variable. Used to read a percentile of
/// the size of detail off its root mean square, as if the detail were normally distributed.
/// </summary>
public static class HalfNormal
{
    /// <summary>
    /// The quantile <paramref name="p"/> of |Z|: the z with erf(z / sqrt 2) = p, found by bisection. 1.645 at
    /// 0.9, 1.960 at 0.95.
    /// </summary>
    /// <param name="p">The probability, between 0 and 1.</param>
    public static double Quantile(double p)
    {
        double low = 0.0, high = 10.0;
        for (int step = 0; step < 60; step++)
        {
            double middle = 0.5 * (low + high);
            if (Erf(middle / Math.Sqrt(2.0)) < p) low = middle;
            else high = middle;
        }
        return 0.5 * (low + high);
    }

    /// <summary>The error function, by Abramowitz and Stegun 7.1.26 (absolute error under 1.5e-7).</summary>
    /// <param name="x">The argument.</param>
    public static double Erf(double x)
    {
        double sign = Math.Sign(x);
        x = Math.Abs(x);
        double t = 1.0 / (1.0 + 0.3275911 * x);
        double y = 1.0 - ((((1.061405429 * t - 1.453152027) * t + 1.421413741) * t - 0.284496736) * t + 0.254829592)
                   * t * Math.Exp(-x * x);
        return sign * y;
    }
}

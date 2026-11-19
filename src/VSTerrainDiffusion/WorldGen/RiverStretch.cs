using System;
using System.Collections.Generic;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// The channel from one river cell to the next downstream: a smooth curve between their centreline
/// points, along which width, depth, water surface and current change evenly from one cell's to the
/// other's.
/// </summary>
/// <remarks>
/// <para>The curve is a cubic Hermite through both points, leaving each along that cell's own centreline
/// direction (<see cref="RiverCell.Heading"/>), with tangents as long as the chord. Neighbouring
/// stretches share their end point and its direction, so a river's banks follow one smooth line
/// instead of a chain of straight pieces.</para>
/// <para>A column is measured against the nearest point of the curve: its distance from it, and how far
/// along the stretch that point is. The curve is sampled every <see cref="SampleSpacing"/> blocks for
/// that.</para>
/// <para>The next cell is found by its column (<see cref="RiverCell.NextColumn"/>) among the cells the
/// chunk was given. Where it is not among them (the water runs into the sea), the stretch keeps the
/// first cell's size throughout. One instance is reused stretch after stretch: not thread safe.</para>
/// </remarks>
public sealed class RiverStretch
{
    /// <summary>Blocks between samples of the curve.</summary>
    private const double SampleSpacing = 0.25;

    /// <summary>Most samples taken of one stretch.</summary>
    private const int MaxSegments = 32;

    /// <summary>The chunk's river cells.</summary>
    private readonly RiverCell[] _rivers;

    /// <summary>Index of each river cell by its column.</summary>
    private readonly Dictionary<(int X, int Z), int> _byColumn;

    /// <summary>The sampled curve, <see cref="_segments"/> + 1 points.</summary>
    private readonly double[] _xs = new double[MaxSegments + 1], _zs = new double[MaxSegments + 1];

    /// <summary>Straight pieces the loaded curve is sampled into.</summary>
    private int _segments;

    /// <summary>The cells the loaded stretch runs from and to (the same where the next is not given).</summary>
    private RiverCell _from, _to;

    /// <summary>The sampled curve's bounds.</summary>
    public double MinX { get; private set; }

    /// <inheritdoc cref="MinX"/>
    public double MaxX { get; private set; }

    /// <inheritdoc cref="MinX"/>
    public double MinZ { get; private set; }

    /// <inheritdoc cref="MinX"/>
    public double MaxZ { get; private set; }

    /// <summary>The widest reach anywhere along the stretch, blocks.</summary>
    public double MaxReach => Math.Max(_from.Reach, _to.Reach);

    /// <summary>Whether the stretch is a dry bed.</summary>
    public bool Dry => _from.Dry;

    /// <summary>Indexes a chunk's river cells by column, for stretches between them.</summary>
    /// <param name="rivers">The chunk's river cells, its own and its halo's.</param>
    public RiverStretch(RiverCell[] rivers)
    {
        _rivers = rivers;
        _byColumn = new Dictionary<(int, int), int>(rivers.Length);
        for (int i = 0; i < rivers.Length; i++) _byColumn[(rivers[i].ColumnX, rivers[i].ColumnZ)] = i;
    }

    /// <summary>
    /// Loads the stretch from cell <paramref name="index"/> to the next downstream. False where the
    /// water goes no further: there is no stretch, and the channel ends at the last one's end.
    /// </summary>
    /// <param name="index">The cell, into the chunk's river cells.</param>
    /// <returns>Whether there is a stretch.</returns>
    public bool Load(int index)
    {
        _from = _rivers[index];
        if (_from.NextColumn is not { } next) return false;
        bool joined = _byColumn.TryGetValue(next, out int to);
        _to = joined ? _rivers[to] : _from;

        double x0 = _from.X, z0 = _from.Z;
        double x1 = joined ? _to.X : _from.NextX, z1 = joined ? _to.Z : _from.NextZ;
        double chord = Math.Sqrt((x1 - x0) * (x1 - x0) + (z1 - z0) * (z1 - z0));
        if (!(chord > 1e-6)) return false;

        (double tx0, double tz0) = Tangent(_from.Heading, x1 - x0, z1 - z0, chord);
        (double tx1, double tz1) = joined ? Tangent(_to.Heading, x1 - x0, z1 - z0, chord) : (tx0, tz0);

        _segments = Math.Clamp((int)Math.Ceiling(chord / SampleSpacing), 1, MaxSegments);
        MinX = MinZ = double.MaxValue;
        MaxX = MaxZ = double.MinValue;
        for (int k = 0; k <= _segments; k++)
        {
            double s = (double)k / _segments, s2 = s * s, s3 = s2 * s;
            double h00 = 2.0 * s3 - 3.0 * s2 + 1.0, h10 = s3 - 2.0 * s2 + s;
            double h01 = -2.0 * s3 + 3.0 * s2, h11 = s3 - s2;
            double x = h00 * x0 + h10 * tx0 + h01 * x1 + h11 * tx1;
            double z = h00 * z0 + h10 * tz0 + h01 * z1 + h11 * tz1;
            _xs[k] = x;
            _zs[k] = z;
            MinX = Math.Min(MinX, x);
            MaxX = Math.Max(MaxX, x);
            MinZ = Math.Min(MinZ, z);
            MaxZ = Math.Max(MaxZ, z);
        }
        return true;
    }

    /// <summary>
    /// A curve end's tangent: the cell's centreline direction, as long as the chord. Where that would
    /// point back against the chord, the chord's own direction, so the curve cannot loop.
    /// </summary>
    private static (double X, double Z) Tangent(double heading, double chordX, double chordZ, double chord)
    {
        double x = Math.Cos(heading), z = Math.Sin(heading);
        if (x * chordX + z * chordZ <= 0.0) return (chordX, chordZ);
        return (x * chord, z * chord);
    }

    /// <summary>
    /// The nearest point of the loaded curve to a column: the distance to it, how far along the stretch
    /// it is (0 at the first cell, 1 at the next), the curve's direction there, and which side of the
    /// curve the column is on.
    /// </summary>
    /// <param name="x">The column's X.</param>
    /// <param name="z">The column's Z.</param>
    /// <param name="along">0 to 1 along the stretch.</param>
    /// <param name="heading">The curve's direction at that point, radians atan2(dz, dx).</param>
    /// <param name="side">Positive on the side the heading turns towards when it grows (+Z of +X).</param>
    /// <returns>The distance, blocks.</returns>
    public double Nearest(double x, double z, out double along, out double heading, out double side)
    {
        double best = double.MaxValue;
        along = 0.0;
        heading = 0.0;
        side = 0.0;
        for (int k = 0; k < _segments; k++)
        {
            double ax = _xs[k], az = _zs[k], bx = _xs[k + 1] - ax, bz = _zs[k + 1] - az;
            double length = bx * bx + bz * bz;
            double u = length > 0.0 ? Math.Clamp(((x - ax) * bx + (z - az) * bz) / length, 0.0, 1.0) : 0.0;
            double dx = x - (ax + u * bx), dz = z - (az + u * bz);
            double distance = dx * dx + dz * dz;
            if (distance >= best) continue;
            best = distance;
            along = (k + u) / _segments;
            heading = Math.Atan2(bz, bx);
            side = bx * (z - az) - bz * (x - ax);
        }
        return Math.Sqrt(best);
    }

    /// <summary>Half the channel's width at a point along the stretch, blocks.</summary>
    /// <param name="along">0 to 1 along the stretch.</param>
    /// <returns>The half width.</returns>
    public double HalfWidthAt(double along) => Lerp(_from.WidthBlocks, _to.WidthBlocks, along) / 2.0;

    /// <summary>How far from the curve columns are in the channel at a point along the stretch, blocks.</summary>
    /// <param name="along">0 to 1 along the stretch.</param>
    /// <returns>The reach.</returns>
    public double ReachAt(double along) => RiverCell.ReachOf(Lerp(_from.WidthBlocks, _to.WidthBlocks, along));

    /// <summary>Depth on the centreline at a point along the stretch, blocks.</summary>
    /// <param name="along">0 to 1 along the stretch.</param>
    /// <returns>The depth.</returns>
    public double DepthAt(double along) => Lerp(_from.DepthBlocks, _to.DepthBlocks, along);

    /// <summary>The water surface block at a point along the stretch.</summary>
    /// <param name="along">0 to 1 along the stretch.</param>
    /// <returns>The surface block.</returns>
    public int TopAt(double along) => (int)Math.Round(Lerp(_from.TopY, _to.TopY, along));

    /// <summary>How the river bends at a point along the stretch, radians (<see cref="RiverCell.Turn"/>).</summary>
    /// <param name="along">0 to 1 along the stretch.</param>
    /// <returns>The turn: positive toward the side the heading turns to when it grows.</returns>
    public double TurnAt(double along) => Lerp(_from.Turn, _to.Turn, along);

    /// <summary>Mean current at a point along the stretch, m/s.</summary>
    /// <param name="along">0 to 1 along the stretch.</param>
    /// <returns>The current.</returns>
    public double SpeedAt(double along) => Lerp(_from.Speed, _to.Speed, along);

    /// <summary>Straight-line blend of two values.</summary>
    private static double Lerp(double a, double b, double t) => a + (b - a) * t;
}

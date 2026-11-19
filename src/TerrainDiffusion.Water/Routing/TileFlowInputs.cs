using System;
using TerrainDiffusion.Water.Grid;
using TerrainDiffusion.Water.Meander;
using TerrainDiffusion.Water.Numerics;

namespace TerrainDiffusion.Water.Routing;

/// <summary>What a cell's water does, as far as its tile's levels decide it.</summary>
internal enum CellKind : byte
{
    /// <summary>The sea: water ends here (<see cref="D8.Sink"/>).</summary>
    Sea = 0,
    /// <summary>Has a strictly lower neighbour: steps down to one of them.</summary>
    Slope = 1,
    /// <summary>On a flat (no lower neighbour): steps across it to a neighbour of its level nearer an outlet.</summary>
    Flat = 2,
    /// <summary>No way down at all: a sink (never expected; every level is filled from the sea).</summary>
    Stuck = 3,
    /// <summary>A channel cell (<see cref="ChannelCell"/>): steps where its channel goes, decided outside the
    /// graph.</summary>
    Channel = 4,
}

/// <summary>
/// Everything about one tile's cells that their directions depend on except their discharge: which neighbours
/// each cell may step to, the direction at the base meander wavelength, and the meander inputs to aim at a longer
/// one (<see cref="DirectionAt"/>) once a cell's discharge is final and calls for it.
/// </summary>
/// <remarks>
/// <para>The rules are those of the river graph since its first version. A land cell steps to a strictly lower
/// known neighbour: the lowest (steepest descent), or with a heading (<see cref="MeanderField"/>) one of the two
/// either side of it, dithered so paths keep the heading on average (<see cref="Aim"/>). A cell of a flat (no
/// lower neighbour) steps to a neighbour of its level strictly nearer an outlet by the distances across the flat
/// (<see cref="Lakes.FlatResolver"/>): the steepest descent per unit length, or aimed down the distance turned by
/// its swing. Every step is strictly downhill on (level, distance across the flat), so there are no cycles.</para>
/// <para><see cref="Allowed"/> is the set a cell chooses from, so it is also exactly the set of cells that may
/// flow into each cell: a cell's discharge is final once every neighbour that may step into it has chosen.</para>
/// <para>The heading is <c>downhill + amplitude · field</c>, the field at the wavelength for the cell's
/// discharge (<see cref="MeanderField.FieldAt(long, long, double, double)"/>); at the base wavelength it is
/// bit for bit the heading the meander field computes. Most cells drain too little for a longer wavelength, so
/// their direction (<see cref="BaseDirection"/>) is worked out here, while tiles are prepared in parallel.</para>
/// </remarks>
internal sealed class TileFlowInputs
{
    /// <summary>Inputs for <paramref name="cells"/> cells, with or without meander inputs.</summary>
    private TileFlowInputs(int cells, bool meander, bool followsRiver)
    {
        Kind = new CellKind[cells];
        Allowed = new byte[cells];
        BaseDirection = new sbyte[cells];
        if (meander)
        {
            Angle = new double[cells];
            Amplitude = new double[cells];
            Field = new double[cells];
        }
        if (followsRiver)
        {
            FieldAmplitude = new double[cells];
        }
    }

    /// <summary>Per cell, what its water does.</summary>
    public CellKind[] Kind { get; }

    /// <summary>Per cell, the neighbours it may step to: bit <c>d</c> for direction code <c>d</c>.</summary>
    public byte[] Allowed { get; }

    /// <summary>Per cell, its direction at the base meander wavelength: where it aims (<see cref="Aims"/>), the
    /// allowed step toward <c>Angle + Amplitude · Field</c>, dithered; elsewhere the steepest allowed step;
    /// <see cref="D8.Sink"/> in the sea and at sinks.</summary>
    public sbyte[] BaseDirection { get; }

    /// <summary>Per cell, the angle its swing turns: straight downhill on a slope, down the distance on a flat;
    /// NaN where it keeps the steepest step. Null without meandering.</summary>
    public double[]? Angle { get; }

    /// <summary>Per cell, its swing amplitude, radians; NaN where the relief holds it in. Null without
    /// meandering.</summary>
    public double[]? Amplitude { get; }

    /// <summary>Per cell, the swing amplitude for the field laid over the world, where <see cref="Amplitude"/>
    /// is the sine's (rivers that bend on their own); null otherwise (<see cref="Amplitude"/> is the field's).
    /// A river at the discharge cap swings with the field (see <see cref="DirectionInField"/>).</summary>
    public double[]? FieldAmplitude { get; }

    /// <summary>Per cell, the swing field at the base wavelength. Null without meandering.</summary>
    public double[]? Field { get; }

    /// <summary>Approximate memory held, in bytes.</summary>
    public long ByteSize => 3L * Kind.Length + 24L * (Angle?.Length ?? 0) + 8L * (FieldAmplitude?.Length ?? 0);

    /// <summary>Whether a cell's direction depends on its swing (and so, with a growing wavelength, on its
    /// discharge): it is on a slope or a flat, with an angle and a swing amplitude.</summary>
    /// <param name="cell">The cell.</param>
    /// <returns>True where it aims.</returns>
    public bool Aims(int cell) =>
        Angle is not null && Kind[cell] is CellKind.Slope or CellKind.Flat
        && !double.IsNaN(Angle[cell]) && !double.IsNaN(Amplitude![cell]);

    /// <summary>
    /// The inputs of the tile at (<paramref name="tileStart"/>, <paramref name="tileStart"/>) of a window.
    /// </summary>
    /// <param name="level">Window of water levels, row-major <c>side²</c>; NaN where not known.</param>
    /// <param name="across">Window of distances across the flats (NaN off flats), <c>side²</c>.</param>
    /// <param name="side">Window side in cells.</param>
    /// <param name="tileStart">Window row and column of the tile's first cell.</param>
    /// <param name="tileSize">Tile side in cells.</param>
    /// <param name="headings">The tile's meander headings (with the cells' dither), or null without
    /// meandering.</param>
    /// <param name="followsRiver">Whether each river bends on its own (<see cref="MeanderSettings.FollowsRiver"/>):
    /// the amplitudes are then those of a sine (<see cref="RiverPhase.SwingFor"/>), and an aiming cell's
    /// direction is worked out only once its phase is known.</param>
    /// <param name="channel">Per cell of the tile, its channel direction (<see cref="ChannelCell"/>) or −1; empty
    /// for none. A channel cell steps where its channel goes, whatever its neighbours.</param>
    /// <returns>The inputs.</returns>
    public static TileFlowInputs Build(ReadOnlySpan<float> level, ReadOnlySpan<float> across, int side, int tileStart,
                                       int tileSize, MeanderHeadings? headings, bool followsRiver = false,
                                       ReadOnlySpan<sbyte> channel = default)
    {
        if (level.Length != side * side || across.Length != side * side || tileStart < 0 || tileStart + tileSize > side
            || (headings is not null && headings.TileSize != tileSize))
        {
            throw new ArgumentException("Inconsistent window, tile or headings sizes.");
        }
        var inputs = new TileFlowInputs(tileSize * tileSize, headings is not null, headings is not null && followsRiver);
        ReadOnlySpan<int> rowStep = D8.RowStep, columnStep = D8.ColumnStep;
        for (int ty = 0; ty < tileSize; ty++)
        {
            for (int tx = 0; tx < tileSize; tx++)
            {
                int y = tileStart + ty, x = tileStart + tx;
                int t = ty * tileSize + tx;
                float here = level[y * side + x];
                if (!channel.IsEmpty && channel[t] >= 0)
                {
                    inputs.Kind[t] = CellKind.Channel;
                    inputs.Allowed[t] = (byte)(1 << channel[t]);
                    inputs.BaseDirection[t] = channel[t];
                    SetNoAim(inputs, t);
                    continue;
                }
                if (here <= 0.0f)                                       // the sea (false for NaN)
                {
                    inputs.Kind[t] = CellKind.Sea;
                    inputs.BaseDirection[t] = D8.Sink;
                    SetNoAim(inputs, t);
                    continue;
                }

                // A slope: every strictly lower known neighbour; the lowest is the steepest descent
                float lowest = here;
                int best = D8.Undecided;
                byte allowed = 0;
                for (int d = 0; d < D8.NeighbourCount; d++)
                {
                    int ny = y + rowStep[d], nx = x + columnStep[d];
                    if ((uint)ny >= (uint)side || (uint)nx >= (uint)side)
                    {
                        continue;
                    }
                    float there = level[ny * side + nx];
                    if (!(there < here))                                // false for NaN
                    {
                        continue;
                    }
                    allowed |= (byte)(1 << d);
                    if (there < lowest)
                    {
                        lowest = there;
                        best = d;
                    }
                }
                if (best >= 0)
                {
                    inputs.Kind[t] = CellKind.Slope;
                    inputs.Allowed[t] = allowed;
                    inputs.BaseDirection[t] = (sbyte)best;
                    if (headings is not null)
                    {
                        inputs.Angle![t] = headings.Downhill[t];
                        inputs.SetAim(t, headings, followsRiver);
                    }
                    continue;
                }

                // A flat: neighbours of its level strictly nearer an outlet; the steepest descent per unit length
                double distance = across[y * side + x];
                double steepest = 0.0, towardRow = 0.0, towardColumn = 0.0;
                for (int d = 0; d < D8.NeighbourCount; d++)
                {
                    int ny = y + rowStep[d], nx = x + columnStep[d];
                    if ((uint)ny >= (uint)side || (uint)nx >= (uint)side)
                    {
                        continue;
                    }
                    int m = ny * side + nx;
                    double there = across[m];
                    if (level[m] != here || !(there < distance))        // false for NaN
                    {
                        continue;
                    }
                    allowed |= (byte)(1 << d);
                    double descent = distance - there, rate = descent;
                    if (rowStep[d] != 0 && columnStep[d] != 0)
                    {
                        descent *= 0.5;
                        rate *= Diagonal;
                    }
                    towardRow += rowStep[d] * descent;
                    towardColumn += columnStep[d] * descent;
                    if (rate > steepest)
                    {
                        steepest = rate;
                        best = d;
                    }
                }
                if (best < 0)
                {
                    inputs.Kind[t] = CellKind.Stuck;
                    inputs.BaseDirection[t] = D8.Sink;
                    SetNoAim(inputs, t);
                    continue;
                }
                inputs.Kind[t] = CellKind.Flat;
                inputs.Allowed[t] = allowed;
                inputs.BaseDirection[t] = (sbyte)best;
                if (headings is not null)
                {
                    inputs.Angle![t] = Math.Atan2(towardRow, towardColumn);
                    inputs.SetAim(t, headings, followsRiver);
                }
            }
        }
        return inputs;
    }

    /// <summary>
    /// The direction of a cell that aims (<see cref="Aims"/>), given the swing field at its wavelength: the allowed
    /// step toward <c>Angle + Amplitude · field</c>, dithered. With <see cref="Field"/> (the base wavelength) it is
    /// <see cref="BaseDirection"/>.
    /// </summary>
    /// <param name="cell">The cell.</param>
    /// <param name="field">The swing field at the cell's wavelength.</param>
    /// <param name="dither">The cell's dither in [0, 1) (<see cref="CellHash"/>).</param>
    /// <returns>A direction code 0-7.</returns>
    public sbyte DirectionAt(int cell, double field, double dither)
    {
        double swing = Amplitude![cell] * field;
        return (sbyte)Aim(Angle![cell] + swing, dither, Allowed[cell]);
    }

    /// <summary>
    /// The direction of a cell that aims, swung by the field laid over the world: the allowed step toward
    /// <c>Angle + amplitude · field</c>, dithered, with the field's amplitude for the cell's target sinuosity.
    /// </summary>
    /// <param name="cell">The cell.</param>
    /// <param name="field">The swing field at the cell's wavelength.</param>
    /// <param name="dither">The cell's dither in [0, 1).</param>
    /// <returns>A direction code 0-7.</returns>
    public sbyte DirectionInField(int cell, double field, double dither)
    {
        double swing = (FieldAmplitude ?? Amplitude!)[cell] * field;
        return (sbyte)Aim(Angle![cell] + swing, dither, Allowed[cell]);
    }

    /// <summary>Stores a cell's swing amplitude and base field (its <see cref="Angle"/> is set), and if it aims,
    /// its <see cref="BaseDirection"/> toward them. A river that bends on its own swings by the sine's amplitude
    /// for the cell's target sinuosity (NaN where the relief holds it in, as for the field); its direction then
    /// waits on its phase, and <see cref="BaseDirection"/> of an aiming cell is not used.</summary>
    private void SetAim(int cell, MeanderHeadings headings, bool followsRiver)
    {
        double amplitude = headings.SwingAmplitude[cell];
        Amplitude![cell] = followsRiver && !double.IsNaN(amplitude) ? RiverPhase.SwingFor(headings.Sinuosity[cell]) : amplitude;
        if (FieldAmplitude is not null)
        {
            FieldAmplitude[cell] = amplitude;
        }
        Field![cell] = headings.Field[cell];
        if (Aims(cell))
        {
            BaseDirection[cell] = DirectionAt(cell, Field[cell], headings.Dither[cell]);
        }
    }

    /// <summary>
    /// The step toward <paramref name="heading"/> among the allowed neighbours: one of the two either side of the
    /// heading, picked by the dither so paths keep the heading on average, if allowed; else the allowed neighbour
    /// closest to the heading.
    /// </summary>
    /// <param name="heading">Heading, radians.</param>
    /// <param name="dither">Dither in [0, 1).</param>
    /// <param name="allowed">Allowed steps, bit <c>d</c> for code <c>d</c> (not empty).</param>
    /// <returns>A direction code 0-7.</returns>
    public static int Aim(double heading, double dither, byte allowed)
    {
        double angle = PythonMath.Mod(heading, TwoPi);
        int octant = (int)PythonMath.FloorDivide(angle, QuarterPi) % 8;
        double withinOctant = angle - octant * QuarterPi;
        // Probability of the neighbour past the heading (counter-clockwise), from the tangent of the angle into
        // the octant: a straight line at that angle steps diagonally that often.
        double pastProbability = octant % 2 == 0 ? Math.Tan(withinOctant) : 1.0 - Math.Tan(QuarterPi - withinOctant);
        int before = D8.CodeByOctant[octant], past = D8.CodeByOctant[(octant + 1) % 8];
        (int first, int second) = dither < pastProbability ? (past, before) : (before, past);
        if ((allowed & (1 << first)) != 0)
        {
            return first;
        }
        if ((allowed & (1 << second)) != 0)
        {
            return second;
        }

        int pick = D8.Undecided;
        double smallestGap = 10.0;
        ReadOnlySpan<double> headings = D8.Heading;
        for (int d = 0; d < D8.NeighbourCount; d++)
        {
            if ((allowed & (1 << d)) != 0)
            {
                double gap = Math.Abs(PythonMath.Mod(headings[d] - angle + Math.PI, TwoPi) - Math.PI);
                if (gap < smallestGap)
                {
                    smallestGap = gap;
                    pick = d;
                }
            }
        }
        return pick;
    }

    /// <summary>Marks a cell as never aiming (sea, sinks, channels).</summary>
    private static void SetNoAim(TileFlowInputs inputs, int cell)
    {
        if (inputs.Angle is not null)
        {
            inputs.Angle[cell] = double.NaN;
            inputs.Amplitude![cell] = double.NaN;
            inputs.Field![cell] = double.NaN;
        }
    }

    /// <summary>π/4: one octant.</summary>
    private const double QuarterPi = Math.PI / 4.0;
    /// <summary>2π: a full turn.</summary>
    private const double TwoPi = 2.0 * Math.PI;
    /// <summary>√½: a diagonal step's unit vector components.</summary>
    private static readonly double Diagonal = Math.Sqrt(0.5);
}

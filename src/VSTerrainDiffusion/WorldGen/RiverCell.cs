using System;
using TerrainDiffusion.Water.Grid;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// A point on a river's smoothed centreline, one per river column, in world blocks (a column's
/// centre is at its integer coordinates). Its channel runs along a smooth curve to the next point
/// downstream (<see cref="RiverStretch"/>), deepest along the line and shallowing to the banks.
/// </summary>
/// <param name="X">The smoothed centreline point's X.</param>
/// <param name="Z">The smoothed centreline point's Z.</param>
/// <param name="NextX">The next point downstream's X; equal to <paramref name="X"/> where there is none.</param>
/// <param name="NextZ">The next point downstream's Z; equal to <paramref name="Z"/> where there is none.</param>
/// <param name="ColumnX">The river column's X, which the centreline point is smoothed from.</param>
/// <param name="ColumnZ">The river column's Z.</param>
/// <param name="Step">The D8 code of the column's step downstream, -1 where its water goes no further.</param>
/// <param name="TopY">The water surface block: <c>ElevationToBlockY(Level)</c> of its own ground.</param>
/// <param name="WidthBlocks">Channel width, at least 1.</param>
/// <param name="DepthBlocks">Depth on the centreline below <paramref name="TopY"/>, 1 to <see cref="RiverGeometry.MaxDepthBlocks"/>.</param>
/// <param name="Speed">Mean velocity, m/s.</param>
/// <param name="Heading">Direction of the smoothed centreline, radians atan2(dz, dx): 0 is east, π/2 south.</param>
/// <param name="Dry">Too little runoff for water: a dry bed.</param>
/// <param name="Turn">How the river bends here, radians: positive a right turn, negative a left (see <c>RiverGeometry.Turn</c>).</param>
/// <param name="InLake">Under a lake: the cell carries the river's current through the lake, and its channel cuts only
/// the land past the lake's shore, where the river tapers into the lake.</param>
/// <param name="LakeFlux">Under a lake, the current per square block of depth on the path: a lake column y
/// blocks from it flows at <c>LakeFlux × LakeSpread(y / LakeReach) × depth²</c> m/s (<see cref="LakeSpread"/>).</param>
/// <param name="LakeReach">Under a lake, how far either side of the path its current spreads, blocks.</param>
public readonly record struct RiverCell(
    float X,
    float Z,
    float NextX,
    float NextZ,
    int ColumnX,
    int ColumnZ,
    sbyte Step,
    short TopY,
    float WidthBlocks,
    byte DepthBlocks,
    float Speed,
    float Heading,
    bool Dry,
    float Turn = 0f,
    bool InLake = false,
    float LakeFlux = 0f,
    float LakeReach = 0f)
{
    /// <summary>
    /// Centreline current over mean current in a parabolic channel under the lubrication
    /// approximation: 35/24 (see <see cref="SpeedAcross"/>).
    /// </summary>
    public const double CentreSpeedRatio = 35.0 / 24.0;

    /// <summary>
    /// The current at a point across a channel, by the classical lubrication approximation.
    /// </summary>
    /// <remarks>
    /// Shallow, slow water moves as a thin film: the depth-averaged velocity at a point goes with the
    /// local depth squared, u = G h², G set by the slope and the water's viscosity, so the flux through a
    /// strip is G h³. The discharge Q fixes G across a section: u = Q h² / ∫ h³ dy. A parabolic channel,
    /// h = D (1 - s²) with s the distance from the centreline over the half-width b, has ∫ h³ dy =
    /// (32/35) D³ b and area (4/3) D b, so u = (35/24) V (1 - s²)², V the mean velocity: 1.46 V on the
    /// centreline, nothing at the banks. Under a lake the same law holds over the lake's own section
    /// (<see cref="LakeFlux"/>), so a river slows as it widens and deepens into it.
    /// </remarks>
    /// <param name="meanSpeed">The channel's mean current, m/s.</param>
    /// <param name="across">Distance from the centreline over the half-width; 1 or more at the banks.</param>
    /// <returns>The current, m/s.</returns>
    public static double SpeedAcross(double meanSpeed, double across)
    {
        double s = Math.Min(1.0, across), rest = 1.0 - s * s;
        return CentreSpeedRatio * meanSpeed * rest * rest;
    }

    /// <summary>
    /// How much of a river's current reaches a lake column off its path, 1 on the path and falling
    /// smoothly to 0 at <see cref="LakeReach"/>: (1 - s²)², s the distance over the reach.
    /// </summary>
    /// <remarks>
    /// A chunk sees a lake only so far beyond its halo, so the section a river spreads over must end
    /// somewhere. Ending it sharply drew straight edges in the water, still on one side and moving on
    /// the other. Weighting both the section's ∫ h³ and each column's current by this taper keeps the
    /// discharge whole and lets the current die away. Narrow lakes end at their shores first, where
    /// the depth itself takes the current to nothing.
    /// </remarks>
    /// <param name="across">Distance from the path over <see cref="LakeReach"/>.</param>
    /// <returns>The share, 0 to 1.</returns>
    public static double LakeSpread(double across)
    {
        if (!(across < 1.0)) return 0.0;
        double rest = 1.0 - across * across;
        return rest * rest;
    }

    /// <summary>
    /// The discharge through the channel as drawn, m³/s with a block as a metre: the mean current
    /// through its parabolic section, (4/3) depth × half-width. What a lake it runs into carries on.
    /// </summary>
    public double DischargeBlocks => Speed * (4.0 / 3.0) * DepthBlocks * (WidthBlocks / 2.0);

    /// <summary>
    /// ∫ h³ dy across the channel as drawn, blocks⁴: (32/35) depth³ × half-width. The discharge over it
    /// times depth² is the current (<see cref="SpeedAcross"/>).
    /// </summary>
    public double ChannelDepthCubed => 32.0 / 35.0 * DepthBlocks * DepthBlocks * DepthBlocks * (WidthBlocks / 2.0);

    /// <summary>Columns whose centres are this close to the segment are in the channel; 0.75 keeps one-block rivers face-connected on diagonals.</summary>
    public double Reach => ReachOf(WidthBlocks);

    /// <summary>Distance from a column centre to the segment.</summary>
    public double DistanceTo(double x, double z)
    {
        double ax = X, az = Z, bx = NextX - ax, bz = NextZ - az;
        double length = bx * bx + bz * bz;
        double t = length > 0.0 ? Math.Clamp(((x - ax) * bx + (z - az) * bz) / length, 0.0, 1.0) : 0.0;
        double dx = x - (ax + t * bx), dz = z - (az + t * bz);
        return Math.Sqrt(dx * dx + dz * dz);
    }

    /// <summary>Blocks of water below <see cref="TopY"/> at a distance from the centreline: parabolic, at least 1.</summary>
    public int DepthAt(double distance) => Depth(distance, WidthBlocks / 2.0, DepthBlocks);

    /// <summary>
    /// Blocks of water below the surface at a distance from a centreline: parabolic across the channel,
    /// at least 1.
    /// </summary>
    /// <param name="distance">Blocks from the centreline.</param>
    /// <param name="halfWidth">Half the channel's width, blocks.</param>
    /// <param name="centreDepth">Depth on the centreline, blocks.</param>
    /// <returns>The depth, blocks.</returns>
    public static int Depth(double distance, double halfWidth, double centreDepth)
    {
        double across = Math.Min(1.0, distance / Math.Max(0.5, halfWidth));
        return Math.Max(1, (int)Math.Round(centreDepth * (1.0 - across * across)));
    }

    /// <summary>Columns from a centreline that are in the channel: half its width, at least 0.75.</summary>
    /// <param name="widthBlocks">The channel's width, blocks.</param>
    /// <returns>The reach, blocks.</returns>
    public static double ReachOf(double widthBlocks) => Math.Max(0.75, widthBlocks / 2.0);

    /// <summary>The column the water goes to next, or null where it goes no further.</summary>
    public (int X, int Z)? NextColumn =>
        D8.IsStep(Step) ? (ColumnX + D8.ColumnStep[Step], ColumnZ + D8.RowStep[Step]) : null;
}

using System;
using System.Globalization;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>The outline a <c>/tdiff pregen</c> job fills.</summary>
public enum PregenShape
{
    /// <summary>A disc: every block within the radius, measured straight.</summary>
    Circle,

    /// <summary>A square: every block within the radius along both axes.</summary>
    Square,

    /// <summary>A rectangle: one radius east/west, another north/south.</summary>
    Rectangle
}

/// <summary>
/// The area a pregeneration job covers: a shape around a centre block, with a radius along each axis.
/// A circle and a square have the same radius on both axes.
///
/// <para>The area answers the three questions the job asks of it: does a box come within reach of it
/// (<see cref="Reaches"/>), how far out is a point in its own terms (<see cref="Rank"/>, so that
/// nearest-first order fills a growing copy of the shape), and what does the same shape look like
/// grown to another size (<see cref="Scaled"/>, for the coarse windows).</para>
///
/// <para>Radii are blocks, X east/west and Z north/south, as in the game.</para>
/// </summary>
/// <param name="Shape">The outline.</param>
/// <param name="CentreX">Block X the area centres on.</param>
/// <param name="CentreZ">Block Z the area centres on.</param>
/// <param name="RadiusX">Reach east and west of the centre, in blocks.</param>
/// <param name="RadiusZ">Reach north and south of the centre, in blocks.</param>
public readonly record struct PregenArea(PregenShape Shape, int CentreX, int CentreZ, int RadiusX, int RadiusZ)
{
    /// <summary>A disc of <paramref name="radius"/> blocks.</summary>
    public static PregenArea Circle(int x, int z, int radius) => new(PregenShape.Circle, x, z, radius, radius);

    /// <summary>A square reaching <paramref name="radius"/> blocks along each axis.</summary>
    public static PregenArea Square(int x, int z, int radius) => new(PregenShape.Square, x, z, radius, radius);

    /// <summary>A rectangle reaching <paramref name="northSouth"/> and <paramref name="eastWest"/> blocks.</summary>
    public static PregenArea Rectangle(int x, int z, int northSouth, int eastWest) =>
        new(PregenShape.Rectangle, x, z, eastWest, northSouth);

    /// <summary>The larger of the two radii.</summary>
    public int MaxRadius => Math.Max(RadiusX, RadiusZ);

    /// <summary>
    /// The same shape and centre with each radius passed through <paramref name="scale"/>.
    /// </summary>
    /// <param name="scale">Maps a radius in blocks to the new radius in blocks.</param>
    public PregenArea Scaled(Func<int, int> scale) => this with { RadiusX = scale(RadiusX), RadiusZ = scale(RadiusZ) };

    /// <summary>
    /// Whether any block of the box from (<paramref name="minX"/>, <paramref name="minZ"/>) to
    /// (<paramref name="maxX"/>, <paramref name="maxZ"/>), inclusive, lies within
    /// <paramref name="margin"/> blocks of the area. A circle grows by the margin as a circle, a
    /// square or rectangle by the margin along each axis.
    /// </summary>
    public bool Reaches(long minX, long minZ, long maxX, long maxZ, long margin)
    {
        // The box's nearest point to the centre, as an offset from it.
        long nearX = Math.Clamp(CentreX, minX, maxX) - (long)CentreX;
        long nearZ = Math.Clamp(CentreZ, minZ, maxZ) - (long)CentreZ;
        return Contains(nearX, nearZ, margin);
    }

    /// <summary>
    /// Whether the offset (<paramref name="dx"/>, <paramref name="dz"/>) from the centre lies within
    /// <paramref name="margin"/> blocks of the area.
    /// </summary>
    public bool Contains(long dx, long dz, long margin)
    {
        long reachX = RadiusX + margin, reachZ = RadiusZ + margin;
        return Shape == PregenShape.Circle
            ? dx * dx + dz * dz <= reachX * reachX
            : Math.Abs(dx) <= reachX && Math.Abs(dz) <= reachZ;
    }

    /// <summary>
    /// How far out the offset (<paramref name="dx"/>, <paramref name="dz"/>) is, as a fraction of the
    /// area's edge in that direction: 0 at the centre, 1 on the edge, and the same value all round
    /// every smaller copy of the shape. Sorting by it fills the area from the centre outward, so a
    /// job stopped part way leaves a solid, smaller copy of the shape. A circle ranks by squared
    /// distance, which sorts the same as distance.
    /// </summary>
    public double Rank(long dx, long dz)
    {
        double x = dx / (double)Math.Max(1, RadiusX), z = dz / (double)Math.Max(1, RadiusZ);
        return Shape == PregenShape.Circle ? x * x + z * z : Math.Max(Math.Abs(x), Math.Abs(z));
    }

    /// <summary>The area in a few words, as chat and the log show it.</summary>
    public string Describe() => Shape switch
    {
        PregenShape.Circle => $"a circle of radius {TilePregenerator.Count(RadiusX)} blocks around ({CentreX}, {CentreZ})",
        PregenShape.Square => $"a square {TilePregenerator.Count(RadiusX)} blocks out from ({CentreX}, {CentreZ})",
        _ => $"a rectangle {TilePregenerator.Count(RadiusZ)} blocks north/south and " +
             $"{TilePregenerator.Count(RadiusX)} east/west of ({CentreX}, {CentreZ})"
    };

    /// <summary>The area as the save records it: <c>shape,x,z,radiusX,radiusZ</c>.</summary>
    public string Serialize() =>
        string.Create(CultureInfo.InvariantCulture, $"{Shape},{CentreX},{CentreZ},{RadiusX},{RadiusZ}");

    /// <summary>Reads an area written by <see cref="Serialize"/>.</summary>
    /// <returns>False when <paramref name="text"/> is not one.</returns>
    public static bool TryParse(string text, out PregenArea area)
    {
        area = default;
        string[] parts = text.Split(',');
        if (parts.Length != 5 || !Enum.TryParse(parts[0], out PregenShape shape) || !Enum.IsDefined(shape)) return false;

        var values = new int[4];
        for (int i = 0; i < 4; i++)
        {
            if (!int.TryParse(parts[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out values[i]))
                return false;
        }
        if (values[2] < 1 || values[3] < 1) return false;

        area = new PregenArea(shape, values[0], values[1], values[2], values[3]);
        return true;
    }
}

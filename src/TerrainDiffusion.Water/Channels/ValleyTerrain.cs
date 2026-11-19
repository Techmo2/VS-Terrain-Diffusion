using System;
using TerrainDiffusion.Water.Meander;

namespace TerrainDiffusion.Water.Channels;

/// <summary>
/// What a box's valley paths (<see cref="ValleyPaths"/>) weigh besides the heights, worked out once per box: the
/// valley floor under each cell, and each cell's wander.
/// </summary>
/// <remarks>
/// <para><b>Floor.</b> The lowest ground within <see cref="TrunkRequest.ValleyRadiusCells"/> of the cell.</para>
/// <para><b>Wander.</b> A factor from 1 to <c>1 + </c><see cref="TrunkRequest.WanderStrength"/> on each cell's cost:
/// smooth value noise on a lattice <see cref="TrunkRequest.WanderCells"/> apart in world cells, from the world seed
/// (<see cref="TrunkMeanderSettings.Seed"/>). On flat ground, where the valley cost is the same everywhere and the
/// cheapest way would be a straight line, the way winds between the noise's hollows; in a valley the slopes still
/// cost far more and hold it to the floor. It depends on world coordinates alone, so neighbouring boxes see the same
/// noise.</para>
/// </remarks>
internal sealed class ValleyTerrain
{
    /// <summary>The floor and wander of a request's box.</summary>
    public ValleyTerrain(TrunkRequest request)
    {
        int size = request.Size;
        Floor = ValleyPaths.MinimumFilter(request.Heights, size, request.ValleyRadiusCells);
        Wander = new float[size * size];
        double strength = Math.Max(0.0, request.WanderStrength);
        int spacing = Math.Max(1, request.WanderCells);
        uint seed = (request.Meander?.Seed ?? 0u) ^ 0x3A11_D3E5u;
        for (int row = 0; row < size; row++)
        {
            long worldRow = request.OriginRow + row;
            long latticeRow = FloorDiv(worldRow, spacing);
            double fr = Smooth((worldRow - latticeRow * spacing) / (double)spacing);
            for (int column = 0; column < size; column++)
            {
                long worldColumn = request.OriginColumn + column;
                long latticeColumn = FloorDiv(worldColumn, spacing);
                double fc = Smooth((worldColumn - latticeColumn * spacing) / (double)spacing);
                double top = Lerp(CellHash.UnitInterval(latticeRow, latticeColumn, seed),
                                  CellHash.UnitInterval(latticeRow, latticeColumn + 1, seed), fc);
                double bottom = Lerp(CellHash.UnitInterval(latticeRow + 1, latticeColumn, seed),
                                     CellHash.UnitInterval(latticeRow + 1, latticeColumn + 1, seed), fc);
                Wander[row * size + column] = (float)(1.0 + strength * Lerp(top, bottom, fr));
            }
        }
    }

    /// <summary>Per cell, the lowest ground within the valley radius, metres.</summary>
    public float[] Floor { get; }

    /// <summary>Per cell, the factor (1 or more) on its cost.</summary>
    public float[] Wander { get; }

    /// <summary>Smoothstep: eases a lattice fraction so the noise has no creases.</summary>
    private static double Smooth(double t) => t * t * (3.0 - 2.0 * t);

    /// <summary>Linear interpolation.</summary>
    private static double Lerp(double a, double b, double t) => a + (b - a) * t;

    /// <summary>Division rounding down.</summary>
    private static long FloorDiv(long value, long divisor) =>
        value >= 0 ? value / divisor : -((-value + divisor - 1) / divisor);
}

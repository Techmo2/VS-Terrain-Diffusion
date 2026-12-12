using System;

namespace VSTerrainDiffusion.Pipeline.Rivers;

/// <summary>
/// One straight piece of a river's curve (<see cref="RiverCurves.CollectValleyPieces"/>), in native pixels of the
/// world (rows down, columns across; a pixel's edges lie on whole numbers), with what the river is like at its two
/// ends: 0 upstream, 1 downstream. Two pieces that meet share the meeting point to the bit, and everything given at
/// it, so a valley shaped from them runs on across the join without a seam.
/// </summary>
/// <param name="Y0">Row of its upstream end.</param>
/// <param name="X0">Column of its upstream end.</param>
/// <param name="Y1">Row of its downstream end.</param>
/// <param name="X1">Column of its downstream end.</param>
/// <param name="DirY0">The curve's direction at the upstream end, a unit vector's rows ((0, 0) for a river that is a
/// single point).</param>
/// <param name="DirX0">Its columns.</param>
/// <param name="DirY1">The curve's direction at the downstream end, rows.</param>
/// <param name="DirX1">Its columns.</param>
/// <param name="Level0">Water level at its upstream end, metres.</param>
/// <param name="Level1">Water level at its downstream end, metres (never above <paramref name="Level0"/>).</param>
/// <param name="Area0">Area draining through its upstream end, km².</param>
/// <param name="Area1">Area draining through its downstream end, km².</param>
/// <param name="FromHead0">How far down the river from its head its upstream end lies, native pixels (along the
/// course as routed).</param>
/// <param name="FromHead1">The same for its downstream end.</param>
/// <param name="Course">
/// The course it belongs to: one river from its head down to where it ends (in another river or the sea), as one
/// region routed it (<see cref="CourseKey"/>). A valley is shaped along a course as a whole, its pieces' floors and
/// walls blended where they meet.
/// </param>
public readonly record struct ValleyPiece(double Y0, double X0, double Y1, double X1,
                                          double DirY0, double DirX0, double DirY1, double DirX1,
                                          float Level0, float Level1, float Area0, float Area1,
                                          float FromHead0, float FromHead1, long Course)
{
    /// <summary>Region indices (rows and columns of regions) a course key holds: [−2^15, 2^15).</summary>
    private const int RegionIndexBias = 1 << 15;

    /// <summary>
    /// The key of the course whose head is cell <paramref name="head"/> of region (<paramref name="regionRow"/>,
    /// <paramref name="regionCol"/>)'s arrays: the same in every tile, whatever else a tile gathers, and different for
    /// every course of the world (16 bits for each region index, 31 for the cell).
    /// </summary>
    public static long CourseKey(int regionRow, int regionCol, int head)
    {
        if (regionRow < -RegionIndexBias || regionRow >= RegionIndexBias || regionCol < -RegionIndexBias ||
            regionCol >= RegionIndexBias || head < 0)
            throw new ArgumentOutOfRangeException(nameof(head), "a course key holds region indices of ±32768 and cells from 0");
        return ((long)(regionRow + RegionIndexBias) << 47) | ((long)(regionCol + RegionIndexBias) << 31) | (uint)head;
    }
}

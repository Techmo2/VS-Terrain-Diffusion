using System;

namespace TerrainDiffusion.Water.Channels;

/// <summary>
/// Where a trunk river crosses from one routing box into the next, from the terrain on both sides of their shared
/// edge alone, so both boxes put the crossing in the same place without knowing each other's river.
/// </summary>
public static class TrunkCrossings
{
    /// <summary>
    /// The position along a shared edge where the river crosses: of the positions at least
    /// <paramref name="margin"/> from either end, the one whose higher side is lowest (the lowest gap in the edge;
    /// ties to the first). Both boxes must pass the same two rows, in the same order along the edge.
    /// </summary>
    /// <param name="near">Heights of one box's cells along the edge.</param>
    /// <param name="far">Heights of the other box's cells beside them, position for position.</param>
    /// <param name="margin">Positions kept clear at each end (corners belong to diagonal crossings).</param>
    /// <returns>The position.</returns>
    /// <exception cref="ArgumentException">The rows differ in length or are too short for the margin.</exception>
    public static int Choose(ReadOnlySpan<float> near, ReadOnlySpan<float> far, int margin)
    {
        if (near.Length != far.Length || near.Length <= 2 * margin)
        {
            throw new ArgumentException("The two rows must be the same length, longer than twice the margin.");
        }
        int best = margin;
        float lowest = float.PositiveInfinity;
        for (int k = margin; k < near.Length - margin; k++)
        {
            float gap = MathF.Max(near[k], far[k]);
            if (gap < lowest)
            {
                lowest = gap;
                best = k;
            }
        }
        return best;
    }

    /// <summary>
    /// The water surface where a river crosses between two cells: the higher of their heights, so the cell on
    /// either side can be the river's at that level (both boxes agree on it).
    /// </summary>
    /// <param name="inside">Height of one cell, metres.</param>
    /// <param name="outside">Height of the other, metres.</param>
    /// <returns>The level, metres.</returns>
    public static float Level(float inside, float outside) => MathF.Max(inside, outside);
}

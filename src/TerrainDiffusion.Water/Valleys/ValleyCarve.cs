using System;

namespace TerrainDiffusion.Water.Valleys;

/// <summary>How terrain is squeezed to a river (<see cref="ValleyCarve"/>).</summary>
public sealed record CarveSettings
{
    /// <summary>
    /// The steepest side slope the squeeze aims for, rise over run. The mask reaches <c>change / Slope</c> out
    /// from a point whose ground is changed by <c>change</c> metres.
    /// </summary>
    public float Slope { get; init; } = 0.2f;

    /// <summary>The least the mask reaches from any changed point, cells.</summary>
    public float MinReach { get; init; } = 4f;

    /// <summary>The most the mask reaches from any changed point, cells.</summary>
    public float MaxReach { get; init; } = 48f;

    /// <summary>How far below its water level the river's bed is put, metres.</summary>
    public float Bed { get; init; } = 1f;

    /// <summary>The most that ground below the river is raised, metres: beyond it the river would ride a dam.</summary>
    public float MaxRaise { get; init; } = 6f;

    /// <summary>The side of a cell, metres.</summary>
    public float CellMetres { get; init; } = 30f;
}

/// <summary>
/// Fits fine terrain to a river's water level by squeezing it, inside a feathered mask.
/// </summary>
/// <remarks>
/// <para>Where a trunk river has to cross ground that is in its way, the terrain around it is <em>squeezed</em>
/// toward the river's level: on the river the ground becomes that level exactly, at the edge of the mask it is
/// untouched, and between the two every height is pulled toward the level by a share that fades out with
/// distance: <c>new height = level + (height − level) · share(distance / reach)</c>.</para>
/// <para>Unlike subtracting a fixed depth, this flattens the bumps near the river along with everything else, so
/// nothing is left standing in the channel, and the sides come down to it in a smooth slope that keeps the
/// terrain's own texture, scaled. The mask reaches further where the change is larger, so slopes stay gentle: a
/// deep cut makes a wide valley, a slight one a narrow one.</para>
/// <para>Ground <em>below</em> the river's level is squeezed up to it the same way (a low rise carrying the river
/// across a hollow), but only up to <see cref="CarveSettings.MaxRaise"/>.</para>
/// </remarks>
public static class ValleyCarve
{
    /// <summary>A change smaller than this, metres, is not worth a mask.</summary>
    private const float MinChange = 0.25f;

    /// <summary>Half the window, cells, the reach is evened out over along the river.</summary>
    private const int ReachSmoothing = 4;

    /// <summary>Squeezes terrain toward a river's level.</summary>
    /// <param name="height">Ground heights, metres, row-major, <paramref name="rows"/> × <paramref name="columns"/>.</param>
    /// <param name="rows">Rows of the terrain.</param>
    /// <param name="columns">Columns of the terrain.</param>
    /// <param name="river">The river's cells (indices into <paramref name="height"/>).</param>
    /// <param name="water">Per river cell, the water level the river needs there, metres.</param>
    /// <param name="settings">How to squeeze.</param>
    /// <param name="reachLimit">Per river cell, the furthest the mask may reach from it, cells (infinite for no
    /// limit). For keeping a river's mask out of ground whose owner cannot know of the river.</param>
    /// <returns>New heights with the river's bed at <c>water − Bed</c> and the ground around it brought to meet
    /// it. Cells further than the mask reaches from every changed river cell are returned as they were.</returns>
    public static float[] Squeeze(ReadOnlySpan<float> height, int rows, int columns, ReadOnlySpan<int> river,
                                  ReadOnlySpan<float> water, CarveSettings settings, ReadOnlySpan<float> reachLimit)
    {
        float[] squeezed = height.ToArray();
        int cells = rows * columns;

        // What each river cell needs: lowering (a positive change), or raising (negative, limited). Every other
        // cell then looks to its nearest changed river cell for the level to meet and how far the mask reaches.
        var isRiver = new bool[cells];
        var levelAt = new float[cells];
        var reachAt = new float[cells];
        var lowersAt = new bool[cells];
        var limitAt = new float[cells];
        Array.Fill(limitAt, float.PositiveInfinity);
        bool any = false;
        for (int k = 0; k < river.Length; k++)
        {
            int cell = river[k];
            float ground = height[cell];
            float change = ground - (water[k] - settings.Bed);
            if (change < 0f) change = Math.Max(change, -settings.MaxRaise);
            if (!(Math.Abs(change) > MinChange)) continue;
            any = true;
            isRiver[cell] = true;
            levelAt[cell] = ground - change;
            reachAt[cell] = Math.Clamp(Math.Abs(change) / settings.Slope / settings.CellMetres, settings.MinReach,
                                       settings.MaxReach);
            lowersAt[cell] = change > 0f;
            limitAt[cell] = Math.Min(limitAt[cell], reachLimit[k]);
        }
        if (!any) return squeezed;

        // Along the river the reach is evened out, so the valley's width does not jump from one cell to the next
        float[] reach = MaximumFilter(reachAt, rows, columns, ReachSmoothing);
        (float[] distance, int[] nearest) = DistanceTransform.ToNearest(isRiver, rows, columns);

        for (int cell = 0; cell < cells; cell++)
        {
            int near = nearest[cell];
            float reachNear = Math.Max(reach[near], settings.MinReach);
            reachNear = Math.Max(Math.Min(reachNear, limitAt[near]), 1e-3f);
            // The share of its own height a cell keeps: none on the river, all of it at the mask's edge (smoothstep)
            float t = Math.Clamp(distance[cell] / reachNear, 0f, 1f);
            if (t >= 1f) continue;
            float share = t * t * (3f - 2f * t);
            float pulled = levelAt[near] + (height[cell] - levelAt[near]) * share;
            // A lowering never raises ground that was already below the level, and a raising never lowers
            squeezed[cell] = lowersAt[near] ? Math.Min(height[cell], pulled) : Math.Max(height[cell], pulled);
        }
        return squeezed;
    }

    /// <summary>The largest value within <paramref name="radius"/> cells of each cell along both axes (a square
    /// window, done one axis at a time).</summary>
    private static float[] MaximumFilter(float[] values, int rows, int columns, int radius)
    {
        var along = new float[values.Length];
        for (int row = 0; row < rows; row++)
        for (int column = 0; column < columns; column++)
        {
            float best = 0f;
            int from = Math.Max(0, column - radius), to = Math.Min(columns - 1, column + radius);
            for (int c = from; c <= to; c++) best = Math.Max(best, values[row * columns + c]);
            along[row * columns + column] = best;
        }

        var result = new float[values.Length];
        for (int row = 0; row < rows; row++)
        for (int column = 0; column < columns; column++)
        {
            float best = 0f;
            int from = Math.Max(0, row - radius), to = Math.Min(rows - 1, row + radius);
            for (int r = from; r <= to; r++) best = Math.Max(best, along[r * columns + column]);
            result[row * columns + column] = best;
        }
        return result;
    }
}

/// <summary>
/// Exact Euclidean distance from every cell of a grid to the nearest of a set of cells, and which cell that is
/// (Felzenszwalb and Huttenlocher 2012: one pass along the columns, then the lower envelope of parabolas along
/// each row).
/// </summary>
internal static class DistanceTransform
{
    /// <summary>Stands in for "no feature in this column": larger than any squared distance on a real grid.</summary>
    private const float Far = 1e18f;

    /// <summary>The distance to, and index of, the nearest feature cell of every cell.</summary>
    /// <param name="feature">The feature cells; at least one must be set.</param>
    /// <param name="rows">Rows of the grid.</param>
    /// <param name="columns">Columns of the grid.</param>
    /// <returns>Per cell, the distance in cells and the nearest feature cell's index.</returns>
    public static (float[] Distance, int[] Nearest) ToNearest(bool[] feature, int rows, int columns)
    {
        int cells = rows * columns;
        // Pass 1, along each column: the nearest feature in the cell's own column, as a row (−1 for none)
        var nearestRow = new int[cells];
        for (int column = 0; column < columns; column++)
        {
            int last = -1;
            for (int row = 0; row < rows; row++)
            {
                if (feature[row * columns + column]) last = row;
                nearestRow[row * columns + column] = last;
            }
            last = -1;
            for (int row = rows - 1; row >= 0; row--)
            {
                int at = row * columns + column;
                if (feature[at]) last = row;
                if (last >= 0 && (nearestRow[at] < 0 || last - row < row - nearestRow[at])) nearestRow[at] = last;
            }
        }

        // Pass 2, along each row: the column q minimising (column − q)² + (distance within column q)²
        var distance = new float[cells];
        var nearest = new int[cells];
        var vertex = new int[columns];          // columns whose parabolas form the lower envelope
        var bound = new float[columns + 1];     // where each of them takes over
        var squared = new float[columns];
        for (int row = 0; row < rows; row++)
        {
            for (int q = 0; q < columns; q++)
            {
                int feat = nearestRow[row * columns + q];
                float d = feat - row;
                squared[q] = feat < 0 ? Far : d * d;
            }

            int k = 0;
            vertex[0] = 0;
            bound[0] = float.NegativeInfinity;
            bound[1] = float.PositiveInfinity;
            for (int q = 1; q < columns; q++)
            {
                // Drop the parabolas the new one undercuts before they take over (bound[0] is −∞, so one stays)
                float crossing = Crossing(squared, vertex[k], q);
                while (crossing <= bound[k])
                {
                    k--;
                    crossing = Crossing(squared, vertex[k], q);
                }
                k++;
                vertex[k] = q;
                bound[k] = crossing;
                bound[k + 1] = float.PositiveInfinity;
            }

            k = 0;
            for (int column = 0; column < columns; column++)
            {
                while (bound[k + 1] < column) k++;
                int q = vertex[k];
                float across = column - q;
                int at = row * columns + column;
                distance[at] = MathF.Sqrt(across * across + squared[q]);
                nearest[at] = nearestRow[row * columns + q] * columns + q;
            }
        }
        return (distance, nearest);
    }

    /// <summary>The column at which the parabola rooted at column <paramref name="q"/> falls below the one rooted
    /// at column <paramref name="v"/> (v &lt; q).</summary>
    private static float Crossing(float[] squared, int v, int q) =>
        (squared[q] + (float)q * q - (squared[v] + (float)v * v)) / (2f * (q - v));
}

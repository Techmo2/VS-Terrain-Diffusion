using System;
using System.Collections.Generic;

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
/// <para>A cell's level and share are blended from every river cell within reach, each weighing more the nearer
/// it is and fading to nothing at its reach, so the result is as smooth as the terrain, and beside the river
/// its nearest cells decide, so no bank is pulled below the bed beside it. The river's own cells are set to their
/// beds. (Taking each cell's pull from its nearest river cell alone cut thin ridges and grooves running straight
/// out from the river wherever the nearest river cell changed to one that pulled differently, as across a bend;
/// taking the strongest of all pulls dug trenches beside a river, where a lower stretch downstream pulled the
/// banks of a higher one below its bed.)</para>
/// </remarks>
public static class ValleyCarve
{
    /// <summary>
    /// Cells beside ground a river's owner cannot know of in which its pull has no say at all: the boxes either
    /// side of a seam blend only the rivers both know there, so they meet without a step.
    /// </summary>
    private const float SeamBand = 2f;

    /// <summary>A change smaller than this, metres, is not worth a mask.</summary>
    private const float MinChange = 0.25f;

    /// <summary>
    /// The most a mask's reach changes from one cell to the next, cells per cell. A river cell's reach follows how
    /// much its ground is changed, which can jump from one river cell to the next where the cut does; two
    /// neighbouring river cells that reach very differently far meet in a line straight out from the river,
    /// pulled hard on one side and barely on the other.
    /// </summary>
    private const float ReachChange = 0.25f;

    /// <summary>Squeezes terrain toward a river's level.</summary>
    /// <param name="height">Ground heights, metres, row-major, <paramref name="rows"/> × <paramref name="columns"/>.</param>
    /// <param name="rows">Rows of the terrain.</param>
    /// <param name="columns">Columns of the terrain.</param>
    /// <param name="river">The river's cells (indices into <paramref name="height"/>). A cell may be listed more
    /// than once, for rivers that share it: the lowest water is the river's there.</param>
    /// <param name="water">Per river cell, the water level the river needs there, metres.</param>
    /// <param name="settings">How to squeeze.</param>
    /// <param name="roomOf">Per river cell, which of <paramref name="rooms"/> its pull keeps to.</param>
    /// <param name="rooms">Per grid cell, how far it lies from ground whose owner cannot know of the river (which
    /// must not change), cells; null where all of it may. A pull has no say within <see cref="SeamBand"/> cells of
    /// such ground, so beside a seam both boxes blend the same rivers, and fades in over the next
    /// <see cref="CarveSettings.MinReach"/>.</param>
    /// <param name="keep">Cells left exactly as they are (a river crossing a lake on its surface: the lake's bed
    /// must stay, or the lake would drain).</param>
    /// <returns>New heights with the river's bed at <c>water − Bed</c> and the ground around it brought to meet
    /// it. Cells further than the mask reaches from every changed river cell are returned as they were.</returns>
    public static float[] Squeeze(ReadOnlySpan<float> height, int rows, int columns, ReadOnlySpan<int> river,
                                  ReadOnlySpan<float> water, CarveSettings settings, ReadOnlySpan<int> roomOf,
                                  IReadOnlyList<float[]?> rooms, ReadOnlySpan<int> keep)
    {
        int cells = rows * columns;
        var kept = new bool[cells];
        foreach (int cell in keep) kept[cell] = true;

        // The bed each river cell needs of each group of rivers the same boxes know (each room): the lowest
        // water's, where rivers of a group share a cell. Groups are kept apart, so beside a seam the boxes either
        // side, which know different groups, still pull alike with the groups both know
        var beds = new Dictionary<(int Cell, int Group), float>();
        var onRiver = new bool[cells];
        for (int k = 0; k < river.Length; k++)
        {
            int cell = river[k];
            onRiver[cell] = true;
            float wanted = water[k] - settings.Bed;
            if (!beds.TryGetValue((cell, roomOf[k]), out float bed) || wanted < bed) beds[(cell, roomOf[k])] = wanted;
        }

        // What each needs: its bed lowered (a positive change) or raised (negative, limited), and how far its pull
        // reaches for that. A river cell itself is set to the lowest bed any group needs of it
        var pulls = new List<(int Cell, int Group, float Level, float Reach)>();
        var riverBed = new float[cells];
        Array.Fill(riverBed, float.PositiveInfinity);
        foreach (((int cell, int group), float bed) in beds)
        {
            float change = height[cell] - bed;
            if (change < 0f) change = Math.Max(change, -settings.MaxRaise);
            if (!(Math.Abs(change) > MinChange)) continue;
            float level = height[cell] - change;
            riverBed[cell] = Math.Min(riverBed[cell], level);
            pulls.Add((cell, group, level, Math.Clamp(Math.Abs(change) / settings.Slope / settings.CellMetres,
                                                      settings.MinReach, settings.MaxReach)));
        }
        float[] squeezed = height.ToArray();
        if (pulls.Count == 0) return squeezed;

        // Along the river the reach is evened out, so the valley's width does not jump from one cell to the next:
        // within each group, so that rivers one box does not know cannot widen those it does
        var weight = new float[cells];
        var weightedLevel = new float[cells];
        var weightedShare = new float[cells];
        for (int g = 0; g < rooms.Count; g++)
        {
            float[]? reachAt = null;
            foreach ((int cell, int group, _, float reach) in pulls)
            {
                if (group == g) (reachAt ??= new float[cells])[cell] = Math.Max(reachAt[cell], reach);
            }
            if (reachAt == null) continue;
            float[] spread = Spread(reachAt, rows, columns, ReachChange);

            // Every pull's weight, level and share added up per cell
            foreach ((int cell, int group, float level, _) in pulls)
            {
                if (group != g) continue;
                Accumulate(rows, columns, cell, level, Math.Max(spread[cell], settings.MinReach), rooms[g],
                           settings.MinReach, weight, weightedLevel, weightedShare);
            }
        }

        for (int cell = 0; cell < cells; cell++)
        {
            if (kept[cell]) continue;
            if (onRiver[cell])
            {
                // The river's own cells: the bed it needs, where that is worth a change
                if (float.IsFinite(riverBed[cell])) squeezed[cell] = riverBed[cell];
                continue;
            }
            if (!(weight[cell] > 0f)) continue;
            float target = weightedLevel[cell] / weight[cell], share = weightedShare[cell] / weight[cell];
            float pulled = target + (height[cell] - target) * share;
            // Raised no more than the most a river's ground is raised: beyond that the land would be built up
            squeezed[cell] = Math.Min(pulled, height[cell] + settings.MaxRaise * (1f - share));
        }
        return squeezed;
    }

    /// <summary>
    /// Adds one river cell's pull to the cells within <paramref name="radius"/> of it: its weight (largest beside
    /// it, fading smoothly to none at the radius), times its level and times the share of its own height each cell
    /// would keep under it alone (none on the river, all at the radius: a smoothstep).
    /// </summary>
    /// <param name="rows">Rows of the terrain.</param>
    /// <param name="columns">Columns of the terrain.</param>
    /// <param name="cell">The river cell.</param>
    /// <param name="level">The level it pulls toward, metres.</param>
    /// <param name="radius">How far it reaches, cells.</param>
    /// <param name="room">How far each cell lies from ground the pull must not change, cells; null for none. The
    /// pull fades out over the last <paramref name="fade"/> cells toward it.</param>
    /// <param name="fade">Cells over which the pull fades out toward ground it must not change.</param>
    /// <param name="weight">Sum of weights per cell.</param>
    /// <param name="weightedLevel">Sum of weight times level per cell.</param>
    /// <param name="weightedShare">Sum of weight times kept share per cell.</param>
    private static void Accumulate(int rows, int columns, int cell, float level, float radius, float[]? room,
                                   float fade, float[] weight, float[] weightedLevel, float[] weightedShare)
    {
        int row0 = cell / columns, column0 = cell % columns, span = (int)radius;
        float inverse = 1f / radius, radiusSquared = radius * radius;
        for (int row = Math.Max(row0 - span, 0); row <= Math.Min(row0 + span, rows - 1); row++)
        {
            int dr = row - row0;
            int half = (int)MathF.Sqrt(radiusSquared - dr * dr);
            for (int column = Math.Max(column0 - half, 0); column <= Math.Min(column0 + half, columns - 1); column++)
            {
                int dc = column - column0, at = row * columns + column;
                float squared = dr * dr + dc * dc, t = MathF.Sqrt(squared) * inverse;
                if (t >= 1f) continue;
                float kept = t * t * (3f - 2f * t);
                if (room != null)
                {
                    // Toward ground that must not change, the pull fades out
                    float u = Math.Clamp((room[at] - SeamBand) / fade, 0f, 1f);
                    if (u <= 0f) continue;
                    kept = 1f - (1f - kept) * (u * u * (3f - 2f * u));
                }
                // Nearer river cells weigh more; every weight fades to none at its reach
                float w = (1f - kept) / (1f + squared);
                weight[at] += w;
                weightedLevel[at] += w * level;
                weightedShare[at] += w * kept;
            }
        }
    }

    /// <summary>
    /// Raises every value to at least each other value less <paramref name="perCell"/> times the distance between
    /// them (a chamfer distance, steps of 1 and √2): the smallest field at or above the values whose neighbouring
    /// values differ by at most <paramref name="perCell"/> a cell.
    /// </summary>
    private static float[] Spread(float[] values, int rows, int columns, float perCell)
    {
        var field = (float[])values.Clone();
        float straight = perCell, diagonal = perCell * 1.41421356f;
        // Down and to the right, from the cells already passed (left, and the row above)
        for (int row = 0; row < rows; row++)
        for (int column = 0; column < columns; column++)
        {
            int at = row * columns + column;
            float best = field[at];
            if (column > 0) best = Math.Max(best, field[at - 1] - straight);
            if (row > 0)
            {
                best = Math.Max(best, field[at - columns] - straight);
                if (column > 0) best = Math.Max(best, field[at - columns - 1] - diagonal);
                if (column < columns - 1) best = Math.Max(best, field[at - columns + 1] - diagonal);
            }
            field[at] = best;
        }
        // And back up and to the left
        for (int row = rows - 1; row >= 0; row--)
        for (int column = columns - 1; column >= 0; column--)
        {
            int at = row * columns + column;
            float best = field[at];
            if (column < columns - 1) best = Math.Max(best, field[at + 1] - straight);
            if (row < rows - 1)
            {
                best = Math.Max(best, field[at + columns] - straight);
                if (column < columns - 1) best = Math.Max(best, field[at + columns + 1] - diagonal);
                if (column > 0) best = Math.Max(best, field[at + columns - 1] - diagonal);
            }
            field[at] = best;
        }
        return field;
    }
}

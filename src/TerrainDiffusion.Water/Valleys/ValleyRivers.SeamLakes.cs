using System;
using System.Collections.Generic;

namespace TerrainDiffusion.Water.Valleys;

/// <summary>
/// Seam lakes in trunk routing: with a reach of 3, the level a box's trunks are routed and profiled over includes
/// the lakes standing on its seams (<see cref="SeamPit"/>), so a trunk crosses such a lake on its surface and leaves
/// it where it spills instead of cutting straight through its rim.
/// </summary>
/// <remarks>
/// <para>A box's own flood stops at its edges, so a lake on a seam is in neither box's flood. Routed over that
/// flood, a trunk saw only the dry bed of the lake and a rim to cut through, and the cut drained the lake.</para>
/// <para>A box's draft plan (<see cref="Draft"/>) is worked out by every box within two of it, and its seam lakes
/// need its neighbours: so they can be part of it only when a solve reads three boxes out. With less, the routing
/// level is the box's own flood level, as before.</para>
/// </remarks>
public sealed partial class ValleyRivers
{
    /// <summary>Reach from which seam lakes are routed over (see the class remarks).</summary>
    private const int SeamLakeReach = 3;

    /// <summary>Each box's routing level, once worked out.</summary>
    private readonly Dictionary<BoxCoord, float[]> _routeLevels = new();

    /// <summary>
    /// The level a box's trunks are routed and profiled over, metres: its open flood's level, with (at a reach of
    /// 3) the lakes on its seams standing on it.
    /// </summary>
    private float[] RouteLevel(BoxCoord box)
    {
        BoxFlood water = Open(box)!;
        if (_settings.Reach < SeamLakeReach) return water.Level;
        if (_routeLevels.TryGetValue(box, out float[]? level)) return level;

        level = water.Level;
        for (int side = 0; side < BoxSide.Count; side++)
        {
            SeamKey key = SeamKey.Along(box, side);
            Seam? seam = SeamOf(key);
            if (seam == null) continue;
            SeamLakes lakes = LakesOf(key)!;
            int gutterRow = key.GutterRow(box);
            var filled = new HashSet<SeamPit>(ReferenceEqualityComparer.Instance);
            for (int at = 0; at < 2 * _size; at++)
            {
                // The lakes drawn are those a stream fills (Spill): pits a stream's worth of water reaches. Pits of
                // one merged lake share it, and it is laid once
                if (seam.NextKind[at] != Seam.Pit || !(seam.Flow[at] >= _settings.StreamCells)) continue;
                SeamPit lake = lakes.Lake(at / _size, at % _size);
                if (!filled.Add(lake)) continue;
                List<int> under = gutterRow == 0 ? lake.FirstCells : lake.SecondCells;
                foreach (int cell in under)
                {
                    if (level[cell] >= lake.Level) continue;
                    if (ReferenceEquals(level, water.Level)) level = (float[])water.Level.Clone();
                    level[cell] = lake.Level;
                }
            }
        }
        _routeLevels[box] = level;
        return level;
    }

    /// <summary>
    /// Whether a trunk crossing a seam drains a lake on it: the trunk leaves one of the seam's boxes for the other
    /// and runs below the lake's surface under it, either at the cell it leaves by (held down by a canyon,
    /// <see cref="ICoarseOrder.CanyonLevel"/>, or by an exit level below the lake, <see cref="ExitLevel"/>) or on
    /// its way through the box it enters (<see cref="PassageOf"/>). Its cut then runs through the lake's bed.
    /// Both boxes of the seam know that trunk, so they work this out alike.
    /// </summary>
    private bool DrainedByTrunk(SeamKey key, SeamPit lake)
    {
        float below = lake.Level - StandingMetres;
        for (int gutterRow = 0; gutterRow < 2; gutterRow++)
        {
            BoxCoord box = key.Box(gutterRow), other = key.Box(1 - gutterRow);
            TrunkPlan? plan = Plan(box);
            if (plan == null || plan.ExitCell < 0 || box.Neighbour(plan.ExitSide) != other) continue;
            List<int> leaving = gutterRow == 0 ? lake.FirstCells : lake.SecondCells;
            if (leaving.Contains(plan.ExitCell) && Math.Min(_order.CanyonLevel(box), ExitLevel(box)) < below) return true;

            if (PassageOf(box) is not { } passage) continue;
            var entering = new HashSet<int>(gutterRow == 0 ? lake.SecondCells : lake.FirstCells);
            for (int k = 0; k < passage.Cells.Length; k++)
            {
                if (passage.Water[k] < below && entering.Contains(passage.Cells[k])) return true;
            }
        }
        return false;
    }

    /// <summary>Whether a cell of a box lies under standing water its trunks cross on the surface (a lake of its
    /// flood, a seam lake it is routed over, or a basin lake): the squeeze leaves its bed as it is.</summary>
    private bool UnderStandingWater(BoxCoord box, int cell) => RouteLevel(box)[cell] > Height(box)![cell] + StandingMetres;

    /// <summary>Whether a passage's trunk crosses standing water on its surface at its <paramref name="k"/>th
    /// cell (<see cref="UnderStandingWater"/>, and the trunk's water no lower than the lake's).</summary>
    private bool CrossesOnSurface(Passage passage, int k) =>
        UnderStandingWater(passage.Box, passage.Cells[k])
        && passage.Water[k] >= RouteLevel(passage.Box)[passage.Cells[k]] - StandingMetres;

    /// <summary>Depth of water, metres, from which a cell counts as under standing water.</summary>
    private const float StandingMetres = 0.01f;
}

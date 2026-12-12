using System;
using System.Collections.Generic;
using TerrainDiffusion.Water.Grid;

namespace TerrainDiffusion.Water.Valleys;

/// <summary>
/// Basin lakes: the lakes the coarse order puts in closed basins (<see cref="ICoarseOrder.LakeLevel"/>), laid over
/// a box's fine terrain before anything is routed on it, and the canyons that let trunks out of them
/// (<see cref="ICoarseOrder.CanyonLevel"/>).
/// </summary>
/// <remarks>
/// <para>A basin the coarse flood has to fill to get out of cannot be crossed by a river that only runs downhill.
/// It is filled as a lake up to a set depth, and the rest of the way out is cut. Both levels are coarse facts,
/// the same for every box that asks, so the boxes of one basin draw one lake and agree on the canyon.</para>
/// <para>A box's <em>surface</em> is its fine ground with the lake standing on it: every land cell of a basin box
/// below the basin's lake level is raised to that level, and so is every land cell of any box that is connected,
/// below a neighbouring basin's lake level, to the side facing that basin (the lake runs on over the seam
/// instead of ending in a wall of water). Floods, gutters and seam lakes are worked out on the surface; the
/// ground the box is built on stays the fine ground.</para>
/// </remarks>
public sealed partial class ValleyRivers
{
    /// <summary>Each box's surface, once worked out; the box's heights themselves where no basin lake reaches it.</summary>
    private readonly Dictionary<BoxCoord, float[]?> _surfaces = new();

    /// <summary>
    /// A box's surface: its fine heights with the basin lakes that reach it standing on them (see the class
    /// remarks); null where it has no terrain. Reads the box and its neighbours' coarse facts only.
    /// </summary>
    private float[]? Surface(BoxCoord box)
    {
        float[]? height = Height(box);                  // also the check that the box may be read
        if (_surfaces.TryGetValue(box, out float[]? surface)) return surface;
        if (height != null)
        {
            Span<float> beside = stackalloc float[BoxSide.Count];
            for (int side = 0; side < BoxSide.Count; side++) beside[side] = _order.LakeLevel(box.Neighbour(side));
            surface = BasinLake.Raise(height, _size, _order.LakeLevel(box), beside) ?? height;
        }
        _surfaces[box] = surface;
        return surface;
    }

    /// <summary>Whether a cell of a box lies under a basin lake (<see cref="Surface"/>).</summary>
    private bool UnderBasinLake(BoxCoord box, int cell) => Surface(box)![cell] > Height(box)![cell];
}

/// <summary>Lays a basin lake over fine terrain (<see cref="ValleyRivers"/>' basin lakes).</summary>
public static class BasinLake
{
    /// <summary>
    /// A box's heights with the basin lakes that reach it standing on them: land cells below the box's own lake
    /// level raised to it; then, lowest lake first, the land cells connected (8-neighbour, through land below the
    /// level) to a side whose neighbour holds a higher lake, raised to that lake's level, where that water is held
    /// in: a spill that would run on to another side of the box, or meet lower lake water, would drain the lake
    /// rather than spread it, and is left out.
    /// </summary>
    /// <param name="height">The box's fine heights, metres, row-major; at or below 0 is sea, never raised.</param>
    /// <param name="size">Box side, cells.</param>
    /// <param name="own">The box's own lake level, or NaN.</param>
    /// <param name="beside">The lake level of the neighbour across each side (<see cref="BoxSide"/>), or NaN.</param>
    /// <returns>The raised heights, or null where no cell is raised.</returns>
    public static float[]? Raise(ReadOnlySpan<float> height, int size, float own, ReadOnlySpan<float> beside)
    {
        float[]? surface = null;
        if (float.IsFinite(own))
        {
            for (int cell = 0; cell < height.Length; cell++)
            {
                if (height[cell] > 0f && height[cell] < own) (surface ??= height.ToArray())[cell] = own;
            }
        }

        // The sides whose neighbour holds a higher lake, lowest lake first (ties by side, so the order is fixed)
        Span<int> sides = stackalloc int[BoxSide.Count];
        int count = 0;
        for (int side = 0; side < BoxSide.Count; side++)
        {
            float level = beside[side];
            if (float.IsFinite(level) && !(level <= own)) sides[count++] = side;
        }
        for (int i = 1; i < count; i++)
        {
            for (int j = i; j > 0 && beside[sides[j]] < beside[sides[j - 1]]; j--) (sides[j], sides[j - 1]) = (sides[j - 1], sides[j]);
        }
        for (int i = 0; i < count; i++)
        {
            int side = sides[i];
            List<int>? spill = HeldSpill(height, surface, size, side, beside[side]);
            if (spill == null) continue;
            surface ??= height.ToArray();
            foreach (int cell in spill) surface[cell] = Math.Max(surface[cell], beside[side]);
        }
        return surface;
    }

    /// <summary>
    /// The land cells below <paramref name="level"/> connected through such cells to the box's edge along
    /// <paramref name="side"/>, or null where that water is not held in the box: it reaches another side, or a
    /// cell a lower lake already stands on.
    /// </summary>
    private static List<int>? HeldSpill(ReadOnlySpan<float> height, float[]? surface, int size, int side, float level)
    {
        var queue = new Queue<int>();
        var seen = new HashSet<int>();
        for (int k = 0; k < size; k++)
        {
            int cell = BoxSide.Cell(side, k, size);
            if (height[cell] > 0f && height[cell] < level && seen.Add(cell)) queue.Enqueue(cell);
        }
        var spill = new List<int>();
        ReadOnlySpan<int> rowStep = D8.RowStep, columnStep = D8.ColumnStep;
        while (queue.Count > 0)
        {
            int cell = queue.Dequeue();
            int row = cell / size, column = cell % size;
            bool onEdge = row == 0 || column == 0 || row == size - 1 || column == size - 1;
            if (onEdge && !OnSide(row, column, side, size)) return null;
            if (surface != null && surface[cell] > height[cell] && surface[cell] < level) return null;
            spill.Add(cell);
            for (int code = 0; code < D8.NeighbourCount; code++)
            {
                int r = row + rowStep[code], c = column + columnStep[code];
                if ((uint)r >= (uint)size || (uint)c >= (uint)size) continue;
                int neighbour = r * size + c;
                if (height[neighbour] > 0f && height[neighbour] < level && seen.Add(neighbour)) queue.Enqueue(neighbour);
            }
        }
        return spill;
    }

    /// <summary>Whether a cell on the box's edge lies along <paramref name="side"/>.</summary>
    private static bool OnSide(int row, int column, int side, int size) => side switch
    {
        BoxSide.North => row == 0,
        BoxSide.South => row == size - 1,
        BoxSide.West => column == 0,
        _ => column == size - 1,
    };
}

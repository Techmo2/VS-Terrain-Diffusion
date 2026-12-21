using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using VSTerrainDiffusion.Core;
using VSTerrainDiffusion.Pipeline.Rivers;
using static VSTerrainDiffusion.Core.IntMath;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// The ground Algernon's Watersheds routes its streams over while they are drawn into the model: the
/// coarse map roughened (<see cref="CoarseRoutingTerrain"/>, the conditioning lab's "coarse" routing
/// terrain), as block heights.
///
/// <para><b>Why not the model's own terrain.</b> With Watersheds as a river input source the model's
/// terrain waits on Watersheds' streams, so Watersheds cannot also be routing over that terrain: the
/// two would wait on each other for ever. The coarse map is made before any river is drawn, and roughened
/// as rough as each 7.7 km cell says its terrain is, so water gathers into branching networks on it the
/// way it does on land of that kind (Hurst 0.5, lab 2026-12-05). The model then makes the valleys where
/// the streams were routed, at the levels Watersheds gave them.</para>
///
/// <para><b>The surface.</b> The routing terrain is computed in fixed regions of
/// <see cref="RegionCells"/> routing cells (90 m each at 30 m), always the same region for the same
/// place, so every answer is the same however the questions arrive; and interpolated bilinearly between
/// the routing cells' centres, so a stream's profile slopes rather than steps every 90 m. Heights are
/// the world's own mapping of the metres (<see cref="DiffusionWorldSettings.ElevationToBlockY"/>), so
/// they are the heights the model's terrain would have if it were this surface.</para>
///
/// <para>Thread safe, and never waits on the inference scheduler: the coarse map is read without it
/// (<see cref="TerrainDiffusionProvider.CoarseSlice"/>). Watersheds asks from
/// its own worker threads while the main pipeline may be waiting on those very threads with the
/// scheduler held.</para>
/// </summary>
internal sealed class RoutingSurface
{
    /// <summary>Routing cells per region side: 64 cells of 90 m, 5.8 km at the default scale.</summary>
    private const int RegionCells = 64;

    /// <summary>Regions kept: Watersheds' widest streams reach some 40 km either side of a chunk.</summary>
    private const int CachedRegions = 512;

    /// <summary>The roughened coarse map.</summary>
    private readonly CoarseRoutingTerrain _terrain;

    /// <summary>The world's grid and height mapping.</summary>
    private readonly DiffusionWorldSettings _settings;

    /// <summary>Native pixels per routing cell.</summary>
    private readonly int _cellPixels;

    /// <summary>Guards <see cref="_regions"/> and <see cref="_recency"/>; never held while a region is computed.</summary>
    private readonly object _gate = new();

    /// <summary>Kept regions by (row, column), each computed once by whichever thread asks first.</summary>
    private readonly Dictionary<(int Row, int Column), LinkedListNode<Region>> _regions = new();

    /// <summary>Kept regions in use order, most recent last.</summary>
    private readonly LinkedList<Region> _recency = new();

    /// <summary>The last region each thread read, so a run of nearby questions takes no lock.</summary>
    private readonly ThreadLocal<Region> _lastRegion = new();

    /// <summary>One region of routing cells, computed on first read.</summary>
    private sealed class Region
    {
        /// <summary>The region's (row, column) among regions.</summary>
        public readonly (int Row, int Column) Key;

        /// <summary>Its cells' elevations, metres, row-major, <see cref="RegionCells"/> square.</summary>
        public readonly Lazy<float[]> Cells;

        /// <summary>A region and how to compute it.</summary>
        public Region((int Row, int Column) key, Func<float[]> compute)
        {
            Key = key;
            Cells = new Lazy<float[]>(compute, LazyThreadSafetyMode.ExecutionAndPublication);
        }
    }

    /// <summary>The surface of one world.</summary>
    /// <param name="coarse">Reads the coarse map without the scheduler.</param>
    /// <param name="weightChannel">The coarse map's blend weight channel.</param>
    /// <param name="seed">The world's seed.</param>
    /// <param name="settings">The world's grid and height mapping.</param>
    /// <param name="nativeMetres">Metres per native pixel.</param>
    /// <param name="coarseCellPixels">Native pixels per coarse cell.</param>
    public RoutingSurface(CoarseRoutingTerrain.CoarseSlice coarse, int weightChannel, Func<ulong> seed,
                          DiffusionWorldSettings settings, double nativeMetres, int coarseCellPixels)
    {
        _terrain = new CoarseRoutingTerrain(coarse, weightChannel, seed, nativeMetres, coarseCellPixels);
        _settings = settings;
        _cellPixels = CoarseRoutingTerrain.HydroFactor(nativeMetres);
    }

    /// <summary>What the surface is, for a river input source's identity: changing it moves the streams.</summary>
    public static string Identity => string.Create(CultureInfo.InvariantCulture,
        $"surface({CoarseRoutingTerrain.Identity},region{RegionCells},bilinear)");

    /// <summary>The surface's height at a block column, as a block Y.</summary>
    /// <param name="blockX">World block X.</param>
    /// <param name="blockZ">World block Z.</param>
    public int BlockYAt(int blockX, int blockZ) => _settings.ElevationToBlockY(ElevationAt(blockX, blockZ));

    /// <summary>
    /// <see cref="BlockYAt"/> before it is cut to a whole block, for ground that is reshaped before it is
    /// built (Rivers' valleys, <see cref="RiversCompat.ValleyHeight"/>).
    /// </summary>
    /// <param name="blockX">World block X.</param>
    /// <param name="blockZ">World block Z.</param>
    public double ExactBlockYAt(int blockX, int blockZ) => _settings.ElevationToBlockYExact(ElevationAt(blockX, blockZ));

    /// <summary>
    /// The surface's elevation at a block column's centre, metres: bilinear between the four routing
    /// cells whose centres surround it.
    /// </summary>
    /// <param name="blockX">World block X.</param>
    /// <param name="blockZ">World block Z.</param>
    public float ElevationAt(int blockX, int blockZ)
    {
        int scale = Math.Max(1, _settings.Scale);
        // In routing cells, with each cell's centre at a whole number.
        double u = ((blockX + 0.5 - _settings.OriginBlockX) / scale) / _cellPixels - 0.5;
        double v = ((blockZ + 0.5 - _settings.OriginBlockZ) / scale) / _cellPixels - 0.5;
        int column = (int)Math.Floor(u), row = (int)Math.Floor(v);
        float fu = (float)(u - column), fv = (float)(v - row);

        float top = Lerp(Cell(row, column), Cell(row, column + 1), fu);
        float bottom = Lerp(Cell(row + 1, column), Cell(row + 1, column + 1), fu);
        return Lerp(top, bottom, fv);
    }

    /// <summary>One routing cell's elevation, metres.</summary>
    private float Cell(int row, int column)
    {
        int regionRow = FloorDiv(row, RegionCells), regionColumn = FloorDiv(column, RegionCells);
        Region region = RegionAt(regionRow, regionColumn);
        float[] cells;
        try
        {
            cells = region.Cells.Value;
        }
        catch
        {
            // A lazy value keeps its exception: forget the region, so the next question computes it again.
            Forget(region);
            throw;
        }
        return cells[(row - regionRow * RegionCells) * RegionCells + (column - regionColumn * RegionCells)];
    }

    /// <summary>Drops a region whose computation failed, from the kept ones and this thread's last.</summary>
    private void Forget(Region region)
    {
        lock (_gate)
        {
            if (_regions.TryGetValue(region.Key, out LinkedListNode<Region> node) && node.Value == region)
            {
                _regions.Remove(region.Key);
                _recency.Remove(node);
            }
        }
        if (_lastRegion.Value == region) _lastRegion.Value = null;
    }

    /// <summary>A region, from this thread's last, the kept ones, or made and kept.</summary>
    private Region RegionAt(int regionRow, int regionColumn)
    {
        Region last = _lastRegion.Value;
        if (last != null && last.Key == (regionRow, regionColumn)) return last;

        Region region;
        lock (_gate)
        {
            var key = (regionRow, regionColumn);
            if (_regions.TryGetValue(key, out LinkedListNode<Region> node))
            {
                _recency.Remove(node);
                _recency.AddLast(node);
                region = node.Value;
            }
            else
            {
                region = new Region(key, () => ComputeRegion(regionRow, regionColumn));
                _regions[key] = _recency.AddLast(region);
                while (_recency.Count > CachedRegions)
                {
                    _regions.Remove(_recency.First!.Value.Key);
                    _recency.RemoveFirst();
                }
            }
        }

        _lastRegion.Value = region;
        return region;
    }

    /// <summary>
    /// A region's routing cells: the routing terrain over exactly the region's native pixels (always the
    /// same window for the same region, so always the same values), one value per cell.
    /// </summary>
    private float[] ComputeRegion(int regionRow, int regionColumn)
    {
        int side = RegionCells * _cellPixels;
        int i0 = regionRow * side, j0 = regionColumn * side;
        float[] pixels = _terrain.Window(i0, j0, i0 + side, j0 + side);

        var cells = new float[RegionCells * RegionCells];
        for (int row = 0; row < RegionCells; row++)
        for (int column = 0; column < RegionCells; column++)
            cells[row * RegionCells + column] = pixels[row * _cellPixels * side + column * _cellPixels];
        return cells;
    }

    /// <summary>Linear interpolation.</summary>
    private static float Lerp(float a, float b, float t) => a + t * (b - a);
}

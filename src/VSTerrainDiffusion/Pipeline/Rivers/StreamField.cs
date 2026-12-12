using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using static VSTerrainDiffusion.Core.IntMath;

namespace VSTerrainDiffusion.Pipeline.Rivers;

/// <summary>
/// Rivers over the whole world, routed from an elevation of the world itself, as the control adapter
/// is given them: a port of terrain-diffusion's <c>inference/stream_field.py</c> (<c>StreamField</c>).
///
/// <b>Consistency across tiles.</b> Routing is not local: a river's order depends on everything
/// upstream. A latent tile reads the rivers under its own 512 pixels, and overlapping tiles must read
/// the same rivers or their blend would show it. So rivers are computed on a fixed grid of square
/// regions (<see cref="RegionPixels"/> native pixels), each routed with <see cref="HaloPixels"/> of
/// terrain around it and kept only inside, and every window is cut from those regions: one answer per
/// pixel, whoever asks. A river's upstream area counts only what lies within its region's halo, so its
/// order may step by one where it crosses into the next region; its course does not depend on the
/// region except within a few cells of a halo's edge.
///
/// <b>What the adapter is given.</b> The streams of <see cref="MinOrder"/> and up as Strahler orders
/// (0, "no stream", everywhere else), thickened by <see cref="Stroke"/> pixels as training drew them;
/// and, with <see cref="Levels"/>, each river's water level (<see cref="RiverLevels"/>), thickened the
/// same way, each pixel of the stroke taking the lowest level within it. The sea is not drawn, and
/// pooled water is never an input: the routing crosses depressions to their spill points, as
/// Hydrography90m's network does.
///
/// <b>How rivers are drawn.</b> With <see cref="Curves"/> (the default in the mod) each river is a
/// chain of smooth curves through the vertices of its routed course (<see cref="RiverCurves"/>), so it
/// has no straight runs on the grid's eight directions and no corners. Without it, every routing cell
/// of a river is drawn as its F x F pixels, as the conditioning lab and training draw them, cell for
/// cell the same as terrain-diffusion's <c>StreamField</c>.
///
/// Safe to call from several threads. A region is computed outside the lock and stored only once
/// complete, so work abandoned part way (a preempted tile) leaves nothing behind; two threads asking
/// for the same new region at once may both route it, and the second result is dropped.
/// </summary>
public sealed class StreamField
{
    /// <summary>
    /// The elevation to route over native pixels [i0, i1) x [j0, j1): metres, row-major. The sea is
    /// wherever it is at or below 0 m.
    /// </summary>
    public delegate float[] ElevationSource(int i0, int j0, int i1, int j1);

    /// <summary>A terrain to route: its elevation, metres, and where water leaves it (the sea), row-major.</summary>
    public readonly record struct Terrain(float[] Elevation, bool[] Sea);

    /// <summary>The terrain to route over native pixels [i0, i1) x [j0, j1).</summary>
    public delegate Terrain TerrainSource(int i0, int j0, int i1, int j1);

    /// <summary>
    /// One routed region: its cells' orders and levels (NaN off the rivers; null without levels), or
    /// with <see cref="Curves"/> its rivers' curves instead.
    /// </summary>
    private sealed class Region
    {
        /// <summary>Strahler order per routing cell, unfiltered; null with curves.</summary>
        public byte[] Order;

        /// <summary>Water level per routing cell, or null.</summary>
        public float[] Levels;

        /// <summary>The curves reaching the region's pixels, or null without curves.</summary>
        public RiverCurves Curves;
    }

    /// <summary>What the field routes.</summary>
    private readonly TerrainSource _terrain;

    /// <summary>What <see cref="_terrain"/> is, for <see cref="Status"/>: "draft", "coarse map".</summary>
    private readonly string _terrainName;

    /// <summary>The world's native pixel size, metres.</summary>
    private readonly double _nativeM;

    /// <summary>Most regions kept.</summary>
    private readonly int _cacheRegions;

    /// <summary>Routed regions by (row, column), most recently used last.</summary>
    private readonly Dictionary<(int, int), LinkedListNode<((int, int) Key, Region Value)>> _cache = new();

    /// <summary>Recency order of <see cref="_cache"/>.</summary>
    private readonly LinkedList<((int, int) Key, Region Value)> _recency = new();

    /// <summary>Guards the cache.</summary>
    private readonly object _lock = new();

    /// <summary>Backing counters of <see cref="Status"/>.</summary>
    private long _regionsRouted, _elevationTicks, _routingTicks;

    /// <summary>A field over the whole world, routing an elevation whose sea is at or below 0 m.</summary>
    /// <param name="elevation">What to route.</param>
    /// <param name="nativeM">The world's native pixel size, metres.</param>
    /// <param name="minOrder">Streams of lower order are given as "no stream".</param>
    /// <param name="stroke">Thickening of the streams, pixels.</param>
    /// <param name="regionPixels">Region side, native pixels; a multiple of the routing factor.</param>
    /// <param name="haloPixels">Terrain routed around each region, native pixels; a multiple of the routing factor.</param>
    /// <param name="cacheRegions">Regions kept in memory.</param>
    /// <param name="levels">Also give each river's water level.</param>
    /// <param name="curves">Draw rivers as smooth curves through their courses' vertices rather than cell by cell.</param>
    /// <exception cref="ArgumentException">The region or halo is not a multiple of the routing factor.</exception>
    public StreamField(ElevationSource elevation, double nativeM, int minOrder, int stroke, int regionPixels,
                       int haloPixels, int cacheRegions, bool levels, bool curves = false)
        : this(SeaAtOrBelowZero(elevation), "draft", nativeM, minOrder, stroke, regionPixels, haloPixels, cacheRegions,
               levels, curves)
    {
    }

    /// <summary>A field over the whole world, routing a terrain that knows its own sea.</summary>
    /// <param name="terrain">What to route.</param>
    /// <param name="terrainName">What it is, for <see cref="Status"/>: "draft", "coarse map".</param>
    /// <param name="nativeM">The world's native pixel size, metres.</param>
    /// <param name="minOrder">Streams of lower order are given as "no stream".</param>
    /// <param name="stroke">Thickening of the streams, pixels.</param>
    /// <param name="regionPixels">Region side, native pixels; a multiple of the routing factor.</param>
    /// <param name="haloPixels">Terrain routed around each region, native pixels; a multiple of the routing factor.</param>
    /// <param name="cacheRegions">Regions kept in memory.</param>
    /// <param name="levels">Also give each river's water level.</param>
    /// <param name="curves">Draw rivers as smooth curves through their courses' vertices rather than cell by cell.</param>
    /// <exception cref="ArgumentException">The region or halo is not a multiple of the routing factor.</exception>
    public StreamField(TerrainSource terrain, string terrainName, double nativeM, int minOrder, int stroke,
                       int regionPixels, int haloPixels, int cacheRegions, bool levels, bool curves)
    {
        F = StreamRouting.HydroFactor(nativeM);
        if (regionPixels <= 0 || regionPixels % F != 0 || haloPixels < 0 || haloPixels % F != 0)
            throw new ArgumentException($"The region and halo must be multiples of {F} native pixels");
        _terrain = terrain;
        _terrainName = terrainName;
        _nativeM = nativeM;
        MinOrder = minOrder;
        Stroke = stroke;
        RegionPixels = regionPixels;
        HaloPixels = haloPixels;
        _cacheRegions = Math.Max(1, cacheRegions);
        Levels = levels;
        Curves = curves;
    }

    /// <summary>Native pixels per routing cell.</summary>
    public int F { get; }

    /// <summary>The smallest order given.</summary>
    public int MinOrder { get; }

    /// <summary>Thickening of the streams, pixels.</summary>
    public int Stroke { get; }

    /// <summary>Region side, native pixels.</summary>
    public int RegionPixels { get; }

    /// <summary>Terrain routed around each region, native pixels.</summary>
    public int HaloPixels { get; }

    /// <summary>Whether water levels are given.</summary>
    public bool Levels { get; }

    /// <summary>Whether rivers are drawn as curves (<see cref="RiverCurves"/>) rather than cell by cell.</summary>
    public bool Curves { get; }

    /// <summary>Regions routed so far, and the time spent reading their elevation and routing it, for the log.</summary>
    public string Status
    {
        get
        {
            long n = Interlocked.Read(ref _regionsRouted);
            double elevation = Interlocked.Read(ref _elevationTicks) * 1000.0 / Stopwatch.Frequency;
            double routing = Interlocked.Read(ref _routingTicks) * 1000.0 / Stopwatch.Frequency;
            return $"{n} river regions routed ({_terrainName} {elevation / 1000:F1} s, routing {routing / 1000:F1} s)";
        }
    }

    /// <summary>
    /// The elevation the rivers are routed on over native pixels [i0, i1) x [j0, j1), metres,
    /// row-major: the draft, or whatever else the field routes. Computed afresh unless its source keeps it.
    /// </summary>
    public float[] RoutedElevation(int i0, int j0, int i1, int j1) => _terrain(i0, j0, i1, j1).Elevation;

    /// <summary>An elevation as a terrain whose sea is wherever it is at or below 0 m (the draft's sea).</summary>
    public static TerrainSource SeaAtOrBelowZero(ElevationSource elevation) => (i0, j0, i1, j1) =>
    {
        float[] heights = elevation(i0, j0, i1, j1);
        var sea = new bool[heights.Length];
        for (int k = 0; k < heights.Length; k++) sea[k] = heights[k] <= 0f;
        return new Terrain(heights, sea);
    };

    /// <summary>Forgets every routed region (the world changed).</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _cache.Clear();
            _recency.Clear();
        }
    }

    /// <summary>
    /// The control window over native pixels [i0, i0 + size) x [j0, j0 + size): the streams
    /// (orders, 0 for no stream) and, with <see cref="Levels"/>, the water levels (NaN where none),
    /// row-major.
    /// </summary>
    /// <param name="i0">First row.</param>
    /// <param name="j0">First column.</param>
    /// <param name="size">Side.</param>
    /// <param name="streams">Receives size * size orders.</param>
    /// <param name="levels">Receives size * size levels, or null to skip them.</param>
    public void Window(int i0, int j0, int size, byte[] streams, float[] levels)
    {
        if (Curves)
        {
            DrawCurves(i0, j0, size, size, streams, Levels ? levels : null);
            return;
        }
        Streams(i0, j0, size, size, streams);
        if (Levels && levels != null) RiverLevelsInto(i0, j0, size, size, levels);
    }

    /// <summary>
    /// Draws the curves of every region the window [i0, i0 + h) x [j0, j0 + w) overlaps, each region
    /// its own pixels: the orders (0 where no river is), and the levels (NaN where none) if asked.
    /// </summary>
    private void DrawCurves(int i0, int j0, int h, int w, byte[] streams, float[] levels)
    {
        Array.Clear(streams, 0, h * w);
        if (levels != null) Array.Fill(levels, float.NaN, 0, h * w);
        int r = RegionPixels;
        for (int ri = FloorDiv(i0, r); ri <= FloorDiv(i0 + h - 1, r); ri++)
        {
            for (int rj = FloorDiv(j0, r); rj <= FloorDiv(j0 + w - 1, r); rj++)
                GetRegion(ri, rj).Curves.Draw(i0, j0, h, w, streams, levels);
        }
    }

    /// <summary>Whether <see cref="ValleyPieces"/> has anything to give: the rivers are curves with levels.</summary>
    public bool HasValleys => Curves && Levels;

    /// <summary>
    /// Straight pieces of every river curve that comes within the rectangle [top, bottom] x [left, right] of
    /// native pixels, with their levels and draining areas (<see cref="RiverCurves.CollectValleyPieces"/>). Each
    /// curve is given by the one region its first point lies in, so the regions asked are those within
    /// <see cref="CurveReachPixels"/> of the rectangle: a curve that comes within it starts no further out.
    /// Nothing unless <see cref="HasValleys"/>.
    /// </summary>
    /// <param name="top">The rectangle's first row, native pixels.</param>
    /// <param name="left">Its first column.</param>
    /// <param name="bottom">Its last row.</param>
    /// <param name="right">Its last column.</param>
    /// <returns>The pieces.</returns>
    public List<ValleyPiece> ValleyPieces(double top, double left, double bottom, double right)
    {
        var pieces = new List<ValleyPiece>();
        if (!HasValleys) return pieces;
        int r = RegionPixels;
        int i0 = FloorDiv((int)Math.Floor(top - CurveReachPixels), r), i1 = FloorDiv((int)Math.Floor(bottom + CurveReachPixels), r);
        int j0 = FloorDiv((int)Math.Floor(left - CurveReachPixels), r), j1 = FloorDiv((int)Math.Floor(right + CurveReachPixels), r);
        for (int ri = i0; ri <= i1; ri++)
        {
            for (int rj = j0; rj <= j1; rj++) GetRegion(ri, rj).Curves.CollectValleyPieces(top, left, bottom, right, pieces);
        }
        return pieces;
    }

    /// <summary>
    /// The furthest, native pixels, a curve reaches from its first point: one routing cell's step between its
    /// vertices (3 pixels, 4.3 on the diagonal), as smoothing and meandering leave it, with room to spare.
    /// </summary>
    private const double CurveReachPixels = 24.0;

    /// <summary>
    /// The streams the adapter is given over [i0, i0 + h) x [j0, j0 + w): orders of
    /// <see cref="MinOrder"/> and up, thickened by <see cref="Stroke"/> pixels (read with that margin,
    /// so a window's edge thickens like its inside).
    /// </summary>
    public void Streams(int i0, int j0, int h, int w, byte[] destination)
    {
        if (Curves)
        {
            DrawCurves(i0, j0, h, w, destination, null);
            return;
        }

        int s = Stroke, hm = h + 2 * s, wm = w + 2 * s;
        byte[] order = Native(CellOrders, i0 - s, j0 - s, hm, wm);
        for (int k = 0; k < order.Length; k++)
        {
            if (order[k] < MinOrder) order[k] = 0;
        }
        if (s == 0)
        {
            Array.Copy(order, destination, h * w);
            return;
        }

        // A square max filter, separable: along rows, then down columns of the kept part.
        var rowMax = new byte[hm * w];
        for (int y = 0; y < hm; y++)
        {
            for (int x = 0; x < w; x++)
            {
                byte best = 0;
                for (int dx = 0; dx <= 2 * s; dx++) best = Math.Max(best, order[y * wm + x + dx]);
                rowMax[y * w + x] = best;
            }
        }
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                byte best = 0;
                for (int dy = 0; dy <= 2 * s; dy++) best = Math.Max(best, rowMax[(y + dy) * w + x]);
                destination[y * w + x] = best;
            }
        }
    }

    /// <summary>
    /// The water levels the adapter is given over [i0, i0 + h) x [j0, j0 + w): metres, NaN where
    /// none, thickened by <see cref="Stroke"/> pixels as the streams are, each stroke pixel taking the
    /// lowest level within it.
    /// </summary>
    public void RiverLevelsInto(int i0, int j0, int h, int w, float[] destination)
    {
        if (Curves)
        {
            DrawCurves(i0, j0, h, w, new byte[h * w], Levels ? destination : null);
            if (!Levels) Array.Fill(destination, float.NaN, 0, h * w);
            return;
        }

        int s = Stroke, hm = h + 2 * s, wm = w + 2 * s;
        float[] level = Native(CellLevels, i0 - s, j0 - s, hm, wm);
        if (s == 0)
        {
            Array.Copy(level, destination, h * w);
            return;
        }

        // A square min filter over the levels, NaN counting as none.
        var rowMin = new float[hm * w];
        for (int y = 0; y < hm; y++)
        {
            for (int x = 0; x < w; x++)
            {
                float lowest = float.PositiveInfinity;
                for (int dx = 0; dx <= 2 * s; dx++)
                {
                    float v = level[y * wm + x + dx];
                    if (v < lowest) lowest = v;         // false for NaN
                }
                rowMin[y * w + x] = lowest;
            }
        }
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                float lowest = float.PositiveInfinity;
                for (int dy = 0; dy <= 2 * s; dy++) lowest = Math.Min(lowest, rowMin[(y + dy) * w + x]);
                destination[y * w + x] = float.IsPositiveInfinity(lowest) ? float.NaN : lowest;
            }
        }
    }

    /// <summary>
    /// A per-routing-cell map on native pixels [i0, i0 + h) x [j0, j0 + w): each cell's value over its
    /// F x F pixels.
    /// </summary>
    private T[] Native<T>(Func<int, int, int, int, T[]> perCell, int i0, int j0, int h, int w)
    {
        int f = F;
        int ci0 = FloorDiv(i0, f), cj0 = FloorDiv(j0, f);
        int rows = FloorDiv(i0 + h - 1, f) - ci0 + 1, cols = FloorDiv(j0 + w - 1, f) - cj0 + 1;
        T[] cells = perCell(ci0, cj0, rows, cols);
        var native = new T[h * w];
        for (int y = 0; y < h; y++)
        {
            int rowBase = (FloorDiv(i0 + y, f) - ci0) * cols;
            for (int x = 0; x < w; x++) native[y * w + x] = cells[rowBase + FloorDiv(j0 + x, f) - cj0];
        }
        return native;
    }

    /// <summary>Strahler orders (unfiltered) of routing cells [ci0, ci0 + rows) x [cj0, cj0 + cols), cut from the regions.</summary>
    private byte[] CellOrders(int ci0, int cj0, int rows, int cols)
    {
        var output = new byte[rows * cols];
        CutFromRegions(ci0, cj0, rows, cols, region => region.Order, output);
        return output;
    }

    /// <summary>Water levels (NaN off the rivers) of routing cells [ci0, ci0 + rows) x [cj0, cj0 + cols), cut from the regions.</summary>
    private float[] CellLevels(int ci0, int cj0, int rows, int cols)
    {
        var output = new float[rows * cols];
        Array.Fill(output, float.NaN);
        if (Levels) CutFromRegions(ci0, cj0, rows, cols, region => region.Levels, output);
        return output;
    }

    /// <summary>Copies the part of each region that routing cells [ci0, ci0 + rows) x [cj0, cj0 + cols) overlap.</summary>
    private void CutFromRegions<T>(int ci0, int cj0, int rows, int cols, Func<Region, T[]> layer, T[] output)
    {
        int n = RegionPixels / F;           // cells per region side
        for (int ri = FloorDiv(ci0, n); ri <= FloorDiv(ci0 + rows - 1, n); ri++)
        {
            for (int rj = FloorDiv(cj0, n); rj <= FloorDiv(cj0 + cols - 1, n); rj++)
            {
                int a0 = Math.Max(ci0, ri * n), a1 = Math.Min(ci0 + rows, (ri + 1) * n);
                int b0 = Math.Max(cj0, rj * n), b1 = Math.Min(cj0 + cols, (rj + 1) * n);
                T[] source = layer(GetRegion(ri, rj));
                for (int a = a0; a < a1; a++)
                {
                    Array.Copy(source, (a - ri * n) * n + (b0 - rj * n), output, (a - ci0) * cols + (b0 - cj0), b1 - b0);
                }
            }
        }
    }

    /// <summary>Region (ri, rj), routed with its halo and cut to its own cells. Cached.</summary>
    private Region GetRegion(int ri, int rj)
    {
        var key = (ri, rj);
        lock (_lock)
        {
            if (_cache.TryGetValue(key, out var node))
            {
                _recency.Remove(node);
                _recency.AddLast(node);
                return node.Value.Value;
            }
        }

        int r = RegionPixels, h = HaloPixels, f = F, side = r + 2 * h;
        int i0 = ri * r - h, j0 = rj * r - h;
        long started = Stopwatch.GetTimestamp();
        (float[] elevation, bool[] sea) = _terrain(i0, j0, i0 + side, j0 + side);
        long read = Stopwatch.GetTimestamp();

        RoutedGrid routed = StreamRouting.FromElevation(elevation, sea, side, side, _nativeM);
        float[] cellLevels = Levels ? RiverLevels.RiverCellLevels(elevation, sea, side, side, routed, f, MinOrder) : null;

        var region = new Region();
        if (Curves)
        {
            // The curves of the whole routed grid's rivers that reach the region's own pixels.
            region.Curves = RiverCurves.Build(routed, cellLevels, MinOrder, f, i0, j0, ri * r, rj * r, r,
                                              RiverCurves.BrushRadiusFor(f, Stroke));
        }
        else
        {
            // Keep the region's own cells, [h / f, (h + r) / f) of the routed grid on each axis.
            int n = r / f, offset = h / f, routedCols = routed.Cols;
            region.Order = new byte[n * n];
            region.Levels = Levels ? new float[n * n] : null;
            for (int a = 0; a < n; a++)
            {
                Array.Copy(routed.Order, (a + offset) * routedCols + offset, region.Order, a * n, n);
                if (Levels) Array.Copy(cellLevels, (a + offset) * routedCols + offset, region.Levels, a * n, n);
            }
        }
        long done = Stopwatch.GetTimestamp();
        Interlocked.Increment(ref _regionsRouted);
        Interlocked.Add(ref _elevationTicks, read - started);
        Interlocked.Add(ref _routingTicks, done - read);

        lock (_lock)
        {
            if (_cache.TryGetValue(key, out var existing)) return existing.Value.Value;     // routed twice at once
            _cache[key] = _recency.AddLast((key, region));
            while (_cache.Count > _cacheRegions)
            {
                var oldest = _recency.First;
                _recency.RemoveFirst();
                _cache.Remove(oldest.Value.Key);
            }
        }
        return region;
    }
}

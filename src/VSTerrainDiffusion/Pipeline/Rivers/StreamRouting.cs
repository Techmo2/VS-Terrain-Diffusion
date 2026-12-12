using System;
using System.Collections.Generic;

namespace VSTerrainDiffusion.Pipeline.Rivers;

/// <summary>
/// A routed grid (<see cref="StreamRouting.Route"/>), row-major, per cell: its Strahler order (0 off
/// the channels), the area draining through it (its own included, km²) and the neighbour it drains
/// to, as an index into <see cref="StreamRouting.RowStep"/> / <see cref="StreamRouting.ColStep"/>
/// (-1 where water leaves the grid: the outlets and the grid's edge).
/// </summary>
public sealed class RoutedGrid
{
    /// <summary>Rows of cells.</summary>
    public int Rows { get; }

    /// <summary>Columns of cells.</summary>
    public int Cols { get; }

    /// <summary>Strahler order per cell; 0 off the channels.</summary>
    public byte[] Order { get; }

    /// <summary>Area draining through each cell, its own included, km².</summary>
    public float[] UpstreamKm2 { get; }

    /// <summary>The direction each cell drains in (0-7), or -1 where water leaves the grid.</summary>
    public sbyte[] Downstream { get; }

    /// <summary>A routed grid of <paramref name="rows"/> x <paramref name="cols"/> cells.</summary>
    public RoutedGrid(int rows, int cols, byte[] order, float[] upstreamKm2, sbyte[] downstream)
    {
        Rows = rows;
        Cols = cols;
        Order = order;
        UpstreamKm2 = upstreamKm2;
        Downstream = downstream;
    }
}

/// <summary>
/// Streams of a terrain, routed the way Hydrography90m routes them: a port of terrain-diffusion's
/// <c>inference/stream_routing.py</c>, which the control adapter's training data and the conditioning
/// lab use, kept to give the same streams cell for cell.
///
/// The control adapter learned rivers from Hydrography90m: streams with their Strahler order, routed
/// on MERIT Hydro's ~90 m grid, a cell being a channel once 0.05 km² drains through it. This computes
/// them the same way from any elevation:
/// <list type="number">
/// <item>average the elevation onto the ~90 m grid (<see cref="HydroFactor"/> native pixels a cell);</item>
/// <item>route it: a priority flood from the outlets (the sea and the grid's edge; Barnes, Lehman
/// and Mulla 2014) fills the depressions and gives every cell the neighbour it drains to, the one
/// that flooded it, so water crosses filled depressions towards their spill point. Inside a filled
/// depression every cell has the same level; ties leave by the cell's own elevation, so a river
/// crosses a filled lake along its floor;</item>
/// <item>accumulate the drained area down that tree, mark channels at <see cref="ChannelAreaKm2"/>,
/// and give each channel cell its Strahler order (1 at a head; one more where two or more
/// tributaries of the highest order meet).</item>
/// </list>
/// The grid's edge drains, so a river's upstream area only counts what lies inside the grid: callers
/// route a halo around the part they keep (<see cref="StreamField"/>).
/// </summary>
public static class StreamRouting
{
    /// <summary>Hydrography90m's grid: 3 arc-seconds, MERIT's nominal 90 m.</summary>
    public const double HydroCellM = 90.0;

    /// <summary>Hydrography90m's channel initiation: the upstream area of a stream's first cell, km².</summary>
    public const double ChannelAreaKm2 = 0.05;

    /// <summary>Row step of each drainage direction (the D8 neighbours, row by row).</summary>
    public static readonly int[] RowStep = { -1, -1, -1, 0, 0, 1, 1, 1 };

    /// <summary>Column step of each drainage direction.</summary>
    public static readonly int[] ColStep = { -1, 0, 1, -1, 1, -1, 0, 1 };

    /// <summary>(row step + 1) * 3 + (column step + 1) to the drainage direction; -1 for no step.</summary>
    private static readonly sbyte[] DirectionOfStep = { 0, 1, 2, 3, -1, 4, 5, 6, 7 };

    /// <summary>Native pixels per routing cell: 3 at 30 m, 1 at 90 m.</summary>
    /// <param name="nativeM">The world's native pixel size, metres.</param>
    public static int HydroFactor(double nativeM) =>
        Math.Max(1, (int)Math.Round(HydroCellM / nativeM, MidpointRounding.ToEven));

    /// <summary>
    /// The routing of a native-resolution elevation, averaged onto the routing grid: cells of
    /// <see cref="HydroFactor"/> native pixels from the window's first pixel. Windows meant to agree
    /// where they overlap must start on one lattice of routing cells.
    /// </summary>
    /// <param name="elevation">Metres, row-major, <paramref name="height"/> x <paramref name="width"/>.</param>
    /// <param name="sea">Where water leaves, the same shape. A cell is an outlet when most of its pixels are.</param>
    /// <param name="height">Rows, a multiple of the routing factor.</param>
    /// <param name="width">Columns, a multiple of the routing factor.</param>
    /// <param name="nativeM">The native pixel size, metres.</param>
    /// <returns>The routed grid of height / f x width / f cells.</returns>
    /// <exception cref="ArgumentException">A side is not a multiple of the routing factor.</exception>
    public static RoutedGrid FromElevation(float[] elevation, bool[] sea, int height, int width, double nativeM)
    {
        int f = HydroFactor(nativeM);
        if (height % f != 0 || width % f != 0)
            throw new ArgumentException($"A routed window must be a multiple of {f} native pixels, not {height} x {width}");

        int rows = height / f, cols = width / f, block = f * f;
        var z = new double[rows * cols];
        var outlet = new bool[rows * cols];
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                // The sum of a block's float32 heights is exact in double, so its order does not
                // matter and the mean matches numpy's bit for bit.
                double sum = 0;
                int seaPixels = 0;
                for (int y = r * f; y < r * f + f; y++)
                {
                    for (int x = c * f; x < c * f + f; x++)
                    {
                        sum += elevation[y * width + x];
                        if (sea[y * width + x]) seaPixels++;
                    }
                }
                z[r * cols + c] = sum / block;
                outlet[r * cols + c] = (double)seaPixels / block > 0.5;
            }
        }
        return Route(z, outlet, rows, cols, nativeM * f);
    }

    /// <summary>Routes an elevation grid (the class summary): each cell's order, upstream area and direction.</summary>
    /// <param name="z">Elevation, metres, row-major.</param>
    /// <param name="outlet">Where water leaves (the sea); those cells and the grid's edge drain, and are never channels.</param>
    /// <param name="rows">Rows of cells.</param>
    /// <param name="cols">Columns of cells.</param>
    /// <param name="cellM">The cell size, metres.</param>
    /// <param name="channelAreaKm2">The upstream area at which a cell is a channel.</param>
    /// <returns>The routed grid.</returns>
    public static RoutedGrid Route(double[] z, bool[] outlet, int rows, int cols, double cellM = HydroCellM,
                                   double channelAreaKm2 = ChannelAreaKm2)
    {
        FloodTree(z, outlet, rows, cols, out int[] parent, out int[] visit);
        double cellKm2 = cellM / 1000.0 * (cellM / 1000.0);
        Strahler(parent, visit, outlet, channelAreaKm2 / cellKm2, out double[] upstream, out byte[] order);

        int n = rows * cols;
        var upstreamKm2 = new float[n];
        var downstream = new sbyte[n];
        for (int i = 0; i < n; i++)
        {
            upstreamKm2[i] = (float)(upstream[i] * cellKm2);
            int p = parent[i];
            downstream[i] = p < 0
                ? (sbyte)-1
                : DirectionOfStep[(p / cols - i / cols + 1) * 3 + (p % cols - i % cols + 1)];
        }
        return new RoutedGrid(rows, cols, order, upstreamKm2, downstream);
    }

    /// <summary>A cell's place in the flood: its fill level, then its own elevation, then when it arrived.</summary>
    private readonly struct FloodKey : IComparable<FloodKey>
    {
        /// <summary>The water level the cell fills to, which it passes on to the cells it floods.</summary>
        public readonly double Level;

        /// <summary>Its own elevation: a filled depression is crossed along its floor.</summary>
        private readonly double _z;

        /// <summary>Arrival order, which makes every key distinct and the flood deterministic.</summary>
        private readonly long _arrival;

        /// <summary>A key.</summary>
        public FloodKey(double level, double z, long arrival)
        {
            Level = level;
            _z = z;
            _arrival = arrival;
        }

        /// <summary>Lexicographic, as the Python heap compares its tuples.</summary>
        public int CompareTo(FloodKey other)
        {
            int c = Level.CompareTo(other.Level);
            if (c != 0) return c;
            c = _z.CompareTo(other._z);
            return c != 0 ? c : _arrival.CompareTo(other._arrival);
        }
    }

    /// <summary>
    /// Priority flood of <paramref name="z"/> from the outlet cells and the grid's edge.
    /// </summary>
    /// <param name="z">Elevation, row-major.</param>
    /// <param name="outlet">Outlet cells.</param>
    /// <param name="rows">Rows.</param>
    /// <param name="cols">Columns.</param>
    /// <param name="parent">The cell each cell drains to (flat index), -1 for outlets and edge cells.</param>
    /// <param name="visit">Every cell in flood order: each comes after the cell it drains to.</param>
    private static void FloodTree(double[] z, bool[] outlet, int rows, int cols, out int[] parent, out int[] visit)
    {
        int n = rows * cols;
        parent = new int[n];
        Array.Fill(parent, -1);
        var seen = new bool[n];
        visit = new int[n];
        var heap = new PriorityQueue<int, FloodKey>(Math.Max(16, 2 * (rows + cols)));
        long arrival = 0;

        for (int y = 0; y < rows; y++)
        {
            for (int x = 0; x < cols; x++)
            {
                int i = y * cols + x;
                if (!outlet[i] && y != 0 && x != 0 && y != rows - 1 && x != cols - 1) continue;
                seen[i] = true;
                heap.Enqueue(i, new FloodKey(z[i], z[i], arrival++));
            }
        }

        int k = 0;
        while (heap.TryDequeue(out int i, out FloodKey key))
        {
            visit[k++] = i;
            double level = key.Level;
            int y = i / cols, x = i % cols;
            for (int d = 0; d < 8; d++)
            {
                int yy = y + RowStep[d], xx = x + ColStep[d];
                if (yy < 0 || xx < 0 || yy >= rows || xx >= cols) continue;
                int j = yy * cols + xx;
                if (seen[j]) continue;
                seen[j] = true;
                parent[j] = i;
                heap.Enqueue(j, new FloodKey(Math.Max(z[j], level), z[j], arrival++));
            }
        }
        if (k != n) Array.Resize(ref visit, k);
    }

    /// <summary>Upstream cell counts and Strahler orders (0 off the channels) down the flood tree, children first.</summary>
    /// <param name="parent">The flood tree.</param>
    /// <param name="visit">Its cells in flood order.</param>
    /// <param name="outlet">Outlet cells, which are never channels.</param>
    /// <param name="channelCells">The upstream cells at which a cell is a channel.</param>
    /// <param name="upstream">Cells draining through each cell, its own included.</param>
    /// <param name="order">Strahler order per cell.</param>
    private static void Strahler(int[] parent, int[] visit, bool[] outlet, double channelCells,
                                 out double[] upstream, out byte[] order)
    {
        int n = parent.Length;
        upstream = new double[n];
        Array.Fill(upstream, 1.0);
        for (int k = visit.Length - 1; k >= 0; k--)
        {
            int i = visit[k];
            int p = parent[i];
            if (p >= 0) upstream[p] += upstream[i];
        }

        order = new byte[n];
        var top = new byte[n];      // the highest order among a cell's channel tributaries
        var count = new byte[n];    // how many tributaries have it
        for (int k = visit.Length - 1; k >= 0; k--)
        {
            int i = visit[k];
            if (outlet[i] || upstream[i] < channelCells) continue;
            byte o = top[i] == 0 ? (byte)1 : (byte)(top[i] + (count[i] >= 2 ? 1 : 0));
            order[i] = o;
            int p = parent[i];
            if (p < 0) continue;
            if (o > top[p])
            {
                top[p] = o;
                count[p] = 1;
            }
            else if (o == top[p] && count[p] < 255)
            {
                count[p]++;
            }
        }
    }
}

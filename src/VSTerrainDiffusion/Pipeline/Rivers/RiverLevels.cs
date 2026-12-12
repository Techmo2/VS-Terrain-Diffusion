using System;

namespace VSTerrainDiffusion.Pipeline.Rivers;

/// <summary>
/// Water levels along routed rivers, for an adapter that holds each river at a level: a port of
/// terrain-diffusion's <c>stream_field.river_cell_levels</c> and the profile fit of
/// <c>data/river_profiles.py</c> it uses, kept to give the same levels value for value.
///
/// Training's levels are the real terrain's valley floor along the mapped rivers, made to fall
/// downstream. Here they are the same fit on the elevation the rivers were routed on:
/// <list type="number">
/// <item><b>thalweg:</b> each river cell's raw height is the lowest land within one native pixel of
/// its centre pixel (one 90 m cell at 30 m);</item>
/// <item><b>profile:</b> along the routed drainage tree, the heights that never rise downstream and
/// deviate least (in absolute value) from the raw ones: isotonic regression on medians, so a pit
/// or a bump is cut or filled to the river around it, and an outlier only moves the profile where
/// it is the local majority.</item>
/// </list>
/// So a river routed on the draft is held at the draft's own valley floor, falling all the way to
/// its outlet: rivers stay navigable to the sea, the levels cutting through any barrier the routing
/// crossed to a spill point.
/// </summary>
public static class RiverLevels
{
    /// <summary>
    /// The water level of each river cell of a routed grid, NaN off the rivers.
    /// </summary>
    /// <param name="elevation">The native elevation the grid was routed on, metres, row-major.</param>
    /// <param name="sea">Its sea, the same shape.</param>
    /// <param name="height">Native rows.</param>
    /// <param name="width">Native columns.</param>
    /// <param name="routing">The grid's routing (<see cref="StreamRouting.FromElevation"/>).</param>
    /// <param name="f">Native pixels per routing cell.</param>
    /// <param name="minOrder">River cells are those of this Strahler order and up.</param>
    /// <returns>Levels per routing cell, metres; NaN off the rivers.</returns>
    public static float[] RiverCellLevels(float[] elevation, bool[] sea, int height, int width, RoutedGrid routing,
                                          int f, int minOrder)
    {
        int rows = routing.Rows, cols = routing.Cols, n = rows * cols;
        int centre = (f - 1) / 2;

        // Each cell's thalweg: the lowest land within one native pixel of its centre pixel (+inf with none).
        var raw = new double[n];
        var river = new bool[n];
        for (int r = 0; r < rows; r++)
        {
            int y0 = Math.Max(0, r * f + centre - 1), y1 = Math.Min(height - 1, r * f + centre + 1);
            for (int c = 0; c < cols; c++)
            {
                int x0 = Math.Max(0, c * f + centre - 1), x1 = Math.Min(width - 1, c * f + centre + 1);
                double lowest = double.PositiveInfinity;
                for (int y = y0; y <= y1; y++)
                {
                    for (int x = x0; x <= x1; x++)
                    {
                        int p = y * width + x;
                        float e = elevation[p];
                        if (!sea[p] && float.IsFinite(e) && e < lowest) lowest = e;
                    }
                }
                int i = r * cols + c;
                raw[i] = lowest;
                river[i] = routing.Order[i] >= minOrder && double.IsFinite(lowest);
            }
        }

        // A river cell drains to the river cell downstream of it; where that is no river cell, the
        // water leaves the river there.
        var parent = new int[n];
        for (int i = 0; i < n; i++)
        {
            parent[i] = -1;
            int d = routing.Downstream[i];
            if (!river[i] || d < 0) continue;
            int tr = i / cols + StreamRouting.RowStep[d], tc = i % cols + StreamRouting.ColStep[d];
            if (tr < 0 || tr >= rows || tc < 0 || tc >= cols) continue;
            int target = tr * cols + tc;
            if (river[target]) parent[i] = target;
        }

        double[] levels = TreeLevels(raw, parent, river);
        var result = new float[n];
        for (int i = 0; i < n; i++) result[i] = (float)levels[i];
        return result;
    }

    /// <summary>
    /// Levels on a drainage tree that is already known: the profile that never rises downstream with
    /// the least absolute deviation from <paramref name="raw"/>.
    /// </summary>
    /// <param name="raw">The raw heights, finite on the river.</param>
    /// <param name="parent">The element each river element drains to, -1 where water leaves the river.</param>
    /// <param name="river">The river elements.</param>
    /// <returns>The levels on the river; NaN elsewhere and on any loop no outlet reaches.</returns>
    public static double[] TreeLevels(double[] raw, int[] parent, bool[] river)
    {
        int[] visit = OutletsFirst(parent, river);
        int m = visit.Length;
        var position = new int[parent.Length];
        Array.Fill(position, -1);
        for (int k = 0; k < m; k++) position[visit[k]] = k;

        var y = new double[m];
        var upOf = new int[m];
        for (int k = 0; k < m; k++)
        {
            y[k] = raw[visit[k]];
            int downstream = parent[visit[k]];
            upOf[k] = downstream >= 0 ? position[downstream] : -1;
        }

        double[] fitted = MonotoneProfile(y, upOf);
        var levels = new double[parent.Length];
        Array.Fill(levels, double.NaN);
        for (int k = 0; k < m; k++) levels[visit[k]] = fitted[k];
        return levels;
    }

    /// <summary>
    /// The river elements ordered so that each comes after the one it drains to: breadth first up the
    /// tree from its outlets (in index order), each element's tributaries in index order. Elements on a
    /// loop, which no outlet reaches, are left out.
    /// </summary>
    internal static int[] OutletsFirst(int[] parent, bool[] river)
    {
        int n = parent.Length;
        var firstChild = new int[n + 1];        // tributaries of p: children[firstChild[p]..firstChild[p + 1])
        for (int p = 0; p < n; p++)
        {
            if (river[p] && parent[p] >= 0) firstChild[parent[p] + 1]++;
        }
        for (int p = 0; p < n; p++) firstChild[p + 1] += firstChild[p];

        var children = new int[firstChild[n]];
        var filled = new int[n];
        Array.Copy(firstChild, filled, n);
        for (int p = 0; p < n; p++)
        {
            if (river[p] && parent[p] >= 0) children[filled[parent[p]]++] = p;
        }

        var order = new int[n];
        int count = 0;
        for (int p = 0; p < n; p++)
        {
            if (river[p] && parent[p] < 0) order[count++] = p;
        }
        for (int i = 0; i < count; i++)
        {
            int p = order[i];
            for (int j = firstChild[p]; j < firstChild[p + 1]; j++) order[count++] = children[j];
        }
        Array.Resize(ref order, count);
        return order;
    }

    /// <summary>
    /// Heights never rising downstream, with the least absolute deviation from <paramref name="y"/>,
    /// on a tree in flood order.
    ///
    /// Exact isotonic regression on a tree is costly, so the tree is cut into chains: from each outlet
    /// up the branch draining the most elements, and from every other branch's mouth up its own
    /// largest branch. Each chain is fitted on its own by pool-adjacent-violators on medians
    /// (non-decreasing going upstream; a pool's value is its members' median), then held at or above
    /// the height of the element it drains into. A chain is fitted after the one it drains into, so
    /// its mouth's height is known.
    /// </summary>
    /// <param name="y">The raw height of each element, in flood order.</param>
    /// <param name="upOf">The flood-order index of the element each drains to, -1 at outlets; always smaller than its own.</param>
    /// <returns>The fitted heights, in flood order.</returns>
    internal static double[] MonotoneProfile(double[] y, int[] upOf)
    {
        int m = y.Length;
        var size = new long[m];             // elements draining through each element, its own included
        Array.Fill(size, 1L);
        for (int i = m - 1; i >= 0; i--)
        {
            if (upOf[i] >= 0) size[upOf[i]] += size[i];
        }
        var main = new int[m];              // the upstream element continuing each element's chain
        Array.Fill(main, -1);
        for (int i = 0; i < m; i++)
        {
            int p = upOf[i];
            if (p >= 0 && (main[p] < 0 || size[i] > size[main[p]])) main[p] = i;
        }

        var fitted = new double[m];
        var chain = new int[m];
        var values = new double[m];         // the chain's raw heights, downstream first
        var blockValue = new double[m];     // each pool's median
        var blockStart = new int[m];        // each pool's first position in the chain
        var scratch = new double[m];
        for (int start = 0; start < m; start++)
        {
            int mouth = upOf[start];
            if (mouth >= 0 && main[mouth] == start) continue;       // not a chain's most downstream element

            int length = 0;
            for (int i = start; i >= 0; i = main[i])
            {
                chain[length] = i;
                values[length] = y[i];
                length++;
            }

            // Pool adjacent violators on medians: pools of non-decreasing medians, going upstream.
            int blocks = 0;
            for (int k = 0; k < length; k++)
            {
                int first = k;
                double value = values[k];
                while (blocks > 0 && blockValue[blocks - 1] > value)
                {
                    first = blockStart[blocks - 1];
                    value = Median(values, first, k - first + 1, scratch);
                    blocks--;
                }
                blockValue[blocks] = value;
                blockStart[blocks] = first;
                blocks++;
            }

            double floor = mouth >= 0 ? fitted[mouth] : double.NegativeInfinity;
            for (int b = 0; b < blocks; b++)
            {
                int last = b + 1 < blocks ? blockStart[b + 1] : length;
                double value = Math.Max(blockValue[b], floor);
                for (int k = blockStart[b]; k < last; k++) fitted[chain[k]] = value;
            }
        }
        return fitted;
    }

    /// <summary>
    /// The median of <paramref name="count"/> values from <paramref name="start"/>, as numpy takes it:
    /// the middle value, or the mean of the two middle values of an even count.
    /// </summary>
    private static double Median(double[] values, int start, int count, double[] scratch)
    {
        Array.Copy(values, start, scratch, 0, count);
        int half = count >> 1;
        if ((count & 1) == 1) return Select(scratch, count, half);
        double upper = Select(scratch, count, half);
        // Select leaves every value below position half at or below the upper middle value, so the
        // lower middle value is the largest of them.
        double lower = scratch[0];
        for (int i = 1; i < half; i++)
        {
            if (scratch[i] > lower) lower = scratch[i];
        }
        return (lower + upper) / 2;
    }

    /// <summary>
    /// The <paramref name="k"/>-th smallest of the first <paramref name="count"/> values (Hoare's
    /// quickselect, median-of-three pivots), partially reordering them: smaller positions end at or
    /// below it, larger ones at or above.
    /// </summary>
    private static double Select(double[] a, int count, int k)
    {
        int lo = 0, hi = count - 1;
        while (hi > lo)
        {
            if (hi - lo < 16)
            {
                for (int i = lo + 1; i <= hi; i++)        // insertion sort the short range
                {
                    double v = a[i];
                    int j = i - 1;
                    while (j >= lo && a[j] > v)
                    {
                        a[j + 1] = a[j];
                        j--;
                    }
                    a[j + 1] = v;
                }
                return a[k];
            }

            int mid = lo + (hi - lo) / 2;
            if (a[mid] < a[lo]) (a[mid], a[lo]) = (a[lo], a[mid]);
            if (a[hi] < a[lo]) (a[hi], a[lo]) = (a[lo], a[hi]);
            if (a[hi] < a[mid]) (a[hi], a[mid]) = (a[mid], a[hi]);
            double pivot = a[mid];

            int left = lo, right = hi;
            while (left <= right)
            {
                while (a[left] < pivot) left++;
                while (a[right] > pivot) right--;
                if (left > right) break;
                (a[left], a[right]) = (a[right], a[left]);
                left++;
                right--;
            }
            // [lo, right] <= pivot <= [left, hi], and anything between equals the pivot.
            if (k <= right) hi = right;
            else if (k >= left) lo = left;
            else return a[k];
        }
        return a[k];
    }
}

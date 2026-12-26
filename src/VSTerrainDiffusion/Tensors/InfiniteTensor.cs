using System;
using System.Collections.Generic;
using VSTerrainDiffusion.Core;

namespace VSTerrainDiffusion.Tensors;

/// <summary>
/// A lazy, sliding-window "infinite" tensor backed by a <see cref="MemoryTileStore"/>.
/// Each computed window output is stored in an LRU cache keyed by window index; overlapping
/// windows are summed to produce the final slice. Create instances through the store only.
/// Thread safe exactly when its store is: every read holds the store's lock, if it has one, and a
/// dependency in another store is read under that store's lock instead.
/// </summary>
public sealed class InfiniteTensor
{
    /// <summary>The name it is registered and cached under.</summary>
    private readonly string _id;

    /// <summary>Shape per dimension; null entries mean unbounded.</summary>
    private readonly int?[] _shape;

    /// <summary>How its windows tile its pixels.</summary>
    private readonly TensorWindow _outputWindow;

    /// <summary>Computes one window, or null for a batched tensor.</summary>
    private readonly TensorFunction _function;

    /// <summary>Computes several windows at once, or null.</summary>
    private readonly BatchTensorFunction _batchFunction;

    /// <summary>Most windows per <see cref="_batchFunction"/> call; 0 when not batched.</summary>
    private readonly int _batchSize;

    /// <summary>Tensors each window is computed from.</summary>
    private readonly InfiniteTensor[] _deps;

    /// <summary>For each dependency, the slice of it a window reads, by window index.</summary>
    private readonly TensorWindow[] _depWindows;

    /// <summary>The store whose cache holds the windows.</summary>
    private readonly MemoryTileStore _store;

    /// <summary>
    /// Creates a tensor; use <see cref="MemoryTileStore.GetOrCreate"/> or
    /// <see cref="MemoryTileStore.GetOrCreateBatched"/>.
    /// </summary>
    /// <param name="id">The registered name.</param>
    /// <param name="shape">Length per dimension; null for unbounded.</param>
    /// <param name="outputWindow">How windows tile the pixels.</param>
    /// <param name="function">Computes one window, or null.</param>
    /// <param name="batchFunction">Computes several, or null.</param>
    /// <param name="batchSize">Most windows per batch call.</param>
    /// <param name="deps">Tensors each window is computed from.</param>
    /// <param name="depWindows">Which slice of each dependency a window reads.</param>
    /// <param name="store">The owning store.</param>
    internal InfiniteTensor(
        string id,
        int?[] shape,
        TensorWindow outputWindow,
        TensorFunction function,
        BatchTensorFunction batchFunction,
        int batchSize,
        InfiniteTensor[] deps,
        TensorWindow[] depWindows,
        MemoryTileStore store)
    {
        _id = id;
        _shape = shape;
        _outputWindow = outputWindow;
        _function = function;
        _batchFunction = batchFunction;
        _batchSize = batchSize;
        _deps = deps;
        _depWindows = depWindows;
        _store = store;
    }

    /// <summary>Retrieves a contiguous slice; <paramref name="start"/> inclusive, <paramref name="end"/> exclusive.</summary>
    public FloatTensor GetSlice(int[] start, int[] end) => GetSlice(start, end, Scratch.Unpooled);

    /// <summary>
    /// <see cref="GetSlice(int[], int[])"/> with the slice's values borrowed from <paramref name="scratch"/>: for a
    /// slice read and dropped within the caller's work, which most are.
    /// </summary>
    public FloatTensor GetSlice(int[] start, int[] end, Scratch scratch)
    {
        using MemoryTileStore.Access access = _store.Enter();
        int n = _shape.Length;
        int[][] pixelRange = BuildRange(start, end);
        int[] lo = _outputWindow.GetLowestIntersection(pixelRange);
        int[] hi = _outputWindow.GetHighestIntersection(pixelRange);
        var windows = new List<int[]>();
        IterateWindows(lo, hi, windows.Add);

        _store.BeginRead(_id, windows);
        try
        {
            EnsureComputed(pixelRange);

            var outShape = new int[n];
            for (int d = 0; d < n; d++) outShape[d] = end[d] - start[d];
            var output = new FloatTensor(outShape, scratch);

            foreach (int[] windowIndex in windows) CopyWindow(windowIndex);
            return output;

            // Adds the part of one window that overlaps the slice.
            void CopyWindow(int[] windowIndex)
            {
                FloatTensor cached = _store.GetCachedWindow(_id, windowIndex);
                if (cached == null) return;

                int[][] wBounds = _outputWindow.GetBounds(windowIndex);

                var isect = new int[n][];
                for (int d = 0; d < n; d++)
                {
                    int a = Math.Max(pixelRange[d][0], wBounds[d][0]);
                    int b = Math.Min(pixelRange[d][1], wBounds[d][1]);
                    if (a >= b) return; // no overlap
                    isect[d] = new[] { a, b };
                }

                var srcRegion = new int[n][];
                var dstRegion = new int[n][];
                for (int d = 0; d < n; d++)
                {
                    srcRegion[d] = new[] { isect[d][0] - wBounds[d][0], isect[d][1] - wBounds[d][0] };
                    dstRegion[d] = new[] { isect[d][0] - pixelRange[d][0], isect[d][1] - pixelRange[d][0] };
                }

                output.AddFrom(cached, dstRegion, srcRegion);
            }
        }
        finally
        {
            _store.EndRead(_id, windows);
        }
    }

    /// <summary>
    /// Ensures every window intersecting any of <paramref name="pixelRanges"/> is cached, with their dependencies, in
    /// one pass: windows of several reads computed together share the batches of every stage they need. For a caller
    /// about to read all of them (a round of tiles).
    /// </summary>
    /// <param name="pixelRanges">The reads, each per dimension [start, end).</param>
    internal void EnsureComputed(IReadOnlyList<int[][]> pixelRanges) => EnsureComputedRanges(pixelRanges);

    /// <summary>
    /// Pins, until the result is disposed, every cached window computing <paramref name="pixelRanges"/> would read: the
    /// cached windows under the ranges, and for those not cached, the cached windows their computation reads, down
    /// through this store's tensors - the same walk as <see cref="CollectUncomputed"/>, keeping what it stops at. None of
    /// them is evicted meanwhile, whatever else is computed (<see cref="MemoryTileStore.BeginRead"/>), so computing the
    /// ranges needs exactly the windows <see cref="CollectUncomputed"/> found missing when this was called. For a caller
    /// that prepared inputs for those windows alone (the river drawings of the steered ones) and must not need more.
    /// </summary>
    /// <param name="pixelRanges">The reads, each per dimension [start, end).</param>
    internal IDisposable PinFrontier(IReadOnlyList<int[][]> pixelRanges)
    {
        using MemoryTileStore.Access access = _store.Enter();
        var scope = new PinScope(_store);
        try
        {
            PinFrontierRanges(pixelRanges, scope);
        }
        catch
        {
            scope.Unpin();
            throw;
        }
        return scope;
    }

    /// <summary>One tensor's part of <see cref="PinFrontier"/>: pins its cached windows, walks on below the others.</summary>
    private void PinFrontierRanges(IReadOnlyList<int[][]> pixelRanges, PinScope scope)
    {
        var cached = new List<int[]>();
        var pendingSet = new HashSet<string>();
        var pending = new List<int[]>();
        foreach (int[][] range in pixelRanges)
        {
            int[] lo = _outputWindow.GetLowestIntersection(range);
            int[] hi = _outputWindow.GetHighestIntersection(range);
            IterateWindows(lo, hi, wi =>
            {
                if (!pendingSet.Add(string.Join(",", wi))) return;
                if (_store.IsWindowCached(_id, wi)) cached.Add(wi);
                else pending.Add(wi);
            });
        }
        scope.Pin(_id, cached);

        if (pending.Count == 0) return;
        for (int i = 0; i < _deps.Length; i++)
        {
            if (_deps[i]._store != _store) continue;
            var depRanges = new List<int[][]>(pending.Count);
            foreach (int[] wi in pending) depRanges.Add(_depWindows[i].GetBounds(wi));
            _deps[i].PinFrontierRanges(depRanges, scope);
        }
    }

    /// <summary>The windows <see cref="PinFrontier"/> pinned, per tensor, unpinned once.</summary>
    private sealed class PinScope : IDisposable
    {
        private readonly MemoryTileStore _store;
        private List<(string Id, List<int[]> Windows)> _pins = new();

        public PinScope(MemoryTileStore store) => _store = store;

        /// <summary>Pins <paramref name="windows"/> of tensor <paramref name="id"/>; the caller holds the store's access.</summary>
        public void Pin(string id, List<int[]> windows)
        {
            if (windows.Count == 0) return;
            _store.BeginRead(id, windows);
            _pins.Add((id, windows));
        }

        /// <summary>Unpins everything; the caller holds the store's access.</summary>
        public void Unpin()
        {
            if (_pins == null) return;
            foreach ((string id, List<int[]> windows) in _pins) _store.EndRead(id, windows);
            _pins = null;
        }

        public void Dispose()
        {
            using MemoryTileStore.Access access = _store.Enter();
            Unpin();
        }
    }

    /// <summary>Ensures every window touching a pixel range is cached.</summary>
    /// <param name="pixelRange">Per dimension, [start, end).</param>
    private void EnsureComputed(int[][] pixelRange)
        => EnsureComputedRanges(new List<int[][]> { pixelRange });

    /// <summary>
    /// Ensures every window intersecting any of the given pixel ranges is cached, recursively
    /// resolving upstream dependencies first. Ranges are kept separate (no bounding-box union) so
    /// only windows that actually intersect a request are computed.
    /// </summary>
    private void EnsureComputedRanges(IReadOnlyList<int[][]> pixelRanges)
    {
        // Entered from a dependent tensor too, which may live in another store.
        using MemoryTileStore.Access access = _store.Enter();
        var pendingSet = new HashSet<string>();
        var pending = new List<int[]>();

        foreach (int[][] range in pixelRanges)
        {
            int[] lo = _outputWindow.GetLowestIntersection(range);
            int[] hi = _outputWindow.GetHighestIntersection(range);
            IterateWindows(lo, hi, wi =>
            {
                if (_store.IsWindowCached(_id, wi)) return;
                string key = string.Join(",", wi);
                if (pendingSet.Add(key)) pending.Add(wi);
            });
        }

        if (pending.Count == 0) return;

        for (int i = 0; i < _deps.Length; i++)
        {
            var depRanges = new List<int[][]>(pending.Count);
            foreach (int[] wi in pending) depRanges.Add(_depWindows[i].GetBounds(wi));
            _deps[i].EnsureComputedRanges(depRanges);
        }

        if (_batchSize > 0 && _batchFunction != null) ComputeBatched(pending);
        else foreach (int[] windowIndex in pending) ComputeSingle(windowIndex);
    }

    /// <summary>
    /// Finds, without computing anything, the windows a read of <paramref name="pixelRanges"/> would compute
    /// in the tensors <paramref name="watched"/> names: the same walk as <see cref="EnsureComputedRanges"/>,
    /// through the windows not cached and the dependency slices they read, reporting instead of computing.
    /// For work that must be ready before a read starts, found while the read can still be put off.
    ///
    /// <para>Dependencies in another store are not followed: they have locks of their own, which this must
    /// not wait on, and nothing watched lives there. The answer holds until this store's caches next change,
    /// so the caller is whatever serialises it (the device thread for the terrain's stages).</para>
    /// </summary>
    /// <param name="pixelRanges">The reads, each per dimension [start, end).</param>
    /// <param name="watched">The ids of the tensors whose windows are wanted.</param>
    /// <param name="found">Called once per window to be computed in a watched tensor, with its id.</param>
    internal void CollectUncomputed(IReadOnlyList<int[][]> pixelRanges, IReadOnlySet<string> watched,
                                    Action<string, int[]> found)
    {
        using MemoryTileStore.Access access = _store.Enter();
        var pendingSet = new HashSet<string>();
        var pending = new List<int[]>();

        foreach (int[][] range in pixelRanges)
        {
            int[] lo = _outputWindow.GetLowestIntersection(range);
            int[] hi = _outputWindow.GetHighestIntersection(range);
            IterateWindows(lo, hi, wi =>
            {
                if (_store.IsWindowCached(_id, wi)) return;
                if (pendingSet.Add(string.Join(",", wi))) pending.Add(wi);
            });
        }

        if (pending.Count == 0) return;
        if (watched.Contains(_id)) foreach (int[] windowIndex in pending) found(_id, windowIndex);

        for (int i = 0; i < _deps.Length; i++)
        {
            if (_deps[i]._store != _store) continue;
            var depRanges = new List<int[][]>(pending.Count);
            foreach (int[] wi in pending) depRanges.Add(_depWindows[i].GetBounds(wi));
            _deps[i].CollectUncomputed(depRanges, watched, found);
        }
    }

    /// <summary>
    /// Computes one window from its dependencies' slices and caches it. The slices are borrowed for the call and
    /// given back after it: a window function reads its arguments and returns a result of its own
    /// (<see cref="TensorFunction"/>).
    /// </summary>
    /// <param name="windowIndex">The window.</param>
    private void ComputeSingle(int[] windowIndex)
    {
        using var slices = new Scratch();
        var args = new List<FloatTensor>(_deps.Length);
        for (int i = 0; i < _deps.Length; i++) args.Add(SliceDep(i, windowIndex, slices));

        FloatTensor result = _function(windowIndex, args);
        ValidateOutputShape(result, windowIndex);
        _store.CacheWindow(_id, windowIndex, result);
    }

    /// <summary>
    /// Computes windows <see cref="_batchSize"/> at a time, always a full batch: a short one is
    /// padded with copies of its last window and their results dropped. Which windows share a batch
    /// depends on the order they were asked for, and a batch of another size runs other kernels with
    /// other rounding - enough to move terrain by a block - so without this the same seed and settings
    /// generated slightly different ground depending on where the player went first, and
    /// <c>/wgen regen</c> could not reproduce what was there. Within a full batch each window's result
    /// does not depend on its neighbours in it.
    /// </summary>
    private void ComputeBatched(List<int[]> windowIndices)
    {
        int from = 0;
        while (from < windowIndices.Count)
        {
            int to = Math.Min(from + _batchSize, windowIndices.Count);
            var batch = windowIndices.GetRange(from, to - from);
            int real = batch.Count;
            while (batch.Count < _batchSize) batch.Add(batch[real - 1]);

            // Borrowed for the call, as in ComputeSingle.
            using var slices = new Scratch();
            var args = new List<IReadOnlyList<FloatTensor>>(_deps.Length);
            for (int i = 0; i < _deps.Length; i++)
            {
                var depArgs = new List<FloatTensor>(batch.Count);
                foreach (int[] windowIndex in batch) depArgs.Add(SliceDep(i, windowIndex, slices));
                args.Add(depArgs);
            }

            IReadOnlyList<FloatTensor> outputs = _batchFunction(batch, args);
            for (int k = 0; k < real; k++)
            {
                FloatTensor result = outputs[k];
                ValidateOutputShape(result, batch[k]);
                _store.CacheWindow(_id, batch[k], result);
            }

            from = to;
        }
    }

    /// <summary>The slice of a dependency a window reads.</summary>
    /// <param name="depIndex">Which dependency.</param>
    /// <param name="windowIndex">The window.</param>
    /// <param name="scratch">Where the slice's values come from.</param>
    /// <returns>The slice.</returns>
    private FloatTensor SliceDep(int depIndex, int[] windowIndex, Scratch scratch)
    {
        int[][] bounds = _depWindows[depIndex].GetBounds(windowIndex);
        var depStart = new int[bounds.Length];
        var depEnd = new int[bounds.Length];
        for (int d = 0; d < bounds.Length; d++)
        {
            depStart[d] = bounds[d][0];
            depEnd[d] = bounds[d][1];
        }
        return _deps[depIndex].GetSlice(depStart, depEnd, scratch);
    }

    /// <summary>Checks a computed window has the window's shape.</summary>
    /// <param name="result">The computed window.</param>
    /// <param name="windowIndex">Its index, for the message.</param>
    /// <exception cref="InvalidOperationException">The shape differs.</exception>
    private void ValidateOutputShape(FloatTensor result, int[] windowIndex)
    {
        int n = _outputWindow.Size.Length;
        if (result.Shape.Length != n)
        {
            throw new InvalidOperationException(
                $"Function for tensor '{_id}' returned shape with {result.Shape.Length} dims, expected {n}");
        }
        for (int d = 0; d < n; d++)
        {
            if (result.Shape[d] != _outputWindow.Size[d])
            {
                throw new InvalidOperationException(
                    $"Function for tensor '{_id}' returned shape[{d}]={result.Shape[d]}, expected {_outputWindow.Size[d]}");
            }
        }
    }

    /// <summary>Pairs start and end into per-dimension ranges.</summary>
    /// <param name="start">Inclusive starts.</param>
    /// <param name="end">Exclusive ends.</param>
    /// <returns>Per dimension, [start, end).</returns>
    private static int[][] BuildRange(int[] start, int[] end)
    {
        int n = start.Length;
        var range = new int[n][];
        for (int d = 0; d < n; d++) range[d] = new[] { start[d], end[d] };
        return range;
    }

    /// <summary>Iterates over all window index combinations in the inclusive range [lo, hi].</summary>
    private static void IterateWindows(int[] lo, int[] hi, Action<int[]> action)
    {
        int n = lo.Length;
        for (int d = 0; d < n; d++) if (lo[d] > hi[d]) return;

        var current = (int[])lo.Clone();
        while (true)
        {
            action((int[])current.Clone());

            int d = n - 1;
            for (; d >= 0; d--)
            {
                current[d]++;
                if (current[d] <= hi[d]) break;
                current[d] = lo[d];
                if (d == 0) return;
            }
        }
    }
}

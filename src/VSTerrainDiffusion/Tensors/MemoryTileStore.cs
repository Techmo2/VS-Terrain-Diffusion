using System;
using System.Collections.Generic;
using System.Threading;

namespace VSTerrainDiffusion.Tensors;

/// <summary>
/// Computes a single window of an <see cref="InfiniteTensor"/>. The arguments, the dependencies' slices, are lent
/// for the call only and reused afterwards: read them, change them if useful, but return a tensor of its own and
/// keep no reference to them.
/// </summary>
public delegate FloatTensor TensorFunction(int[] windowIndex, IReadOnlyList<FloatTensor> args);

/// <summary>Batched variant of <see cref="TensorFunction"/>; args[depIdx][batchIdx], lent the same way.</summary>
public delegate IReadOnlyList<FloatTensor> BatchTensorFunction(
    IReadOnlyList<int[]> windowIndices, IReadOnlyList<IReadOnlyList<FloatTensor>> args);

/// <summary>
/// In-memory factory and LRU cache for <see cref="InfiniteTensor"/> window outputs.
/// All registered tensors share one byte budget and access-ordered eviction queue.
///
/// <para>Not thread safe by default: its caller keeps it to one thread at a time (the inference
/// scheduler does, for the terrain's stages). A store made thread safe holds a lock of its own around
/// every read of its tensors, computing included (<see cref="Enter"/>), so any number of threads may read
/// them without anything else in common - the coarse map's store, read from other mods' threads while a
/// tile holds the scheduler.</para>
/// </summary>
public sealed class MemoryTileStore
{
    /// <summary>
    /// Holds a thread safe store's lock for the life of the scope; does nothing for a store without one.
    /// A <see cref="Monitor"/> lock, so a thread already holding it can enter again, as a slice's read
    /// does while computing the windows under it.
    /// </summary>
    internal readonly struct Access : IDisposable
    {
        /// <summary>The lock held, or null.</summary>
        private readonly object _gate;

        /// <summary>Takes <paramref name="gate"/>, if there is one.</summary>
        /// <param name="gate">The store's lock, or null.</param>
        public Access(object gate)
        {
            _gate = gate;
            if (gate != null) Monitor.Enter(gate);
        }

        /// <summary>Releases the lock taken.</summary>
        public void Dispose()
        {
            if (_gate != null) Monitor.Exit(_gate);
        }
    }

    /// <summary>The lock around every operation of a thread safe store, or null for a store that has none.</summary>
    private readonly object _gate;

    /// <summary>One tensor's cached windows, by index.</summary>
    private sealed class WindowCache
    {
        /// <summary>Window index to its node in the shared eviction order.</summary>
        public readonly Dictionary<WindowKey, LinkedListNode<CacheNode>> Map = new();

        /// <summary>
        /// Windows a slice is being read from, with how many reads: they are not evicted until the
        /// slice has been copied out of them. A window can be pinned before it is computed.
        /// </summary>
        public readonly Dictionary<WindowKey, int> Pins = new();
    }

    /// <summary>One cached window, in the shared eviction order.</summary>
    private sealed class CacheNode
    {
        /// <summary>The tensor it belongs to.</summary>
        public string CacheId;

        /// <summary>Its window index.</summary>
        public WindowKey Key;

        /// <summary>The computed window.</summary>
        public FloatTensor Value;
    }

    /// <summary>A window index as a dictionary key, compared by value.</summary>
    private readonly struct WindowKey : IEquatable<WindowKey>
    {
        /// <summary>The index, copied.</summary>
        private readonly int[] _index;

        /// <summary>Hash of the index, computed once.</summary>
        private readonly int _hash;

        /// <summary>Creates a key.</summary>
        /// <param name="index">The window index; copied.</param>
        public WindowKey(int[] index)
        {
            _index = (int[])index.Clone();
            int h = 17;
            foreach (int v in _index) h = h * 31 + v;
            _hash = h;
        }

        /// <summary>Whether two keys hold the same index.</summary>
        /// <param name="other">The other key.</param>
        /// <returns>True if equal.</returns>
        public bool Equals(WindowKey other)
        {
            if (_index.Length != other._index.Length) return false;
            for (int i = 0; i < _index.Length; i++)
                if (_index[i] != other._index[i]) return false;
            return true;
        }

        /// <summary>Whether an object is an equal key.</summary>
        /// <param name="obj">The object.</param>
        /// <returns>True if equal.</returns>
        public override bool Equals(object obj) => obj is WindowKey k && Equals(k);

        /// <summary>The precomputed hash.</summary>
        /// <returns>The hash.</returns>
        public override int GetHashCode() => _hash;

        /// <summary>A copy of the index.</summary>
        /// <returns>The index.</returns>
        public int[] ToArray() => (int[])_index.Clone();
    }

    /// <summary>Each tensor's cached windows, by tensor id.</summary>
    private readonly Dictionary<string, WindowCache> _caches = new();

    /// <summary>Registered tensors, by id.</summary>
    private readonly Dictionary<string, InfiniteTensor> _tensors = new();

    /// <summary>Every cached window, least recently used first.</summary>
    private readonly LinkedList<CacheNode> _order = new();

    /// <summary>The byte budget shared by all tensors; long.MaxValue for none.</summary>
    private readonly long _cacheLimitBytes;

    /// <summary>Bytes of windows cached now.</summary>
    private long _cachedBytes;

    /// <summary>Windows computed and cached since startup.</summary>
    private long _totalComputedWindowCount;

    /// <summary>Creates an empty store.</summary>
    /// <param name="cacheLimitBytes">The byte budget for every tensor's windows together.</param>
    /// <param name="threadSafe">Whether it keeps a lock of its own (see the class remarks).</param>
    public MemoryTileStore(long cacheLimitBytes, bool threadSafe = false)
    {
        _cacheLimitBytes = cacheLimitBytes;
        _gate = threadSafe ? new object() : null;
    }

    /// <summary>
    /// Takes the store's lock until the returned scope is disposed, if it is thread safe: around a read of
    /// one of its tensors, or anything else that must not interleave with one.
    /// </summary>
    internal Access Enter() => new(_gate);

    // ---------------------------------------------------------------------
    // Factory
    // ---------------------------------------------------------------------

    /// <summary>Creates a non-batched tensor, or returns the existing one registered under <paramref name="id"/>.</summary>
    public InfiniteTensor GetOrCreate(
        string id,
        int?[] shape,
        TensorFunction function,
        TensorWindow outputWindow,
        InfiniteTensor[] deps,
        TensorWindow[] depWindows)
    {
        using Access access = Enter();
        if (_tensors.TryGetValue(id, out var existing)) return existing;

        var tensor = new InfiniteTensor(id, shape, outputWindow, function, null, 0,
            deps, depWindows, this);
        Register(id, tensor);
        return tensor;
    }

    /// <summary>Creates a batched tensor, or returns the existing one.</summary>
    public InfiniteTensor GetOrCreateBatched(
        string id,
        int?[] shape,
        BatchTensorFunction batchFunction,
        TensorWindow outputWindow,
        InfiniteTensor[] deps,
        TensorWindow[] depWindows,
        int batchSize)
    {
        using Access access = Enter();
        if (_tensors.TryGetValue(id, out var existing)) return existing;

        var tensor = new InfiniteTensor(id, shape, outputWindow, null, batchFunction, batchSize,
            deps, depWindows, this);
        Register(id, tensor);
        return tensor;
    }

    /// <summary>Records a new tensor and gives it a cache.</summary>
    /// <param name="id">Its name.</param>
    /// <param name="tensor">The tensor.</param>
    private void Register(string id, InfiniteTensor tensor)
    {
        _tensors[id] = tensor;
        _caches[id] = new WindowCache();
    }

    // ---------------------------------------------------------------------
    // Cache operations (called from InfiniteTensor, inside Enter)
    // ---------------------------------------------------------------------

    /// <summary>Caches a computed window, or marks it recently used if already cached.</summary>
    /// <param name="id">The tensor.</param>
    /// <param name="windowIndex">The window.</param>
    /// <param name="output">The computed values.</param>
    internal void CacheWindow(string id, int[] windowIndex, FloatTensor output)
    {
        var cache = _caches[id];
        var key = new WindowKey(windowIndex);
        if (cache.Map.TryGetValue(key, out var node))
        {
            _order.Remove(node);
            _order.AddLast(node);
            return;
        }

        var added = _order.AddLast(new CacheNode { CacheId = id, Key = key, Value = output });
        cache.Map[key] = added;
        _cachedBytes += output.ByteSize;
        Interlocked.Increment(ref _totalComputedWindowCount);
    }

    /// <summary>Number of windows newly computed and cached since startup.</summary>
    public long TotalComputedWindowCount => Interlocked.Read(ref _totalComputedWindowCount);

    /// <summary>
    /// Pins the windows a slice is about to be read from, computed or not, so that computing it (and
    /// anything its computation reads in turn) cannot evict them before the slice is copied.
    /// </summary>
    /// <remarks>
    /// Only the windows under the slice are pinned, not the whole tensor. A large tensor read a part
    /// at a time - a block at a time, say - would otherwise pin every window it ever
    /// cached, and once those outgrew the budget every other window would be evicted straight after
    /// each read and recomputed by the next, the coarse map's hundreds of times over.
    /// </remarks>
    /// <param name="id">The tensor.</param>
    /// <param name="windows">The windows under the slice.</param>
    internal void BeginRead(string id, IReadOnlyList<int[]> windows)
    {
        Dictionary<WindowKey, int> pins = _caches[id].Pins;
        foreach (int[] window in windows)
        {
            var key = new WindowKey(window);
            pins.TryGetValue(key, out int reads);
            pins[key] = reads + 1;
        }
    }

    /// <summary>Unpins a read's windows, and evicts if over budget.</summary>
    /// <param name="id">The tensor.</param>
    /// <param name="windows">The windows <see cref="BeginRead"/> pinned.</param>
    internal void EndRead(string id, IReadOnlyList<int[]> windows)
    {
        Dictionary<WindowKey, int> pins = _caches[id].Pins;
        foreach (int[] window in windows)
        {
            var key = new WindowKey(window);
            if (!pins.TryGetValue(key, out int reads)) continue;
            if (reads <= 1) pins.Remove(key);
            else pins[key] = reads - 1;
        }
        EvictIfNeeded();
    }

    /// <summary>Whether a cached window is pinned by a read in progress.</summary>
    private bool IsPinned(CacheNode node) => _caches[node.CacheId].Pins.ContainsKey(node.Key);

    /// <summary>
    /// Drops least recently used unpinned windows until within budget, or until only pinned windows
    /// are left.
    /// </summary>
    private void EvictIfNeeded()
    {
        if (_cacheLimitBytes == long.MaxValue) return;

        while (_cachedBytes > _cacheLimitBytes)
        {
            LinkedListNode<CacheNode> candidate = _order.First;
            while (candidate != null && IsPinned(candidate.Value))
                candidate = candidate.Next;

            // Reads pin the windows under their slice until it has been copied. If every entry is
            // pinned, the outermost read will trim the cache when it completes.
            if (candidate == null) break;

            _order.Remove(candidate);
            _caches[candidate.Value.CacheId].Map.Remove(candidate.Value.Key);
            _cachedBytes -= candidate.Value.Value.ByteSize;
        }
    }

    /// <summary>A cached window, marked recently used, or null.</summary>
    /// <param name="id">The tensor.</param>
    /// <param name="windowIndex">The window.</param>
    /// <returns>The window, or null.</returns>
    internal FloatTensor GetCachedWindow(string id, int[] windowIndex)
    {
        if (!_caches.TryGetValue(id, out var cache)) return null;
        if (!cache.Map.TryGetValue(new WindowKey(windowIndex), out var node)) return null;
        _order.Remove(node);
        _order.AddLast(node);
        return node.Value.Value;
    }

    /// <summary>Whether a window is cached, without touching its recency.</summary>
    /// <param name="id">The tensor.</param>
    /// <param name="windowIndex">The window.</param>
    /// <returns>True if cached.</returns>
    internal bool IsWindowCached(string id, int[] windowIndex)
        => _caches.TryGetValue(id, out var cache) && cache.Map.ContainsKey(new WindowKey(windowIndex));

    /// <summary>Removes all cached window outputs for every registered tensor.</summary>
    public void ClearAllCaches()
    {
        using Access access = Enter();
        foreach (var cache in _caches.Values)
        {
            cache.Map.Clear();
        }
        _order.Clear();
        _cachedBytes = 0;
    }

    /// <summary>Total bytes currently held across all window caches.</summary>
    public long CachedBytes => Interlocked.Read(ref _cachedBytes);
}

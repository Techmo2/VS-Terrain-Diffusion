using System;
using System.Collections.Generic;
using System.Threading;

namespace VSTerrainDiffusion.Core;

/// <summary>
/// Fixed regions of a grid, each computed once on first use and kept, the least recently used dropped
/// beyond a capacity: the store behind the routing surface (<see cref="WorldGen.RoutingSurface"/>), its rainfall
/// (<see cref="WorldGen.RoutingClimate"/>) and the draft (<see cref="Pipeline.WorldPipeline"/>), whose answers must
/// be the same however questions arrive, so every place always belongs to the same region and a region is always
/// computed the same way.
///
/// <para>Thread safe. A region is computed by whichever thread asks first, outside the store's lock;
/// threads asking for it meanwhile wait for that one computation. A computation that throws is
/// forgotten, so the next question computes the region again rather than meeting the same exception.
/// Each thread remembers the last region it read, so a run of nearby questions takes no lock.</para>
/// </summary>
/// <typeparam name="TRegion">What a region holds.</typeparam>
internal sealed class RegionCache<TRegion> where TRegion : class
{
    /// <summary>Computes the region at (row, column) among regions.</summary>
    private readonly Func<int, int, TRegion> _compute;

    /// <summary>Regions kept at most.</summary>
    private readonly int _capacity;

    /// <summary>Guards <see cref="_entries"/> and <see cref="_recency"/>; never held while a region is computed.</summary>
    private readonly object _gate = new();

    /// <summary>Kept regions by (row, column).</summary>
    private readonly Dictionary<(int Row, int Column), LinkedListNode<Entry>> _entries = new();

    /// <summary>Kept regions in use order, most recent last.</summary>
    private readonly LinkedList<Entry> _recency = new();

    /// <summary>The last region each thread read.</summary>
    private readonly ThreadLocal<Entry> _last = new();

    /// <summary>Raised by <see cref="Clear"/>, so a thread's last region from before it is not served.</summary>
    private volatile int _generation;

    /// <summary>One region, computed on first read.</summary>
    private sealed class Entry
    {
        /// <summary>The region's (row, column) among regions.</summary>
        public readonly (int Row, int Column) Key;

        /// <summary>Its contents.</summary>
        public readonly Lazy<TRegion> Value;

        /// <summary>The store's <see cref="_generation"/> when the entry was made.</summary>
        public readonly int Generation;

        /// <summary>A region and how to compute it.</summary>
        public Entry((int Row, int Column) key, Func<TRegion> compute, int generation)
        {
            Key = key;
            Value = new Lazy<TRegion>(compute, LazyThreadSafetyMode.ExecutionAndPublication);
            Generation = generation;
        }
    }

    /// <summary>An empty store.</summary>
    /// <param name="compute">Computes the region at (row, column); the same arguments must always give the same region.</param>
    /// <param name="capacity">Regions kept at most; at least 1.</param>
    public RegionCache(Func<int, int, TRegion> compute, int capacity)
    {
        ArgumentNullException.ThrowIfNull(compute);
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _compute = compute;
        _capacity = capacity;
    }

    /// <summary>The region at (row, column) among regions, computed if it is not kept.</summary>
    /// <param name="row">The region's row.</param>
    /// <param name="column">The region's column.</param>
    public TRegion Get(int row, int column)
    {
        Entry entry = EntryAt(row, column);
        try
        {
            return entry.Value.Value;
        }
        catch
        {
            // A lazy value keeps its exception: forget the region, so the next question computes it again.
            Forget(entry);
            throw;
        }
    }

    /// <summary>
    /// The region at (row, column) if it is kept and computed, without computing it; null otherwise (not kept, or
    /// being computed, or failed). For a store whose regions may be computed only under a condition the caller holds
    /// or not (the draft: only with the inference scheduler), so a caller can look first and take the condition only
    /// when it must compute.
    /// </summary>
    /// <param name="row">The region's row.</param>
    /// <param name="column">The region's column.</param>
    public TRegion TryGet(int row, int column)
    {
        var key = (row, column);
        Entry last = _last.Value;
        if (last != null && last.Key == key && last.Generation == _generation && last.Value.IsValueCreated)
            return last.Value.Value;

        Entry entry;
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out LinkedListNode<Entry> node) || !node.Value.Value.IsValueCreated) return null;
            _recency.Remove(node);
            _recency.AddLast(node);
            entry = node.Value;
        }
        _last.Value = entry;
        return entry.Value.Value;
    }

    /// <summary>A region's entry, from this thread's last, the kept ones, or made and kept.</summary>
    private Entry EntryAt(int row, int column)
    {
        var key = (row, column);
        Entry last = _last.Value;
        if (last != null && last.Key == key && last.Generation == _generation) return last;

        Entry entry;
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out LinkedListNode<Entry> node))
            {
                _recency.Remove(node);
                _recency.AddLast(node);
                entry = node.Value;
            }
            else
            {
                entry = new Entry(key, () => _compute(row, column), _generation);
                _entries[key] = _recency.AddLast(entry);
                while (_recency.Count > _capacity)
                {
                    _entries.Remove(_recency.First!.Value.Key);
                    _recency.RemoveFirst();
                }
            }
        }

        _last.Value = entry;
        return entry;
    }

    /// <summary>
    /// Forgets every region, for a store whose regions would now compute differently (the world's seed changed).
    /// A computation under way finishes for whoever waits on it, and is not kept.
    /// </summary>
    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
            _recency.Clear();
            _generation++;
        }
    }

    /// <summary>Drops a region whose computation failed, from the kept ones and this thread's last.</summary>
    private void Forget(Entry entry)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(entry.Key, out LinkedListNode<Entry> node) && node.Value == entry)
            {
                _entries.Remove(entry.Key);
                _recency.Remove(node);
            }
        }
        if (_last.Value == entry) _last.Value = null;
    }
}

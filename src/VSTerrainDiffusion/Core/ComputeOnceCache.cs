using System;
using System.Collections.Generic;
using System.Threading;

namespace VSTerrainDiffusion.Core;

/// <summary>
/// A bounded cache of values that are costly to compute and the same every time: each key is computed
/// once, by the first thread to ask, and threads asking for it meanwhile wait for that result rather
/// than computing it again.
///
/// <para><b>Failures are not kept.</b> A computation that throws is forgotten, so the next request
/// tries again; the threads that were waiting on it see the same exception.</para>
///
/// <para><b>Eviction by generations.</b> Entries live in two generations. Requests read both and move
/// what they find into the newer one; when the newer one fills, it becomes the older and the old older
/// one is dropped whole. So what is still being asked for stays, between
/// <c>generationSize</c> and twice as many entries are kept, and every operation is constant time with no
/// recency list to maintain.</para>
///
/// <para>Thread safe. The lock is held only to look up and file entries, never while computing.</para>
/// </summary>
/// <typeparam name="TKey">What identifies a value.</typeparam>
/// <typeparam name="TValue">The value.</typeparam>
internal sealed class ComputeOnceCache<TKey, TValue> where TKey : notnull
{
    /// <summary>Entries per generation.</summary>
    private readonly int _generationSize;

    /// <summary>Guards both generations.</summary>
    private readonly object _gate = new();

    /// <summary>Entries asked for since the last turnover.</summary>
    private Dictionary<TKey, Lazy<TValue>> _newer = new();

    /// <summary>Entries from the generation before, dropped at the next turnover unless asked for again.</summary>
    private Dictionary<TKey, Lazy<TValue>> _older = new();

    /// <summary>Values computed, for status lines.</summary>
    private long _computed;

    /// <summary>Requests answered without computing, for status lines.</summary>
    private long _reused;

    /// <summary>A cache keeping at least <paramref name="generationSize"/> recently asked-for values.</summary>
    /// <param name="generationSize">Entries per generation; between this and twice as many are kept.</param>
    public ComputeOnceCache(int generationSize)
    {
        _generationSize = Math.Max(1, generationSize);
    }

    /// <summary>Values computed so far.</summary>
    public long Computed => Interlocked.Read(ref _computed);

    /// <summary>Requests answered with a value already computed (or being computed by another thread).</summary>
    public long Reused => Interlocked.Read(ref _reused);

    /// <summary>
    /// The value for <paramref name="key"/>: kept, being computed by another thread (waited for), or
    /// computed now on this thread with <paramref name="compute"/>.
    /// </summary>
    /// <param name="key">What to look up.</param>
    /// <param name="compute">Computes the value; must give the same value for the same key every time.</param>
    /// <returns>The value.</returns>
    public TValue GetOrCompute(TKey key, Func<TValue> compute)
    {
        Lazy<TValue> entry;
        bool created = false;
        lock (_gate)
        {
            if (!_newer.TryGetValue(key, out entry))
            {
                if (!_older.Remove(key, out entry))
                {
                    entry = new Lazy<TValue>(compute, LazyThreadSafetyMode.ExecutionAndPublication);
                    created = true;
                }
                _newer[key] = entry;
                if (_newer.Count >= _generationSize)
                {
                    _older = _newer;
                    _newer = new Dictionary<TKey, Lazy<TValue>>(_generationSize);
                }
            }
        }
        Interlocked.Increment(ref created ? ref _computed : ref _reused);

        try
        {
            return entry.Value;
        }
        catch
        {
            Forget(key, entry);
            throw;
        }
    }

    /// <summary>Forgets everything kept.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _newer = new Dictionary<TKey, Lazy<TValue>>();
            _older = new Dictionary<TKey, Lazy<TValue>>();
        }
    }

    /// <summary>Drops a failed entry, if it is still the one filed under its key.</summary>
    private void Forget(TKey key, Lazy<TValue> failed)
    {
        lock (_gate)
        {
            if (_newer.TryGetValue(key, out Lazy<TValue> newer) && ReferenceEquals(newer, failed)) _newer.Remove(key);
            if (_older.TryGetValue(key, out Lazy<TValue> older) && ReferenceEquals(older, failed)) _older.Remove(key);
        }
    }
}

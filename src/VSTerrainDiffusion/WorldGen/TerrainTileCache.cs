using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// The terrain tiles a world keeps in memory: at most <see cref="Capacity"/> of them, the least recently
/// used dropped first, and tiles brought in by far-reaching lookups dropped before a player's own.
/// </summary>
/// <remarks>
/// <para><b>Many readers, no shared lock.</b> Chunk generation, the surface pass, Watersheds, Farseer and
/// Fast Map (through Algernon's Terrain Sampler) all look tiles up, many thousands of times a second from
/// a dozen threads. So a lookup that finds its tile takes no lock at all: each entry carries its own
/// last-use stamp and peek mark, written with atomic operations, and the cache keeps its own count
/// rather than asking the dictionary for one (a <see cref="ConcurrentDictionary{TKey,TValue}"/> takes
/// every one of its locks to count itself). An earlier version did both, and took a global lock on every
/// lookup while the cache was full; profiled in game it had a dozen threads queued on that lock, spinning
/// for seconds at a time.</para>
///
/// <para><b>Trimming.</b> Whichever thread finds the cache over budget trims it, in one pass that sorts
/// the entries by last use and drops the oldest until the cache is back within budget. That is a sort
/// of a few hundred entries, microseconds, for each tile made or read in, which itself takes milliseconds;
/// a lookup that finds its tile only reads the count. Only one thread trims at a time; any other that finds the cache
/// over budget meanwhile carries on, since the trim under way will see its tile too.</para>
///
/// <para><b>Peeked tiles go first.</b> The translocator search and other far-reaching callers peek four
/// times a second at points up to 8000 blocks away. Left to a plain LRU that walk pushes the ground a
/// player is standing on out of the cache, to be generated again the moment they move. So tiles a peek
/// (or pregeneration, or a read from the tile database for a far caller) brought in are marked, and
/// spent before anything else - but only down to <see cref="PeekReserve"/>, below which the cache falls
/// back to a plain LRU. A player's own lookup takes a peeked tile over as its own. The stamp itself
/// stays on the one clock: an earlier version put peeked tiles in a band below it, which made them
/// always the victim and had a peek evicting its own tiles between one map layer's walk and the next,
/// regenerating them three times over.</para>
///
/// <para>Tiles are held as <see cref="Lazy{T}"/>, so that concurrent requests for one tile make it once.
/// A tile dropped while its maker is still at work is only lost to the cache; whoever is waiting on it
/// still gets it.</para>
/// </remarks>
internal sealed class TerrainTileCache
{
    /// <summary>
    /// Peeked tiles kept regardless of age. One peek needs about three at the default tile size,
    /// since its map layers are held to the ground it actually reads.
    ///
    /// Deliberately small. The reserve is what stops a peek evicting its own working set between
    /// one map layer's walk and the next, but every slot it holds is one a player's terrain cannot
    /// use, and too large a reserve stops the policy engaging at all once the cache is nearly full
    /// - measured at 24 with a 142 tile cache, the player lost every tile they had.
    /// </summary>
    private const int PeekReserve = 4;

    /// <summary>One cached tile, with when it was last used and whether a peek brought it in.</summary>
    private sealed class Entry
    {
        /// <summary>The tile, made on first use.</summary>
        public readonly Lazy<TerrainTile> Tile;

        /// <summary>The cache's clock when the tile was last looked up; read and written atomically.</summary>
        public long LastUse;

        /// <summary>1 while the tile counts as peeked (in <see cref="_peeked"/>); changed atomically.</summary>
        public int Peeked;

        public Entry(Lazy<TerrainTile> tile, bool peeked)
        {
            Tile = tile;
            Peeked = peeked ? 1 : 0;
        }
    }

    /// <summary>The tiles, by the provider's tile key.</summary>
    private readonly ConcurrentDictionary<long, Entry> _entries = new();

    /// <summary>Held by the one thread trimming the cache, along with <see cref="_byLastUse"/>.</summary>
    private readonly object _trimming = new();

    /// <summary>The entries a trim sorts, kept from one trim to the next so that a trim allocates nothing.</summary>
    private readonly List<(long LastUse, long Key, Entry Entry)> _byLastUse = new();

    /// <summary>Tiles in <see cref="_entries"/>, kept alongside it.</summary>
    private int _count;

    /// <summary>Entries marked <see cref="Entry.Peeked"/>.</summary>
    private int _peeked;

    /// <summary>The clock last-use stamps are taken from.</summary>
    private long _clock;

    /// <param name="capacity">The most tiles kept; at least 1.</param>
    public TerrainTileCache(int capacity)
    {
        Capacity = Math.Max(1, capacity);
    }

    /// <summary>The most tiles kept once a trim has run.</summary>
    public int Capacity { get; }

    /// <summary>
    /// The cached tile under <paramref name="key"/>, or null, marked as just used. A player's lookup
    /// (<paramref name="claim"/>) takes a peeked tile over as its own.
    /// </summary>
    public Lazy<TerrainTile> Find(long key, bool claim)
    {
        if (!_entries.TryGetValue(key, out Entry entry)) return null;
        if (claim) Unmark(entry);
        Touch(entry);
        return entry.Tile;
    }

    /// <summary>
    /// Caches <paramref name="tile"/> under <paramref name="key"/>, unless another thread cached one there
    /// first; either way returns the tile now cached, marked as just used.
    /// </summary>
    /// <param name="key">The provider's tile key.</param>
    /// <param name="tile">The tile, made or still to be made.</param>
    /// <param name="peeked">Whether a peek brought it in; see the class remarks.</param>
    /// <param name="added">Whether <paramref name="tile"/> itself was cached.</param>
    public Lazy<TerrainTile> Add(long key, Lazy<TerrainTile> tile, bool peeked, out bool added)
    {
        var entry = new Entry(tile, peeked);
        Touch(entry);
        while (true)
        {
            if (_entries.TryAdd(key, entry))
            {
                Interlocked.Increment(ref _count);
                if (peeked) Interlocked.Increment(ref _peeked);
                added = true;
                return tile;
            }

            // Lost the race: the winner's tile is the same tile. Looked up as the caller would have,
            // unless a trim has dropped it in between, in which case try again.
            Lazy<TerrainTile> cached = Find(key, claim: !peeked);
            if (cached != null)
            {
                added = false;
                return cached;
            }
        }
    }

    /// <summary>Whether the tile under <paramref name="key"/> is cached and made. Does not count as a use.</summary>
    public bool IsMade(long key) => _entries.TryGetValue(key, out Entry entry) && entry.Tile.IsValueCreated;

    /// <summary>
    /// The tile under <paramref name="key"/> if it is cached and made, marked as just used; otherwise
    /// false. Never waits on a tile being made.
    /// </summary>
    public bool TryGetMade(long key, out TerrainTile tile)
    {
        if (_entries.TryGetValue(key, out Entry entry) && entry.Tile.IsValueCreated)
        {
            Touch(entry);
            tile = entry.Tile.Value;
            return true;
        }

        tile = null;
        return false;
    }

    /// <summary>Every cached tile that is made, at the moment each is reached.</summary>
    public IEnumerable<TerrainTile> MadeTiles
    {
        get
        {
            foreach (KeyValuePair<long, Entry> pair in _entries)
            {
                if (pair.Value.Tile.IsValueCreated) yield return pair.Value.Tile.Value;
            }
        }
    }

    /// <summary>Drops every tile; returns how many went.</summary>
    public int Clear()
    {
        int dropped = 0;
        foreach (KeyValuePair<long, Entry> pair in _entries)
        {
            if (Remove(pair.Key, pair.Value)) dropped++;
        }
        return dropped;
    }

    /// <summary>
    /// Drops the least recently used tiles, peeked ones first, until the cache is within
    /// <see cref="Capacity"/> - unless another thread is already doing so. Never drops
    /// <paramref name="protectedKey"/>: the tile just handed out, which its caller is about to read
    /// column by column and would otherwise make again on the very next one.
    /// </summary>
    public void Trim(long protectedKey)
    {
        if (Volatile.Read(ref _count) <= Capacity || !Monitor.TryEnter(_trimming)) return;
        try
        {
            int excess = Volatile.Read(ref _count) - Capacity;
            if (excess <= 0) return;

            List<(long LastUse, long Key, Entry Entry)> oldestFirst = _byLastUse;
            foreach (KeyValuePair<long, Entry> pair in _entries)
            {
                if (pair.Key != protectedKey) oldestFirst.Add((Volatile.Read(ref pair.Value.LastUse), pair.Key, pair.Value));
            }
            oldestFirst.Sort(static (a, b) => a.LastUse.CompareTo(b.LastUse));

            // Peeked tiles first, down to the reserve; then everything, peeked or not. An entry the
            // first pass dropped fails to drop again in the second, so it is not counted twice.
            int spendablePeeks = Volatile.Read(ref _peeked) - PeekReserve;
            for (int i = 0; i < oldestFirst.Count && excess > 0 && spendablePeeks > 0; i++)
            {
                (_, long key, Entry entry) = oldestFirst[i];
                if (Volatile.Read(ref entry.Peeked) == 0 || !Remove(key, entry)) continue;
                excess--;
                spendablePeeks--;
            }

            for (int i = 0; i < oldestFirst.Count && excess > 0; i++)
            {
                (_, long key, Entry entry) = oldestFirst[i];
                if (Remove(key, entry)) excess--;
            }
        }
        finally
        {
            _byLastUse.Clear();
            Monitor.Exit(_trimming);
        }
    }

    /// <summary>Stamps an entry with the clock's next tick.</summary>
    private void Touch(Entry entry) => Volatile.Write(ref entry.LastUse, Interlocked.Increment(ref _clock));

    /// <summary>Takes an entry out of the peeked count, if it is in it.</summary>
    private void Unmark(Entry entry)
    {
        // Checked first so that the common case, a tile no peek brought in, writes nothing shared.
        if (Volatile.Read(ref entry.Peeked) != 0 && Interlocked.Exchange(ref entry.Peeked, 0) != 0)
        {
            Interlocked.Decrement(ref _peeked);
        }
    }

    /// <summary>
    /// Drops <paramref name="entry"/> if it is still the one cached under <paramref name="key"/>, and
    /// says whether it was.
    /// </summary>
    private bool Remove(long key, Entry entry)
    {
        if (!_entries.TryRemove(new KeyValuePair<long, Entry>(key, entry))) return false;
        Interlocked.Decrement(ref _count);
        Unmark(entry);
        return true;
    }
}

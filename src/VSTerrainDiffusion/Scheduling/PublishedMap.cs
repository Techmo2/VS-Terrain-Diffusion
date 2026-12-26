using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace VSTerrainDiffusion.Scheduling;

/// <summary>
/// A map from 64-bit keys to values that never change once published: one thread writes, any number read, and
/// nobody takes a lock (read-copy-update, as the Linux kernel publishes read-mostly data).
///
/// <para><b>Readers</b> load the slot array once and probe it; every slot holds either nothing, a tombstone, or an
/// <see cref="Entry"/> that was completely built before the writer stored it. A reader therefore sees each key
/// either as it was or as it is, never half written, and finishes in a bounded number of steps (wait-free).</para>
///
/// <para><b>The writer</b> stores a new entry with a release write, so readers see its fields. To grow or to clear
/// out tombstones it builds a whole new array and publishes it in one reference write; readers still probing the
/// old array finish there, and may miss what was added since - a miss, which the caller treats as "not made yet"
/// and asks for, never a wrong answer. The garbage collector reclaims an old array once no reader holds it,
/// which is the grace period RCU otherwise has to manage by hand.</para>
///
/// <para><b>Eviction</b> is approximately least-recently-used: readers stamp the entry they find with the time
/// (a plain store to a word of its own; a lost stamp only makes the entry look a little older), and the writer
/// drops the stalest when asked (<see cref="TrimTo"/>). A value dropped here stays alive for whoever already holds
/// it.</para>
///
/// <para><b>Speculative entries go first.</b> An entry published or read only speculatively - for a far-reaching
/// look, for later - is marked, and a trim spends marked entries before any other, oldest first, but only down to a
/// small reserve: below it every entry is trimmed by age alike. So a far-reaching caller cannot push the entries in
/// earnest use out, nor lose its own working set between one read and the next (which a plain "marked go first"
/// rule does: it evicts the speculative caller's newest entry while it is still reading it). An earnest read
/// clears the mark.</para>
///
/// <para><b>One writer.</b> The thread of the first write becomes the writer; a write from any other thread is a
/// bug and throws, so the guarantee cannot be lost quietly. Shard the keys to have several writers
/// (one map per writer).</para>
/// </summary>
/// <typeparam name="TValue">The value type; treated as immutable once published.</typeparam>
internal sealed class PublishedMap<TValue> where TValue : class
{
    /// <summary>How a read counts towards keeping what it finds.</summary>
    public enum Read
    {
        /// <summary>A use in earnest: stamps the entry, and clears its speculative mark.</summary>
        Earnest,

        /// <summary>A speculative use: stamps the entry, leaving it marked if it was.</summary>
        Speculative,

        /// <summary>A look that is no use (a check that it exists): changes nothing.</summary>
        Look,
    }

    /// <summary>One published key and value, built completely before it is stored.</summary>
    internal sealed class Entry
    {
        /// <summary>The key.</summary>
        public readonly long Key;

        /// <summary>The value.</summary>
        public readonly TValue Value;

        /// <summary>When a reader last found it, in <see cref="Stopwatch"/> ticks; for eviction only.</summary>
        public long LastUse;

        /// <summary>1 while only speculative readers have used it; cleared by an earnest read. For eviction only.</summary>
        public int Speculative;

        /// <summary>An entry, stamped as used now.</summary>
        /// <param name="key">The key.</param>
        /// <param name="value">The value.</param>
        /// <param name="speculative">Whether it is published for a speculative reader (see the class remarks).</param>
        public Entry(long key, TValue value, bool speculative = false)
        {
            Key = key;
            Value = value;
            LastUse = Stopwatch.GetTimestamp();
            Speculative = speculative ? 1 : 0;
        }
    }

    /// <summary>Marks a removed slot, so probes for keys stored past it carry on.</summary>
    private static readonly Entry Tombstone = new(long.MinValue, null);

    /// <summary>Fewest slots an array has.</summary>
    private const int MinimumSlots = 16;

    /// <summary>The slots, a power of two long, at most half used (entries and tombstones), so a probe always ends.</summary>
    private Entry[] _slots = new Entry[MinimumSlots];

    /// <summary>Live entries. Writer only.</summary>
    private int _count;

    /// <summary>Tombstones in <see cref="_slots"/>. Writer only.</summary>
    private int _tombstones;

    /// <summary>The writer's managed thread id, once it has written; 0 before.</summary>
    private int _writer;

    /// <summary>Live entries, as the writer last left them; exact on the writer's thread.</summary>
    public int Count => Volatile.Read(ref _count);

    /// <summary>The value published for <paramref name="key"/>, if any. Any thread; never blocks.</summary>
    /// <param name="key">The key.</param>
    /// <param name="value">The value, or null.</param>
    /// <param name="read">How the read counts towards keeping the entry.</param>
    /// <returns>Whether one was found.</returns>
    public bool TryGet(long key, out TValue value, Read read = Read.Earnest)
    {
        Entry[] slots = Volatile.Read(ref _slots);
        int mask = slots.Length - 1;
        for (int i = Mix(key) & mask, probes = 0; probes < slots.Length; i = (i + 1) & mask, probes++)
        {
            Entry entry = Volatile.Read(ref slots[i]);
            if (entry == null) break;
            if (entry == Tombstone || entry.Key != key) continue;

            if (read != Read.Look) Volatile.Write(ref entry.LastUse, Stopwatch.GetTimestamp());
            // Checked first, so the common case - an entry nobody marked - writes nothing.
            if (read == Read.Earnest && Volatile.Read(ref entry.Speculative) != 0) Volatile.Write(ref entry.Speculative, 0);
            value = entry.Value;
            return true;
        }

        value = null;
        return false;
    }

    /// <summary>Publishes <paramref name="value"/> for <paramref name="key"/>, replacing any value it had. Writer only.</summary>
    /// <param name="key">The key.</param>
    /// <param name="value">The value; not null.</param>
    /// <param name="speculative">
    /// Whether it is published for speculative readers only (see the class remarks): trimmed before others until it
    /// is read in earnest.
    /// </param>
    public void Set(long key, TValue value, bool speculative = false)
    {
        ArgumentNullException.ThrowIfNull(value);
        CheckWriter();

        if ((_count + _tombstones + 1) * 2 > _slots.Length) Rebuild(_count + 1);

        var entry = new Entry(key, value, speculative);
        Entry[] slots = _slots;
        int mask = slots.Length - 1;
        int firstFree = -1;
        for (int i = Mix(key) & mask; ; i = (i + 1) & mask)
        {
            Entry current = slots[i];
            if (current == null)
            {
                // Not present: into the first tombstone passed, else here.
                int at = firstFree >= 0 ? firstFree : i;
                if (firstFree >= 0) _tombstones--;
                Volatile.Write(ref slots[at], entry);
                Volatile.Write(ref _count, _count + 1);
                return;
            }
            if (current == Tombstone)
            {
                if (firstFree < 0) firstFree = i;
                continue;
            }
            if (current.Key == key)
            {
                Volatile.Write(ref slots[i], entry);
                return;
            }
        }
    }

    /// <summary>Removes <paramref name="key"/>'s value, if it has one. Writer only.</summary>
    /// <param name="key">The key.</param>
    /// <returns>Whether there was one.</returns>
    public bool Remove(long key)
    {
        CheckWriter();
        Entry[] slots = _slots;
        int mask = slots.Length - 1;
        for (int i = Mix(key) & mask, probes = 0; probes < slots.Length; i = (i + 1) & mask, probes++)
        {
            Entry current = slots[i];
            if (current == null) return false;
            if (current == Tombstone || current.Key != key) continue;

            Volatile.Write(ref slots[i], Tombstone);
            _tombstones++;
            Volatile.Write(ref _count, _count - 1);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Drops entries until at most <paramref name="capacity"/> are left, and returns what was dropped (for the
    /// caller's accounting): speculative entries first, oldest first, down to <paramref name="speculativeReserve"/> of
    /// them; then the least recently found of all. Writer only.
    /// </summary>
    /// <param name="capacity">How many to keep.</param>
    /// <param name="speculativeReserve">Speculative entries kept from the first pass (see the class remarks).</param>
    /// <returns>The keys dropped; empty when nothing was.</returns>
    public IReadOnlyList<long> TrimTo(int capacity, int speculativeReserve = 0)
    {
        CheckWriter();
        int excess = _count - Math.Max(0, capacity);
        if (excess <= 0) return Array.Empty<long>();

        // Readers keep stamping entries while this runs, so the stamps are copied out once and sorted as copied:
        // sorting on live stamps would compare an entry differently from one moment to the next, which a sort
        // does not survive. A mark cleared meanwhile only spares the entry from the first pass.
        var live = new Entry[_count];
        var stamps = new long[_count];
        int found = 0, marked = 0;
        foreach (Entry entry in _slots)
        {
            if (entry == null || entry == Tombstone) continue;
            live[found] = entry;
            stamps[found] = Volatile.Read(ref entry.LastUse);
            if (Volatile.Read(ref entry.Speculative) != 0) marked++;
            found++;
        }
        Array.Sort(stamps, live);

        var dropped = new List<long>(excess);
        var gone = new bool[found];
        int spendable = marked - Math.Max(0, speculativeReserve);
        for (int k = 0; k < found && dropped.Count < excess && spendable > 0; k++)
        {
            if (Volatile.Read(ref live[k].Speculative) == 0) continue;
            Drop(k);
            spendable--;
        }
        for (int k = 0; k < found && dropped.Count < excess; k++)
        {
            if (!gone[k]) Drop(k);
        }

        // Many tombstones make probes long; a rebuild clears them.
        if (_tombstones > _count) Rebuild(_count);
        return dropped;

        void Drop(int k)
        {
            gone[k] = true;
            dropped.Add(live[k].Key);
            Remove(live[k].Key);
        }
    }

    /// <summary>
    /// The values published at the moment of the call, in no particular order. Any thread; a snapshot, which may miss
    /// what is published while it is read.
    /// </summary>
    public List<TValue> Snapshot()
    {
        Entry[] slots = Volatile.Read(ref _slots);
        var values = new List<TValue>(Count);
        for (int i = 0; i < slots.Length; i++)
        {
            Entry entry = Volatile.Read(ref slots[i]);
            if (entry != null && entry != Tombstone) values.Add(entry.Value);
        }
        return values;
    }

    /// <summary>Removes every entry. Writer only.</summary>
    public void Clear()
    {
        CheckWriter();
        Volatile.Write(ref _slots, new Entry[MinimumSlots]);
        _tombstones = 0;
        Volatile.Write(ref _count, 0);
    }

    /// <summary>
    /// Copies the live entries into a fresh array sized for <paramref name="needed"/> entries at a quarter full,
    /// and publishes it. Writer only.
    /// </summary>
    private void Rebuild(int needed)
    {
        int length = MinimumSlots;
        while (length < needed * 4) length <<= 1;

        var fresh = new Entry[length];
        int mask = length - 1;
        foreach (Entry entry in _slots)
        {
            if (entry == null || entry == Tombstone) continue;
            int i = Mix(entry.Key) & mask;
            while (fresh[i] != null) i = (i + 1) & mask;
            fresh[i] = entry;
        }

        // Every entry in it is complete before readers can reach the array.
        Volatile.Write(ref _slots, fresh);
        _tombstones = 0;
    }

    /// <summary>Makes the calling thread the writer on its first write, and refuses any other thereafter.</summary>
    /// <exception cref="InvalidOperationException">Called from a thread other than the writer.</exception>
    private void CheckWriter()
    {
        int me = Environment.CurrentManagedThreadId;
        int writer = _writer;
        if (writer == me) return;
        if (writer == 0 && Interlocked.CompareExchange(ref _writer, me, 0) == 0) return;
        throw new InvalidOperationException("A published map has one writer; another thread wrote to it.");
    }

    /// <summary>Spreads a key's bits over the low ones (MurmurHash3's 64-bit finaliser).</summary>
    private static int Mix(long key)
    {
        ulong h = (ulong)key;
        h ^= h >> 33;
        h *= 0xff51afd7ed558ccdUL;
        h ^= h >> 33;
        h *= 0xc4ceb9fe1a85ec53UL;
        h ^= h >> 33;
        return (int)h;
    }
}

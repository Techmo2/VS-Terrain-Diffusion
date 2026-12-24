using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

namespace VSTerrainDiffusion.Core;

/// <summary>
/// Arrays kept between pieces of work for reuse, by element type and exact length. Building a tile needs the same
/// few dozen temporary rasters every time, most of them over the 85 KB at which .NET puts an array on its large
/// object heap. Allocated afresh, they made this mod the largest source of large-object churn in a game: each
/// allocation counts toward the next collection, and the large object heap, which is not compacted, is left full
/// of gaps (profile 2026-12-24: the game collected 30 times a second while generating, pausing every thread for
/// 40 % of the time). Kept here, a tile's rasters are the previous tile's.
///
/// <para><b>Exact lengths.</b> An array is handed out only for its own length, never a longer one, so code that
/// reads <c>array.Length</c> sees what it asked for, as with <c>new T[n]</c>. The pipeline asks for a handful of
/// distinct lengths, so this costs nothing in reuse.</para>
///
/// <para><b>Zeroed.</b> <see cref="Take{T}"/> clears a reused array before handing it out: callers rely on fresh
/// arrays being zero (accumulating into them, or leaving parts unwritten), and the terrain must not depend on
/// what a previous tile left behind.</para>
///
/// <para><b>Bounded.</b> At most <see cref="ShelfDepth"/> arrays of one type and length, and
/// <see cref="ByteLimit"/> bytes in all, are kept; an array given back beyond either is left to the collector.
/// <see cref="Release"/> drops everything, for when a world closes. Arrays smaller than
/// <see cref="MinimumBytes"/> are not kept at all: allocating them is cheaper than keeping track of them.</para>
///
/// <para>Thread safe. Only arrays of unmanaged elements are kept, so a kept array holds no references and keeps
/// nothing else alive.</para>
///
/// <para>Code borrows through a <see cref="Scratch"/>, which gives back everything it handed out when the work
/// is done; this class is its store.</para>
/// </summary>
internal static class ScratchArrays
{
    /// <summary>
    /// Arrays kept per element type and length: enough for the most of one length a piece of work holds at once
    /// (a 16-window latent batch's noisy samples, and then some).
    /// </summary>
    internal const int ShelfDepth = 32;

    /// <summary>The most bytes kept in all.</summary>
    internal const long ByteLimit = 384L << 20;

    /// <summary>Arrays below this size are allocated and dropped as usual, never kept.</summary>
    internal const int MinimumBytes = 4096;

    /// <summary>Bytes in kept arrays right now.</summary>
    private static long _keptBytes;

    /// <summary>Arrays handed out at or above <see cref="MinimumBytes"/>, since the last <see cref="Release"/>.</summary>
    private static long _taken;

    /// <summary>Of <see cref="_taken"/>, those that were reused rather than allocated.</summary>
    private static long _reused;

    /// <summary>Every element type's shelves, so <see cref="Release"/> can empty them all.</summary>
    private static readonly ConcurrentBag<Action> Clearers = new();

    /// <summary>
    /// A zeroed array of exactly <paramref name="length"/> elements: a kept one when there is one, else a new one.
    /// </summary>
    /// <param name="length">Elements; 0 or more.</param>
    internal static T[] Take<T>(int length) where T : unmanaged
    {
        if (!IsKept<T>(length)) return new T[length];

        Interlocked.Increment(ref _taken);
        T[] array = Shelves<T>.TryTake(length);
        if (array == null) return new T[length];

        Interlocked.Increment(ref _reused);
        Interlocked.Add(ref _keptBytes, -BytesOf(array));
        Array.Clear(array);
        return array;
    }

    /// <summary>
    /// Takes <paramref name="array"/> back for reuse, unless it is too small to keep or the limits are reached.
    /// The caller must not touch it afterwards.
    /// </summary>
    internal static void Give<T>(T[] array) where T : unmanaged
    {
        if (array == null || !IsKept<T>(array.Length)) return;

        long bytes = BytesOf(array);
        if (Interlocked.Add(ref _keptBytes, bytes) > ByteLimit || !Shelves<T>.TryPut(array))
            Interlocked.Add(ref _keptBytes, -bytes);
    }

    /// <summary>Drops every kept array (a world closed) and restarts the counts.</summary>
    internal static void Release()
    {
        foreach (Action clear in Clearers) clear();
        Interlocked.Exchange(ref _keptBytes, 0);
        Interlocked.Exchange(ref _taken, 0);
        Interlocked.Exchange(ref _reused, 0);
    }

    /// <summary>For the status command: how much is kept and how often an array was reused.</summary>
    internal static string Describe()
    {
        long taken = Interlocked.Read(ref _taken), reused = Interlocked.Read(ref _reused);
        return $"{Interlocked.Read(ref _keptBytes) / (1 << 20)} MB kept, " +
               (taken == 0 ? "none handed out yet" : $"{100.0 * reused / taken:F1} % of {taken:N0} reused");
    }

    /// <summary>Whether arrays of this type and length are kept.</summary>
    private static bool IsKept<T>(int length) where T : unmanaged =>
        (long)length * Unsafe.SizeOf<T>() >= MinimumBytes;

    /// <summary>An array's size in bytes.</summary>
    private static long BytesOf<T>(T[] array) where T : unmanaged => (long)array.Length * Unsafe.SizeOf<T>();

    /// <summary>The kept arrays of one element type, a bounded stack per length.</summary>
    private static class Shelves<T> where T : unmanaged
    {
        /// <summary>Per length, the kept arrays; each stack is its own lock.</summary>
        private static readonly ConcurrentDictionary<int, Stack<T[]>> ByLength = new();

        static Shelves() => Clearers.Add(Clear);

        /// <summary>A kept array of this length, or null.</summary>
        public static T[] TryTake(int length)
        {
            if (!ByLength.TryGetValue(length, out Stack<T[]> shelf)) return null;
            lock (shelf) return shelf.Count > 0 ? shelf.Pop() : null;
        }

        /// <summary>Keeps the array unless its shelf is full.</summary>
        public static bool TryPut(T[] array)
        {
            Stack<T[]> shelf = ByLength.GetOrAdd(array.Length, _ => new Stack<T[]>(ShelfDepth));
            lock (shelf)
            {
                if (shelf.Count >= ShelfDepth) return false;
                shelf.Push(array);
                return true;
            }
        }

        /// <summary>Empties every shelf of this type.</summary>
        private static void Clear()
        {
            foreach (Stack<T[]> shelf in ByLength.Values)
                lock (shelf) shelf.Clear();
        }
    }
}

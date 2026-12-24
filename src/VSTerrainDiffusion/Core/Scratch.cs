using System;
using System.Collections.Generic;

namespace VSTerrainDiffusion.Core;

/// <summary>
/// The temporary arrays of one piece of work, such as building a tile or running a model step. It hands out zeroed
/// arrays exactly as <c>new T[n]</c> would, and gives them all back to <see cref="ScratchArrays"/> when disposed, so
/// the next piece of work reuses them instead of allocating its own.
///
/// <para><b>The rule:</b> an array from a scratch dies with it. Nothing may keep one past
/// <see cref="Dispose"/>: not a cache, not a result handed to code that keeps it, not another thread still
/// working. A method that fills a result for its caller takes the caller's scratch, so the result lives as long
/// as the caller's work; one that returns something to be kept is given <see cref="Unpooled"/>, which hands out
/// ordinary arrays and takes nothing back. Temporaries that do not leave a method come from a scratch of its own,
/// disposed when it returns.</para>
///
/// <para>Thread safe, so parallel loops inside one piece of work may share it; disposing it while another thread
/// still borrows from it breaks the rule above.</para>
/// </summary>
public sealed class Scratch : IDisposable
{
    /// <summary>
    /// Hands out ordinary arrays and keeps no record of them: for results that outlive the work, and for callers
    /// that keep what they are given. Disposing it does nothing.
    /// </summary>
    public static readonly Scratch Unpooled = new(pooled: false);

    /// <summary>Whether arrays are borrowed from <see cref="ScratchArrays"/> and given back.</summary>
    private readonly bool _pooled;

    /// <summary>What is out, by element type, to give back; also the lock for each list.</summary>
    private readonly List<float[]> _floats = new();
    private readonly List<int[]> _ints = new();
    private readonly List<byte[]> _bytes = new();

    /// <summary>A scratch whose arrays are reused by the next piece of work once this one is disposed.</summary>
    public Scratch() : this(pooled: true)
    {
    }

    private Scratch(bool pooled) => _pooled = pooled;

    /// <summary>A zeroed float array of exactly <paramref name="length"/> elements, alive until disposal.</summary>
    public float[] Floats(int length) => Borrow(_floats, length);

    /// <summary>A zeroed int array of exactly <paramref name="length"/> elements, alive until disposal.</summary>
    public int[] Ints(int length) => Borrow(_ints, length);

    /// <summary>A zeroed byte array of exactly <paramref name="length"/> elements, alive until disposal.</summary>
    public byte[] Bytes(int length) => Borrow(_bytes, length);

    /// <summary>A copy of <paramref name="source"/> in an array of this scratch.</summary>
    public float[] Copy(float[] source)
    {
        float[] copy = Floats(source.Length);
        Array.Copy(source, copy, source.Length);
        return copy;
    }

    /// <summary>Gives every array handed out back for reuse. Safe to call again; it then gives back nothing.</summary>
    public void Dispose()
    {
        if (!_pooled) return;
        GiveBack(_floats);
        GiveBack(_ints);
        GiveBack(_bytes);
    }

    /// <summary>An array from the store, recorded to be given back.</summary>
    private T[] Borrow<T>(List<T[]> lent, int length) where T : unmanaged
    {
        if (!_pooled) return new T[length];
        T[] array = ScratchArrays.Take<T>(length);
        lock (lent) lent.Add(array);
        return array;
    }

    /// <summary>Gives back one type's arrays and forgets them.</summary>
    private static void GiveBack<T>(List<T[]> lent) where T : unmanaged
    {
        lock (lent)
        {
            foreach (T[] array in lent) ScratchArrays.Give(array);
            lent.Clear();
        }
    }
}

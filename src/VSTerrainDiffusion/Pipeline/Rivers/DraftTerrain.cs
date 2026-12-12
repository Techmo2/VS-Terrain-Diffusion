using System;
using System.Collections.Generic;
using static VSTerrainDiffusion.Core.IntMath;

namespace VSTerrainDiffusion.Pipeline.Rivers;

/// <summary>
/// The draft's elevation, kept in square blocks for <see cref="StreamField"/> to route.
///
/// A routed region reads the draft over itself and its halo: with the default 1536-pixel regions
/// and halo, 4608 pixels square, three by three regions. Neighbouring regions read mostly the same
/// draft, so it is kept, as elevation in blocks of one region (4 bytes a pixel), rather than left to
/// the tile cache as decoder windows (about 14 bytes a pixel, with their weights and overlap), which
/// would also crowd out the terrain being generated.
///
/// Every block is always computed over the same window, so the draft at a pixel is the same whichever
/// region reads it, and regions agree on the rivers they share. Where blocks meet, the draft differs
/// from one computed across the seam only by the elevation smoothing's edge extrapolation, which
/// the pipeline's padding keeps to hundredths of a metre.
///
/// Safe to call from several threads. A block is computed outside the lock and kept only once
/// complete, so an interrupted computation leaves nothing behind.
/// </summary>
public sealed class DraftTerrain
{
    /// <summary>Elevation in metres over native pixels [i0, i1) x [j0, j1), row-major.</summary>
    public delegate float[] Source(int i0, int j0, int i1, int j1);

    /// <summary>What the draft is computed by.</summary>
    private readonly Source _source;

    /// <summary>Block side, native pixels.</summary>
    private readonly int _block;

    /// <summary>Most blocks kept.</summary>
    private readonly int _capacity;

    /// <summary>Blocks by (row, column), most recently used last.</summary>
    private readonly Dictionary<(int, int), LinkedListNode<((int, int) Key, float[] Value)>> _blocks = new();

    /// <summary>Recency order of <see cref="_blocks"/>.</summary>
    private readonly LinkedList<((int, int) Key, float[] Value)> _recency = new();

    /// <summary>Guards the cache.</summary>
    private readonly object _lock = new();

    /// <summary>A draft computed by <paramref name="source"/> in blocks of <paramref name="block"/> pixels.</summary>
    /// <param name="source">Computes the draft.</param>
    /// <param name="block">Block side, native pixels.</param>
    /// <param name="capacity">Blocks kept.</param>
    public DraftTerrain(Source source, int block, int capacity)
    {
        _source = source;
        _block = block;
        _capacity = Math.Max(1, capacity);
    }

    /// <summary>
    /// Blocks worth keeping for regions of <paramref name="regionPixels"/> with
    /// <paramref name="haloPixels"/> around them: all that one region reads, and a row more, so
    /// moving on to a neighbouring region computes only the blocks it does not share.
    /// </summary>
    public static int CapacityFor(int regionPixels, int haloPixels)
    {
        int side = 2 * ((haloPixels + regionPixels - 1) / regionPixels) + 1;
        return side * side + 2 * side;
    }

    /// <summary>Forgets every block (the world changed).</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _blocks.Clear();
            _recency.Clear();
        }
    }

    /// <summary>The draft's elevation over native pixels [i0, i1) x [j0, j1), metres, row-major.</summary>
    public float[] Window(int i0, int j0, int i1, int j1)
    {
        int h = i1 - i0, w = j1 - j0, b = _block;
        var output = new float[h * w];
        for (int bi = FloorDiv(i0, b); bi <= FloorDiv(i1 - 1, b); bi++)
        {
            for (int bj = FloorDiv(j0, b); bj <= FloorDiv(j1 - 1, b); bj++)
            {
                float[] block = GetBlock(bi, bj);
                int a0 = Math.Max(i0, bi * b), a1 = Math.Min(i1, (bi + 1) * b);
                int c0 = Math.Max(j0, bj * b), c1 = Math.Min(j1, (bj + 1) * b);
                for (int a = a0; a < a1; a++)
                {
                    Array.Copy(block, (a - bi * b) * b + (c0 - bj * b), output, (a - i0) * w + (c0 - j0), c1 - c0);
                }
            }
        }
        return output;
    }

    /// <summary>Block (bi, bj), computed if it is not kept.</summary>
    private float[] GetBlock(int bi, int bj)
    {
        var key = (bi, bj);
        lock (_lock)
        {
            if (_blocks.TryGetValue(key, out var node))
            {
                _recency.Remove(node);
                _recency.AddLast(node);
                return node.Value.Value;
            }
        }

        int b = _block;
        float[] block = _source(bi * b, bj * b, (bi + 1) * b, (bj + 1) * b);

        lock (_lock)
        {
            if (_blocks.TryGetValue(key, out var existing)) return existing.Value.Value;
            _blocks[key] = _recency.AddLast((key, block));
            while (_blocks.Count > _capacity)
            {
                var oldest = _recency.First;
                _recency.RemoveFirst();
                _blocks.Remove(oldest.Value.Key);
            }
        }
        return block;
    }
}

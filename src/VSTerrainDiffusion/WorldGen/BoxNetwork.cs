using System;
using TerrainDiffusion.Water.Grid;
using TerrainDiffusion.Water.Valleys;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// The rivers of one solved box (<see cref="BoxRivers"/>) as a network to walk along: downstream by each river
/// cell's step, upstream by its main inflow. Everything a river's drawn shape is worked out from (its centreline,
/// heading, taper and the current it carries through a lake) walks this, and stays within the box, so every
/// chunk of the box draws a cell the same.
/// </summary>
/// <remarks>
/// <para><b>Which way is up a river.</b> At every cell, the inflow that carries the most water: by its trunk
/// discharge, then by how much of the box drains through it, then by lower ground, then by position. The
/// inflow with the lowest ground alone strays on a flat valley floor, where the river and the ground beside it
/// lie level; the drainage does not.</para>
/// <para>Not thread safe: used while one box is being built.</para>
/// </remarks>
public sealed class BoxNetwork
{
    /// <summary>Marks a main inflow not worked out yet.</summary>
    private const int Unknown = -2;

    /// <summary>The solved box.</summary>
    private readonly BoxRivers _rivers;

    /// <summary>Each cell's main inflow, once worked out; −1 for none.</summary>
    private readonly int[] _mainInflow;

    /// <summary>Wraps a solved box.</summary>
    /// <param name="rivers">The solved box.</param>
    /// <param name="blockX">Block X of the box's first column.</param>
    /// <param name="blockZ">Block Z of the box's first column.</param>
    public BoxNetwork(BoxRivers rivers, int blockX, int blockZ)
    {
        _rivers = rivers;
        BlockX = blockX;
        BlockZ = blockZ;
        _mainInflow = new int[rivers.Size * rivers.Size];
        Array.Fill(_mainInflow, Unknown);
    }

    /// <summary>Cells per box edge.</summary>
    public int Size => _rivers.Size;

    /// <summary>Block X of the box's first column.</summary>
    public int BlockX { get; }

    /// <summary>Block Z of the box's first column.</summary>
    public int BlockZ { get; }

    /// <summary>The solved box.</summary>
    public BoxRivers Rivers => _rivers;

    /// <summary>Whether a cell carries a river.</summary>
    /// <param name="cell">The cell, row-major within the box.</param>
    /// <returns>True for a stream, turned stream or trunk cell.</returns>
    public bool IsRiver(int cell) => _rivers.Kind[cell] != RiverKind.None;

    /// <summary>The D8 code of a river cell's step downstream, or −1 where its water goes no further.</summary>
    /// <param name="cell">The cell.</param>
    /// <returns>The code, or −1.</returns>
    public int Step(int cell)
    {
        int code = _rivers.Next[cell];
        return D8.IsStep(code) ? code : -1;
    }

    /// <summary>The river cell a cell's water steps into within the box, or −1.</summary>
    /// <param name="cell">The cell.</param>
    /// <returns>The next cell, or −1 where the river ends or leaves the box.</returns>
    public int Downstream(int cell)
    {
        int code = _rivers.Next[cell];
        if (!D8.IsStep(code)) return -1;
        int size = Size, row = cell / size + D8.RowStep[code], column = cell % size + D8.ColumnStep[code];
        if ((uint)row >= (uint)size || (uint)column >= (uint)size) return -1;
        int next = row * size + column;
        return IsRiver(next) ? next : -1;
    }

    /// <summary>The main inflow of a river cell within the box (see the class remarks), or −1 if none.</summary>
    /// <param name="cell">The cell.</param>
    /// <returns>The inflow, or −1.</returns>
    public int MainInflow(int cell)
    {
        int known = _mainInflow[cell];
        if (known != Unknown) return known;

        int size = Size, row = cell / size, column = cell % size, best = -1;
        for (int code = 0; code < D8.NeighbourCount; code++)
        {
            // The neighbour whose water steps into this cell by this code
            int r = row - D8.RowStep[code], c = column - D8.ColumnStep[code];
            if ((uint)r >= (uint)size || (uint)c >= (uint)size) continue;
            int source = r * size + c;
            if (!IsRiver(source) || _rivers.Next[source] != code) continue;
            if (best < 0 || Carries(source, best)) best = source;
        }
        _mainInflow[cell] = best;
        return best;
    }

    /// <summary>Whether inflow <paramref name="a"/> carries more than inflow <paramref name="b"/>: more trunk
    /// discharge, then more of the box upstream, then lower ground, then the smaller index.</summary>
    private bool Carries(int a, int b)
    {
        if (_rivers.Discharge[a] != _rivers.Discharge[b]) return _rivers.Discharge[a] > _rivers.Discharge[b];
        if (_rivers.Area[a] != _rivers.Area[b]) return _rivers.Area[a] > _rivers.Area[b];
        if (_rivers.Ground[a] != _rivers.Ground[b]) return _rivers.Ground[a] < _rivers.Ground[b];
        return a < b;
    }
}

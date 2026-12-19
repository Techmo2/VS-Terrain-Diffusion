using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using VSTerrainDiffusion.WorldGen;
using static VSTerrainDiffusion.Core.IntMath;

namespace VSTerrainDiffusion.Api;

/// <summary>
/// One <see cref="SeaMap.FindNearest"/> search: rings of coarse cells outward from the column until the
/// nearest that are sea at their centre are found, then the way to each walked for its first sea column.
///
/// <para><b>Why rings, then walks.</b> A cell whose centre is below sea level is certainly sea there, and
/// cheap to find: the coarse map is read in pieces of <see cref="PieceCells"/> cells, once each. But the
/// coast lies between centres, where the blended elevation crosses 0 (<see cref="TerrainDiffusionProvider.IsCoarseSea"/>),
/// and can be up to <see cref="ShoreReachCells"/> cells nearer than the sea centre beyond it. So every sea
/// cell that near the nearest is walked towards, in steps of 1/<see cref="StepsPerCell"/> cell, and the
/// first step that is sea narrowed down to the block, asking exactly what <see cref="SeaMap.IsSea"/> asks.</para>
///
/// <para>Reads only the coarse map, so it never waits on the inference device. Not thread safe: one
/// search, one thread.</para>
/// </summary>
internal sealed class SeaSearch
{
    /// <summary>Cells a side of the pieces the coarse map is read in.</summary>
    private const int PieceCells = 16;

    /// <summary>
    /// How much nearer than its own centre a sea cell's shore may lie, in cells: the blend between centres
    /// reaches across one cell's diagonal, √2.
    /// </summary>
    private const double ShoreReachCells = 1.5;

    /// <summary>Steps a walk takes per cell before narrowing a step down to the block.</summary>
    private const int StepsPerCell = 16;

    /// <summary>The world's terrain, for the coarse map and its sea test.</summary>
    private readonly TerrainDiffusionProvider _provider;

    /// <summary>The world's grid.</summary>
    private readonly WorldGrid _grid;

    /// <summary>Stops the search between rings and between walks.</summary>
    private readonly CancellationToken _cancellation;

    /// <summary>Blocks along a coarse cell.</summary>
    private readonly int _cellBlocks;

    /// <summary>The pieces of the map read so far, by piece row and column; each holds elevation first.</summary>
    private readonly Dictionary<(int Row, int Column), float[]> _pieces = new();

    /// <summary>A search of one world's sea.</summary>
    /// <param name="provider">The world's terrain.</param>
    /// <param name="grid">The world's grid.</param>
    /// <param name="cancellation">Stops the search.</param>
    public SeaSearch(TerrainDiffusionProvider provider, WorldGrid grid, CancellationToken cancellation)
    {
        _provider = provider;
        _grid = grid;
        _cancellation = cancellation;
        _cellBlocks = grid.CoarseCellBlocks;
    }

    /// <summary>The nearest sea to a column within <paramref name="maxDistance"/> blocks, or null.</summary>
    /// <param name="x">The column's X.</param>
    /// <param name="z">The column's Z.</param>
    /// <param name="maxDistance">How far to look, blocks.</param>
    public SeaPoint? Find(int x, int z, int maxDistance)
    {
        CoarseCell home = _grid.CoarseCellAt(x, z);
        if (_provider.IsCoarseSea(x, z)) return new SeaPoint(x, z, 0.0, home);

        double reach = ShoreReachCells * _cellBlocks;
        SeaPoint? best = null;
        foreach ((CoarseCell cell, double distance) in SeaCellsNear(x, z, home, maxDistance, reach).OrderBy(c => c.Distance))
        {
            // This cell's shore is no nearer than its centre less the reach: no better than what is found.
            if (best is { } found && distance - reach > found.Distance) break;
            _cancellation.ThrowIfCancellationRequested();
            if (ShoreToward(x, z, cell) is { } shore && shore.Distance <= maxDistance &&
                (best == null || shore.Distance < best.Value.Distance))
            {
                best = shore;
            }
        }
        return best;
    }

    /// <summary>
    /// The cells that are sea at their centre, ring by ring outward from the column's own, until no further
    /// ring can hold a shore nearer than the nearest sea centre found (or than the search reaches).
    /// </summary>
    private List<(CoarseCell Cell, double Distance)> SeaCellsNear(int x, int z, CoarseCell home, int maxDistance, double reach)
    {
        var found = new List<(CoarseCell, double)>();
        double nearest = double.PositiveInfinity;
        int lastRing = Math.Min(SeaMap.MaxSearchCells, (int)Math.Ceiling((double)maxDistance / _cellBlocks) + 1);
        for (int ring = 0; ring <= lastRing; ring++)
        {
            // The column lies in its own cell's box, so every centre on this ring is at least this far.
            double closest = (ring - 0.5) * _cellBlocks;
            if (closest > Math.Min(nearest, maxDistance) + reach) break;
            _cancellation.ThrowIfCancellationRequested();

            foreach (CoarseCell cell in Ring(home, ring))
            {
                if (!(Elevation(cell) < 0f)) continue;
                (double centreX, double centreZ) = _grid.CoarseCellCentre(cell);
                double distance = Math.Sqrt((centreX - x) * (centreX - x) + (centreZ - z) * (centreZ - z));
                found.Add((cell, distance));
                nearest = Math.Min(nearest, distance);
            }
        }
        return found;
    }

    /// <summary>
    /// The first sea column on the straight way from a column to a sea cell's centre (and half a cell past
    /// it, should the blend put the centre itself a hair on the land side), or null if the way stays dry.
    /// </summary>
    private SeaPoint? ShoreToward(int x, int z, CoarseCell cell)
    {
        (double centreX, double centreZ) = _grid.CoarseCellCentre(cell);
        double dx = centreX - x, dz = centreZ - z, length = Math.Sqrt(dx * dx + dz * dz);
        if (length < 1e-9) return null;
        dx /= length;
        dz /= length;

        (int X, int Z) At(double along) => ((int)Math.Round(x + dx * along), (int)Math.Round(z + dz * along));
        bool IsSea(double along)
        {
            (int px, int pz) = At(along);
            return _provider.IsCoarseSea(px, pz);
        }

        double end = length + 0.5 * _cellBlocks, step = Math.Max(1.0, (double)_cellBlocks / StepsPerCell);
        double land = 0.0;   // the start is land, or the search would not be walking
        for (double along = Math.Min(step, end); ; along = Math.Min(along + step, end))
        {
            if (IsSea(along))
            {
                // Land at `land`, sea at `along`: halve the gap down to one block.
                double sea = along;
                while (sea - land > 1.0)
                {
                    double middle = 0.5 * (land + sea);
                    if (IsSea(middle)) sea = middle;
                    else land = middle;
                }
                (int shoreX, int shoreZ) = At(sea);
                double distance = Math.Sqrt((double)(shoreX - x) * (shoreX - x) + (double)(shoreZ - z) * (shoreZ - z));
                return new SeaPoint(shoreX, shoreZ, distance, cell);
            }
            land = along;
            if (along >= end) return null;
        }
    }

    /// <summary>A cell's mean elevation, metres, from the piece of the coarse map that holds it.</summary>
    private float Elevation(CoarseCell cell)
    {
        int pieceRow = FloorDiv(cell.Row, PieceCells), pieceColumn = FloorDiv(cell.Column, PieceCells);
        if (!_pieces.TryGetValue((pieceRow, pieceColumn), out float[] piece))
        {
            piece = _provider.ReadCoarse(pieceRow * PieceCells, pieceColumn * PieceCells, PieceCells, PieceCells);
            _pieces[(pieceRow, pieceColumn)] = piece;
        }
        // Elevation is channel 0, so the piece's first plane.
        return piece[(cell.Row - pieceRow * PieceCells) * PieceCells + (cell.Column - pieceColumn * PieceCells)];
    }

    /// <summary>The cells exactly <paramref name="ring"/> cells from <paramref name="home"/> along the farther axis.</summary>
    private static IEnumerable<CoarseCell> Ring(CoarseCell home, int ring)
    {
        if (ring == 0)
        {
            yield return home;
            yield break;
        }
        for (int c = -ring; c <= ring; c++)
        {
            yield return new CoarseCell(home.Row - ring, home.Column + c);
            yield return new CoarseCell(home.Row + ring, home.Column + c);
        }
        for (int r = -ring + 1; r <= ring - 1; r++)
        {
            yield return new CoarseCell(home.Row + r, home.Column - ring);
            yield return new CoarseCell(home.Row + r, home.Column + ring);
        }
    }
}

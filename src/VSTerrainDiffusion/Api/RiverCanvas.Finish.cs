using System;

namespace VSTerrainDiffusion.Api;

/// <summary>
/// The canvas's life on Terrain Diffusion's side: cleared for a window, each source's drawing closed off
/// with its corridor, and the whole turned into what the model reads.
/// </summary>
public sealed partial class RiverCanvas
{
    /// <summary>Chamfer distance of a step to a side neighbour, in thirds of a pixel.</summary>
    private const int StraightStep = 3;

    /// <summary>Chamfer distance of a step to a corner neighbour: 4/3, close to the square root of 2.</summary>
    private const int DiagonalStep = 4;

    /// <summary>Per pixel, the chamfer distance to the nearest pixel that is not water, in thirds of a pixel.</summary>
    private readonly int[] _distance;

    /// <summary>Per water pixel, the radius of the widest disc of water covering it, pixels: half its river's width.</summary>
    private readonly float[] _thickness;

    /// <summary>Scratch for <see cref="SpreadCorridor"/>: the current source's pixels spread along rows.</summary>
    private readonly bool[] _spread;

    /// <summary>Side of the area the model generates from a drawing, pixels.</summary>
    internal int WindowSize => _windowSize;

    /// <summary>
    /// Clears the canvas for the window whose first native pixel is (<paramref name="windowRow"/>,
    /// <paramref name="windowColumn"/>); the canvas itself starts a margin before it.
    /// </summary>
    /// <param name="windowRow">The window's first row in the model's native pixels (along Z).</param>
    /// <param name="windowColumn">The window's first column (along X).</param>
    internal void Begin(int windowRow, int windowColumn)
    {
        _row0 = windowRow - MarginPixels;
        _column0 = windowColumn - MarginPixels;
        Array.Clear(_widthBlocks);
        Array.Clear(_order);
        Array.Clear(_water);
        Array.Fill(_level, float.PositiveInfinity);
        Array.Clear(_covered);
        Array.Clear(_paintedBySource);
        _coverAll = false;
        _anyWater = false;
        _sourcePainted = false;
        _corridorPixels = DefaultCorridorPixels;
    }

    /// <summary>
    /// Closes off one source's drawing: spreads the cover of what it painted by its
    /// <see cref="CorridorPixels"/>, and readies the canvas for the next source.
    /// </summary>
    internal void EndSource()
    {
        if (_sourcePainted)
        {
            SpreadCorridor(_corridorPixels);
            Array.Clear(_paintedBySource);
        }

        _sourcePainted = false;
        _corridorPixels = DefaultCorridorPixels;
    }

    /// <summary>
    /// Writes what the model reads over the window (the canvas without its margin), row-major: each
    /// pixel's order (0 for no river), its water level (NaN for none) and whether the drawing speaks there.
    /// </summary>
    /// <param name="orders">Receives the window's orders.</param>
    /// <param name="levels">Receives the window's levels, metres; or null when they are not wanted.</param>
    /// <param name="cover">Receives 1 where the drawing speaks, 0 where it does not.</param>
    /// <returns>Whether the drawing speaks anywhere in the window.</returns>
    internal bool Finish(byte[] orders, float[] levels, byte[] cover)
    {
        if (_anyWater) MeasureWater();

        bool said = false;
        double metresPerPixel = (double)_blocksPerPixel * _metresPerBlock;
        for (int row = 0; row < _windowSize; row++)
        {
            int canvasRow = (row + MarginPixels) * _size + MarginPixels;
            int windowRow = row * _windowSize;
            for (int column = 0; column < _windowSize; column++)
            {
                int k = canvasRow + column, o = windowRow + column;
                bool covered = _coverAll || _covered[k];
                int order = 0;
                if (covered)
                {
                    order = _order[k];
                    if (_widthBlocks[k] > 0f) order = Math.Max(order, OrderForWidth(_widthBlocks[k] * _metresPerBlock));
                    if (_water[k]) order = Math.Max(order, OrderForWidth((2.0 * _thickness[k] - 1.0) * metresPerPixel));
                }

                orders[o] = (byte)order;
                cover[o] = covered ? (byte)1 : (byte)0;
                said |= covered;
                if (levels != null)
                    levels[o] = order > 0 && float.IsFinite(_level[k]) ? _level[k] : float.NaN;
            }
        }
        return said;
    }

    /// <summary>
    /// Covers a square of side 2 <paramref name="radius"/> + 1 around every pixel the current source painted
    /// (two passes of a sliding count, along rows and then columns).
    /// </summary>
    /// <param name="radius">The corridor's reach, pixels.</param>
    private void SpreadCorridor(int radius)
    {
        int size = _size;
        for (int row = 0; row < size; row++)
        {
            int first = row * size, count = 0;
            for (int column = 0; column <= Math.Min(radius, size - 1); column++)
                if (_paintedBySource[first + column]) count++;
            for (int column = 0; column < size; column++)
            {
                _spread[first + column] = count > 0;
                int leaving = column - radius, entering = column + radius + 1;
                if (leaving >= 0 && _paintedBySource[first + leaving]) count--;
                if (entering < size && _paintedBySource[first + entering]) count++;
            }
        }

        for (int column = 0; column < size; column++)
        {
            int count = 0;
            for (int row = 0; row <= Math.Min(radius, size - 1); row++)
                if (_spread[row * size + column]) count++;
            for (int row = 0; row < size; row++)
            {
                if (count > 0) _covered[row * size + column] = true;
                int leaving = row - radius, entering = row + radius + 1;
                if (leaving >= 0 && _spread[leaving * size + column]) count--;
                if (entering < size && _spread[entering * size + column]) count++;
            }
        }
    }

    /// <summary>
    /// Measures how wide the river is at every water pixel: the radius of the widest disc that fits in
    /// the water and covers the pixel (the water's "local thickness"). The discs are centred on the
    /// water's ridge, where the distance to dry land peaks across the river, so two rivers side by side
    /// never borrow each other's width across the land between them.
    /// </summary>
    private void MeasureWater()
    {
        ChamferDistance();

        int size = _size;
        for (int k = 0; k < _thickness.Length; k++)
            _thickness[k] = _water[k] ? _distance[k] / (float)StraightStep : 0f;

        for (int row = 0; row < size; row++)
        for (int column = 0; column < size; column++)
        {
            int k = row * size + column, d = _distance[k];
            if (d == 0 || !IsRidge(row, column, d)) continue;

            float radius = Math.Min(d / (float)StraightStep, MarginPixels);
            int reach = (int)Math.Ceiling(radius) - 1;
            float radiusSquared = radius * radius;
            for (int dz = -reach; dz <= reach; dz++)
            {
                int r = row + dz;
                if ((uint)r >= (uint)size) continue;
                for (int dx = -reach; dx <= reach; dx++)
                {
                    int c = column + dx;
                    if ((uint)c >= (uint)size || dx * dx + dz * dz >= radiusSquared) continue;
                    int p = r * size + c;
                    if (_water[p] && radius > _thickness[p]) _thickness[p] = radius;
                }
            }
        }
    }

    /// <summary>
    /// Whether a water pixel at chamfer distance <paramref name="d"/> is on its river's ridge: no side
    /// neighbour is further from dry land. Off the canvas counts as dry.
    /// </summary>
    private bool IsRidge(int row, int column, int d)
    {
        int size = _size, k = row * size + column;
        return (column == 0 || _distance[k - 1] <= d) && (column == size - 1 || _distance[k + 1] <= d)
            && (row == 0 || _distance[k - size] <= d) && (row == size - 1 || _distance[k + size] <= d);
    }

    /// <summary>
    /// The 3-4 chamfer distance from every water pixel to the nearest pixel that is not water, in
    /// thirds of a pixel (a pixel at the water's edge is 3), by the usual forward and backward passes.
    /// Off the canvas counts as dry, which the margin keeps away from the window.
    /// </summary>
    private void ChamferDistance()
    {
        int size = _size;
        for (int row = 0; row < size; row++)
        for (int column = 0; column < size; column++)
        {
            int k = row * size + column;
            if (!_water[k])
            {
                _distance[k] = 0;
                continue;
            }

            int up = row > 0 ? _distance[k - size] : 0;
            int left = column > 0 ? _distance[k - 1] : 0;
            int upLeft = row > 0 && column > 0 ? _distance[k - size - 1] : 0;
            int upRight = row > 0 && column < size - 1 ? _distance[k - size + 1] : 0;
            _distance[k] = Math.Min(Math.Min(up, left) + StraightStep, Math.Min(upLeft, upRight) + DiagonalStep);
        }

        for (int row = size - 1; row >= 0; row--)
        for (int column = size - 1; column >= 0; column--)
        {
            int k = row * size + column;
            if (!_water[k]) continue;

            int down = row < size - 1 ? _distance[k + size] : 0;
            int right = column < size - 1 ? _distance[k + 1] : 0;
            int downRight = row < size - 1 && column < size - 1 ? _distance[k + size + 1] : 0;
            int downLeft = row < size - 1 && column > 0 ? _distance[k + size - 1] : 0;
            int best = Math.Min(Math.Min(down, right) + StraightStep, Math.Min(downRight, downLeft) + DiagonalStep);
            if (best < _distance[k]) _distance[k] = best;
        }
    }
}

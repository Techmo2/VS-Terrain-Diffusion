using System;
using System.Collections.Generic;

namespace TerrainDiffusion.Water.Valleys;

/// <summary>
/// The lakes of an unbounded world worked out one box at a time: each box's own hollows, and the hollows that
/// straddle the seams between boxes, each filled over the two boxes it lies in, joined into one.
/// </summary>
/// <remarks>
/// <para><b>Seams.</b> A box filled on its own (<see cref="LakeFill"/>) drains every hollow its edge crosses over
/// that edge, so ground that falls toward a seam from both sides holds no water on either. Each of a box's four
/// seams is therefore filled as one rectangle of the box and the neighbour across it, with the pair's outer ring
/// and the sea as outlets: the lakes a flood of the two boxes joined finds. The box takes, cell by cell, the highest
/// of its four seam fills.</para>
/// <para><b>Why the highest of the four is enough, and agrees across seams.</b> Let <c>o</c> be a box's own fill
/// and <c>U</c> the fill of one of its seams, on the box's cells.</para>
/// <list type="number">
/// <item><c>U ≥ o</c>: the joined fill has the box's outlets except those along the seam, and every way out of the
/// box over the seam must still cross the neighbour.</item>
/// <item><c>U</c> raises a cell above <c>o</c> only where the cell's lowest way out of the box crosses that seam's
/// edge and no other (strictly lower than every way out over the other edges or into the sea): the other edges stay
/// outlets of the joined fill. A cell is therefore raised by at most one seam (any other seam's fill keeps the raising
/// seam's edge as an outlet, and gives <c>o</c>), and edge cells only by their own edge's seam; corner cells, on two
/// edges at once, by none.</item>
/// <item>Two neighbouring cells are never raised by different seams: were <c>x</c> raised to <c>a</c> and its
/// neighbour <c>y</c> to <c>b</c> by different seams, <c>x</c>'s fill could drain through <c>y</c>, so
/// <c>a ≤ o(y) &lt; b</c>, and likewise <c>b ≤ o(x) &lt; a</c>.</item>
/// <item>So within a box, a cell's level comes from its own fill or from the one seam that raises it, and next to a
/// lake no ground or water stands lower than the lake. Across a seam, the cells on both edges take their levels from
/// that seam's fill alone, so a lake crossing it lies at one level on both sides. Where boxes meet at a corner, the
/// corner cells are dry.</item>
/// </list>
/// <para>A lake larger than two boxes is cut short where it reaches the pair's outer edge: it spills there, at the
/// height of the ground on that edge, so it is smaller than the whole world's flood would make it but never stands
/// against lower ground.</para>
/// <para><b>Small lakes.</b> Given <see cref="SmallLakes"/>, each seam's fill has its bodies of water under the
/// minimum dried before the box takes it, and before the neighbour's half is kept. A body of water in the result is
/// a body of one fill, whole, so the result is the water without the minimum less its smaller bodies, the same on
/// both sides of a seam (<see cref="SmallLakes"/>).</para>
/// <para><b>Order.</b> A seam's fill depends on its two boxes' heights alone, so every box gets the same lakes
/// whenever and in whatever order boxes are worked out. Filling a seam also gives the neighbour's half: its lake
/// cells are kept for the neighbour (<see cref="MaxPendingHalves"/>) so that each seam is usually filled once, a
/// cache that changes no result.</para>
/// <para><b>Memory.</b> One box's heights and levels, a neighbour's heights, a pair's heights and levels (seven
/// box-sized float arrays in all, reused from box to box), and the kept halves' lake cells; with
/// <see cref="SmallLakes"/>, its flags and largest body as well.</para>
/// <para><b>Threads.</b> An instance works out one box at a time.</para>
/// </remarks>
public sealed class BoxLakes
{
    /// <summary>Seam halves kept for boxes not yet worked out, by default.</summary>
    public const int DefaultMaxPendingHalves = 32;

    /// <summary>Box side, cells.</summary>
    private readonly int _size;

    /// <summary>Writes a box's heights, metres, row-major, into every cell of the array given (box side squared).</summary>
    private readonly Action<BoxCoord, float[]> _readHeights;

    /// <summary>Whether a box may still be worked out, so that its half of a seam filled for a neighbour is worth
    /// keeping.</summary>
    private readonly Func<BoxCoord, bool> _mayBeSolved;

    /// <summary>The fill, reused for every rectangle.</summary>
    private readonly LakeFill _fill = new();

    /// <summary>Dries each fill's bodies of water under a minimum of columns; null to keep every one.</summary>
    private readonly SmallLakes? _smallLakes;

    /// <summary>The heights of the box last worked out.</summary>
    private readonly float[] _heights;

    /// <summary>The water level of the box last worked out.</summary>
    private readonly float[] _level;

    /// <summary>The heights of the neighbour across the seam being filled.</summary>
    private readonly float[] _neighbour;

    /// <summary>The heights of the two boxes of the seam being filled, joined (row-major over the pair).</summary>
    private readonly float[] _pairHeights;

    /// <summary>The water level of the pair being filled.</summary>
    private readonly float[] _pairLevel;

    /// <summary>The lake cells of seams already filled, for the box on each one's other side, by that box and the
    /// side of it the seam runs along.</summary>
    private readonly Dictionary<(BoxCoord Box, int Side), SeamHalf> _pending = new();

    /// <summary>Lakes for boxes of <paramref name="size"/> cells a side.</summary>
    /// <param name="size">Box side, cells.</param>
    /// <param name="readHeights">Writes a box's heights, metres, row-major (at or below 0 is sea), into every cell
    /// of the array given. Must give the same heights for a box every time.</param>
    /// <param name="mayBeSolved">Whether a box may still be worked out: its half of a seam is kept only then.</param>
    /// <param name="maxPendingHalves">Seam halves kept at most; those farthest from the box last worked out are
    /// dropped first.</param>
    /// <param name="smallLakes">Dries every fill's bodies of water under its minimum of columns before the box takes
    /// the fill (see the remarks); null to keep every one.</param>
    public BoxLakes(int size, Action<BoxCoord, float[]> readHeights, Func<BoxCoord, bool> mayBeSolved,
                    int maxPendingHalves = DefaultMaxPendingHalves, SmallLakes? smallLakes = null)
    {
        if (size < 2) throw new ArgumentOutOfRangeException(nameof(size), "A box has at least two cells a side.");
        _size = size;
        _readHeights = readHeights;
        _mayBeSolved = mayBeSolved;
        MaxPendingHalves = Math.Max(0, maxPendingHalves);
        _smallLakes = smallLakes;
        int cells = size * size;
        _heights = new float[cells];
        _level = new float[cells];
        _neighbour = new float[cells];
        _pairHeights = new float[2 * cells];
        _pairLevel = new float[2 * cells];
    }

    /// <summary>Seam halves kept at most for boxes not yet worked out.</summary>
    public int MaxPendingHalves { get; }

    /// <summary>Seam halves kept now.</summary>
    public int PendingHalves => _pending.Count;

    /// <summary>The heights of the box last worked out (<see cref="Solve"/>), metres, row-major.</summary>
    public ReadOnlySpan<float> Heights => _heights;

    /// <summary>The water level of the box last worked out, metres, row-major: its ground, or the surface of the
    /// lake over it (a lake stands wherever the level is above the height).</summary>
    public ReadOnlySpan<float> Level => _level;

    /// <summary>The boxes whose heights working out a box reads: the box and its four neighbours.</summary>
    /// <param name="box">The box.</param>
    /// <returns>The boxes.</returns>
    public static IEnumerable<BoxCoord> Reads(BoxCoord box)
    {
        yield return box;
        for (int side = 0; side < BoxSide.Count; side++) yield return box.Neighbour(side);
    }

    /// <summary>
    /// Works out a box's lakes: reads its heights and, for each seam not filled yet, its neighbour's, and leaves them
    /// in <see cref="Heights"/> and <see cref="Level"/> until the next box.
    /// </summary>
    /// <param name="box">The box.</param>
    public void Solve(BoxCoord box)
    {
        _readHeights(box, _heights);
        _heights.AsSpan().CopyTo(_level);
        for (int side = 0; side < BoxSide.Count; side++)
        {
            if (_pending.Remove((box, side), out SeamHalf? half))
            {
                half.RaiseOnto(_level);
                continue;
            }
            FillSeam(box, side);
        }
        DropFarHalves(box);
    }

    /// <summary>
    /// Fills a box's seam with the neighbour across <paramref name="side"/>: raises <see cref="_level"/> to the
    /// pair's fill, and keeps the neighbour's lake cells for it.
    /// </summary>
    private void FillSeam(BoxCoord box, int side)
    {
        BoxCoord neighbour = box.Neighbour(side);
        _readHeights(neighbour, _neighbour);

        // The pair as one rectangle: stacked across a north or south seam, side by side across a west or east one
        int size = _size;
        bool stacked = BoxSide.RunsAlongColumns(side);
        int columns = stacked ? size : 2 * size, rows = stacked ? 2 * size : size;
        int neighbourSlot = side is BoxSide.North or BoxSide.West ? 0 : 1;
        var home = new PairPart(stacked, columns, size, 1 - neighbourSlot);
        var across = new PairPart(stacked, columns, size, neighbourSlot);
        home.Place(_heights, _pairHeights);
        across.Place(_neighbour, _pairHeights);

        _fill.Fill(_pairHeights, columns, rows, _pairLevel);
        _smallLakes?.Dry(_pairHeights, columns, rows, _pairLevel);

        home.RaiseOnto(_pairLevel, _level);
        if (MaxPendingHalves > 0 && _mayBeSolved(neighbour))
        {
            _pending[(neighbour, BoxSide.Opposite(side))] = across.LakeCells(_pairHeights, _pairLevel);
        }
    }

    /// <summary>Drops the kept halves farthest from <paramref name="last"/> once there are more than
    /// <see cref="MaxPendingHalves"/>. They are filled again if their box is worked out after all, the same.</summary>
    private void DropFarHalves(BoxCoord last)
    {
        if (_pending.Count <= MaxPendingHalves) return;
        var keys = new List<(BoxCoord Box, int Side)>(_pending.Keys);
        keys.Sort((a, b) => b.Box.DistanceTo(last).CompareTo(a.Box.DistanceTo(last)));
        for (int i = 0; i < keys.Count && _pending.Count > MaxPendingHalves; i++) _pending.Remove(keys[i]);
    }

    /// <summary>Where one box of a pair lies in the pair's joined rectangle.</summary>
    /// <param name="Stacked">Whether the pair is stacked (one box above the other) rather than side by side.</param>
    /// <param name="Columns">Cells along each row of the pair.</param>
    /// <param name="Size">Box side, cells.</param>
    /// <param name="Slot">0 for the first box of the pair (north or west), 1 for the second.</param>
    private readonly record struct PairPart(bool Stacked, int Columns, int Size, int Slot)
    {
        /// <summary>The pair's index of the box's first cell of a row.</summary>
        private int RowStart(int row) => Stacked ? (Slot * Size + row) * Columns : row * Columns + Slot * Size;

        /// <summary>Copies the box's values into its part of the pair.</summary>
        public void Place(float[] box, float[] pair)
        {
            for (int row = 0; row < Size; row++) Array.Copy(box, row * Size, pair, RowStart(row), Size);
        }

        /// <summary>Raises the box's levels to the pair's where those are higher.</summary>
        public void RaiseOnto(float[] pairLevel, float[] level)
        {
            for (int row = 0; row < Size; row++)
            {
                int from = RowStart(row), to = row * Size;
                for (int column = 0; column < Size; column++)
                {
                    float candidate = pairLevel[from + column];
                    if (candidate > level[to + column]) level[to + column] = candidate;
                }
            }
        }

        /// <summary>The box's cells under the pair's lakes, with their levels (counted first, so that the arrays are
        /// made once, at their size).</summary>
        public SeamHalf LakeCells(float[] pairHeights, float[] pairLevel)
        {
            int count = 0;
            for (int row = 0; row < Size; row++)
            {
                int from = RowStart(row);
                for (int column = 0; column < Size; column++)
                {
                    if (pairLevel[from + column] > pairHeights[from + column]) count++;
                }
            }

            var cells = new int[count];
            var levels = new float[count];
            int k = 0;
            for (int row = 0; row < Size; row++)
            {
                int from = RowStart(row);
                for (int column = 0; column < Size; column++)
                {
                    if (!(pairLevel[from + column] > pairHeights[from + column])) continue;
                    cells[k] = row * Size + column;
                    levels[k++] = pairLevel[from + column];
                }
            }
            return new SeamHalf(cells, levels);
        }
    }

    /// <summary>A box's cells under the lakes of one of its seams' fills, and their levels; elsewhere the fill
    /// stands at the ground.</summary>
    private sealed record SeamHalf(int[] Cells, float[] Levels)
    {
        /// <summary>Raises a box's levels to the seam's where those are higher.</summary>
        public void RaiseOnto(float[] level)
        {
            for (int k = 0; k < Cells.Length; k++)
            {
                if (Levels[k] > level[Cells[k]]) level[Cells[k]] = Levels[k];
            }
        }
    }
}

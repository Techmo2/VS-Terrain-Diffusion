using System;
using System.Collections.Generic;

namespace VSTerrainDiffusion.Api;

/// <summary>
/// One square of the world for an <see cref="IRiverInputSource"/> to draw its rivers on, for the model
/// to generate terrain around.
///
/// <para><b>The grid.</b> The canvas is a square of <see cref="Size"/> x <see cref="Size"/> pixels, each
/// <see cref="BlocksPerPixel"/> x <see cref="BlocksPerPixel"/> world blocks: the model's own native
/// pixels (30 m of terrain each), which is the finest detail it is told rivers at. Rows run along Z and
/// columns along X; pixel (row, column) covers blocks X in [<see cref="MinBlockX"/> + column x
/// <see cref="BlocksPerPixel"/>, + <see cref="BlocksPerPixel"/>), likewise Z. It is a little larger than
/// the area the model generates from it, so a river's width and the corridor around it are measured the
/// same in every drawing that sees it.</para>
///
/// <para><b>What can be said.</b> The model reads, per pixel, three things (terrain-diffusion's
/// <c>data/control_channels.py</c>, which it was trained on):</para>
/// <list type="bullet">
/// <item><b>a river, and its size</b>, as a Strahler order. Draw rivers at their real width: the model was
/// trained on rivers drawn across the water they run in, and makes a valley that fits the width it is
/// shown. Give a width (<see cref="PaintRiver"/>, <see cref="DrawSegment"/>), an order
/// (<see cref="PaintOrder"/>), or just mark the water (<see cref="PaintWater"/>) and let the canvas
/// measure how wide each river is.</item>
/// <item><b>its water level</b>, in metres above sea level (optional, per pixel). The model brings the
/// valley floor to it. Leave it out (NaN) to let the model choose.</item>
/// <item><b>where the drawing speaks at all</b> (its cover). Inside the cover, a pixel with no river says
/// "no river of order <see cref="MinOrder"/> or more here", and the model makes no valley there; outside
/// it nothing is said, and the model makes the valleys real terrain of its kind would have. Every river
/// pixel covers a corridor <see cref="CorridorPixels"/> wide around it, so drawing only the big rivers
/// does not flatten the land between them. A source that knows <em>every</em> river in an area can
/// say so with <see cref="Cover(int, int)"/>, <see cref="CoverBlocks"/> or <see cref="CoverAll"/>.</item>
/// </list>
///
/// <para>Where sources overlap, the larger river wins and the lower water level does, as in training.
/// Anything drawn outside the canvas is ignored, so a source need not clip its rivers.</para>
///
/// <para><b>Threads.</b> One canvas is drawn by one source at a time. A source may paint from several
/// threads of its own at once, provided no two of them paint the same pixel.</para>
/// </summary>
public sealed partial class RiverCanvas
{
    /// <summary>
    /// The least Strahler order drawn. The model was trained on streams of order 4 and up (smaller ones
    /// are runoff down hillsides, not rivers), so anything drawn smaller is drawn at this order.
    /// </summary>
    public const int MinOrder = 4;

    /// <summary>
    /// The largest order the model tells apart: its streams channel holds order / 10, capped at 1, so
    /// every river this big or bigger looks the same to it.
    /// </summary>
    public const int MaxOrder = 10;

    /// <summary>
    /// The width of an order-<see cref="MinOrder"/> river, metres; each order above it is about twice as
    /// wide (<see cref="OrderForWidth"/>).
    /// </summary>
    public const double MinOrderWidthMetres = 12.0;

    /// <summary>How far, in pixels, a drawn river's cover reaches beyond it unless a source says otherwise.</summary>
    public const int DefaultCorridorPixels = 24;

    /// <summary>
    /// The canvas's margin around the area the model generates from it, in pixels. A river's width is
    /// measured, and its corridor spread, at most this far, so every drawing of a place agrees.
    /// </summary>
    internal const int MarginPixels = 32;

    /// <summary>
    /// How close to a thin river's centre line a pixel's centre has to be for it to be drawn: enough
    /// that a line narrower than a pixel stays connected (diagonally too).
    /// </summary>
    private const double ThinLineRadiusPixels = 0.71;

    /// <summary>Side of the area the model generates from a drawing, pixels.</summary>
    private readonly int _windowSize;

    /// <summary>Side of the canvas, pixels: the window and a margin all round.</summary>
    private readonly int _size;

    /// <summary>World blocks per pixel along each axis.</summary>
    private readonly int _blocksPerPixel;

    /// <summary>World block X of native pixel column 0, the model's origin.</summary>
    private readonly int _originBlockX;

    /// <summary>World block Z of native pixel row 0, the model's origin.</summary>
    private readonly int _originBlockZ;

    /// <summary>Metres of terrain one block spans horizontally.</summary>
    private readonly float _metresPerBlock;

    /// <summary>The world's sea level, a block Y.</summary>
    private readonly int _seaLevelY;

    /// <summary>The world's block heights back to the model's metres.</summary>
    private readonly Func<float, float> _elevationOfBlockY;

    /// <summary>Per pixel, the widest river drawn on it with a width, in blocks; 0 for none.</summary>
    private readonly float[] _widthBlocks;

    /// <summary>Per pixel, the largest order drawn on it explicitly; 0 for none.</summary>
    private readonly byte[] _order;

    /// <summary>Per pixel, whether it was marked as river water of a width to be measured.</summary>
    private readonly bool[] _water;

    /// <summary>Per pixel, the lowest water level drawn on it, metres; +infinity for none.</summary>
    private readonly float[] _level;

    /// <summary>Per pixel, whether the drawing speaks there.</summary>
    private readonly bool[] _covered;

    /// <summary>Per pixel, whether the source drawing now painted it, for its corridor.</summary>
    private readonly bool[] _paintedBySource;

    /// <summary>Whether a source has declared the whole canvas covered.</summary>
    private bool _coverAll;

    /// <summary>Whether any pixel has been marked as water, so widths have to be measured.</summary>
    private bool _anyWater;

    /// <summary>Whether the source drawing now has painted anything.</summary>
    private bool _sourcePainted;

    /// <summary>Native pixel row of the canvas's first row.</summary>
    private int _row0;

    /// <summary>Native pixel column of the canvas's first column.</summary>
    private int _column0;

    /// <summary>A canvas for windows of one size, in one world's grid. Only Terrain Diffusion creates them.</summary>
    /// <param name="windowSize">Side of the area the model generates from a drawing, pixels.</param>
    /// <param name="blocksPerPixel">World blocks per pixel (the world's scale).</param>
    /// <param name="originBlockX">World block X of native pixel column 0.</param>
    /// <param name="originBlockZ">World block Z of native pixel row 0.</param>
    /// <param name="metresPerBlock">Metres of terrain per block, horizontally.</param>
    /// <param name="seaLevelY">The world's sea level.</param>
    /// <param name="elevationOfBlockY">Converts a block height to the model's metres.</param>
    internal RiverCanvas(int windowSize, int blocksPerPixel, int originBlockX, int originBlockZ,
                         float metresPerBlock, int seaLevelY, Func<float, float> elevationOfBlockY)
    {
        _windowSize = windowSize;
        _size = windowSize + 2 * MarginPixels;
        _blocksPerPixel = Math.Max(1, blocksPerPixel);
        _originBlockX = originBlockX;
        _originBlockZ = originBlockZ;
        _metresPerBlock = metresPerBlock;
        _seaLevelY = seaLevelY;
        _elevationOfBlockY = elevationOfBlockY;

        int pixels = _size * _size;
        _widthBlocks = new float[pixels];
        _order = new byte[pixels];
        _water = new bool[pixels];
        _level = new float[pixels];
        _covered = new bool[pixels];
        _paintedBySource = new bool[pixels];
        _distance = new int[pixels];
        _thickness = new float[pixels];
        _spread = new bool[pixels];
    }

    // ------------------------------------------------------------------ the grid

    /// <summary>Pixels along each side of the canvas.</summary>
    public int Size => _size;

    /// <summary>World blocks per pixel, along each axis.</summary>
    public int BlocksPerPixel => _blocksPerPixel;

    /// <summary>World block X of the canvas's west edge (its first column's first block).</summary>
    public int MinBlockX => _originBlockX + _column0 * _blocksPerPixel;

    /// <summary>World block Z of the canvas's north edge (its first row's first block).</summary>
    public int MinBlockZ => _originBlockZ + _row0 * _blocksPerPixel;

    /// <summary>World block X just past the canvas's east edge.</summary>
    public int MaxBlockX => MinBlockX + _size * _blocksPerPixel;

    /// <summary>World block Z just past the canvas's south edge.</summary>
    public int MaxBlockZ => MinBlockZ + _size * _blocksPerPixel;

    /// <summary>Metres of the model's terrain one block spans horizontally.</summary>
    public float MetresPerBlock => _metresPerBlock;

    /// <summary>The world's sea level, a block Y: the sea's water reaches up to just below it.</summary>
    public int SeaLevelY => _seaLevelY;

    /// <summary>
    /// How far, in pixels, the cover of each river pixel the current source draws reaches around it (see
    /// the class remarks). Reset to <see cref="DefaultCorridorPixels"/> before every source draws; at
    /// most <see cref="MarginPixels"/>.
    /// </summary>
    public int CorridorPixels
    {
        get => _corridorPixels;
        set => _corridorPixels = Math.Clamp(value, 0, MarginPixels);
    }

    /// <summary>Backing field of <see cref="CorridorPixels"/>.</summary>
    private int _corridorPixels = DefaultCorridorPixels;

    /// <summary>The block X at the centre of a column's pixels.</summary>
    /// <param name="column">The column, 0 to <see cref="Size"/> - 1.</param>
    public int BlockXOf(int column) => MinBlockX + column * _blocksPerPixel + _blocksPerPixel / 2;

    /// <summary>The block Z at the centre of a row's pixels.</summary>
    /// <param name="row">The row, 0 to <see cref="Size"/> - 1.</param>
    public int BlockZOf(int row) => MinBlockZ + row * _blocksPerPixel + _blocksPerPixel / 2;

    /// <summary>
    /// Where a world X falls among the columns, continuously: column c spans [c, c + 1), so its
    /// centre is at c + 0.5.
    /// </summary>
    /// <param name="blockX">World block X.</param>
    public double ColumnAt(double blockX) => (blockX - MinBlockX) / _blocksPerPixel;

    /// <summary>Where a world Z falls among the rows, continuously (see <see cref="ColumnAt"/>).</summary>
    /// <param name="blockZ">World block Z.</param>
    public double RowAt(double blockZ) => (blockZ - MinBlockZ) / _blocksPerPixel;

    /// <summary>Whether a pixel is on the canvas.</summary>
    /// <param name="row">Its row.</param>
    /// <param name="column">Its column.</param>
    public bool Contains(int row, int column) => (uint)row < (uint)_size && (uint)column < (uint)_size;

    /// <summary>Whether a box of world blocks reaches the canvas, for skipping rivers that cannot.</summary>
    /// <param name="minX">The box's least X.</param>
    /// <param name="minZ">The box's least Z.</param>
    /// <param name="maxX">The box's greatest X.</param>
    /// <param name="maxZ">The box's greatest Z.</param>
    public bool Overlaps(double minX, double minZ, double maxX, double maxZ) =>
        maxX >= MinBlockX && minX < MaxBlockX && maxZ >= MinBlockZ && minZ < MaxBlockZ;

    // ------------------------------------------------------------------ heights and sizes

    /// <summary>
    /// The model's elevation, in metres above sea level, of ground whose top block is at
    /// <paramref name="blockY"/> in this world, for giving a water level as a block height. Fractions
    /// of a block are interpolated. The sea's surface, on top of block <see cref="SeaLevelY"/> - 1, is 0 m.
    /// </summary>
    /// <param name="blockY">A block height.</param>
    public float ElevationOfBlockY(float blockY) => _elevationOfBlockY(blockY);

    /// <summary>
    /// The Strahler order the model is told for a river this wide: <see cref="MinOrder"/> at
    /// <see cref="MinOrderWidthMetres"/>, one more for every doubling, between <see cref="MinOrder"/> and
    /// <see cref="MaxOrder"/>; 0 for no width.
    /// </summary>
    /// <remarks>
    /// Real rivers roughly double in width with each order (order 4 creeks ~10 m, order 6 ~50 m, order 8
    /// ~200 m, order 10 ~800 m); the model learned sizes from real rivers drawn at their real widths, so
    /// this is how a width reads to it. Approximate, and deliberately simple.
    /// </remarks>
    /// <param name="widthMetres">Bank-to-bank width in the model's metres (blocks x <see cref="MetresPerBlock"/>).</param>
    public static int OrderForWidth(double widthMetres)
    {
        if (!(widthMetres > 0.0)) return 0;
        double order = MinOrder + Math.Log2(widthMetres / MinOrderWidthMetres);
        return Math.Clamp((int)Math.Round(order, MidpointRounding.AwayFromZero), MinOrder, MaxOrder);
    }

    // ------------------------------------------------------------------ painting pixels

    /// <summary>
    /// Marks a pixel as river water whose width the canvas measures from the shape of all the water
    /// drawn (the widest disc that fits in it), for sources that know where water is rather than how
    /// wide each river is.
    /// </summary>
    /// <param name="row">The pixel's row.</param>
    /// <param name="column">The pixel's column.</param>
    /// <param name="levelMetres">The water's surface, metres above sea level, or NaN for none.</param>
    public void PaintWater(int row, int column, float levelMetres = float.NaN)
    {
        if (!TryIndex(row, column, out int k)) return;
        _water[k] = true;
        _anyWater = true;
        Mark(k, levelMetres);
    }

    /// <summary>Draws a pixel of a river of a known width.</summary>
    /// <param name="row">The pixel's row.</param>
    /// <param name="column">The pixel's column.</param>
    /// <param name="widthBlocks">The river's bank-to-bank width, blocks.</param>
    /// <param name="levelMetres">The water's surface, metres above sea level, or NaN for none.</param>
    public void PaintRiver(int row, int column, float widthBlocks, float levelMetres = float.NaN)
    {
        if (!(widthBlocks > 0f) || !TryIndex(row, column, out int k)) return;
        if (widthBlocks > _widthBlocks[k]) _widthBlocks[k] = widthBlocks;
        Mark(k, levelMetres);
    }

    /// <summary>Draws a pixel of a river of a known Strahler order.</summary>
    /// <param name="row">The pixel's row.</param>
    /// <param name="column">The pixel's column.</param>
    /// <param name="order">The order; drawn between <see cref="MinOrder"/> and <see cref="MaxOrder"/>.</param>
    /// <param name="levelMetres">The water's surface, metres above sea level, or NaN for none.</param>
    public void PaintOrder(int row, int column, int order, float levelMetres = float.NaN)
    {
        if (order <= 0 || !TryIndex(row, column, out int k)) return;
        var clamped = (byte)Math.Clamp(order, MinOrder, MaxOrder);
        if (clamped > _order[k]) _order[k] = clamped;
        Mark(k, levelMetres);
    }

    // ------------------------------------------------------------------ drawing courses

    /// <summary>
    /// Draws a straight piece of river from one point to another: every pixel within half the river's
    /// width of the line between them (at least a thin line's worth), with the width, level and order
    /// changing linearly along it.
    /// </summary>
    /// <param name="from">One end.</param>
    /// <param name="to">The other end.</param>
    public void DrawSegment(RiverPoint from, RiverPoint to)
    {
        double ax = ColumnAt(from.X), az = RowAt(from.Z), bx = ColumnAt(to.X), bz = RowAt(to.Z);
        double halfA = from.WidthBlocks / (2.0 * _blocksPerPixel), halfB = to.WidthBlocks / (2.0 * _blocksPerPixel);
        double reach = Math.Max(Math.Max(halfA, halfB), ThinLineRadiusPixels);

        int column0 = Math.Max(0, (int)Math.Floor(Math.Min(ax, bx) - reach));
        int column1 = Math.Min(_size - 1, (int)Math.Ceiling(Math.Max(ax, bx) + reach));
        int row0 = Math.Max(0, (int)Math.Floor(Math.Min(az, bz) - reach));
        int row1 = Math.Min(_size - 1, (int)Math.Ceiling(Math.Max(az, bz) + reach));
        if (column0 > column1 || row0 > row1) return;

        double dx = bx - ax, dz = bz - az, lengthSquared = dx * dx + dz * dz;
        bool levels = float.IsFinite(from.LevelMetres) && float.IsFinite(to.LevelMetres);
        for (int row = row0; row <= row1; row++)
        {
            double pz = row + 0.5;
            for (int column = column0; column <= column1; column++)
            {
                double px = column + 0.5;
                double t = lengthSquared > 0.0 ? Math.Clamp(((px - ax) * dx + (pz - az) * dz) / lengthSquared, 0.0, 1.0) : 0.0;
                double ox = px - (ax + t * dx), oz = pz - (az + t * dz);
                double half = Math.Max(halfA + t * (halfB - halfA), ThinLineRadiusPixels);
                if (ox * ox + oz * oz > half * half) continue;

                float level = levels ? (float)(from.LevelMetres + t * (to.LevelMetres - from.LevelMetres)) : float.NaN;
                int order = OrderAlong(from.Order, to.Order, t);
                if (order > 0) PaintOrder(row, column, order, level);
                else PaintRiver(row, column, (float)(from.WidthBlocks + t * (to.WidthBlocks - from.WidthBlocks)), level);
            }
        }
    }

    /// <summary>
    /// Draws a river along a course: a <see cref="DrawSegment"/> between each point and the next. A
    /// single point is drawn as a round pool of its width.
    /// </summary>
    /// <param name="points">The course, in order.</param>
    public void DrawPath(IReadOnlyList<RiverPoint> points)
    {
        if (points == null || points.Count == 0) return;
        if (points.Count == 1)
        {
            DrawSegment(points[0], points[0]);
            return;
        }

        for (int k = 1; k < points.Count; k++) DrawSegment(points[k - 1], points[k]);
    }

    /// <summary>
    /// The order a segment gives a point a fraction <paramref name="t"/> along it: interpolated when both
    /// ends have one, the one that does when only one does, else 0 (use the width).
    /// </summary>
    private static int OrderAlong(int from, int to, double t)
    {
        if (from > 0 && to > 0) return (int)Math.Round(from + t * (to - from), MidpointRounding.AwayFromZero);
        return Math.Max(from, to);
    }

    // ------------------------------------------------------------------ cover

    /// <summary>
    /// Declares that the drawing knows every river at a pixel: if none is drawn there, there is none
    /// of order <see cref="MinOrder"/> or more.
    /// </summary>
    /// <param name="row">The pixel's row.</param>
    /// <param name="column">The pixel's column.</param>
    public void Cover(int row, int column)
    {
        if (TryIndex(row, column, out int k)) _covered[k] = true;
    }

    /// <summary>Declares that the drawing knows every river in a box of world blocks (see <see cref="Cover(int, int)"/>).</summary>
    /// <param name="minX">The box's least X.</param>
    /// <param name="minZ">The box's least Z.</param>
    /// <param name="maxX">The box's greatest X, exclusive.</param>
    /// <param name="maxZ">The box's greatest Z, exclusive.</param>
    public void CoverBlocks(double minX, double minZ, double maxX, double maxZ)
    {
        int column0 = Math.Max(0, (int)Math.Floor(ColumnAt(minX)));
        int column1 = Math.Min(_size, (int)Math.Ceiling(ColumnAt(maxX)));
        int row0 = Math.Max(0, (int)Math.Floor(RowAt(minZ)));
        int row1 = Math.Min(_size, (int)Math.Ceiling(RowAt(maxZ)));
        for (int row = row0; row < row1; row++)
            Array.Fill(_covered, true, row * _size + column0, Math.Max(0, column1 - column0));
    }

    /// <summary>Declares that the drawing knows every river on the whole canvas (see <see cref="Cover(int, int)"/>).</summary>
    public void CoverAll() => _coverAll = true;

    // ------------------------------------------------------------------ helpers

    /// <summary>A pixel's index in the buffers, or false when it is off the canvas.</summary>
    private bool TryIndex(int row, int column, out int index)
    {
        index = row * _size + column;
        return Contains(row, column);
    }

    /// <summary>Records that the current source drew a river at pixel <paramref name="k"/>, with its level.</summary>
    private void Mark(int k, float levelMetres)
    {
        _paintedBySource[k] = true;
        _sourcePainted = true;
        if (float.IsFinite(levelMetres) && levelMetres < _level[k]) _level[k] = levelMetres;
    }
}

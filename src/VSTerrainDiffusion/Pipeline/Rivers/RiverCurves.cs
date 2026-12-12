using System;
using System.Collections.Generic;
using static VSTerrainDiffusion.Core.IntMath;

namespace VSTerrainDiffusion.Pipeline.Rivers;

/// <summary>
/// The rivers of one routed region as smooth curves, drawn into the control image in place of the
/// routing cells they were found on.
///
/// <b>Why.</b> Routing (<see cref="StreamRouting"/>) moves water from cell to cell of a ~90 m grid
/// in one of eight directions, so a river drawn cell by cell runs in dead straight lines at multiples
/// of 45° and turns in sharp corners, and the control adapter carves exactly that. Here a river's
/// course only gives the <i>vertices</i> of the river, which are shaped so that it can neither run
/// straight nor turn sharply, and the river itself is a chain of cubic Bézier curves through them:
/// <list type="number">
/// <item><b>Chains.</b> The network (cells of the minimum order and up) is split into chains, each
/// running from a head down to where it ends: at the sea, at the grid's edge, or where it joins a
/// larger river. At a confluence the branch draining the most area carries on as the same chain, so
/// a river is one curve through every confluence it passes, and a tributary ends on it.</item>
/// <item><b>Vertices.</b> One per cell of the chain, starting at the cell's centre, then shaped with
/// the chain's two ends held (a tributary's last on the river it joins, as that river was shaped):
/// <list type="bullet">
/// <item><i>smoothed</i>, <see cref="SmoothingPasses"/> times moving each vertex halfway to the
/// middle of its neighbours (a Gaussian of about two cells along the course), which irons out the
/// grid's staircase and rounds its corners;</item>
/// <item><i>meandering</i>, each vertex pushed across the course by up to
/// <see cref="MeanderAmplitude"/> cells by a smooth field fixed in the world (gradient noise on a
/// lattice <see cref="MeanderSpacing"/> cells apart), so no stretch stays straight: a straight
/// course swings from side to side about once a kilometre;</item>
/// <item><i>relaxed</i>, smoothed again around every vertex where the course still bends tighter
/// than <see cref="TightestRadius"/> (by the circle through it and its neighbours) until none does,
/// so a sharp corner is rounded off and a loop too narrow for the radius closes up.</item>
/// </list></item>
/// <item><b>Curves.</b> The vertices are joined by a centripetal Catmull-Rom spline, written as one
/// cubic Bézier curve per pair (Yuksel, Schaefer and Keyser 2011). It passes through every vertex
/// with the same direction on both sides, and between vertices this close together it bends as the
/// vertices do, no tighter.</item>
/// <item><b>Drawing.</b> A curve is drawn with a round brush as wide as a routing cell plus the
/// stroke on each side (<see cref="BrushRadius"/>), as wide as training drew rivers. Each point of it
/// carries the order and water level of the course at the same fraction of the way between its
/// two vertices' cells; where curves overlap, a pixel takes the highest order and the lowest level,
/// as the stroke does on the grid. Levels never rise downstream along the course, so they never rise
/// along a curve either.</item>
/// </list>
/// The shaped river stays within about two cells (~200 m) of its routed course, further only where
/// it rounds a sharp corner, so it stays in the valley it was routed along.
///
/// <b>Agreement between regions.</b> Every region draws only its own pixels, from its own routing.
/// Each step above moves a vertex only by its neighbours along the chain (at most
/// <see cref="SmoothingPasses"/> plus <see cref="RelaxPasses"/> x (<see cref="RelaxReach"/> + 1)
/// cells away, well inside a region's halo) and by where it lies in the world, never by where a
/// chain was cut off, so two regions whose routing agrees around their shared edge draw the same
/// curve on both sides of it.
///
/// Immutable once built, so any number of threads may draw from it.
/// </summary>
public sealed class RiverCurves
{
    /// <summary>
    /// How many times a course is smoothed before it meanders: each pass moves every vertex halfway
    /// to the middle of its neighbours, so 8 passes spread a corner over a Gaussian of 2 cells.
    /// </summary>
    public const int SmoothingPasses = 8;

    /// <summary>
    /// Spacing of the meander field's lattice, routing cells (720 m at 30 m): a straight course swings
    /// to one side and back about once per lattice cell it crosses.
    /// </summary>
    public const double MeanderSpacing = 8.0;

    /// <summary>
    /// How far the meander field pushes a vertex across its course at most, routing cells (~135 m at
    /// 30 m); typically half that. Enough that no river runs straight, little enough that it stays in
    /// its valley.
    /// </summary>
    public const double MeanderAmplitude = 1.5;

    /// <summary>Vertices over which the meander fades out towards a chain's held ends.</summary>
    public const int MeanderTaper = 4;

    /// <summary>
    /// The tightest a river may bend, as a radius in routing cells (225 m at 30 m, about three times
    /// the width a river is drawn).
    /// </summary>
    public const double TightestRadius = 2.5;

    /// <summary>Most relaxing passes over a course; a corner needs a dozen or so, a narrow loop more.</summary>
    public const int RelaxPasses = 128;

    /// <summary>Vertices either side of one that bends too tightly that are relaxed with it.</summary>
    public const int RelaxReach = 2;

    /// <summary>
    /// What the shaping does to a river, for the tile fingerprint: change it with any constant above or
    /// any step of the shaping, so worlds drawn the old way regenerate their tiles.
    /// </summary>
    public const string Identity = "curves(smooth8,meander1.5/8,taper4,radius2.5,relax128x2)";

    /// <summary>Most distance between the points a curve is drawn with, native pixels.</summary>
    private const double SampleSpacing = 0.5;

    /// <summary>Side of the square tiles curves are filed under for drawing, native pixels.</summary>
    private const int TilePixels = 64;

    /// <summary>
    /// One cubic Bézier curve from one vertex of a chain to the next, in native pixels of the world
    /// (rows down, columns across), with the cells of its two vertices.
    /// </summary>
    private readonly struct Segment
    {
        /// <summary>Control points: the two vertices are (Y0, X0) and (Y3, X3).</summary>
        public readonly double Y0, X0, Y1, X1, Y2, X2, Y3, X3;

        /// <summary>
        /// Where its first and last vertex's cells are in <see cref="_order"/> and <see cref="_level"/>:
        /// the course's cells between them lie in between, in order downstream.
        /// </summary>
        public readonly int From, To;

        /// <summary>
        /// Where its chain's first cell, the river's head, is in the same arrays: <c>From - Head</c> cells of the
        /// course lie upstream of the curve.
        /// </summary>
        public readonly int Head;

        /// <summary>A curve and its cells.</summary>
        public Segment(double y0, double x0, double y1, double x1, double y2, double x2, double y3, double x3,
                       int from, int to, int head)
        {
            Y0 = y0; X0 = x0; Y1 = y1; X1 = x1; Y2 = y2; X2 = x2; Y3 = y3; X3 = x3;
            From = from;
            To = to;
            Head = head;
        }

        /// <summary>The point at fraction t of the way along it.</summary>
        public (double Y, double X) At(double t)
        {
            double u = 1 - t;
            double b0 = u * u * u, b1 = 3 * u * u * t, b2 = 3 * u * t * t, b3 = t * t * t;
            return (b0 * Y0 + b1 * Y1 + b2 * Y2 + b3 * Y3, b0 * X0 + b1 * X1 + b2 * X2 + b3 * X3);
        }

        /// <summary>
        /// Its direction at fraction t of the way along it, as a unit vector (rows, columns); (0, 0) for a curve
        /// that is a single point. The spline is smooth through every vertex, so two curves meeting there give the
        /// same direction.
        /// </summary>
        public (double Y, double X) Direction(double t)
        {
            double u = 1 - t;
            double a = u * u, b = 2 * u * t, c = t * t;
            double dy = a * (Y1 - Y0) + b * (Y2 - Y1) + c * (Y3 - Y2);
            double dx = a * (X1 - X0) + b * (X2 - X1) + c * (X3 - X2);
            double length = Math.Sqrt(dy * dy + dx * dx);
            if (length == 0.0)
            {
                // A vertex shared by its two control points: the chord instead
                dy = Y3 - Y0;
                dx = X3 - X0;
                length = Math.Sqrt(dy * dy + dx * dx);
                if (length == 0.0) return (0.0, 0.0);
            }
            return (dy / length, dx / length);
        }

        /// <summary>Its bounding box (the control points' hull holds the curve).</summary>
        public (double Top, double Left, double Bottom, double Right) Bounds =>
            (Math.Min(Math.Min(Y0, Y1), Math.Min(Y2, Y3)), Math.Min(Math.Min(X0, X1), Math.Min(X2, X3)),
             Math.Max(Math.Max(Y0, Y1), Math.Max(Y2, Y3)), Math.Max(Math.Max(X0, X1), Math.Max(X2, X3)));

        /// <summary>The length of its control polygon, which is never shorter than the curve.</summary>
        public double PolygonLength =>
            Math.Sqrt((Y1 - Y0) * (Y1 - Y0) + (X1 - X0) * (X1 - X0)) +
            Math.Sqrt((Y2 - Y1) * (Y2 - Y1) + (X2 - X1) * (X2 - X1)) +
            Math.Sqrt((Y3 - Y2) * (Y3 - Y2) + (X3 - X2) * (X3 - X2));
    }

    /// <summary>Strahler order of each kept chain's cells, chain after chain.</summary>
    private readonly byte[] _order;

    /// <summary>Water level of each kept chain's cells, metres (NaN where none), or null without levels.</summary>
    private readonly float[] _level;

    /// <summary>Area draining through each kept chain's cell, km² (within the routed grid).</summary>
    private readonly float[] _upstreamKm2;

    /// <summary>Every curve that reaches the region's own pixels.</summary>
    private readonly Segment[] _segments;

    /// <summary>
    /// The curves that reach each tile of the region, as indices into <see cref="_segments"/>: tile
    /// t's are <c>_tileSegments[_tileStart[t] .. _tileStart[t + 1])</c>, tiles row by row.
    /// </summary>
    private readonly int[] _tileStart, _tileSegments;

    /// <summary>The region's own pixels: rows [_row0, _row0 + _size), columns [_col0, _col0 + _size).</summary>
    private readonly int _row0, _col0, _size;

    /// <summary>Native pixels per routing cell: the spacing of a course's vertices before they are shaped.</summary>
    private readonly int _cellPixels;

    /// <summary>Tiles per side of the region.</summary>
    private readonly int _tiles;

    /// <summary>Only <see cref="Build"/> makes one.</summary>
    private RiverCurves(byte[] order, float[] level, float[] upstreamKm2, Segment[] segments, int[] tileStart,
                        int[] tileSegments, int cellPixels, int row0, int col0, int size, int tiles,
                        double brushRadius, double sharpestRadius)
    {
        SharpestRadius = sharpestRadius;
        _cellPixels = cellPixels;
        _order = order;
        _level = level;
        _upstreamKm2 = upstreamKm2;
        _segments = segments;
        _tileStart = tileStart;
        _tileSegments = tileSegments;
        _row0 = row0;
        _col0 = col0;
        _size = size;
        _tiles = tiles;
        BrushRadius = brushRadius;
    }

    /// <summary>Radius of the brush curves are drawn with, native pixels.</summary>
    public double BrushRadius { get; }

    /// <summary>How many curves reach the region's own pixels.</summary>
    public int Count => _segments.Length;

    /// <summary>
    /// The tightest bend of any river that reaches the region's own pixels, as a radius in native
    /// pixels (by the circle through each vertex and its neighbours), for checking: at least
    /// <see cref="TightestRadius"/> routing cells unless a course was too short to relax.
    /// </summary>
    public double SharpestRadius { get; }

    /// <summary>
    /// The brush radius that draws a curve as wide as a routing cell plus <paramref name="stroke"/>
    /// pixels on each side: the width of a river drawn on the grid and thickened by the stroke.
    /// </summary>
    /// <param name="f">Native pixels per routing cell.</param>
    /// <param name="stroke">The stroke, pixels.</param>
    public static double BrushRadiusFor(int f, int stroke) => f / 2.0 + stroke;

    /// <summary>
    /// The curves of a routed grid's rivers that reach a region's own pixels (the class summary). Every
    /// river of the grid is shaped, since a tributary ends where the river it joins was shaped to.
    /// </summary>
    /// <param name="routed">The routing of the region and its halo.</param>
    /// <param name="cellLevels">Water level per routing cell (NaN off the rivers), or null to give none.</param>
    /// <param name="minOrder">The smallest Strahler order drawn.</param>
    /// <param name="f">Native pixels per routing cell.</param>
    /// <param name="originRow">The world's native row of the routed grid's first cell.</param>
    /// <param name="originCol">The world's native column of the routed grid's first cell.</param>
    /// <param name="row0">The region's first native row.</param>
    /// <param name="col0">The region's first native column.</param>
    /// <param name="size">The region's side, native pixels.</param>
    /// <param name="brushRadius">The brush, native pixels (<see cref="BrushRadiusFor"/>).</param>
    /// <returns>The region's curves.</returns>
    public static RiverCurves Build(RoutedGrid routed, float[] cellLevels, int minOrder, int f, int originRow,
                                    int originCol, int row0, int col0, int size, double brushRadius)
    {
        var network = new Network(routed, minOrder);
        List<int[]> chains = network.Chains();
        (double[] Y, double[] X)[] courses = ShapeCourses(chains, network, routed.Cols, originRow / f, originCol / f);
        double half = f / 2.0;

        var order = new List<byte>();
        var level = cellLevels != null ? new List<float>() : null;
        var upstream = new List<float>();
        var segments = new List<Segment>();
        double sharpest = double.PositiveInfinity;

        // Within reach of the region's own pixels, brush included.
        double top = row0 - brushRadius, bottom = row0 + size + brushRadius;
        double left = col0 - brushRadius, right = col0 + size + brushRadius;

        for (int c = 0; c < chains.Count; c++)
        {
            int[] chain = chains[c];
            var (courseY, courseX) = courses[c];

            // Vertex positions in native pixels of the world.
            int n = chain.Length;
            var vy = new double[n];
            var vx = new double[n];
            for (int k = 0; k < n; k++)
            {
                vy[k] = originRow + courseY[k] * f + half;
                vx[k] = originCol + courseX[k] * f + half;
            }

            // The chain's curves that reach the region; its cells are stored only if one does.
            int first = order.Count;
            int kept = 0;
            for (int k = 0; k < Math.Max(1, n - 1); k++)
            {
                Segment segment = n == 1
                    ? new Segment(vy[0], vx[0], vy[0], vx[0], vy[0], vx[0], vy[0], vx[0], first, first, first)
                    : CatmullRomSegment(vy, vx, k, first + k, first + k + 1, first);
                var (sTop, sLeft, sBottom, sRight) = segment.Bounds;
                if (sBottom < top || sTop >= bottom || sRight < left || sLeft >= right) continue;
                segments.Add(segment);
                kept++;
            }
            if (kept == 0) continue;

            for (int k = 1; k < n - 1; k++) sharpest = Math.Min(sharpest, f / Curvature(courseY, courseX, k));
            foreach (int cell in chain)
            {
                order.Add(routed.Order[cell]);
                level?.Add(cellLevels[cell]);
                upstream.Add(routed.UpstreamKm2[cell]);
            }
        }

        return File(order.ToArray(), level?.ToArray(), upstream.ToArray(), segments.ToArray(), f, row0, col0, size,
                    brushRadius, sharpest);
    }

    /// <summary>
    /// Draws the curves over the part of native pixels [i0, i0 + h) x [j0, j0 + w) that is the
    /// region's own: each covered pixel takes the highest order and the lowest level drawn on it.
    /// </summary>
    /// <param name="i0">The window's first row.</param>
    /// <param name="j0">The window's first column.</param>
    /// <param name="h">Its rows.</param>
    /// <param name="w">Its columns.</param>
    /// <param name="streams">Orders, row-major, 0 where nothing is drawn yet.</param>
    /// <param name="levels">Levels, row-major, NaN where none is drawn yet; or null to skip them.</param>
    public void Draw(int i0, int j0, int h, int w, byte[] streams, float[] levels)
    {
        int a0 = Math.Max(i0, _row0), a1 = Math.Min(i0 + h, _row0 + _size);
        int b0 = Math.Max(j0, _col0), b1 = Math.Min(j0 + w, _col0 + _size);
        if (a0 >= a1 || b0 >= b1) return;

        // Tile by tile, each clipped to its tile: a pixel is drawn by exactly the curves filed under
        // its tile, which are all that reach it, and a curve under several tiles is not drawn twice.
        for (int ty = (a0 - _row0) / TilePixels; ty <= (a1 - 1 - _row0) / TilePixels; ty++)
        {
            for (int tx = (b0 - _col0) / TilePixels; tx <= (b1 - 1 - _col0) / TilePixels; tx++)
            {
                var clip = new Clip(
                    Math.Max(a0, _row0 + ty * TilePixels), Math.Min(a1, _row0 + (ty + 1) * TilePixels),
                    Math.Max(b0, _col0 + tx * TilePixels), Math.Min(b1, _col0 + (tx + 1) * TilePixels),
                    i0, j0, w);
                int tile = ty * _tiles + tx;
                for (int s = _tileStart[tile]; s < _tileStart[tile + 1]; s++)
                    DrawSegment(_segments[_tileSegments[s]], clip, streams, levels);
            }
        }
    }

    /// <summary>
    /// Straight pieces of every curve of this region with a level whose control points come within the rectangle
    /// [<paramref name="top"/>, <paramref name="bottom"/>] x [<paramref name="left"/>, <paramref name="right"/>]
    /// (native pixels of the world), each carrying, at its two ends, the curve's direction, the course's water
    /// level, the area draining through it and how far down the river from its head it is: what
    /// <see cref="RiverValleys"/> shapes the valleys by. Each curve is cut into <see cref="PiecesPerCurve"/> chords,
    /// which stay within a fiftieth of a pixel of it at the tightest bend. Nothing without levels.
    /// </summary>
    /// <remarks>
    /// A curve belongs to the region its first point lies in. The region keeps the curves that reach into it from
    /// its neighbours too, as their own region drew them, but those are the neighbours' to give: two regions route
    /// a river near their border a little differently, and which of the two versions a tile got would depend on
    /// which regions its rectangle took in. Each curve given once, by one region, every tile shapes the same
    /// valleys.
    /// </remarks>
    /// <param name="top">The rectangle's first row.</param>
    /// <param name="left">Its first column.</param>
    /// <param name="bottom">Its last row.</param>
    /// <param name="right">Its last column.</param>
    /// <param name="pieces">Receives the pieces.</param>
    public void CollectValleyPieces(double top, double left, double bottom, double right, List<ValleyPiece> pieces)
    {
        if (_level == null) return;
        foreach (Segment s in _segments)
        {
            if (s.Y0 < _row0 || s.Y0 >= _row0 + _size || s.X0 < _col0 || s.X0 >= _col0 + _size) continue;
            var (sTop, sLeft, sBottom, sRight) = s.Bounds;
            if (sBottom < top || sTop > bottom || sRight < left || sLeft > right) continue;

            // Down the river from its head: the vertices were one routing cell apart before they were shaped
            int upstreamCells = s.From - s.Head;
            long course = ValleyPiece.CourseKey(FloorDiv(_row0, _size), FloorDiv(_col0, _size), s.Head);
            (double py, double px) = (s.Y0, s.X0);
            (double dy, double dx) = s.Direction(0.0);
            (float level, float area) = CourseAt(s, 0.0);
            float fromHead = upstreamCells * _cellPixels;
            for (int k = 1; k <= PiecesPerCurve; k++)
            {
                double t = (double)k / PiecesPerCurve;
                (double y, double x) = s.At(t);
                (double nextDy, double nextDx) = s.Direction(t);
                (float nextLevel, float nextArea) = CourseAt(s, t);
                float nextFromHead = (float)((upstreamCells + t * (s.To - s.From)) * _cellPixels);
                if (!float.IsNaN(level) && !float.IsNaN(nextLevel))
                {
                    pieces.Add(new ValleyPiece(py, px, y, x, dy, dx, nextDy, nextDx, level, nextLevel, area, nextArea,
                                               fromHead, nextFromHead, course));
                }
                (py, px, dy, dx, level, area, fromHead) = (y, x, nextDy, nextDx, nextLevel, nextArea, nextFromHead);
            }
        }
    }

    /// <summary>Chords each curve is cut into for <see cref="CollectValleyPieces"/>.</summary>
    private const int PiecesPerCurve = 3;

    /// <summary>
    /// The water level and draining area of the course at fraction <paramref name="t"/> of the way along a curve,
    /// as <see cref="DrawSegment"/> reads them: linearly between its two vertices' cells.
    /// </summary>
    private (float Level, float AreaKm2) CourseAt(in Segment s, double t)
    {
        double along = s.From + t * (s.To - s.From);
        int cell = Math.Min((int)along, s.To);
        if (cell >= s.To) return (_level[cell], _upstreamKm2[cell]);
        double f = along - cell;
        return ((float)(_level[cell] + f * (_level[cell + 1] - _level[cell])),
                (float)(_upstreamKm2[cell] + f * (_upstreamKm2[cell + 1] - _upstreamKm2[cell])));
    }

    /// <summary>The pixels one call to <see cref="DrawSegment"/> may write, and where they are in the window.</summary>
    private readonly struct Clip
    {
        /// <summary>Rows [Row0, Row1) and columns [Col0, Col1), native pixels of the world.</summary>
        public readonly int Row0, Row1, Col0, Col1;

        /// <summary>The window's first row and column, and its width.</summary>
        public readonly int WindowRow, WindowCol, WindowWidth;

        /// <summary>A clip rectangle inside a window.</summary>
        public Clip(int row0, int row1, int col0, int col1, int windowRow, int windowCol, int windowWidth)
        {
            Row0 = row0; Row1 = row1; Col0 = col0; Col1 = col1;
            WindowRow = windowRow; WindowCol = windowCol; WindowWidth = windowWidth;
        }
    }

    /// <summary>
    /// Draws one curve: points no more than <see cref="SampleSpacing"/> apart, each stamped with the
    /// round brush and carrying the course's order and level at its place along the curve.
    /// </summary>
    private void DrawSegment(in Segment s, in Clip clip, byte[] streams, float[] levels)
    {
        double r = BrushRadius;
        var (sTop, sLeft, sBottom, sRight) = s.Bounds;
        if (sBottom + r < clip.Row0 || sTop - r >= clip.Row1 || sRight + r < clip.Col0 || sLeft - r >= clip.Col1)
            return;

        int samples = Math.Max(1, (int)Math.Ceiling(s.PolygonLength / SampleSpacing));
        double r2 = r * r;
        for (int k = 0; k <= samples; k++)
        {
            double t = (double)k / samples, u = 1 - t;
            double b0 = u * u * u, b1 = 3 * u * u * t, b2 = 3 * u * t * t, b3 = t * t * t;
            double py = b0 * s.Y0 + b1 * s.Y1 + b2 * s.Y2 + b3 * s.Y3;
            double px = b0 * s.X0 + b1 * s.X1 + b2 * s.X2 + b3 * s.X3;
            if (py + r < clip.Row0 || py - r >= clip.Row1 || px + r < clip.Col0 || px - r >= clip.Col1) continue;

            // The course at the same fraction of the way from the first vertex's cell to the last's.
            double along = s.From + t * (s.To - s.From);
            int cell = Math.Min((int)along, s.To);
            byte order = _order[cell];
            float level = float.NaN;
            if (levels != null && _level != null)
            {
                level = cell < s.To
                    ? (float)(_level[cell] + (along - cell) * (_level[cell + 1] - _level[cell]))
                    : _level[cell];
            }
            bool hasLevel = !float.IsNaN(level);

            // Every pixel whose centre lies within the brush.
            int rowFirst = Math.Max(clip.Row0, (int)Math.Ceiling(py - r - 0.5));
            int rowLast = Math.Min(clip.Row1 - 1, (int)Math.Floor(py + r - 0.5));
            for (int row = rowFirst; row <= rowLast; row++)
            {
                double dy = row + 0.5 - py, reach = r2 - dy * dy;
                if (reach < 0) continue;
                double halfWidth = Math.Sqrt(reach);
                int colFirst = Math.Max(clip.Col0, (int)Math.Ceiling(px - halfWidth - 0.5));
                int colLast = Math.Min(clip.Col1 - 1, (int)Math.Floor(px + halfWidth - 0.5));
                int rowBase = (row - clip.WindowRow) * clip.WindowWidth - clip.WindowCol;
                for (int col = colFirst; col <= colLast; col++)
                {
                    int at = rowBase + col;
                    if (order > streams[at]) streams[at] = order;
                    if (hasLevel && !(levels[at] <= level)) levels[at] = level;     // also where none is drawn (NaN)
                }
            }
        }
    }

    /// <summary>
    /// The shaped course of every chain (<see cref="ShapeCourse"/>), in routing cells of the routed
    /// grid: one point per cell of the chain. A chain that ends on a larger river ends on that river's
    /// shaped point, so the receiving river is shaped first.
    /// </summary>
    /// <param name="chains">The network's chains (<see cref="Network.Chains"/>).</param>
    /// <param name="network">The network.</param>
    /// <param name="cols">Columns of the routed grid.</param>
    /// <param name="worldRow">The world's routing-cell row of the routed grid's first row.</param>
    /// <param name="worldCol">The world's routing-cell column of its first column.</param>
    /// <returns>Each chain's points' rows and columns.</returns>
    private static (double[] Y, double[] X)[] ShapeCourses(List<int[]> chains, Network network, int cols, int worldRow,
                                                          int worldCol)
    {
        // The chain carrying each network cell on, and where along it: every cell of a chain but
        // the last of one that ends on a larger river, whose last cell is that river's.
        int count = chains.Count;
        var owner = new Dictionary<int, (int Chain, int Index)>();
        var endsOnRiver = new bool[count];
        for (int c = 0; c < count; c++)
        {
            int[] chain = chains[c];
            int m = chain.Length - 1;
            endsOnRiver[c] = m >= 1 && !network.ContinuesInto(chain[m - 1], chain[m]);
            for (int k = 0; k <= (endsOnRiver[c] ? m - 1 : m); k++) owner[chain[k]] = (c, k);
        }

        // Receivers before their tributaries: by how many rivers lie between a chain and its outlet.
        var receiver = new int[count];
        for (int c = 0; c < count; c++) receiver[c] = endsOnRiver[c] ? owner[chains[c][^1]].Chain : -1;
        var depth = new int[count];
        Array.Fill(depth, -1);
        var path = new Stack<int>();
        for (int c = 0; c < count; c++)
        {
            int d = c;
            while (depth[d] < 0 && receiver[d] >= 0)
            {
                path.Push(d);
                d = receiver[d];
            }
            if (depth[d] < 0) depth[d] = 0;
            while (path.Count > 0)
            {
                int next = path.Pop();
                depth[next] = depth[receiver[next]] + 1;
            }
        }
        var order = new int[count];
        for (int c = 0; c < count; c++) order[c] = c;
        Array.Sort(order, (a, b) => depth[a] != depth[b] ? depth[a].CompareTo(depth[b]) : a.CompareTo(b));

        var courses = new (double[] Y, double[] X)[count];
        foreach (int c in order)
        {
            int[] chain = chains[c];
            int m = chain.Length - 1;
            var y = new double[m + 1];
            var x = new double[m + 1];
            for (int k = 0; k <= m; k++)
            {
                y[k] = chain[k] / cols;
                x[k] = chain[k] % cols;
            }
            if (endsOnRiver[c])
            {
                var (river, at) = owner[chain[m]];
                y[m] = courses[river].Y[at];
                x[m] = courses[river].X[at];
            }
            ShapeCourse(y, x, worldRow, worldCol);
            courses[c] = (y, x);
        }
        return courses;
    }

    /// <summary>
    /// Shapes one chain's course in place, its two ends held: smoothed (<see cref="SmoothingPasses"/>),
    /// set meandering (<see cref="MeanderAmplitude"/>), then relaxed wherever it still bends tighter
    /// than <see cref="TightestRadius"/>. Every step moves a point only by its neighbours along the
    /// chain and where it lies in the world, so the result near a point depends only on the course
    /// within a bounded distance of it.
    /// </summary>
    /// <param name="y">The course's rows, routing cells of the routed grid, one point per cell.</param>
    /// <param name="x">Its columns.</param>
    /// <param name="worldRow">The world's routing-cell row of the routed grid's first row.</param>
    /// <param name="worldCol">The world's routing-cell column of its first column.</param>
    private static void ShapeCourse(double[] y, double[] x, int worldRow, int worldCol)
    {
        int m = y.Length - 1;
        if (m < 2) return;
        var nextY = new double[m + 1];
        var nextX = new double[m + 1];

        // Smoothing: each point moves halfway to the middle of its neighbours, all at once.
        for (int pass = 0; pass < SmoothingPasses; pass++)
        {
            for (int k = 1; k < m; k++)
            {
                nextY[k] = 0.5 * y[k] + 0.25 * (y[k - 1] + y[k + 1]);
                nextX[k] = 0.5 * x[k] + 0.25 * (x[k - 1] + x[k + 1]);
            }
            Array.Copy(nextY, 1, y, 1, m - 1);
            Array.Copy(nextX, 1, x, 1, m - 1);
        }

        // Meander: each point set across the course by the world's meander field, fading out
        // towards the held ends so the course still meets them as it arrives.
        for (int k = 1; k < m; k++)
        {
            double ty = y[k + 1] - y[k - 1], tx = x[k + 1] - x[k - 1], length = Math.Sqrt(ty * ty + tx * tx);
            nextY[k] = y[k];
            nextX[k] = x[k];
            if (length < 1e-9) continue;
            double fade = Smootherstep(Math.Min(k, m - k) / (double)MeanderTaper);
            double offset = MeanderAmplitude * fade * MeanderField(worldRow + y[k], worldCol + x[k]);
            nextY[k] += offset * -tx / length;
            nextX[k] += offset * ty / length;
        }
        Array.Copy(nextY, 1, y, 1, m - 1);
        Array.Copy(nextX, 1, x, 1, m - 1);

        // Relaxing: smoothing again, but only around points that still bend too tightly, until none
        // does. A sharp corner is rounded off; a loop narrower than the tightest turn closes up.
        double tightest = 1.0 / TightestRadius;
        var moves = new bool[m + 1];
        for (int pass = 0; pass < RelaxPasses; pass++)
        {
            Array.Clear(moves);
            bool any = false;
            for (int k = 1; k < m; k++)
            {
                if (Curvature(y, x, k) <= tightest) continue;
                any = true;
                for (int j = Math.Max(1, k - RelaxReach); j <= Math.Min(m - 1, k + RelaxReach); j++) moves[j] = true;
            }
            if (!any) break;
            for (int k = 1; k < m; k++)
            {
                nextY[k] = moves[k] ? 0.5 * y[k] + 0.25 * (y[k - 1] + y[k + 1]) : y[k];
                nextX[k] = moves[k] ? 0.5 * x[k] + 0.25 * (x[k - 1] + x[k + 1]) : x[k];
            }
            Array.Copy(nextY, 1, y, 1, m - 1);
            Array.Copy(nextX, 1, x, 1, m - 1);
        }
    }

    /// <summary>
    /// The curvature at point k of a polyline, 1 / routing cells: that of the circle through it and its
    /// two neighbours (Menger). Infinite where two of the three points meet, so they are moved apart.
    /// </summary>
    private static double Curvature(double[] y, double[] x, int k)
    {
        double ay = y[k] - y[k - 1], ax = x[k] - x[k - 1];
        double by = y[k + 1] - y[k], bx = x[k + 1] - x[k];
        double cy = y[k + 1] - y[k - 1], cx = x[k + 1] - x[k - 1];
        double sides = Math.Sqrt((ay * ay + ax * ax) * (by * by + bx * bx) * (cy * cy + cx * cx));
        return sides < 1e-12 ? double.PositiveInfinity : 2.0 * Math.Abs(ay * bx - ax * by) / sides;
    }

    /// <summary>
    /// The world's meander field at a routing-cell position: gradient noise (Perlin's, with his
    /// quintic fade, so it bends smoothly) on a lattice <see cref="MeanderSpacing"/> cells apart,
    /// scaled to about -1 to 1. A course crossing it is pushed to one side, then the other, about
    /// once per lattice cell, and every region sees the same field.
    /// </summary>
    private static double MeanderField(double row, double col)
    {
        double u = row / MeanderSpacing, v = col / MeanderSpacing;
        int i = (int)Math.Floor(u), j = (int)Math.Floor(v);
        double fu = u - i, fv = v - j, a = Fade(fu), b = Fade(fv);
        double n00 = Gradient(i, j, fu, fv), n01 = Gradient(i, j + 1, fu, fv - 1);
        double n10 = Gradient(i + 1, j, fu - 1, fv), n11 = Gradient(i + 1, j + 1, fu - 1, fv - 1);
        double top = n00 + b * (n01 - n00), bottom = n10 + b * (n11 - n10);
        return Math.Sqrt(2.0) * (top + a * (bottom - top));
    }

    /// <summary>A lattice point's unit gradient, from a hash of the point, dotted with the offset (du, dv) from it.</summary>
    private static double Gradient(int i, int j, double du, double dv)
    {
        uint h = unchecked((uint)i * 0x9E3779B1u ^ (uint)j * 0x85EBCA77u ^ 0x27D4EB2Fu);
        h ^= h >> 16;
        h = unchecked(h * 0x7FEB352Du);
        h ^= h >> 15;
        h = unchecked(h * 0x846CA68Bu);
        h ^= h >> 16;
        double angle = h * (2.0 * Math.PI / 4294967296.0);
        return Math.Cos(angle) * du + Math.Sin(angle) * dv;
    }

    /// <summary>Perlin's quintic fade, 6t^5 - 15t^4 + 10t^3: flat at both ends to the second derivative.</summary>
    private static double Fade(double t) => t * t * t * (t * (t * 6 - 15) + 10);

    /// <summary>The quintic fade of t clamped to [0, 1]: 0 at 0, 1 from 1 on.</summary>
    private static double Smootherstep(double t) => Fade(Math.Clamp(t, 0.0, 1.0));

    /// <summary>
    /// The cubic Bézier curve of a centripetal Catmull-Rom spline from vertex <paramref name="v"/> to
    /// the next: its inner control points set the direction at each end from the vertices either
    /// side, so neighbouring curves leave a vertex the way they arrive. Past a chain's end the vertex
    /// before (or after) it is mirrored through it, so the curve ends heading along its last stretch.
    /// </summary>
    /// <param name="y">The chain's vertices' rows, native pixels.</param>
    /// <param name="x">Their columns.</param>
    /// <param name="v">The curve's first vertex.</param>
    /// <param name="from">Where its first vertex's cell is stored.</param>
    /// <param name="to">Where its last vertex's cell is stored.</param>
    /// <param name="head">Where its chain's first cell, the river's head, is stored.</param>
    private static Segment CatmullRomSegment(double[] y, double[] x, int v, int from, int to, int head)
    {
        int last = y.Length - 1;
        double y1 = y[v], x1 = x[v], y2 = y[v + 1], x2 = x[v + 1];
        double y0 = v > 0 ? y[v - 1] : 2 * y1 - y2, x0 = v > 0 ? x[v - 1] : 2 * x1 - x2;
        double y3 = v + 2 <= last ? y[v + 2] : 2 * y2 - y1, x3 = v + 2 <= last ? x[v + 2] : 2 * x2 - x1;

        // Centripetal: each knot interval is the square root of the distance between its vertices.
        double d1 = Math.Sqrt(Math.Sqrt((y1 - y0) * (y1 - y0) + (x1 - x0) * (x1 - x0)));
        double d2 = Math.Sqrt(Math.Sqrt((y2 - y1) * (y2 - y1) + (x2 - x1) * (x2 - x1)));
        double d3 = Math.Sqrt(Math.Sqrt((y3 - y2) * (y3 - y2) + (x3 - x2) * (x3 - x2)));

        double a = 2 * d1 * d1 + 3 * d1 * d2 + d2 * d2, aScale = 3 * d1 * (d1 + d2);
        double c = 2 * d3 * d3 + 3 * d3 * d2 + d2 * d2, cScale = 3 * d3 * (d3 + d2);
        double cy1 = (d1 * d1 * y2 - d2 * d2 * y0 + a * y1) / aScale;
        double cx1 = (d1 * d1 * x2 - d2 * d2 * x0 + a * x1) / aScale;
        double cy2 = (d3 * d3 * y1 - d2 * d2 * y3 + c * y2) / cScale;
        double cx2 = (d3 * d3 * x1 - d2 * d2 * x3 + c * x2) / cScale;
        return new Segment(y1, x1, cy1, cx1, cy2, cx2, y2, x2, from, to, head);
    }

    /// <summary>Files each curve under every tile of the region its brush reaches.</summary>
    private static RiverCurves File(byte[] order, float[] level, float[] upstreamKm2, Segment[] segments,
                                    int cellPixels, int row0, int col0, int size, double brushRadius,
                                    double sharpestRadius)
    {
        int tiles = (size + TilePixels - 1) / TilePixels;
        var ranges = new (int Top, int Bottom, int Left, int Right)[segments.Length];
        var count = new int[tiles * tiles + 1];
        for (int s = 0; s < segments.Length; s++)
        {
            var (top, left, bottom, right) = segments[s].Bounds;
            int t0 = TileOf(top - brushRadius - 0.5, row0, tiles), t1 = TileOf(bottom + brushRadius - 0.5, row0, tiles);
            int l0 = TileOf(left - brushRadius - 0.5, col0, tiles), l1 = TileOf(right + brushRadius - 0.5, col0, tiles);
            ranges[s] = (t0, t1, l0, l1);
            for (int ty = t0; ty <= t1; ty++)
                for (int tx = l0; tx <= l1; tx++) count[ty * tiles + tx + 1]++;
        }

        for (int t = 0; t < tiles * tiles; t++) count[t + 1] += count[t];
        var tileSegments = new int[count[tiles * tiles]];
        var next = (int[])count.Clone();
        for (int s = 0; s < segments.Length; s++)
        {
            var (t0, t1, l0, l1) = ranges[s];
            for (int ty = t0; ty <= t1; ty++)
                for (int tx = l0; tx <= l1; tx++) tileSegments[next[ty * tiles + tx]++] = s;
        }
        return new RiverCurves(order, level, upstreamKm2, segments, count, tileSegments, cellPixels, row0, col0, size,
                               tiles, brushRadius, sharpestRadius);
    }

    /// <summary>The tile holding a coordinate, clamped to the region's.</summary>
    private static int TileOf(double coordinate, int origin, int tiles) =>
        Math.Clamp((int)Math.Floor((coordinate - origin) / TilePixels), 0, tiles - 1);

    /// <summary>
    /// The river network of a routed grid: the cells of the minimum order and up, each with the one it
    /// drains to and the branch that carries on through it.
    /// </summary>
    private sealed class Network
    {
        /// <summary>Strahler order of each cell of the routed grid.</summary>
        private readonly byte[] _order;

        /// <summary>The smallest Strahler order in the network.</summary>
        private readonly int _minOrder;

        /// <summary>The network cell each network cell drains to, or -1 where it leaves the network.</summary>
        private readonly int[] _down;

        /// <summary>How many network cells drain into each cell.</summary>
        private readonly byte[] _tributaries;

        /// <summary>
        /// For each cell, the network cell draining into it from the most area (the first such, by
        /// cell index, of several equal), which carries on through it as the same river; -1 with none.
        /// </summary>
        private readonly int[] _main;

        /// <summary>The network of a routed grid.</summary>
        /// <param name="routed">The routing.</param>
        /// <param name="minOrder">The smallest Strahler order in the network.</param>
        public Network(RoutedGrid routed, int minOrder)
        {
            _order = routed.Order;
            _minOrder = minOrder;
            int cols = routed.Cols, n = routed.Rows * cols;
            _down = new int[n];
            _tributaries = new byte[n];
            _main = new int[n];
            Array.Fill(_main, -1);

            for (int cell = 0; cell < n; cell++)
            {
                _down[cell] = -1;
                int direction = routed.Downstream[cell];
                if (routed.Order[cell] < minOrder || direction < 0) continue;
                int next = cell + StreamRouting.RowStep[direction] * cols + StreamRouting.ColStep[direction];
                // Orders never fall downstream, so only an outlet (order 0) ends the network here.
                if (routed.Order[next] < minOrder) continue;
                _down[cell] = next;
                if (_tributaries[next] < byte.MaxValue) _tributaries[next]++;
                int main = _main[next];
                if (main < 0 || routed.UpstreamKm2[cell] > routed.UpstreamKm2[main]) _main[next] = cell;
            }
        }

        /// <summary>
        /// Whether the river in network cell <paramref name="from"/> carries on through
        /// <paramref name="cell"/>, the next one down: whether it is the branch draining the most area into it.
        /// </summary>
        public bool ContinuesInto(int from, int cell) => _main[cell] == from;

        /// <summary>
        /// Every chain, as cells in order downstream: one from each head (a network cell nothing in the
        /// network drains into), carrying on through each confluence it is the main branch of and
        /// ending on the first it is not, or where the network ends.
        /// </summary>
        public List<int[]> Chains()
        {
            var chains = new List<int[]>();
            var chain = new List<int>();
            for (int head = 0; head < _down.Length; head++)
            {
                if (_order[head] < _minOrder || _tributaries[head] != 0) continue;
                chain.Clear();
                int cell = head;
                chain.Add(cell);
                while (_down[cell] >= 0)
                {
                    int next = _down[cell];
                    chain.Add(next);
                    if (_main[next] != cell) break;     // a tributary ends on the river it joins
                    cell = next;
                }
                chains.Add(chain.ToArray());
            }
            return chains;
        }
    }
}

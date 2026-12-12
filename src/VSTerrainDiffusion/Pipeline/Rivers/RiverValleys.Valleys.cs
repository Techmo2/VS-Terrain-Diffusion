using System;
using System.Collections.Generic;

namespace VSTerrainDiffusion.Pipeline.Rivers;

public sealed partial class RiverValleys
{
    /// <summary>How far above its envelope a valley's bound on fills is lifted where the valley has faded out, metres.</summary>
    private const double FadedLiftMetres = 1000.0;

    /// <summary>
    /// The valleys of one <see cref="Carve"/> call: the river pieces as arrays (positions in native pixels, heights
    /// and widths in metres), their floors once laid (<see cref="LayFloors"/>), and the cross-section a point takes
    /// from them (see the class remarks).
    /// </summary>
    private sealed class Valleys
    {
        /// <summary>Each piece's start, its run to its end, and the run's squared length, native pixels.</summary>
        private readonly double[] _y0, _x0, _dy, _dx, _length2;

        /// <summary>The curve's direction at each end (a unit vector, or zero), for where the floor's edges lie.</summary>
        private readonly double[] _dirY0, _dirX0, _dirY1, _dirX1;

        /// <summary>The river's water level at each end, metres.</summary>
        private readonly double[] _level0, _level1;

        /// <summary>The river's width at each end as the game draws it, metres.</summary>
        private readonly double[] _width0, _width1;

        /// <summary>How far down the river from its head each end lies, metres.</summary>
        private readonly double[] _fromHead0, _fromHead1;

        /// <summary>The floor's height at each end (<see cref="LayFloors"/>), metres.</summary>
        private readonly double[] _floor0, _floor1;

        /// <summary>
        /// How far the model's ground at the floor's left and right edges stands above the floor at each end, metres:
        /// the cut the floor needed there. Left is the side the curve's normal (dx, −dy) points to.
        /// </summary>
        private readonly double[] _cutLeft0, _cutLeft1, _cutRight0, _cutRight1;

        /// <summary>The furthest from a piece's centreline it shapes anything, native pixels (after <see cref="LayFloors"/>).</summary>
        private readonly double[] _reach;

        /// <summary>Each piece's lower floor height and its broadest footslope, for bounding its envelope from below.</summary>
        private readonly double[] _lowestFloor, _broadestFootslope;

        /// <summary>Each piece's floor half-width at its wider end, native pixels.</summary>
        private readonly double[] _widestHalf;

        /// <summary>Metres per native pixel.</summary>
        private readonly double _metres;

        /// <summary>tan of <see cref="WallDegrees"/>, <see cref="SteepestWallDegrees"/> and <see cref="BankDegrees"/>.</summary>
        private readonly double _tanWall, _tanSteepest, _tanBank;

        /// <summary>How far beyond a floor its envelope bounds fills, native pixels.</summary>
        private readonly double _envelopeReach;

        /// <summary>Reads the pieces; their floors are laid by <see cref="LayFloors"/>.</summary>
        public Valleys(List<ValleyPiece> pieces, RiverValleys valleys)
        {
            int n = pieces.Count;
            _y0 = new double[n]; _x0 = new double[n]; _dy = new double[n]; _dx = new double[n];
            _length2 = new double[n];
            _dirY0 = new double[n]; _dirX0 = new double[n]; _dirY1 = new double[n]; _dirX1 = new double[n];
            _level0 = new double[n]; _level1 = new double[n]; _width0 = new double[n]; _width1 = new double[n];
            _fromHead0 = new double[n]; _fromHead1 = new double[n]; _floor0 = new double[n]; _floor1 = new double[n];
            _cutLeft0 = new double[n]; _cutLeft1 = new double[n]; _cutRight0 = new double[n]; _cutRight1 = new double[n];
            _reach = new double[n]; _lowestFloor = new double[n]; _broadestFootslope = new double[n];
            _widestHalf = new double[n];
            _metres = valleys._metresPerPixel;
            _tanWall = Math.Tan(WallDegrees * Math.PI / 180.0);
            _tanSteepest = Math.Tan(SteepestWallDegrees * Math.PI / 180.0);
            _tanBank = Math.Tan(BankDegrees * Math.PI / 180.0);
            _envelopeReach = EnvelopeReachMetres / _metres;

            for (int i = 0; i < n; i++)
            {
                ValleyPiece p = pieces[i];
                _y0[i] = p.Y0;
                _x0[i] = p.X0;
                _dy[i] = p.Y1 - p.Y0;
                _dx[i] = p.X1 - p.X0;
                _length2[i] = _dy[i] * _dy[i] + _dx[i] * _dx[i];
                (_dirY0[i], _dirX0[i], _dirY1[i], _dirX1[i]) = (p.DirY0, p.DirX0, p.DirY1, p.DirX1);
                (_level0[i], _level1[i]) = (p.Level0, p.Level1);
                _width0[i] = valleys._riverWidthMetres(p.Area0);
                _width1[i] = valleys._riverWidthMetres(p.Area1);
                (_fromHead0[i], _fromHead1[i]) = (p.FromHead0 * _metres, p.FromHead1 * _metres);
                double wider = Math.Max(_width0[i], _width1[i]);
                _widestHalf[i] = HalfFloor(wider);
                _broadestFootslope[i] = Footslope(wider);
            }
        }

        /// <summary>
        /// The window of native pixels the floors are read from (<see cref="LayFloors"/>): rows [i0, i1) and columns
        /// [j0, j1), holding every place read and the pixels around it.
        /// </summary>
        public (int I0, int J0, int I1, int J1) FloorWindow()
        {
            double top = double.PositiveInfinity, left = double.PositiveInfinity;
            double bottom = double.NegativeInfinity, right = double.NegativeInfinity;
            for (int i = 0; i < _y0.Length; i++)
            {
                for (int end = 0; end <= 1; end++)
                {
                    double width = end == 0 ? _width0[i] : _width1[i];
                    double y = _y0[i] + end * _dy[i], x = _x0[i] + end * _dx[i];
                    double extent = AlongSamples / 2 * AlongStep(width) + HalfFloor(width);
                    top = Math.Min(top, y - extent);
                    bottom = Math.Max(bottom, y + extent);
                    left = Math.Min(left, x - extent);
                    right = Math.Max(right, x + extent);
                }
            }
            // A point reads the pixel centres either side of it; one more each side for rounding
            int i0 = (int)Math.Floor(top - 0.5) - 1, j0 = (int)Math.Floor(left - 0.5) - 1;
            int i1 = (int)Math.Floor(bottom - 0.5) + 3, j1 = (int)Math.Floor(right - 0.5) + 3;
            return (i0, j0, i1, j1);
        }

        /// <summary>
        /// Lays every piece's floor at both its ends from the model's heights (the class remarks): the lower of the
        /// river's level (plus the rise) and the floor's lower edge, its two edges' heights averaged along the course.
        /// Two pieces meeting read the same places at their shared end, so they lay the same floor there.
        /// </summary>
        public void LayFloors(NativeHeights heights)
        {
            for (int i = 0; i < _y0.Length; i++)
            {
                (_floor0[i], _cutLeft0[i], _cutRight0[i]) =
                    Floor(heights, _y0[i], _x0[i], _dirY0[i], _dirX0[i], _level0[i], _width0[i]);
                (_floor1[i], _cutLeft1[i], _cutRight1[i]) =
                    Floor(heights, _y0[i] + _dy[i], _x0[i] + _dx[i], _dirY1[i], _dirX1[i], _level1[i], _width1[i]);
                _lowestFloor[i] = Math.Min(_floor0[i], _floor1[i]);

                // As far out as the walls let the land down, at the deeper end and side
                double deepest = Math.Max(Math.Max(_cutLeft0[i], _cutRight0[i]), Math.Max(_cutLeft1[i], _cutRight1[i]));
                _reach[i] = _widestHalf[i] + LoweringReach(deepest, _broadestFootslope[i]) / _metres;
            }
        }

        /// <summary>The floor at one end of a piece, and the cut it needed at its left and right edges.</summary>
        private (double Floor, double CutLeft, double CutRight) Floor(NativeHeights heights, double y, double x,
                                                                      double dirY, double dirX, double level,
                                                                      double width)
        {
            double half = HalfFloor(width), step = AlongStep(width);
            double normalY = dirX, normalX = -dirY;
            double left = 0.0, right = 0.0, weights = 0.0;
            int side = AlongSamples / 2;
            for (int k = -side; k <= side; k++)
            {
                double weight = side + 1 - Math.Abs(k);           // triangular, heaviest in the middle
                double ay = y + k * step * dirY, ax = x + k * step * dirX;
                left += weight * heights.At(ay + half * normalY, ax + half * normalX);
                right += weight * heights.At(ay - half * normalY, ax - half * normalX);
                weights += weight;
            }
            left /= weights;
            right /= weights;
            double floor = Math.Min(Math.Max(level, 0.0) + FloorRiseMetres, Math.Min(left, right));
            floor = Math.Max(floor, FloorRiseMetres);                  // no floor below the sea
            return (floor, Math.Max(0.0, left - floor), Math.Max(0.0, right - floor));
        }

        /// <summary>The pieces that can cut or raise some point within <paramref name="halfDiagonal"/> of (cy, cx).</summary>
        public void Near(double cy, double cx, double halfDiagonal, List<int> near)
        {
            near.Clear();
            for (int i = 0; i < _y0.Length; i++)
            {
                if (Distance(i, cy, cx) - halfDiagonal < _reach[i]) near.Add(i);
            }
        }

        /// <summary>
        /// How deep the deepest valley cuts a point (y, x) whose ground stands at <paramref name="ground"/>, and the
        /// highest any would raise it to (a floor or a bank above the ground, as faded; −∞ for none), metres.
        /// </summary>
        public (double Cut, double RaiseTo) CutAndRaise(double y, double x, double ground, List<int> near)
        {
            double deepest = 0.0, raiseTo = double.NegativeInfinity;
            foreach (int i in near)
            {
                Project(i, y, x, out double tu, out double t, out double d, out double side);
                if (tu <= -1.0 || d >= _reach[i]) continue;
                double fade = Fade(i, tu, t);
                if (fade <= 0.0) continue;

                double floor = _floor0[i] + t * (_floor1[i] - _floor0[i]);
                double width = _width0[i] + t * (_width1[i] - _width0[i]);
                double half = HalfFloor(width);
                double cut, target;
                if (d <= half)
                {
                    // The floor: cut down to it, or filled up to it. Only ground below the floor is filled: ground
                    // above it is cut, and a target between the two (a faded floor's) would raise what another
                    // valley cut back towards where it stood
                    double share = d / half, floorHere = floor + CrownMetres * share * share;
                    cut = Math.Max(0.0, ground - floorHere);
                    target = floorHere > ground ? floorHere : double.NegativeInfinity;
                }
                else
                {
                    // The walls: the edge's cut let out (or more, to bring the ground under the steepest walls,
                    // let out the same way), but never below the hyperbola
                    double s = (d - half) * _metres, b = Footslope(width);
                    double cutLeft = _cutLeft0[i] + t * (_cutLeft1[i] - _cutLeft0[i]);
                    double cutRight = _cutRight0[i] + t * (_cutRight1[i] - _cutRight0[i]);
                    double edgeCut = cutRight + (cutLeft - cutRight) * 0.5 * (1.0 + side);
                    double taper = 1.0 - Smoothstep(s / LoweringReach(edgeCut, b));
                    double toWall = ground - floor - CrownMetres - Wall(s, b * _tanWall, b);
                    double toSteepest = ground - floor - CrownMetres - Wall(s, b * _tanSteepest, b);
                    cut = Math.Max(0.0, Math.Min(toWall, Math.Max(edgeCut, toSteepest) * taper));

                    // A bank where the ground drops away from the floor too steeply, let out the same way
                    double bank = floor + CrownMetres - s * _tanBank;
                    target = bank > ground ? ground + (bank - ground) * taper : double.NegativeInfinity;
                }

                deepest = Math.Max(deepest, fade * cut);
                if (target > double.NegativeInfinity) raiseTo = Math.Max(raiseTo, ground + fade * (target - ground));
            }
            return (deepest, raiseTo);
        }

        /// <summary>
        /// The pieces whose envelope can bound a raise to <paramref name="highest"/> metres at some point within
        /// <paramref name="halfDiagonal"/> of (cy, cx): within reach, and with an envelope that can stand lower.
        /// </summary>
        public void Envelopes(double cy, double cx, double halfDiagonal, double highest, List<int> envelopes)
        {
            envelopes.Clear();
            for (int i = 0; i < _y0.Length; i++)
            {
                double beyond = Math.Max(0.0, Distance(i, cy, cx) - halfDiagonal - _widestHalf[i]);
                if (beyond >= _envelopeReach) continue;
                double b = _broadestFootslope[i];                        // the hyperbola is lowest at the broadest
                if (_lowestFloor[i] + Wall(beyond * _metres, b * _tanWall, b) < highest) envelopes.Add(i);
            }
        }

        /// <summary>
        /// The lowest of the valley envelopes (floor and hyperbola) at (y, x), metres: what no fill may rise above;
        /// +∞ where none reaches. A valley fading out (at its head, or upstream of a piece) bounds less and less.
        /// </summary>
        public double LowestEnvelope(double y, double x, List<int> envelopes)
        {
            double lowest = double.PositiveInfinity;
            foreach (int i in envelopes)
            {
                Project(i, y, x, out double tu, out double t, out double d, out _);
                if (tu <= -1.0) continue;
                double width = _width0[i] + t * (_width1[i] - _width0[i]);
                double half = HalfFloor(width), beyond = Math.Max(0.0, d - half);
                if (beyond >= _envelopeReach) continue;

                double share = Math.Min(d, half) / half, b = Footslope(width);
                double envelope = _floor0[i] + t * (_floor1[i] - _floor0[i]) + CrownMetres * share * share
                                  + Wall(beyond * _metres, b * _tanWall, b)
                                  + (1.0 - Fade(i, tu, t)) * FadedLiftMetres;
                lowest = Math.Min(lowest, envelope);
            }
            return lowest;
        }

        /// <summary>
        /// How fully piece i shapes a point: faded in over <see cref="HeadFadeMetres"/> from its river's head, and
        /// over its own length upstream of its start (<paramref name="tu"/> from −1 to 0).
        /// </summary>
        private double Fade(int i, double tu, double t)
        {
            double fromHead = _fromHead0[i] + t * (_fromHead1[i] - _fromHead0[i]);
            return Smoothstep(fromHead / HeadFadeMetres) * Smoothstep(tu + 1.0);
        }

        /// <summary>
        /// Where (y, x) lies from piece i: tu, the fraction of the way along it of its foot on the piece's line
        /// (unclamped), t, the same clamped to the piece, d, its distance from the piece, native pixels, and side,
        /// +1 square to the river's left (the normal (dx, −dy) of the curve's direction) to −1 square to its right.
        /// </summary>
        /// <remarks>
        /// The side is taken against the curve's direction at the foot, between the directions at the piece's ends,
        /// not against the piece itself: beyond a piece's end, where a point's foot is the end it shares with the next
        /// piece, both pieces then find the same side, so nothing taken from it (the walls' cuts) breaks along the rays
        /// from the shared end.
        /// </remarks>
        private void Project(int i, double y, double x, out double tu, out double t, out double d, out double side)
        {
            double py = y - _y0[i], px = x - _x0[i];
            tu = _length2[i] > 0.0 ? (py * _dy[i] + px * _dx[i]) / _length2[i] : 0.0;
            t = Math.Clamp(tu, 0.0, 1.0);
            double ey = py - t * _dy[i], ex = px - t * _dx[i];
            d = Math.Sqrt(ey * ey + ex * ex);
            double dirY = _dirY0[i] + t * (_dirY1[i] - _dirY0[i]), dirX = _dirX0[i] + t * (_dirX1[i] - _dirX0[i]);
            double dirLength = Math.Sqrt(dirY * dirY + dirX * dirX);
            side = d > 0.0 && dirLength > 0.0 ? Math.Clamp((ey * dirX - ex * dirY) / (dirLength * d), -1.0, 1.0) : 0.0;
        }

        /// <summary>Distance from (y, x) to piece i, native pixels.</summary>
        private double Distance(int i, double y, double x)
        {
            Project(i, y, x, out _, out _, out double d, out _);
            return d;
        }

        /// <summary>A floor's half-width for a river this wide (metres), native pixels.</summary>
        private double HalfFloor(double width) => 0.5 * FloorRiverWidths * width / _metres;

        /// <summary>The spacing of the places a floor's edges are read along the course, native pixels.</summary>
        private double AlongStep(double width) =>
            Math.Clamp(0.5 * FloorRiverWidths * width, MinAlongStepMetres, MaxAlongStepMetres) / _metres;

        /// <summary>The footslope (the hyperbola's B) of a river this wide, metres.</summary>
        private static double Footslope(double width) =>
            Math.Clamp(FootslopeRiverWidths * width, MinFootslopeMetres, MaxFootslopeMetres);

        /// <summary>
        /// How far beyond the floor the land is let down from a cut this deep at the edge, metres: over at least
        /// <see cref="LoweringFootslopes"/> footslopes, and over enough that the smoothstep's steepest (1.5 times the
        /// cut over the distance) adds no more than the walls' slope.
        /// </summary>
        private double LoweringReach(double edgeCut, double footslope) =>
            Math.Min(MaxLoweringMetres, Math.Max(LoweringFootslopes * footslope, 1.5 * edgeCut / _tanWall));
    }
}

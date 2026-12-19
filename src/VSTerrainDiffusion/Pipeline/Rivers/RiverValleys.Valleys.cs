using System;
using System.Collections.Generic;

namespace VSTerrainDiffusion.Pipeline.Rivers;

public sealed partial class RiverValleys
{
    /// <summary>How far above its envelope a valley's bound on fills is lifted where the valley has faded out, metres.</summary>
    private const double FadedLiftMetres = 1000.0;

    /// <summary>
    /// The valleys of one <see cref="Carve"/> call: the river pieces as arrays (positions in native pixels, heights
    /// and widths in metres), sorted so that each course's pieces lie together, their floors once laid
    /// (<see cref="LayFloors"/>), and the cross-section a point takes from each course near it (see the class
    /// remarks).
    /// </summary>
    /// <remarks>
    /// <para><b>The same in every tile.</b> A tile gathers the pieces within <see cref="ReachPixels"/> of it, so two
    /// tiles holding a point may hold different parts of a course far from it. Everything a point takes from a course
    /// comes from the pieces near it (those with any weight in the blend, which every tile holding the point holds),
    /// pieces with no weight are skipped, and a course's pieces are summed in the order their region gave them;
    /// the bounds the pieces are pruned by (<see cref="Near"/>, <see cref="Envelopes"/>) hold whatever part of a
    /// course a tile holds. So every tile shapes a point to the bit.</para>
    /// </remarks>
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

        /// <summary>Each piece's lower floor height, metres (after <see cref="LayFloors"/>).</summary>
        private readonly double[] _lowestFloor;

        /// <summary>Each piece's course, an index into the course arrays.</summary>
        private readonly int[] _course;

        /// <summary>Each course's pieces: [_courseStart[c], _courseStart[c + 1]).</summary>
        private readonly int[] _courseStart;

        /// <summary>
        /// The furthest from a course's centreline it shapes anything, native pixels (after <see cref="LayFloors"/>):
        /// the widest floor's half-width and the furthest any of its walls let the land down.
        /// </summary>
        private readonly double[] _courseReach;

        /// <summary>Each course's widest floor half-width (native pixels) and broadest footslope (metres).</summary>
        private readonly double[] _courseWidestHalf, _courseBroadestFootslope;

        /// <summary>Metres per native pixel.</summary>
        private readonly double _metres;

        /// <summary>tan of <see cref="WallDegrees"/>, <see cref="SteepestWallDegrees"/>, <see cref="TaperDegrees"/> and
        /// <see cref="BankDegrees"/>.</summary>
        private readonly double _tanWall, _tanSteepest, _tanTaper, _tanBank;

        /// <summary>How far beyond a floor its envelope bounds fills, native pixels.</summary>
        private readonly double _envelopeReach;

        /// <summary>The narrowest stretch a course's fields are blended over, native pixels (<see cref="BlendMetres"/>).</summary>
        private readonly double _blend;

        /// <summary>Each piece's length, native pixels.</summary>
        private readonly double[] _length;

        /// <summary>
        /// For one course's blend at one point, by place in the list: where the point's foot on each piece's line lies
        /// along the piece, and the squared distance from that line, native pixels (<see cref="Locate"/>).
        /// </summary>
        private readonly double[] _lineAlong, _lineAcross2;

        /// <summary>Each piece's distance from the patch being pruned for (<see cref="Near"/>, <see cref="Envelopes"/>).</summary>
        private readonly double[] _patchDistance;

        /// <summary>Reads the pieces, grouped by course; their floors are laid by <see cref="LayFloors"/>.</summary>
        public Valleys(List<ValleyPiece> pieces, RiverValleys valleys)
        {
            int n = pieces.Count;
            _y0 = new double[n]; _x0 = new double[n]; _dy = new double[n]; _dx = new double[n];
            _length2 = new double[n]; _length = new double[n];
            _dirY0 = new double[n]; _dirX0 = new double[n]; _dirY1 = new double[n]; _dirX1 = new double[n];
            _level0 = new double[n]; _level1 = new double[n]; _width0 = new double[n]; _width1 = new double[n];
            _fromHead0 = new double[n]; _fromHead1 = new double[n]; _floor0 = new double[n]; _floor1 = new double[n];
            _cutLeft0 = new double[n]; _cutLeft1 = new double[n]; _cutRight0 = new double[n]; _cutRight1 = new double[n];
            _lowestFloor = new double[n]; _course = new int[n];
            _lineAlong = new double[n]; _lineAcross2 = new double[n]; _patchDistance = new double[n];
            _metres = valleys._metresPerPixel;
            _tanWall = Math.Tan(WallDegrees * Math.PI / 180.0);
            _tanSteepest = Math.Tan(SteepestWallDegrees * Math.PI / 180.0);
            _tanTaper = Math.Tan(TaperDegrees * Math.PI / 180.0);
            _tanBank = Math.Tan(BankDegrees * Math.PI / 180.0);
            _envelopeReach = EnvelopeReachMetres / _metres;
            _blend = BlendMetres / _metres;

            // Each course's pieces together, in the order its region gave them
            var order = new int[n];
            for (int i = 0; i < n; i++) order[i] = i;
            Array.Sort(order, (a, b) =>
            {
                int byCourse = pieces[a].Course.CompareTo(pieces[b].Course);
                return byCourse != 0 ? byCourse : a.CompareTo(b);
            });

            var starts = new List<int>();
            for (int i = 0; i < n; i++)
            {
                ValleyPiece p = pieces[order[i]];
                if (i == 0 || p.Course != pieces[order[i - 1]].Course) starts.Add(i);
                _course[i] = starts.Count - 1;
                _y0[i] = p.Y0;
                _x0[i] = p.X0;
                _dy[i] = p.Y1 - p.Y0;
                _dx[i] = p.X1 - p.X0;
                _length2[i] = _dy[i] * _dy[i] + _dx[i] * _dx[i];
                _length[i] = Math.Sqrt(_length2[i]);
                (_dirY0[i], _dirX0[i], _dirY1[i], _dirX1[i]) = (p.DirY0, p.DirX0, p.DirY1, p.DirX1);
                (_level0[i], _level1[i]) = (p.Level0, p.Level1);
                _width0[i] = valleys._riverWidthMetres(p.Area0);
                _width1[i] = valleys._riverWidthMetres(p.Area1);
                (_fromHead0[i], _fromHead1[i]) = (p.FromHead0 * _metres, p.FromHead1 * _metres);
            }
            starts.Add(n);
            _courseStart = starts.ToArray();

            int courses = _courseStart.Length - 1;
            _courseReach = new double[courses];
            _courseWidestHalf = new double[courses];
            _courseBroadestFootslope = new double[courses];
            for (int c = 0; c < courses; c++)
            {
                double widest = 0.0;
                for (int i = _courseStart[c]; i < _courseStart[c + 1]; i++) widest = Math.Max(widest, Math.Max(_width0[i], _width1[i]));
                _courseWidestHalf[c] = HalfFloor(widest);
                _courseBroadestFootslope[c] = Footslope(widest);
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
        /// Two pieces meeting read the same places at their shared end, so they lay the same floor there. Then finds
        /// how far each course reaches.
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
            }

            // As far out as the walls let the land down, at the deepest edge cut and broadest footslope of the course
            for (int c = 0; c < _courseReach.Length; c++)
            {
                double deepest = 0.0;
                for (int i = _courseStart[c]; i < _courseStart[c + 1]; i++)
                    deepest = Math.Max(deepest, Math.Max(Math.Max(_cutLeft0[i], _cutRight0[i]), Math.Max(_cutLeft1[i], _cutRight1[i])));
                _courseReach[c] = _courseWidestHalf[c] + LoweringReach(deepest, _courseBroadestFootslope[c]) / _metres;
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

        /// <summary>
        /// The pieces that can cut or raise some point within <paramref name="halfDiagonal"/> of (cy, cx), course by
        /// course: for every course within its reach of the patch, the pieces its blend can take at any point the
        /// course can shape there (no further than its reach, and no further than its nearest piece).
        /// </summary>
        public void Near(double cy, double cx, double halfDiagonal, List<int> near)
        {
            near.Clear();
            for (int c = 0; c < _courseReach.Length; c++)
            {
                double nearest = DistancesToPatch(c, cy, cx);
                if (nearest - halfDiagonal >= _courseReach[c]) continue;
                AddBlended(c, halfDiagonal, Math.Min(_courseReach[c], nearest + halfDiagonal), near);
            }
        }

        /// <summary>
        /// How deep the deepest valley cuts a point (y, x) whose ground stands at <paramref name="ground"/>, and the
        /// highest any would raise it to (a floor or a bank above the ground, as faded; −∞ for none), metres.
        /// </summary>
        public (double Cut, double RaiseTo) CutAndRaise(double y, double x, double ground, List<int> near)
        {
            double deepest = 0.0, raiseTo = double.NegativeInfinity;
            for (int first = 0, end; first < near.Count; first = end)
            {
                int c = _course[near[first]];
                end = CourseEnd(near, first);
                Section v = Blend(near, first, end, y, x);
                if (v.Distance >= _courseReach[c] || v.Fade <= 0.0) continue;

                double half = HalfFloor(v.Width), d = v.Distance;
                double cut, target;
                if (d <= half)
                {
                    // The floor: cut down to it, or filled up to it. Only ground below the floor is filled: ground
                    // above it is cut, and a target between the two (a faded floor's) would raise what another
                    // valley cut back towards where it stood
                    double floorHere = FloorAt(v, d / half);
                    cut = Math.Max(0.0, ground - floorHere);
                    target = floorHere > ground ? floorHere : double.NegativeInfinity;
                }
                else
                {
                    // The walls: the edge's cut let out (or more, to bring the ground under the steepest walls,
                    // let out the same way), but never below the hyperbola
                    double s = (d - half) * _metres, b = Footslope(v.Width);
                    double taper = 1.0 - Smoothstep(s / LoweringReach(v.EdgeCut, b));
                    double toWall = ground - v.Floor - CrownMetres - Wall(s, b * _tanWall, b);
                    double toSteepest = ground - v.Floor - CrownMetres - Wall(s, b * _tanSteepest, b);
                    cut = Math.Max(0.0, Math.Min(toWall, Math.Max(v.EdgeCut, toSteepest) * taper));

                    // A bank where the ground drops away from the floor too steeply, let out the same way
                    double bank = v.Floor + CrownMetres - s * _tanBank;
                    target = bank > ground && taper > 0.0 ? ground + (bank - ground) * taper : double.NegativeInfinity;
                }

                deepest = Math.Max(deepest, v.Fade * cut);
                if (target > double.NegativeInfinity) raiseTo = Math.Max(raiseTo, ground + v.Fade * (target - ground));
            }
            return (deepest, raiseTo);
        }

        /// <summary>
        /// The pieces whose course's envelope can bound a raise to <paramref name="highest"/> metres at some point
        /// within <paramref name="halfDiagonal"/> of (cy, cx), course by course: courses within reach whose envelope
        /// can stand lower there, with every piece their blend there can take.
        /// </summary>
        public void Envelopes(double cy, double cx, double halfDiagonal, double highest, List<int> envelopes)
        {
            envelopes.Clear();
            for (int c = 0; c < _courseReach.Length; c++)
            {
                // The lowest the course's envelope can stand in the patch: its lowest floor, and the hyperbola at
                // the least distance beyond its widest floor (lowest at the broadest footslope)
                double nearest = DistancesToPatch(c, cy, cx), lowestFloor = double.PositiveInfinity;
                for (int i = _courseStart[c]; i < _courseStart[c + 1]; i++) lowestFloor = Math.Min(lowestFloor, _lowestFloor[i]);
                double furthest = _courseWidestHalf[c] + _envelopeReach;          // where an envelope can bound a fill
                double beyond = Math.Max(0.0, nearest - halfDiagonal - _courseWidestHalf[c]);
                if (beyond >= _envelopeReach) continue;
                double b = _courseBroadestFootslope[c];
                if (lowestFloor + Wall(beyond * _metres, b * _tanWall, b) >= highest) continue;

                AddBlended(c, halfDiagonal, Math.Min(furthest, nearest + halfDiagonal), envelopes);
            }
        }

        /// <summary>
        /// The lowest of the valley envelopes (floor and hyperbola) at (y, x), metres: what no fill may rise above;
        /// +∞ where none reaches. A valley fading in from its head bounds less and less.
        /// </summary>
        public double LowestEnvelope(double y, double x, List<int> envelopes)
        {
            double lowest = double.PositiveInfinity;
            for (int first = 0, end; first < envelopes.Count; first = end)
            {
                end = CourseEnd(envelopes, first);
                Section v = Blend(envelopes, first, end, y, x);
                double half = HalfFloor(v.Width), beyond = Math.Max(0.0, v.Distance - half);
                if (beyond >= _envelopeReach) continue;

                double b = Footslope(v.Width);
                double envelope = FloorAt(v, Math.Min(v.Distance, half) / half) + Wall(beyond * _metres, b * _tanWall, b)
                                  + (1.0 - v.Fade) * FadedLiftMetres;
                lowest = Math.Min(lowest, envelope);
            }
            return lowest;
        }

        /// <summary>What a point takes from one course: its distance from it, and the course's fields there.</summary>
        /// <param name="Distance">From the course's nearest piece, native pixels.</param>
        /// <param name="Floor">The floor's height, metres.</param>
        /// <param name="Width">The river's width, metres.</param>
        /// <param name="EdgeCut">The cut the floor needed at its edge on the point's side, metres.</param>
        /// <param name="Fade">How fully the valley is shaped, from 0 at the river's head to 1 from
        /// <see cref="HeadFadeMetres"/> on.</param>
        /// <param name="Ceiling">The highest the floor may stand under the river: the level at the course's nearest
        /// point, plus the rise (<see cref="FloorAt"/>), metres.</param>
        private readonly record struct Section(double Distance, double Floor, double Width, double EdgeCut, double Fade,
                                               double Ceiling);

        /// <summary>
        /// The floor's height at a share d / half of the way from the centreline to its edge (the crown added): the
        /// blended floor, but within the river's own width never above the level at the nearest point of the river
        /// (plus the rise), the cap letting go smoothly between the river's edge and the floor's.
        /// </summary>
        /// <remarks>
        /// The blend averages the floor over the river either side of a point's nearest piece, and where the river's
        /// level kinks convexly (a knickpoint: a steep reach running into a gentle one), the average stands above the
        /// floor at the kink, up to a few metres at the river's edges on the steepest. Capping at the nearest point's
        /// floor would bring back the fans on a wide river, whose floor follows its edges' rough heights; its level is
        /// smooth along it, so the cap binds only at knickpoints.
        /// </remarks>
        private static double FloorAt(Section v, double share)
        {
            const double riverEdge = 1.0 / FloorRiverWidths;
            double floor = v.Floor;
            if (floor > v.Ceiling) floor -= (floor - v.Ceiling) * (1.0 - Smoothstep((share - riverEdge) / (1.0 - riverEdge)));
            return floor + CrownMetres * share * share;
        }

        /// <summary>
        /// What (y, x) takes from the course whose pieces are <paramref name="list"/>[first..end): its distance dmin
        /// from the nearest, and the course's fields averaged along the course within dmin + λ of the point
        /// (λ = <see cref="BlendMetres"/> + <see cref="BlendPerDistance"/> × dmin), each stretch of river weighted
        /// w = (1 − (r² − dmin²) / ((dmin + λ)² − dmin²))² at a distance r: 1 at the nearest, falling smoothly to 0 at
        /// dmin + λ.
        /// </summary>
        /// <remarks>
        /// <para>Beside a reach a point takes that reach's own fields (on the centreline, nearly the nearest piece's
        /// alone, over a few metres of river); further out, and around a bend, where much of the river lies at about the
        /// same distance, it takes all of it together, so the fields turn with the river instead of breaking into a fan
        /// of wedges, one per piece.</para>
        ///
        /// <para>The average is taken along the river, by length, not over the pieces' feet: beyond a bend's vertex
        /// every piece's foot is the vertex, and a sum over feet counts it once for every piece meeting there, so the
        /// blend jumps wherever a piece starts or stops reaching a point, and the walls ripple. The weight is a
        /// polynomial in the distance along a piece from the point's foot on its line, so each piece's share is
        /// integrated exactly (<see cref="WeightMoment0"/>, <see cref="WeightMoment1"/>), and since the fields run
        /// linearly along a piece, the piece's share takes them at the weight's centroid on it.</para>
        /// </remarks>
        private Section Blend(List<int> list, int first, int end, double y, double x)
        {
            // The foot on each piece's line, which the weight along the piece is symmetric about, and the nearest
            double nearest2 = double.PositiveInfinity;
            int nearestAt = first;
            for (int k = first; k < end; k++)
            {
                double distance2 = Locate(list[k], y, x, out _lineAlong[k], out _lineAcross2[k]);
                if (distance2 < nearest2) (nearest2, nearestAt) = (distance2, k);
            }
            double nearest = Math.Sqrt(nearest2);

            // The river within dmin + λ weighs in; Λ² = (dmin + λ)² − dmin² scales the weight
            double stretch = _blend + BlendPerDistance * nearest, reach = nearest + stretch;
            double reach2 = reach * reach, spread2 = reach2 - nearest * nearest, spread = Math.Sqrt(spread2);
            double weights = 0.0, floor = 0.0, width = 0.0, edgeCut = 0.0, fromHead = 0.0;
            for (int k = first; k < end; k++)
            {
                // The chord of the piece's line within reach, from and to its foot, in units of Λ, kept to the piece
                int i = list[k];
                double length = _length[i], halfChord2 = reach2 - _lineAcross2[k];
                if (length <= 0.0 || halfChord2 <= 0.0) continue;
                double along = _lineAlong[k], halfChord = Math.Sqrt(halfChord2);
                double from = (Math.Clamp(along - halfChord, 0.0, length) - along) / spread;
                double to = (Math.Clamp(along + halfChord, 0.0, length) - along) / spread;
                if (to <= from) continue;

                // w = (α − v²)² at v Λ along from the foot, α = 1 − (across² − dmin²)/Λ²
                double alpha = halfChord2 / spread2;
                double weight = spread * (WeightMoment0(to, alpha) - WeightMoment0(from, alpha));
                if (!(weight > 0.0)) continue;                 // a chord too short to weigh anything in the rounding
                double offset = spread * (WeightMoment1(to, alpha) - WeightMoment1(from, alpha)) / weight;
                double t = Math.Clamp((along + offset) / length, 0.0, 1.0);

                weights += weight;
                floor += weight * (_floor0[i] + t * (_floor1[i] - _floor0[i]));
                width += weight * (_width0[i] + t * (_width1[i] - _width0[i]));
                edgeCut += weight * EdgeCut(i, t, Side(i, y, x, FootT(i, along)));
                fromHead += weight * (_fromHead0[i] + t * (_fromHead1[i] - _fromHead0[i]));
            }

            if (weights > 0.0)
            {
                (floor, width, edgeCut, fromHead) = (floor / weights, width / weights, edgeCut / weights, fromHead / weights);
            }
            else
            {
                // Only pieces of no length within reach: the nearest one's fields at the point's foot
                int i = list[nearestAt];
                double t = FootT(i, _lineAlong[nearestAt]);
                floor = _floor0[i] + t * (_floor1[i] - _floor0[i]);
                width = _width0[i] + t * (_width1[i] - _width0[i]);
                edgeCut = EdgeCut(i, t, Side(i, y, x, t));
                fromHead = _fromHead0[i] + t * (_fromHead1[i] - _fromHead0[i]);
            }
            // The level at the nearest point, which the floor under the river may not stand above
            int n = list[nearestAt];
            double tn = FootT(n, _lineAlong[nearestAt]);
            double ceiling = Math.Max(_level0[n] + tn * (_level1[n] - _level0[n]), 0.0) + FloorRiseMetres;
            return new Section(nearest, floor, width, edgeCut, Smoothstep(fromHead / HeadFadeMetres), ceiling);
        }

        /// <summary>∫ (α − v²)² dv from 0 to v: the blend's weight along a piece, in units of Λ.</summary>
        private static double WeightMoment0(double v, double alpha)
        {
            double v2 = v * v;
            return v * (alpha * alpha - 2.0 / 3.0 * alpha * v2 + 0.2 * v2 * v2);
        }

        /// <summary>∫ v (α − v²)² dv from 0 to v: the blend's first moment along a piece, in units of Λ².</summary>
        private static double WeightMoment1(double v, double alpha)
        {
            double v2 = v * v;
            return v2 * (0.5 * alpha * alpha - 0.5 * alpha * v2 + v2 * v2 / 6.0);
        }

        /// <summary>
        /// The cut piece i's floor needed at its edge a fraction t along it, on the side <paramref name="side"/>
        /// (+1 left to −1 right, blending the two between), metres.
        /// </summary>
        private double EdgeCut(int i, double t, double side)
        {
            double cutLeft = _cutLeft0[i] + t * (_cutLeft1[i] - _cutLeft0[i]);
            double cutRight = _cutRight0[i] + t * (_cutRight1[i] - _cutRight0[i]);
            return cutRight + (cutLeft - cutRight) * 0.5 * (1.0 + side);
        }

        /// <summary>
        /// The furthest a piece can lie from a point and still weigh in a course's blend there, wherever the course is
        /// no further than <paramref name="distance"/> (native pixels): λ's reach from the nearest piece.
        /// </summary>
        private double BlendLimit(double distance) => distance * (1.0 + BlendPerDistance) + _blend;

        /// <summary>Where the run of one course's pieces starting at <paramref name="first"/> of a list ends.</summary>
        private int CourseEnd(List<int> list, int first)
        {
            int c = _course[list[first]], end = first + 1;
            while (end < list.Count && _course[list[end]] == c) end++;
            return end;
        }

        /// <summary>
        /// The distance from the patch centre (cy, cx) of each of course c's pieces, kept in <see cref="_patchDistance"/>,
        /// and the least of them, native pixels.
        /// </summary>
        private double DistancesToPatch(int c, double cy, double cx)
        {
            double nearest = double.PositiveInfinity;
            for (int i = _courseStart[c]; i < _courseStart[c + 1]; i++)
            {
                _patchDistance[i] = Math.Sqrt(Locate(i, cy, cx, out _, out _));
                nearest = Math.Min(nearest, _patchDistance[i]);
            }
            return nearest;
        }

        /// <summary>
        /// Adds to <paramref name="list"/> course c's pieces that its blend can take at some point within
        /// <paramref name="halfDiagonal"/> of the patch centre lying no further than <paramref name="distance"/> from
        /// the course (<see cref="DistancesToPatch"/> must have been called for the patch).
        /// </summary>
        private void AddBlended(int c, double halfDiagonal, double distance, List<int> list)
        {
            double limit = BlendLimit(distance);
            for (int i = _courseStart[c]; i < _courseStart[c + 1]; i++)
            {
                if (_patchDistance[i] - halfDiagonal < limit) list.Add(i);
            }
        }

        /// <summary>
        /// Where (y, x) lies from piece i's line: <paramref name="along"/> it from the piece's start, and
        /// <paramref name="across2"/>, the squared distance from it, native pixels. Returns the squared distance from
        /// the piece itself. A piece of no length is its start.
        /// </summary>
        private double Locate(int i, double y, double x, out double along, out double across2)
        {
            double py = y - _y0[i], px = x - _x0[i], length = _length[i];
            if (length <= 0.0)
            {
                along = 0.0;
                across2 = py * py + px * px;
                return across2;
            }
            along = (py * _dy[i] + px * _dx[i]) / length;
            double across = (py * _dx[i] - px * _dy[i]) / length;
            across2 = across * across;
            double past = along - Math.Clamp(along, 0.0, length);       // beyond the piece's ends, along its line
            return across2 + past * past;
        }

        /// <summary>The fraction of the way along piece i of a point's foot on it, from its foot on the line.</summary>
        private double FootT(int i, double along) => _length[i] > 0.0 ? Math.Clamp(along / _length[i], 0.0, 1.0) : 0.0;

        /// <summary>
        /// Which side of the river (y, x) lies on from its foot a fraction t along piece i: +1 square to the river's
        /// left (the normal (dx, −dy) of the curve's direction), −1 square to its right, between at a slant.
        /// </summary>
        /// <remarks>
        /// The side is taken against the curve's direction at the foot, between the directions at the piece's ends,
        /// not against the piece itself: beyond a piece's end, where a point's foot is the end it shares with the next
        /// piece, both pieces then find the same side.
        /// </remarks>
        private double Side(int i, double y, double x, double t)
        {
            double ey = y - _y0[i] - t * _dy[i], ex = x - _x0[i] - t * _dx[i];
            double d = Math.Sqrt(ey * ey + ex * ex);
            double dirY = _dirY0[i] + t * (_dirY1[i] - _dirY0[i]), dirX = _dirX0[i] + t * (_dirX1[i] - _dirX0[i]);
            double dirLength = Math.Sqrt(dirY * dirY + dirX * dirX);
            return d > 0.0 && dirLength > 0.0 ? Math.Clamp((ey * dirX - ex * dirY) / (dirLength * d), -1.0, 1.0) : 0.0;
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
        /// cut over the distance) adds no more than <see cref="TaperDegrees"/> to the land's own slope.
        /// </summary>
        private double LoweringReach(double edgeCut, double footslope) =>
            Math.Min(MaxLoweringMetres, Math.Max(LoweringFootslopes * footslope, 1.5 * edgeCut / _tanTaper));
    }
}

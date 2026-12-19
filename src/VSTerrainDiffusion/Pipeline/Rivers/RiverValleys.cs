using System;
using System.Collections.Generic;

namespace VSTerrainDiffusion.Pipeline.Rivers;

/// <summary>
/// Shapes a valley along every river of the river control into the terrain the rivers base model made: a flat floor
/// the river can run on, never above the water level the model was given for it (<see cref="RiverLevels"/>), with
/// walls of the shape of mountain valley sides.
/// </summary>
/// <remarks>
/// <para><b>Why.</b> The control adapter carves a valley along each river it is given, but not to the river's level:
/// in places the model leaves the river's ground tens to hundreds of metres above it (the river would be dammed and
/// a lake would back up behind), in others it cuts a narrow groove well below it, and nowhere does it leave a floor
/// as wide as the game draws the river. So the valley is shaped here, on the model's heights and before the slope
/// detail is added (<c>TileRaster.AddSlopeNoise</c>, which leaves flat ground flat).</para>
///
/// <para><b>The floor.</b> Flat land <see cref="FloorRiverWidths"/> river widths wide (the river, and half its width
/// of flat land on either side: the river's own width of flat land in all), at width w as the game will draw the
/// river (<c>RiverGeometry</c>). Its height F at a point of the river is the lower of
/// <list type="bullet">
/// <item>the river's level plus <see cref="FloorRiseMetres"/> (land, not water), so the floor never stands above the
/// river: where the model left the ground higher, it is cut down;</item>
/// <item>the model's ground at the floor's edges, on the lower side, averaged along the course over
/// <see cref="AlongSamples"/> places (<see cref="MinAlongStepMetres"/> to <see cref="MaxAlongStepMetres"/> apart,
/// weighted to the middle) so the floor runs smoothly down the river: where the model cut the river lower, its
/// valley is kept, and the groove the adapter leaves along a river is filled up to the floor. A flat-floored
/// mountain valley is a V partly filled, so this is also how a floor comes to be: the fill is bounded by the valley
/// it fills.</item>
/// </list>
/// It rises by <see cref="CrownMetres"/> towards its edges, far less than a block, so it reads as flat but the water
/// on it runs to the middle. No floor lies below the sea.</para>
///
/// <para><b>The walls.</b> Beyond the floor's edge the ground is lowered, never raised (but for banks, below), by the
/// lesser of two cuts:
/// <list type="bullet">
/// <item>down to a hyperbola, F + H(s) at s metres beyond the edge, H(s) = A (√(1 + (s/B)²) − 1): it leaves the floor
/// level and steepens through a concave footslope about B wide towards <see cref="WallDegrees"/>. Near the floor a
/// glacial trough's cross-section is close to a parabola (power-law exponents of 1.5 to 2.5 fit, Graf 1970; Harbor
/// 1992), which the hyperbola is at small s, and further up valley sides stand at the threshold angle of hillslopes,
/// about 30 to 35° in steep mountains (Burbank et al. 1996; Montgomery 2001), which it approaches. B is
/// <see cref="FootslopeRiverWidths"/> river width, <see cref="MinFootslopeMetres"/> to
/// <see cref="MaxFootslopeMetres"/>;</item>
/// <item>the cut the floor needed at its edge on that side of the river (its edge heights averaged along the course,
/// as for the floor, so the model's texture is not smeared across the walls), or more, enough to bring the ground under
/// a steeper hyperbola of the same footslope approaching <see cref="SteepestWallDegrees"/>; tapering to nothing (a
/// smoothstep) over at least <see cref="LoweringFootslopes"/> footslopes, and further for a deep cut so the taper never
/// steepens the land by more than <see cref="TaperDegrees"/> (to at most <see cref="MaxLoweringMetres"/>).</item>
/// </list>
/// Near the floor the hyperbolas govern, so the walls rise from the floor's edge (where both are 0: no wall starts
/// above its floor, wherever the ground at the edge stands above its average along the course) through a smooth
/// concave foot; further out the taper does, and the model's land is only let down, keeping its own relief, by less
/// and less. So a valley cut down through a plateau gets a foot, straight sides and a rounded shoulder, and one cut
/// barely into the model's valley stays the model's. Where the ground beyond the floor's edge drops away more steeply
/// than <see cref="BankDegrees"/>, it is raised to that as a bank.</para>
///
/// <para><b>Gentle where the model and the game disagree (user, 2026-12-14).</b> The game's channels are drawn several
/// times wider than real rivers of their size (a river as many blocks wide as a real one is metres: at 7.5 m a block,
/// 366 m of terrain for 10,000 km² of drainage, against a 150 m stroke given to the model), so the floor is often cut
/// far into the model's valley sides. The walls then rose at up to 60° (<see cref="SteepestWallDegrees"/>), and the
/// let-down's taper could add up to 35° to a hillside's own slope. Now the steepest walls approach 45°, and the taper
/// adds at most <see cref="TaperDegrees"/>. In a 1-D mirror of this cut over model valleys of 8-45° sides, 60-800 m
/// of relief, levels 0-100 m below the model's floor and channels of 116-633 m, the steepest shaped ground stood up to
/// 19° above the steeper of the model's own slope and 35° (90th percentile 12°); with these settings at most 7° (90th
/// percentile 2°), keeping most of the model's texture on the walls (correlation 0.53, against 0.72). A lowering reach
/// of 2 km instead of 1 would gain 2° more but widen every tile's river search.</para>
///
/// <para><b>Along a river.</b> A valley is shaped along each course (a river from its head to where it ends, as
/// routed: <see cref="ValleyPiece.Course"/>) as a whole. A point lies at its distance d from the course's nearest
/// piece and takes the course's floor, width, edge cuts and fade averaged along the river within d +
/// <see cref="BlendMetres"/> + <see cref="BlendPerDistance"/> × d of it, weighted most at the nearest point. Beside a
/// reach that is a few metres of the river, so a point takes that reach's floor and a river's lower reaches never cut
/// into its steeper upper ones; further out, and around a bend, where much of the river lies at about the same
/// distance, it takes all of it together. Taken from the nearest piece alone, every point beyond a bend's vertex would
/// take that vertex's fields unchanged while the walls beside the pieces change along the river, and wherever a
/// valley's depth changes quickly along it (a steep reach, the fade from a head) the walls broke into a fan of facets,
/// one per piece. Under the river itself the floor is kept to the level at its nearest point, which an average over a
/// knickpoint would otherwise top.</para>
///
/// <para><b>Rivers together.</b> Cuts and fills are put together separately: the deepest cut of any course's valley
/// is made first; then the ground is raised towards the highest floor or bank of any, but never above the lowest
/// valley envelope (floor and hyperbola) of any course within <see cref="EnvelopeReachMetres"/>. So where a tributary
/// meets its river, the tributary's floor runs down the river valley's wall to its floor and never dams it, and at a
/// meander's neck the lower reach's walls take the ground.</para>
///
/// <para><b>Heads.</b> A river given to the model begins where its drainage first counts (a minimum Strahler order),
/// part way down a valley the model may not have cut to its level. Its valley fades in over the first
/// <see cref="HeadFadeMetres"/>, so it opens out of the hillside rather than ending in a bowl.</para>
///
/// <para><b>The same everywhere.</b> A point's shape depends only on the river pieces within reach of it, which every
/// tile holding the point gathers, and on the model's heights around them, which every tile reads at the same places
/// (<see cref="NativeHeights"/>). The sea (at or below 0 m) is left alone.</para>
///
/// <para>Thread safe: it holds no state between calls.</para>
/// </remarks>
public sealed partial class RiverValleys
{
    /// <summary>Width of a valley's flat floor, in river widths: the river, and half its width of flat land each side.</summary>
    public const double FloorRiverWidths = 2.0;

    /// <summary>The slope a valley's walls approach, degrees from the horizontal: the threshold angle of mountain hillslopes.</summary>
    public const double WallDegrees = 35.0;

    /// <summary>
    /// The slope the steepest walls left near a floor approach, degrees: steep, yet no cliff where the floor was cut
    /// far into the model's ground (60° until 2026-12-14, the rock faces of glacial troughs, which read as walls in the
    /// game). Near the floor no wall stands above a hyperbola of this slope and the same footslope, so every wall rises
    /// from its floor.
    /// </summary>
    public const double SteepestWallDegrees = 45.0;

    /// <summary>
    /// The most the let-down's taper adds to the land's own slope, degrees: the land beyond the walls is let down by
    /// less and less over a distance long enough for this (up to <see cref="MaxLoweringMetres"/>). It was
    /// <see cref="WallDegrees"/> until 2026-12-14, which on a hillside made walls steeper than either.
    /// </summary>
    public const double TaperDegrees = 15.0;

    /// <summary>Width of the concave footslope between floor and walls (the hyperbola's B), in river widths.</summary>
    public const double FootslopeRiverWidths = 1.0;

    /// <summary>The narrowest footslope, metres.</summary>
    public const double MinFootslopeMetres = 60.0;

    /// <summary>The broadest footslope, metres.</summary>
    public const double MaxFootslopeMetres = 240.0;

    /// <summary>The least distance beyond the floor over which the land is let down, in footslopes.</summary>
    public const double LoweringFootslopes = 2.0;

    /// <summary>The furthest beyond the floor the land is let down, metres.</summary>
    public const double MaxLoweringMetres = 1000.0;

    /// <summary>How far beyond its floor a valley's envelope bounds what other valleys fill, metres.</summary>
    public const double EnvelopeReachMetres = 1000.0;

    /// <summary>How far down a river from its head its valley fades in over, metres.</summary>
    public const double HeadFadeMetres = 1000.0;

    /// <summary>How far a valley's floor stands above its river's water level, metres: land, not water.</summary>
    public const double FloorRiseMetres = 0.5;

    /// <summary>How much a floor rises from its middle to its edges, metres: unseen, but the water on it runs to the middle.</summary>
    public const double CrownMetres = 0.3;

    /// <summary>The steepest the ground may drop away from a floor's edge before it is raised as a bank, degrees.</summary>
    public const double BankDegrees = 45.0;

    /// <summary>Places along the course a floor's edge heights are averaged over (an odd number, centred).</summary>
    public const int AlongSamples = 9;

    /// <summary>The least spacing of those places, metres (a narrow river's floor is smoothed over this much at least).</summary>
    public const double MinAlongStepMetres = 60.0;

    /// <summary>The most spacing of those places, metres (a wide river's floor follows its valley within this much).</summary>
    public const double MaxAlongStepMetres = 120.0;

    /// <summary>The narrowest stretch a course's fields are blended over around a point's nearest piece, metres.</summary>
    public const double BlendMetres = 7.5;

    /// <summary>How much the stretch a course's fields are blended over widens with the distance from the river.</summary>
    public const double BlendPerDistance = 0.6;

    /// <summary>What the shaping does to the terrain, for the tile database's fingerprint.</summary>
    public const string Identity =
        "valleys4(floor2w,edges9x60-120,wall35/45,taper15,foot1w/60-240,lower2foot/1000,envelope1000,head1000,rise0.5,crown0.3,bank45,fill-below,courses7.5+0.6d,integral,cap-level)";

    /// <summary>Side of the squares of cells sorted out together, cells.</summary>
    private const int CellsPerPatch = 16;

    /// <summary>A river's width as the game draws it, metres of terrain, from the area draining through it, km².</summary>
    private readonly Func<double, double> _riverWidthMetres;

    /// <summary>Metres per native pixel.</summary>
    private readonly double _metresPerPixel;

    /// <summary>The widest river's floor's half-width, native pixels.</summary>
    private readonly double _widestHalfFloorPixels;

    /// <summary>Valleys for a world.</summary>
    /// <param name="riverWidthMetres">
    /// A river's width as the game will draw it, metres of terrain, from the area draining through it, km²; never
    /// falling as the area grows, and bounded (the game's widest channel).
    /// </param>
    /// <param name="metresPerPixel">The world's native pixel size, metres.</param>
    public RiverValleys(Func<double, double> riverWidthMetres, double metresPerPixel)
    {
        _riverWidthMetres = riverWidthMetres;
        _metresPerPixel = metresPerPixel;
        _widestHalfFloorPixels = 0.5 * FloorRiverWidths * riverWidthMetres(1e9) / metresPerPixel;
    }

    /// <summary>
    /// How far from an area a river piece can lie and still shape it, native pixels: as far as a valley reaches from
    /// its river, and as far again as its course is blended over there (<see cref="BlendPerDistance"/>). The pieces
    /// within this of an area are all that can shape it.
    /// </summary>
    public double ReachPixels =>
        (_widestHalfFloorPixels + Math.Max(MaxLoweringMetres, EnvelopeReachMetres) / _metresPerPixel) * (1.0 + BlendPerDistance)
        + BlendMetres / _metresPerPixel + 1.0;

    /// <summary>
    /// Shapes the valleys of <paramref name="pieces"/> into a grid of heights (see the class remarks).
    /// </summary>
    /// <param name="elevation">Heights, metres, row-major; changed in place.</param>
    /// <param name="rows">Rows of the grid.</param>
    /// <param name="cols">Columns of the grid.</param>
    /// <param name="firstRow">The grid's first row on the world's grid of such cells, counted from the native
    /// grid's origin: a cell's centre lies (firstRow + row + ½) × <paramref name="pixelsPerCell"/> native rows down.
    /// Positions are worked out from it alone, so every grid holding a cell shapes it to the bit.</param>
    /// <param name="firstCol">The grid's first column on the world's grid of cells.</param>
    /// <param name="pixelsPerCell">Native pixels per grid cell: 1 at native resolution, 1/scale in blocks.</param>
    /// <param name="pieces">Every river piece within <see cref="ReachPixels"/> of the grid.</param>
    /// <param name="nativeHeights">
    /// The model's heights over native rows [i0, i1) and columns [j0, j1), row-major, metres, given (i0, j0, i1, j1):
    /// asked once, for the window the floors are read from.
    /// </param>
    public void Carve(float[] elevation, int rows, int cols, int firstRow, int firstCol, double pixelsPerCell,
                      List<ValleyPiece> pieces, Func<int, int, int, int, float[]> nativeHeights)
    {
        if (pieces.Count == 0) return;
        var valleys = new Valleys(pieces, this);
        (int i0, int j0, int i1, int j1) = valleys.FloorWindow();
        valleys.LayFloors(new NativeHeights(nativeHeights(i0, j0, i1, j1), i0, j0, i1 - i0, j1 - j0));

        var near = new List<int>(64);
        var envelopes = new List<int>(256);
        Span<float> cut = stackalloc float[CellsPerPatch * CellsPerPatch];
        Span<float> raise = stackalloc float[CellsPerPatch * CellsPerPatch];
        double halfDiagonal = 0.5 * Math.Sqrt(2.0) * CellsPerPatch * pixelsPerCell;

        for (int pr = 0; pr < rows; pr += CellsPerPatch)
        {
            for (int pc = 0; pc < cols; pc += CellsPerPatch)
            {
                int r1 = Math.Min(rows, pr + CellsPerPatch), c1 = Math.Min(cols, pc + CellsPerPatch);
                double cy = (firstRow + 0.5 * (pr + r1)) * pixelsPerCell, cx = (firstCol + 0.5 * (pc + c1)) * pixelsPerCell;
                valleys.Near(cy, cx, halfDiagonal, near);
                if (near.Count == 0) continue;

                // The deepest cut of any valley, and the highest any would raise the ground to
                bool raising = false;
                double highest = double.NegativeInfinity;
                for (int r = pr; r < r1; r++)
                {
                    double y = (firstRow + r + 0.5) * pixelsPerCell;
                    for (int c = pc; c < c1; c++)
                    {
                        int at = r * cols + c, local = (r - pr) * CellsPerPatch + (c - pc);
                        double x = (firstCol + c + 0.5) * pixelsPerCell, ground = elevation[at];
                        (double deepest, double raiseTo) = ground > 0.0         // the sea is left alone
                            ? valleys.CutAndRaise(y, x, ground, near)
                            : (0.0, double.NegativeInfinity);
                        cut[local] = (float)deepest;
                        raise[local] = (float)raiseTo;
                        // Compared as the second pass will compare them, in single precision
                        if (raise[local] > elevation[at] - cut[local])
                        {
                            raising = true;
                            highest = Math.Max(highest, raise[local]);
                        }
                    }
                }

                // Raised, but never above any valley's envelope
                if (raising) valleys.Envelopes(cy, cx, halfDiagonal, highest, envelopes);
                for (int r = pr; r < r1; r++)
                {
                    double y = (firstRow + r + 0.5) * pixelsPerCell;
                    for (int c = pc; c < c1; c++)
                    {
                        int at = r * cols + c, local = (r - pr) * CellsPerPatch + (c - pc);
                        float lowered = elevation[at] - cut[local];
                        if (raising && raise[local] > lowered)
                        {
                            double x = (firstCol + c + 0.5) * pixelsPerCell;
                            lowered = (float)Math.Max(lowered, Math.Min(raise[local], valleys.LowestEnvelope(y, x, envelopes)));
                        }
                        elevation[at] = lowered;
                    }
                }
            }
        }
    }

    /// <summary>The walls' rise above the floor's edge at s metres beyond it: the hyperbola H(s).</summary>
    private static double Wall(double s, double a, double b)
    {
        double q = s / b;
        return a * (Math.Sqrt(1.0 + q * q) - 1.0);
    }

    /// <summary>3t² − 2t³ of t clamped to [0, 1].</summary>
    private static double Smoothstep(double t)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        return t * t * (3.0 - 2.0 * t);
    }
}

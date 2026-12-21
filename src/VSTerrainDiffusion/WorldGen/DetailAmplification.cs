using System;
using System.Buffers;
using System.Collections.Generic;
using VSTerrainDiffusion.Core;
using static VSTerrainDiffusion.WorldGen.UndecimatedLaplacianPyramid;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Slope Dependent Detail Amplification: multiplies the model's detail on flat ground, where it is too faint
/// to make a block of difference, so that wide plains and basins do not come out as dead-level plates of
/// blocks.
/// </summary>
/// <remarks>
/// <para><b>Why.</b> A block is a fixed step of height (10 m at the default scale). The model draws plains
/// with real but gentle relief: rises and dips of a metre or two, which all round to the same block, so
/// kilometres of ground end up one level. The shore detail (<see cref="DiffusionWorldSettings.ShoreDetail"/>)
/// solves the same problem for ground within a few metres of the sea, by giving it more block rows per metre;
/// this does it for flat ground at any height, by making its detail taller.</para>
///
/// <para><b>Bands.</b> The elevation is split by an <see cref="UndecimatedLaplacianPyramid"/> into bands of
/// detail an octave apart in size, from hummocks a few blocks across up to swells
/// <see cref="DetailAmplificationSettings.LargestBlocks"/> from crest to crest, over the smooth trend under
/// them. Each band is judged and amplified on its own, against the trend it sits on, so a basin's broad swells
/// and the small banks on top of them are each treated at their own scale. Only detail is ever multiplied:
/// the coarsest trend, and with it every area's average height and tilt, is left as it is.</para>
///
/// <para><b>The model's own units.</b> The model generates the signed square root of elevation in metres and
/// squares it on the way out (<see cref="DiffusionWorldSettings.ModelUnits"/>), and its detail is detail in
/// those units: the same ripple it draws on a plain at sea level and on a plateau at 2000 m is a few
/// centimetres in one and metres in the other. The pyramid, the gate and the gain all work in those units, as
/// the shore rows do, and the result is squared back to metres at the end. In metres the mapping near the
/// waterline is so steeply curved that a few centimetres either side of a low plain read as whole blocks,
/// and a dip below the sea had to be cut off flat.</para>
///
/// <para><b>Everything in blocks.</b> Heights are measured through the height mapping's own blocks per unit
/// where the ground is (<see cref="DiffusionWorldSettings.BlocksPerModelUnitAt"/>), so the shore rows, the
/// compression near the ceiling, the scale and the vertical exaggeration all count: what matters is whether a
/// difference shows in the game, not its size in the model.</para>
///
/// <para><b>The slope gate.</b> A tilted plane already comes out as terraces: one block of rise every so many
/// blocks. Band <c>j</c> only needs help where those terraces are wider than its detail (its wavelength), and
/// never where they are narrower than the smallest flat worth amplifying
/// (<see cref="DetailAmplificationSettings.AreaBlocks"/>). Its tilt is the slope of the trend beneath it,
/// which is the slope of the plane a Gaussian-weighted least-squares fit would give there, so detail does not
/// count as tilt. With <c>rise</c> the blocks that tilt climbs across the wider of those two widths, the gate is
/// <c>2^(-rise^4)</c>: about 1 below half a block, a half at one block, and gone by two. The gate says how much
/// of the gain a pixel gets; it does not change how big its detail is measured to be.</para>
///
/// <para><b>The gain (a Wallis filter).</b> The detail of all the bands together is scaled so that its
/// <see cref="DetailAmplificationSettings.Percentile"/> percentile, by size, reaches one block, and by no more
/// than <see cref="DetailAmplificationSettings.Factor"/>. A windowed percentile would cost a sort at every
/// pixel, so it is read off the detail's root mean square as if the detail were normally distributed (the
/// 90th percentile of its size is 1.645 times the RMS). The gain is <c>(q^4 + 1 / Factor^4)^(-1/4)</c>, with
/// <c>q</c> the percentile in blocks: a smooth minimum of <c>1 / q</c> and the factor (within 16 % of the
/// smaller where the two meet, and within 2 % once one is twice the other), and never below 1.
/// Larger detail grows by the same gain and so ends up taller than a block; detail that already reaches a
/// block is left alone. The detail is measured whole, not as the gate lets it through: measured gated, a lone
/// pixel whose gate is open among neighbours whose gates are shut (a level spot on a coast, say) saw almost
/// no detail around it and got the full factor on detail several blocks tall, which squared back to metres
/// made a spike kilometres high.</para>
///
/// <para><b>Smoothness.</b> Each band's gain is worked out from energies averaged over a neighbourhood the size
/// of that band: its own, and each finer band's carried up and averaged again at every level. A band is
/// therefore only ever multiplied by a gain that varies more slowly than its own detail, which keeps the gain
/// from writing finer texture of its own into the ground, and amplified ground fades into the terrain around
/// it over about the size of the detail amplified: short distances for hummocks, long ones for swells. There
/// are no thresholds or windows: every quantity is a smooth function of the ground.</para>
///
/// <para><b>Where it runs.</b> On the model's native grid (30 m pixels), before the tile is upsampled to
/// blocks. The elevation is fetched <see cref="MarginPixels"/> wider than the window, every level of the
/// pyramid is the same function of the ground around a pixel wherever the window starts, and nothing is read
/// within that margin of the edge, so tiles meet without seams.</para>
///
/// <para><b>Land stays land.</b> The sea is decided by elevation, and a dip below it would flood. Raising
/// land is left as it is, but lowering it is eased: land <c>g</c> units up and lowered by <c>d</c> ends at
/// <c>g e^(-d / g)</c>, which is <c>g - d</c> for small dips and approaches the waterline without reaching it.
/// Cutting dips off at the waterline instead turned a low coastal plain's every hollow into one dead-level
/// plate at sea level.</para>
/// </remarks>
public sealed class DetailAmplification
{
    /// <summary>The most levels the pyramid is built with, whatever the config asks: each one doubles the margin.</summary>
    public const int MaxLevels = 6;

    /// <summary>
    /// The lowest land is eased down to, model units (a micrometre): the exponential would otherwise underflow
    /// to exactly 0 m, which other passes read as sea.
    /// </summary>
    private const float LowestLandUnits = 1e-3f;

    /// <summary>ln 2, so that the slope gate <c>exp(-ln 2 rise^4)</c> is a half at a rise of one block.</summary>
    private const float Ln2 = 0.6931472f;

    /// <summary>The world's height mapping.</summary>
    private readonly DiffusionWorldSettings _world;

    /// <summary>Blocks per native pixel, horizontally: the world's scale.</summary>
    private readonly int _blocksPerPixel;

    /// <summary>Bands of detail: the pyramid's levels.</summary>
    private readonly int _levels;

    /// <summary>For band <c>j</c> at index <c>j - 1</c>: the width, blocks, its tilt is judged across.</summary>
    private readonly float[] _gateWidthBlocks;

    /// <summary>The square of the chosen percentile of the detail's size in units of its RMS (1.645 at the 90th).</summary>
    private readonly float _percentileSquared;

    /// <summary>1 / Factor^4: the gain's ceiling, inside its smooth minimum.</summary>
    private readonly float _inverseFactorFourth;

    /// <summary>Creates the amplification for a world; see <see cref="For"/>.</summary>
    private DetailAmplification(DiffusionWorldSettings world)
    {
        DetailAmplificationSettings settings = world.DetailAmplification;
        _world = world;
        _blocksPerPixel = Math.Max(1, world.Scale);
        _levels = LevelsFor(settings.LargestBlocks, _blocksPerPixel);

        _gateWidthBlocks = new float[_levels];
        for (int level = 1; level <= _levels; level++)
            _gateWidthBlocks[level - 1] = Math.Max(BandWavelength(level) * _blocksPerPixel, settings.AreaBlocks);

        float percentile = (float)HalfNormal.Quantile(settings.Percentile / 100.0);
        _percentileSquared = percentile * percentile;
        float factorSquared = settings.Factor * settings.Factor;
        _inverseFactorFourth = 1f / (factorSquared * factorSquared);
        MarginPixels = ReachOf(_levels);
    }

    /// <summary>The world's amplification, or null when it is off.</summary>
    /// <param name="world">The world's settings.</param>
    public static DetailAmplification For(DiffusionWorldSettings world) =>
        world.DetailAmplification.Enabled ? new DetailAmplification(world) : null;

    /// <summary>
    /// How many bands reach up to detail <paramref name="largestBlocks"/> from crest to crest, at
    /// <paramref name="blocksPerPixel"/>: at least 1, at most <see cref="MaxLevels"/>.
    /// </summary>
    /// <param name="largestBlocks">The longest wavelength to amplify, blocks.</param>
    /// <param name="blocksPerPixel">The world's scale.</param>
    public static int LevelsFor(int largestBlocks, int blocksPerPixel)
    {
        int levels = 1;
        while (levels < MaxLevels && BandWavelength(levels + 1) * blocksPerPixel <= largestBlocks) levels++;
        return levels;
    }

    /// <summary>
    /// Native pixels of elevation <see cref="Lift"/> needs around the window it answers for, on every side.
    /// </summary>
    public int MarginPixels { get; }

    /// <summary>
    /// How far a pixel's lift reads, pixels, with <paramref name="levels"/> bands. Each band's measures read its
    /// trend's reach plus a pixel for the tilt, and its energy is then averaged over its own neighbourhood; the
    /// finer bands' energy is carried up and averaged again at each level.
    /// </summary>
    private static int ReachOf(int levels)
    {
        int reach = 0;
        for (int level = 1; level <= levels; level++)
        {
            int average = SmoothReach(Spacing(level));
            reach = Math.Max(reach + average, TrendReach(level) + 1 + average);
        }
        return reach;
    }

    /// <summary>
    /// How far the amplification moves the ground of a window of native pixels, metres. The work is done in
    /// the model's units (see the class remarks); only the answer is in metres.
    /// </summary>
    /// <param name="elevation">
    /// Elevation, metres, row-major, of the window widened by <see cref="MarginPixels"/> on every side.
    /// </param>
    /// <param name="height">Rows of <paramref name="elevation"/>.</param>
    /// <param name="width">Columns of <paramref name="elevation"/>.</param>
    /// <returns>
    /// The change in elevation, metres, of the window itself, (height - 2 margin) x (width - 2 margin),
    /// row-major; null where nothing in it is amplified.
    /// </returns>
    public float[] Lift(float[] elevation, int height, int width)
    {
        int margin = MarginPixels;
        if (height <= 2 * margin || width <= 2 * margin) throw new ArgumentException("The window has no room inside its margin.");
        int innerHeight = height - 2 * margin, innerWidth = width - 2 * margin;
        if (!AnyLand(elevation, width, margin, innerHeight, innerWidth)) return null;

        int levels = _levels, area = height * width;
        using var rasters = new RasterRental(area);
        float[] scratch = rasters.Next();

        // The ground in the model's units
        float[] ground = rasters.Next();
        for (int i = 0; i < area; i++) ground[i] = DiffusionWorldSettings.ModelUnits(elevation[i]);

        // The pyramid: trend 0 is the ground itself, band j is trend j-1 less trend j
        var trends = new float[levels + 1][];
        trends[0] = ground;
        for (int level = 1; level <= levels; level++) trends[level] = rasters.Next();
        BuildTrends(trends, scratch, height, width);

        // Each band's slope gate, and the energy of its detail, square blocks
        var gates = new float[levels][];
        var energy = new float[levels][];
        for (int band = 0; band < levels; band++)
        {
            gates[band] = rasters.Next();
            energy[band] = rasters.Next();
            MeasureBand(trends[band], trends[band + 1], gates[band], energy[band], height, width, _gateWidthBlocks[band]);
        }

        // Each band's energy averaged over its own neighbourhood
        var own = new float[levels][];
        for (int band = 0; band < levels; band++)
        {
            own[band] = rasters.Next();
            Smooth(energy[band], own[band], scratch, height, width, Spacing(band + 1));
        }

        // The energy of each band and every finer one, averaged over the band's neighbourhood: carried up from
        // the finest and averaged again at each level. The per-pixel energies are spent, so their rasters hold it.
        float[][] finer = energy;
        Array.Copy(own[0], finer[0], area);
        for (int band = 1; band < levels; band++)
        {
            float[] carried = finer[band], ownEnergy = own[band];
            Smooth(finer[band - 1], carried, scratch, height, width, Spacing(band + 1));
            for (int i = 0; i < area; i++) carried[i] += ownEnergy[i];
        }

        // The gains and the lift, model units, from the coarsest band down, adding the energy of the bands
        // coarser than each
        var lift = new float[innerHeight * innerWidth];
        float[] coarser = rasters.Next();
        Array.Clear(coarser, 0, lift.Length);
        for (int band = levels - 1; band >= 0; band--)
        {
            float[] above = trends[band], trend = trends[band + 1], gate = gates[band];
            float[] finerEnergy = finer[band], ownEnergy = own[band];
            for (int r = 0; r < innerHeight; r++)
            {
                int source = (r + margin) * width + margin, target = r * innerWidth;
                for (int c = 0; c < innerWidth; c++)
                {
                    int i = source + c, t = target + c;
                    float extra = Gain(finerEnergy[i] + coarser[t]) - 1f;
                    lift[t] += extra * gate[i] * (above[i] - trend[i]);
                    coarser[t] += ownEnergy[i];
                }
            }
        }

        // Back to metres. Land stays land, its dips eased towards the waterline, and the sea is not touched.
        bool moved = false;
        for (int r = 0; r < innerHeight; r++)
        {
            int source = (r + margin) * width + margin, target = r * innerWidth;
            for (int c = 0; c < innerWidth; c++)
            {
                float meters = elevation[source + c], change = 0f;
                if (meters > 0f)
                {
                    float units = ground[source + c], unitLift = lift[target + c];
                    float lifted = unitLift >= 0f ? units + unitLift : MathF.Max(LowestLandUnits, units * MathF.Exp(unitLift / units));
                    change = DiffusionWorldSettings.MetersOfModelUnits(lifted) - meters;
                }
                lift[target + c] = change;
                moved |= change != 0f;
            }
        }
        return moved ? lift : null;
    }

    /// <summary>
    /// One band's slope gate and the energy of its detail at every pixel (see the class remarks); 0 on the
    /// window's outermost pixels, which have no neighbour on one side and which nothing inside the margin reads.
    /// </summary>
    /// <param name="above">The trend the band was taken from (the finer one), model units.</param>
    /// <param name="trend">The trend under the band, model units.</param>
    /// <param name="gate">Receives the gate, 0 to 1.</param>
    /// <param name="energy">Receives the square of the detail, square blocks.</param>
    /// <param name="height">Rows.</param>
    /// <param name="width">Columns.</param>
    /// <param name="gateWidthBlocks">The width the band's tilt is judged across, blocks.</param>
    private void MeasureBand(float[] above, float[] trend, float[] gate, float[] energy, int height, int width, float gateWidthBlocks)
    {
        ClearBorder(gate, height, width);
        ClearBorder(energy, height, width);

        // A central difference spans two pixels; blocks per pixel turn units per pixel into units per block
        float riseScale = 0.5f * gateWidthBlocks / _blocksPerPixel;
        for (int r = 1; r < height - 1; r++)
        {
            for (int c = 1, i = r * width + 1; c < width - 1; c++, i++)
            {
                float blocksPerUnit = _world.BlocksPerModelUnitAt(trend[i]);
                float alongX = trend[i + 1] - trend[i - 1], alongZ = trend[i + width] - trend[i - width];
                float rise = MathF.Sqrt(alongX * alongX + alongZ * alongZ) * blocksPerUnit * riseScale;
                float riseSquared = rise * rise;
                float detail = (above[i] - trend[i]) * blocksPerUnit;
                gate[i] = MathF.Exp(-Ln2 * riseSquared * riseSquared);
                energy[i] = detail * detail;
            }
        }
    }

    /// <summary>
    /// The gain for detail of mean square <paramref name="energy"/> (square blocks): a smooth minimum
    /// of the gain that brings its percentile up to one block and the factor, never below 1.
    /// </summary>
    private float Gain(float energy)
    {
        float percentileSquared = _percentileSquared * energy;   // q^2, the percentile in blocks squared
        return Math.Max(1f, 1f / MathF.Sqrt(MathF.Sqrt(percentileSquared * percentileSquared + _inverseFactorFourth)));
    }

    /// <summary>Whether any pixel of the window inside the margin is land.</summary>
    private static bool AnyLand(float[] elevation, int width, int margin, int innerHeight, int innerWidth)
    {
        for (int r = 0; r < innerHeight; r++)
        {
            int source = (r + margin) * width + margin;
            for (int c = 0; c < innerWidth; c++)
                if (elevation[source + c] > 0f) return true;
        }
        return false;
    }

    /// <summary>Zeroes the outermost rows and columns of a raster.</summary>
    private static void ClearBorder(float[] raster, int height, int width)
    {
        Array.Clear(raster, 0, width);
        Array.Clear(raster, (height - 1) * width, width);
        for (int r = 1; r < height - 1; r++)
        {
            raster[r * width] = 0f;
            raster[r * width + width - 1] = 0f;
        }
    }

    /// <summary>
    /// Rasters rented from the shared pool for one <see cref="Lift"/>, all returned together. They are large
    /// enough for the runtime's large object heap, which a fresh allocation per tile would churn. A rented
    /// array may be longer than asked for and is not cleared: every use writes it before reading it.
    /// </summary>
    private sealed class RasterRental : IDisposable
    {
        /// <summary>Pixels per raster.</summary>
        private readonly int _length;

        /// <summary>Everything rented so far.</summary>
        private readonly List<float[]> _rented = new();

        /// <summary>A rental of rasters of <paramref name="length"/> pixels.</summary>
        public RasterRental(int length) => _length = length;

        /// <summary>Another raster.</summary>
        public float[] Next()
        {
            float[] raster = ArrayPool<float>.Shared.Rent(_length);
            _rented.Add(raster);
            return raster;
        }

        /// <summary>Returns every raster to the pool.</summary>
        public void Dispose()
        {
            foreach (float[] raster in _rented) ArrayPool<float>.Shared.Return(raster);
            _rented.Clear();
        }
    }
}

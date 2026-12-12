using System;
using TerrainDiffusion.Water.Grid;
using VSTerrainDiffusion.Core;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Channel geometry from a river cell's drainage area and climate: Turc runoff, then downstream
/// hydraulic geometry (Leopold and Maddock): width 5 Q^0.5, depth 0.4 Q^0.4, velocity from
/// continuity. Depth follows discharge alone, so it only grows downstream. The centreline is the
/// river's path smoothed along itself. Uses only what one solved box holds (<see cref="BoxNetwork"/>), so every
/// chunk of the box draws a cell the same. No fused multiply-adds, so every machine gets the same numbers.
/// </summary>
public static class RiverGeometry
{
    /// <summary>
    /// Drainage within its own box, in cells, from which a column is a valley stream, by mode: 1.5, 3 and 6 km².
    /// The thresholds are areas, so a stream starts at the same size at every resolution. They are small beside
    /// a box (59 km² at the default scale), whose own drainage is all a stream is counted over.
    /// </summary>
    /// <param name="mode">The world's river mode.</param>
    /// <param name="settings">The world's settings, for its metres per block.</param>
    /// <returns>The threshold in cells; 0 when the mode has no rivers.</returns>
    public static double ThresholdCells(RiverMode mode, DiffusionWorldSettings settings)
    {
        double km2 = mode switch
        {
            RiverMode.Creek => 1.5,
            RiverMode.River => 3.0,
            RiverMode.Trunk => 6.0,
            _ => 0.0
        };
        double dx = settings.MetersPerBlock;
        return km2 * 1e6 / (dx * dx);
    }

    /// <summary>Chunks around a chunk whose river cells can reach it.</summary>
    public const int HaloChunks = 2;

    /// <summary>
    /// Blocks beyond a channel's edge it still shapes: the slope cut into its banks and their
    /// decoration (<see cref="GenDiffusionTerra.BankSlopeBlocks"/>, <see cref="GenDiffusionTerra.BankBlocks"/>).
    /// </summary>
    public const int BankMarginBlocks = 8;

    /// <summary>
    /// Widest a channel is drawn, in blocks: 93 for the halo of 2 chunks.
    /// </summary>
    /// <remarks>
    /// A column is carved by the curve from a river cell to the next one downstream
    /// (<see cref="RiverStretch"/>), and needs both cells' sizes. Every point of that curve lies within
    /// 4/3 of its chord of either end (it stays inside its Bézier hull), and the chord is at most a
    /// diagonal step plus <see cref="MaxShift"/> at each end. Half the width plus that reach plus
    /// <see cref="MaxShift"/> plus the banks (<see cref="BankMarginBlocks"/>) stays within the halo, so both cells are always among the chunks within
    /// <see cref="HaloChunks"/>, and every chunk draws a stretch the same.
    /// </remarks>
    public static int MaxWidthBlocks { get; } =
        (int)Math.Floor(2.0 * (32 * HaloChunks - MaxShift - 4.0 / 3.0 * (Math.Sqrt(2.0) + 2.0 * MaxShift) - BankMarginBlocks));

    /// <summary>Deepest a channel is cut on its centreline, in blocks.</summary>
    public const int MaxDepthBlocks = 12;

    /// <summary>
    /// Width = <see cref="WidthCoefficient"/> Q^<see cref="WidthExponent"/>, metres from m³/s.
    /// </summary>
    private const double WidthCoefficient = 5.0;

    /// <summary>Exponent of discharge in the width rule; see <see cref="WidthCoefficient"/>.</summary>
    private const double WidthExponent = 0.5;

    /// <summary>
    /// Depth = <see cref="DepthCoefficient"/> Q^<see cref="DepthExponent"/>, metres from m³/s.
    /// </summary>
    private const double DepthCoefficient = 0.4;

    /// <summary>Exponent of discharge in the depth rule; see <see cref="DepthCoefficient"/>.</summary>
    private const double DepthExponent = 0.4;

    /// <summary>Discharge, m³/s, below which a channel is a dry bed.</summary>
    private const double DryDischarge = 0.01;

    /// <summary>Whether a discharge is too little for water: a channel carrying it is a dry bed.</summary>
    /// <param name="q">The discharge, m³/s.</param>
    /// <returns>True for a dry bed.</returns>
    public static bool IsDry(double q) => !(q >= DryDischarge);

    /// <summary>A Julian year, for runoff in mm/yr to discharge in m³/s.</summary>
    private const double SecondsPerYear = 31_557_600.0;

    /// <summary>Cells upstream a bend's incoming heading is taken from.</summary>
    private const int TurnSteps = 4;

    /// <summary>Steps either way the centreline is averaged over, Gaussian weights of this spread.</summary>
    private const int SmoothSteps = 6;

    /// <summary>See <see cref="SmoothSteps"/>.</summary>
    private const double SmoothSigma = 3.0;

    /// <summary>Most a centreline point moves from its column.</summary>
    private const double MaxShift = 2.0;

    /// <summary>Gaussian weights for 0 to <see cref="SmoothSteps"/> steps away.</summary>
    private static readonly double[] SmoothWeights = BuildWeights();

    /// <summary>Computes <see cref="SmoothWeights"/>.</summary>
    private static double[] BuildWeights()
    {
        var weights = new double[SmoothSteps + 1];
        for (int i = 0; i <= SmoothSteps; i++) weights[i] = Math.Exp(-(i * i) / (2.0 * SmoothSigma * SmoothSigma));
        return weights;
    }

    /// <summary>
    /// How much a river's width and depth in metres are scaled up once routing is done, so they are
    /// measured against a player rather than against the terrain.
    /// </summary>
    /// <remarks>
    /// The water is routed on the model's terrain in real metres, and the game shows that terrain shrunk
    /// to <see cref="DiffusionWorldSettings.MetersPerBlock"/> metres a block. A river shrunk with it is a
    /// tenth of its width at 10 m a block. The channel is scaled back up by the same factor, so a river is
    /// as many blocks wide and deep as it is metres, at any resolution.
    /// </remarks>
    /// <param name="settings">The world's settings, for its horizontal and vertical metres per block.</param>
    /// <returns>The factors for width (horizontal) and depth (vertical); 1 where a scale is unset.</returns>
    public static (double Horizontal, double Vertical) HumanScale(DiffusionWorldSettings settings) =>
        settings.MetersPerBlock > 0f && settings.MetersPerBlockVertical > 0f
            ? (settings.MetersPerBlock, settings.MetersPerBlockVertical)
            : (1.0, 1.0);

    /// <summary>Mean annual runoff, mm/yr, from precipitation (mm/yr) and temperature (C) (Turc 1954).</summary>
    public static float Runoff(float precipitationMm, float temperatureC)
    {
        double p = precipitationMm, t = temperatureC;
        if (!(p > 0.0)) return 0f;
        double capacity = Math.Max(1.0, 300.0 + 25.0 * t + 0.05 * t * t * t);
        double ratio = p / capacity;
        double evaporation = Math.Min(p, p / Math.Sqrt(0.9 + ratio * ratio));
        return (float)Math.Max(0.0, p - evaporation);
    }

    /// <summary>
    /// A river cell's mean discharge, m³/s, from its summed runoff (the runoff of every cell it drains, mm/yr,
    /// each cell <see cref="DiffusionWorldSettings.MetersPerBlock"/> square).
    /// </summary>
    /// <remarks>It never falls downstream, and a confluence carries exactly what its inflows bring.</remarks>
    /// <param name="summedRunoffMm">The cell's summed runoff, mm/yr × cells.</param>
    /// <param name="settings">The world's settings.</param>
    /// <returns>The discharge, m³/s.</returns>
    public static double DischargeM3s(double summedRunoffMm, DiffusionWorldSettings settings)
    {
        double dx = settings.MetersPerBlock;
        return summedRunoffMm / 1000.0 * dx * dx / SecondsPerYear;
    }

    /// <summary>
    /// A channel's size from the water through it: width and depth by hydraulic geometry, scaled to a
    /// player's size and into blocks, and the mean speed by continuity. Both grow with the discharge alone,
    /// so a river only ever narrows going upstream.
    /// </summary>
    /// <param name="q">The discharge, m³/s (<see cref="DischargeM3s"/>).</param>
    /// <param name="settings">The world's settings.</param>
    /// <param name="widthFactor">The world's river width multiplier.</param>
    /// <param name="humanScale">Width and depth factors after routing (<see cref="HumanScale"/>).</param>
    /// <returns>The channel's size.</returns>
    public static ChannelSize Size(double q, DiffusionWorldSettings settings, float widthFactor,
                                   (double Horizontal, double Vertical) humanScale)
    {
        double width = WidthCoefficient * Math.Pow(q, WidthExponent);
        double depth = DepthCoefficient * Math.Pow(q, DepthExponent);
        bool dry = !(q >= DryDischarge);
        double velocity = dry ? 0.0 : q / (width * depth);

        // Routing is done: scale the channel up to a player's size, then into blocks of this terrain.
        double widthBlocks = Math.Min(MaxWidthBlocks, Math.Max(1.0, widthFactor * width * humanScale.Horizontal / settings.MetersPerBlock));
        double vertical = settings.MetersPerBlockVertical;
        int depthBlocks = dry || !(vertical > 0.0)
            ? 1
            : (int)Math.Clamp(Math.Round(widthFactor * depth * humanScale.Vertical / vertical), 1, MaxDepthBlocks);
        if (!dry) depthBlocks = Math.Min(MaxDepthBlocks, BowlDepth(depthBlocks));
        return new ChannelSize(widthBlocks, depthBlocks, velocity, dry);
    }

    /// <summary>
    /// A wet channel's centreline depth as cut: its hydraulic depth and <see cref="BowlExtraBlocks"/> more,
    /// at least <see cref="MinWetDepth"/>.
    /// </summary>
    /// <remarks>
    /// Hydraulic geometry makes small rivers a block deep, so their parabolic bed rounds to one flat
    /// layer of water from bank to bank. The extra blocks give every river a bowl. They are cut for the
    /// look: the speed stays that of the hydraulic section, so a lake a river runs into carries on the
    /// same current.
    /// </remarks>
    /// <param name="hydraulicBlocks">The depth from hydraulic geometry, blocks.</param>
    /// <returns>The depth, blocks.</returns>
    public static int BowlDepth(int hydraulicBlocks) => Math.Max(MinWetDepth, hydraulicBlocks + BowlExtraBlocks);

    /// <summary>Blocks a channel is cut deeper than its hydraulic depth (<see cref="BowlDepth"/>).</summary>
    private const int BowlExtraBlocks = 2;

    /// <summary>Least centreline depth of a channel carrying water, blocks.</summary>
    private const int MinWetDepth = 2;

    /// <summary>
    /// Runoff, mm/yr, a river's size is reckoned at where its own basin's is not counted: a valley stream's one
    /// width, and the fine cells of drainage a trunk's coarse discharge stands for (<see cref="CoarseOrder"/>).
    /// </summary>
    public const double TypicalRunoffMm = 300.0;

    /// <summary>
    /// The drainage area, in cells, at which a channel of typical runoff (<see cref="TypicalRunoffMm"/>) is drawn
    /// its widest (<see cref="MaxWidthBlocks"/>): where the coarse order stops counting a trunk's discharge
    /// (<see cref="CoarseOrder"/>). Past it a river is drawn as wide as a channel can be anyway, so no more of
    /// its basin is needed.
    /// </summary>
    /// <param name="settings">The world's settings.</param>
    /// <param name="widthFactor">The world's width multiplier.</param>
    /// <returns>The cap, cells.</returns>
    public static double WidestAreaCells(DiffusionWorldSettings settings, float widthFactor)
    {
        double dx = settings.MetersPerBlock;
        return Math.Max(1.0, Math.Round(AreaForWidthKm2(MaxWidthBlocks, settings, widthFactor) * 1e6 / (dx * dx)));
    }

    /// <summary>
    /// How wide, blocks, a channel of typical runoff (<see cref="TypicalRunoffMm"/>) draining
    /// <paramref name="areaKm2"/> is drawn: <see cref="Size"/>'s width for that discharge.
    /// </summary>
    /// <param name="areaKm2">The drainage area, km².</param>
    /// <param name="settings">The world's settings.</param>
    /// <param name="widthFactor">The world's width multiplier.</param>
    /// <returns>The width, blocks (1 to <see cref="MaxWidthBlocks"/>).</returns>
    public static double TypicalWidthBlocks(double areaKm2, DiffusionWorldSettings settings, float widthFactor)
    {
        double q = Math.Max(0.0, areaKm2) * 1e6 * (TypicalRunoffMm / 1000.0) / SecondsPerYear;
        return Size(q, settings, widthFactor, HumanScale(settings)).WidthBlocks;
    }

    /// <summary>The drainage area, km², at which a channel of typical runoff is drawn
    /// <paramref name="widthBlocks"/> wide (inverting <see cref="Size"/>'s width rule).</summary>
    private static double AreaForWidthKm2(double widthBlocks, DiffusionWorldSettings settings, float widthFactor)
    {
        // Size(): widthBlocks = widthFactor · WidthCoefficient · q^WidthExponent · Horizontal / MetersPerBlock
        double perRootDischarge = widthFactor * WidthCoefficient * HumanScale(settings).Horizontal / settings.MetersPerBlock;
        double q = Math.Pow(widthBlocks / perRootDischarge, 1.0 / WidthExponent);
        return q * SecondsPerYear / (TypicalRunoffMm / 1000.0) / 1e6;
    }

    /// <summary>The river cell at <paramref name="cell"/> of a solved box.</summary>
    /// <param name="net">The box's river network.</param>
    /// <param name="cell">The cell, row-major within the box.</param>
    /// <param name="topY">The water surface block.</param>
    /// <param name="channel">The channel's size there (<see cref="Size"/>, tapered by the caller).</param>
    /// <param name="inLake">Whether the cell lies under a lake: its current only, no channel.</param>
    /// <returns>The river cell.</returns>
    public static RiverCell Cell(BoxNetwork net, int cell, int topY, ChannelSize channel, bool inLake)
    {
        int size = net.Size;
        (double row, double column) = Centreline(net, cell, size);
        (double nextRow, double nextColumn) = (row, column);
        int code = net.Step(cell);
        bool flows = code >= 0;
        if (flows)
        {
            int r = cell / size + D8.RowStep[code], c = cell % size + D8.ColumnStep[code];
            // Beyond the box, the next point is that column itself: its own box smooths nothing at its edge.
            (nextRow, nextColumn) = (uint)r < (uint)size && (uint)c < (uint)size
                ? Centreline(net, r * size + c, size)
                : (r, c);
        }

        double heading = Tangent(net, cell, size, (row, column), flows ? (nextRow, nextColumn) : null);
        return new RiverCell((float)(net.BlockX + column), (float)(net.BlockZ + row), (float)(net.BlockX + nextColumn),
            (float)(net.BlockZ + nextRow), net.BlockX + cell % size, net.BlockZ + cell / size, (sbyte)code,
            (short)topY, (float)channel.WidthBlocks, (byte)channel.DepthBlocks, (float)channel.Speed,
            (float)heading, channel.Dry, (float)Turn(net, cell, size, heading), inLake);
    }

    /// <summary>
    /// The cell's position averaged along its flow path, the same number of steps up- and downstream
    /// (fewer near a box edge or the end of the path, so the line still meets the next box's and
    /// reaches the lake or sea at its end). Upstream follows the main stem (<see cref="BoxNetwork.MainInflow"/>).
    /// </summary>
    private static (double Row, double Column) Centreline(BoxNetwork net, int cell, int size)
    {
        Span<int> down = stackalloc int[SmoothSteps];
        Span<int> up = stackalloc int[SmoothSteps];

        int downCount = 0;
        for (int at = cell; downCount < SmoothSteps; downCount++)
        {
            at = net.Downstream(at);
            if (at < 0) break;
            down[downCount] = at;
        }

        int upCount = 0;
        for (int at = cell; upCount < downCount; upCount++)
        {
            at = net.MainInflow(at);
            if (at < 0) break;
            up[upCount] = at;
        }

        int steps = Math.Min(downCount, upCount);
        double row0 = cell / size, column0 = cell % size;
        double sum = SmoothWeights[0], sumRow = row0 * sum, sumColumn = column0 * sum;
        for (int i = 0; i < steps; i++)
        {
            double w = SmoothWeights[i + 1];
            sumRow += w * (down[i] / size + up[i] / size);
            sumColumn += w * (down[i] % size + up[i] % size);
            sum += 2.0 * w;
        }

        double shiftRow = sumRow / sum - row0, shiftColumn = sumColumn / sum - column0;
        double shift = Math.Sqrt(shiftRow * shiftRow + shiftColumn * shiftColumn);
        if (shift > MaxShift)
        {
            shiftRow *= MaxShift / shift;
            shiftColumn *= MaxShift / shift;
        }
        return (row0 + shiftRow, column0 + shiftColumn);
    }

    /// <summary>
    /// How the river bends at a cell: the heading downstream of it less the heading upstream, in
    /// radians wrapped to (-π, π]. Positive turns towards +Z of +X (clockwise seen from above, a right
    /// turn), negative the other way; 0 on a straight reach or at a path end.
    /// </summary>
    private static double Turn(BoxNetwork net, int cell, int size, double downstream)
    {
        int row = cell / size, column = cell % size, at = cell;
        for (int i = 0; i < TurnSteps; i++)
        {
            int best = net.MainInflow(at);
            if (best < 0) break;
            at = best;
        }
        if (at == cell) return 0.0;

        double upstream = Math.Atan2(row - at / size, column - at % size);
        double turn = downstream - upstream;
        while (turn <= -Math.PI) turn += 2.0 * Math.PI;
        while (turn > Math.PI) turn -= 2.0 * Math.PI;
        return turn;
    }

    /// <summary>
    /// The direction of the smoothed centreline through a cell, radians atan2(dz, dx): from the point
    /// upstream to the point downstream, one-sided at a path end or box edge. Each cell's comes from its
    /// own box alone, so a stretch's curve (<see cref="RiverStretch"/>) is the same from every chunk.
    /// </summary>
    /// <param name="net">The cell's box.</param>
    /// <param name="cell">The cell.</param>
    /// <param name="size">Cells per box edge.</param>
    /// <param name="point">The cell's centreline point, box row and column.</param>
    /// <param name="next">The next centreline point downstream, or null where the water goes no further.</param>
    /// <returns>The direction; 0 for a lone cell.</returns>
    private static double Tangent(BoxNetwork net, int cell, int size, (double Row, double Column) point,
                                  (double Row, double Column)? next)
    {
        int donor = net.MainInflow(cell);
        (double Row, double Column) from = donor >= 0 ? Centreline(net, donor, size) : point;
        (double Row, double Column) to = next ?? point;
        double dz = to.Row - from.Row, dx = to.Column - from.Column;
        return dx == 0.0 && dz == 0.0 ? 0.0 : Math.Atan2(dz, dx);
    }
}

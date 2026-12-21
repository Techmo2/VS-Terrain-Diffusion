using System.Collections.Generic;

namespace TerrainDiffusion.Water.Valleys;

/// <summary>
/// The coarse order: what a flood from the sea over the coarse grid says about each coarse cell (box). It is a
/// one-way valve between boxes: trunk rivers only ever step to a box that ranks lower, so they cannot loop and
/// always reach the sea, whatever the fine terrain looks like.
/// </summary>
/// <remarks>
/// Every answer must be final: the same whenever it is asked. The solver keeps what it works out from them.
/// </remarks>
public interface ICoarseOrder
{
    /// <summary>
    /// The side of the neighbour a box was flooded from, its way down the coarse tree (its <em>parent</em>);
    /// <see cref="BoxSide.None"/> for a box that is sea by the coarse map.
    /// </summary>
    /// <param name="box">The box.</param>
    /// <returns>The side, or <see cref="BoxSide.None"/>.</returns>
    int ParentSide(BoxCoord box);

    /// <summary>
    /// What a box's trunk river carries, in fine cells of drainage: the box's own share plus that of every box
    /// whose way down passes through it. Never falls from a box to its parent.
    /// </summary>
    /// <param name="box">The box.</param>
    /// <returns>The discharge.</returns>
    double Discharge(BoxCoord box);

    /// <summary>
    /// The surface of the lake a box lies in, metres: where the coarse flood has to fill a closed basin to get out
    /// of it, the basin holds a lake, filled no higher than a set depth above
    /// its floor (the rest of the way out is cut: <see cref="CanyonLevel"/>). NaN for a box in no basin. Fine ground of the
    /// box below it is lake.
    /// </summary>
    /// <param name="box">The box.</param>
    /// <returns>The lake's surface, or NaN.</returns>
    float LakeLevel(BoxCoord box) => float.NaN;

    /// <summary>
    /// The highest a box's trunk may stand, metres: the lowest lake surface (<see cref="LakeLevel"/>) of any
    /// basin its trunk drains, the box's own included. A river cannot climb out of a lake, so on the way down from
    /// one the ground is cut to this level wherever it stands higher. Positive infinity where no basin drains
    /// through the box.
    /// </summary>
    /// <param name="box">The box.</param>
    /// <returns>The level, or positive infinity.</returns>
    float CanyonLevel(BoxCoord box) => float.PositiveInfinity;

    /// <summary>Whether one box was flooded before another: it lies nearer the sea along the drainage.</summary>
    /// <param name="box">The box asked about.</param>
    /// <param name="than">The box it is compared with (a neighbour).</param>
    /// <returns>True where <paramref name="box"/> ranks strictly lower than <paramref name="than"/>.</returns>
    bool RanksBelow(BoxCoord box, BoxCoord than);
}

/// <summary>What <see cref="ValleyRivers"/> needs to know about a world.</summary>
public sealed record ValleyRiverSettings
{
    /// <summary>Box side, fine cells.</summary>
    public required int Size { get; init; }

    /// <summary>Drainage from which a valley stream is drawn, fine cells.</summary>
    public required float StreamCells { get; init; }

    /// <summary>Discharge from which a trunk is drawn, fine cells (<see cref="ICoarseOrder.Discharge"/>).</summary>
    public required double TrunkCells { get; init; }

    /// <summary>How many cells of detour a trunk takes to avoid one metre of climb on its way to the stream it
    /// joins.</summary>
    public float ClimbCost { get; init; } = 4f;

    /// <summary>How much a trunk's way across open ground wanders, 0 for none: the roughness it is routed over
    /// varies between 1 and 1 + this.</summary>
    public float Wander { get; init; } = 3f;

    /// <summary>The scale of that wandering, fine cells.</summary>
    public int WanderCells { get; init; } = 12;

    /// <summary>How much more a trunk's way pays for running along a box's side, on top of the wandering: the
    /// roughness at the side is (1 + this) times as high, falling off to none <see cref="EdgeShyCells"/> in. A way
    /// that crosses a ridge along a side cuts next to ground the neighbour beyond does not know is cut (it
    /// cannot see that passage), so the cut would end at the seam in a cliff.</summary>
    public float EdgeShyness { get; init; } = 2f;

    /// <summary>How far in from a box's side its trunks' ways pay for running along it, fine cells
    /// (<see cref="EdgeShyness"/>).</summary>
    public int EdgeShyCells { get; init; } = 16;

    /// <summary>Seeds the wandering.</summary>
    public ulong Seed { get; init; }

    /// <summary>How much trouble (metres) a box accepts on the way its trunk takes through the next box before it
    /// looks for another exit (with <see cref="Reach"/> 2).</summary>
    public float TroubleTolerance { get; init; } = 5f;

    /// <summary>How many metres of cut a metre of water standing over low ground, or arriving too low, counts
    /// for.</summary>
    public float ImpossibleWeight { get; init; } = 4f;

    /// <summary>
    /// How many boxes out a solve reads. 1: the box and its four neighbours (5 boxes); every box's trunk exit is
    /// then the one its own terrain picks. 2: their neighbours as well (13 boxes); each box then chooses its
    /// trunk exit with its neighbours in view. 3: one ring more (25 boxes); trunks then cross the lakes on the seams
    /// along their way instead of cutting through them.
    /// </summary>
    public int Reach { get; init; } = 1;

    /// <summary>How the terrain is squeezed to the trunks.</summary>
    public CarveSettings Carve { get; init; } = new();
}

/// <summary>
/// What a box does with trunks, from its own terrain and the coarse order alone, so that its neighbours can work
/// it out as well.
/// </summary>
public sealed class TrunkPlan
{
    /// <summary>The edge cell the box's trunk leaves by; −1 for a box that is sea by the coarse map.</summary>
    public int ExitCell { get; init; } = -1;

    /// <summary>The side <see cref="ExitCell"/> is on, or <see cref="BoxSide.None"/>.</summary>
    public int ExitSide { get; init; } = BoxSide.None;

    /// <summary>
    /// True where the exit is on a stream the terrain sends toward a neighbour the coarse order allows; false
    /// where there is none and the trunk is forced out.
    /// </summary>
    public bool Natural { get; init; } = true;

    /// <summary>D8 code of the way a trunk takes on down to the exit: the box's open flood, and along a forced
    /// way out the cut.</summary>
    public required sbyte[] Down { get; init; }

    /// <summary>Where an entering trunk may end its crossing: the streams (and the forced way out) that
    /// <see cref="Down"/> leads to the exit from, and the sea.</summary>
    public required bool[] Joins { get; init; }

    /// <summary>Whether a trunk that enters has anything to join (<see cref="Joins"/> is not empty).</summary>
    public bool CanJoin { get; init; }

    /// <summary>Per side a trunk enters by, the D8 code of the way of least effort from each cell to the nearest
    /// of <see cref="Joins"/>, once worked out (<see cref="ValleyRivers"/> fills it as it is asked for).</summary>
    internal sbyte[]?[] Routes { get; } = new sbyte[]?[BoxSide.Count];

    /// <summary>The cells of the box's own trunk: its main stem, and a forced way out.</summary>
    public int[] Stem { get; init; } = System.Array.Empty<int>();

    /// <summary>Per stem cell, the part of the box's own discharge the trunk has gathered by there (0 to 1).</summary>
    public double[] Share { get; init; } = System.Array.Empty<double>();

    /// <summary>The cells of a forced way out, in order down to the exit; empty where the exit is natural.</summary>
    public int[] Forced { get; init; } = System.Array.Empty<int>();
}

/// <summary>
/// A stretch of trunk taken across ground it would not naturally run over, and on to the box's exit: a trunk
/// entering from a neighbour, or a box's own forced way out.
/// </summary>
/// <param name="Box">The box it runs through.</param>
/// <param name="KnownSide">The side of that box across which the neighbour knows of this stretch too (the box the
/// trunk came from), or <see cref="BoxSide.None"/> for a stretch every neighbour can work out (a box's own forced
/// way out).</param>
/// <param name="Cells">Its cells, in order downstream.</param>
/// <param name="Water">Per cell, the trunk's water surface, metres. Never rises downstream.</param>
/// <param name="Cut">Per cell, how far the ground must be cut down for the trunk never to climb, metres.</param>
/// <param name="Fill">Per cell, how far the trunk's water stands over the ground, metres.</param>
/// <param name="StepUp">How far the water it arrives with lies below the level it has to leave at, metres (0 where
/// it arrives above it, as it should).</param>
public sealed record Passage(BoxCoord Box, int KnownSide, int[] Cells, float[] Water, float[] Cut, float[] Fill,
                             float StepUp)
{
    /// <summary>The deepest cut along the stretch, metres.</summary>
    public float DeepestCut
    {
        get
        {
            float deepest = 0f;
            foreach (float cut in Cut) deepest = System.Math.Max(deepest, cut);
            return deepest;
        }
    }

    /// <summary>The most the water stands over the ground along the stretch, metres.</summary>
    public float DeepestFill
    {
        get
        {
            float deepest = 0f;
            foreach (float fill in Fill) deepest = System.Math.Max(deepest, fill);
            return deepest;
        }
    }
}

/// <summary>What a cell of a solved box carries (<see cref="BoxRivers.Kind"/>).</summary>
public static class RiverKind
{
    /// <summary>No river.</summary>
    public const byte None = 0;

    /// <summary>A valley stream, following the terrain's own valleys.</summary>
    public const byte Stream = 1;

    /// <summary>A valley stream turned aside to another stream across ground it would not naturally take.</summary>
    public const byte Turned = 2;

    /// <summary>A trunk, carrying the coarse discharge.</summary>
    public const byte Trunk = 3;
}

/// <summary>How a stream leaving a gutter ends (<see cref="BoxRivers.Outcomes"/>).</summary>
public enum StreamOutcome
{
    /// <summary>Joins a stream of the box it enters.</summary>
    JoinsBoxStream,

    /// <summary>Joins a stream running along a seam.</summary>
    JoinsSeamStream,

    /// <summary>Reaches the sea.</summary>
    ReachesSea,

    /// <summary>Reaches a second seam with no stream to join: turned to the nearest stream.</summary>
    TurnedAside,

    /// <summary>Runs back into its own seam lake.</summary>
    ReturnsToLake,

    /// <summary>Comes round to its own gutter again.</summary>
    Circles,

    /// <summary>Leaves the terrain there is.</summary>
    LeavesData,

    /// <summary>Runs on through the neighbour to a seam this box cannot see; the neighbour knows how it ends.</summary>
    BeyondNeighbour,
}

/// <summary>
/// The water of one box (<see cref="ValleyRivers.Solve"/>). Arrays are row-major, the box's side squared.
/// </summary>
public sealed class BoxRivers
{
    /// <summary>The box.</summary>
    public required BoxCoord Box { get; init; }

    /// <summary>Box side, cells.</summary>
    public required int Size { get; init; }

    /// <summary>
    /// The box's terrain squeezed to the trunks that have to cross it or pass close by, metres: what its rivers
    /// are meant to lie on.
    /// </summary>
    public required float[] Ground { get; init; }

    /// <summary>
    /// <see cref="Ground"/> with a margin of <see cref="ValleyRivers.AroundMargin"/> cells of the neighbours'
    /// terrain around it (row-major, the box's side plus twice the margin): the neighbours' as this box squeezes
    /// them, which near a trunk crossing between the two is as the neighbour squeezes them too. For drawing what
    /// lies along the box's edges alike on both sides.
    /// </summary>
    public required float[] Around { get; init; }

    /// <summary>Standing water over <see cref="Around"/>'s cells as every box that reads them sees it, metres:
    /// each box's routing level, its own flood's lakes and the lakes on its seams (not the lakes as finally drawn,
    /// which only the box itself knows; the ground's height where none stands, NaN beyond what may be read).
    /// </summary>
    public required float[] AroundLevel { get; init; }

    /// <summary>
    /// Surface of standing water, metres: <see cref="Ground"/>, or the lake over it (the box's own lakes and
    /// those spanning its seams).
    /// </summary>
    public required float[] Level { get; init; }

    /// <summary>What each cell carries (<see cref="RiverKind"/>).</summary>
    public required byte[] Kind { get; init; }

    /// <summary>
    /// Where each river cell's water goes next: a D8 code (which may lead out of the box, into the neighbour's
    /// river there), <see cref="Grid.D8.Sink"/> where the river ends (the sea, or a lake on a seam), −1 off the
    /// rivers.
    /// </summary>
    public required sbyte[] Next { get; init; }

    /// <summary>
    /// Each river cell's water surface, metres; never rises along <see cref="Next"/> within a river. A stream's
    /// is the standing water it runs through (<see cref="Level"/>); a trunk's comes down from the level it
    /// entered the box at to the level it leaves at; a turned stream's is cut through the rise it crosses. NaN
    /// off the rivers.
    /// </summary>
    public required float[] Surface { get; init; }

    /// <summary>The trunk's discharge in fine cells of drainage; 0 off the trunk.</summary>
    public required double[] Discharge { get; init; }

    /// <summary>Local drainage of each cell within the box (with the trunk taking water on), cells: tells a
    /// stream from the ground draining into it.</summary>
    public required float[] Area { get; init; }

    /// <summary>How far the trunk is cut below the ground as it was, metres (0 where it runs on it).</summary>
    public required float[] Cut { get; init; }

    /// <summary>The box's trunk plan.</summary>
    public required TrunkPlan Plan { get; init; }

    /// <summary>The trunks neighbours send into the box, and the box's own forced way out if it has one.</summary>
    public required IReadOnlyList<Passage> Passages { get; init; }

    /// <summary>How many streams leaving a gutter of this box's seams ended each way, by
    /// <see cref="StreamOutcome"/>.</summary>
    public required int[] Outcomes { get; init; }

    /// <summary>River ends that did not go on and were turned aside to water that does (dead ends, loops).</summary>
    public int Mended { get; init; }

    /// <summary>River cells dropped because they went nowhere and there was no water to turn them to.</summary>
    public int Dropped { get; init; }

    /// <summary>What was done to hold the box's rivers in their banks (no water above the ground).</summary>
    public BankStats Banks { get; init; }
}

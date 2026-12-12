using System;
using System.Collections.Generic;
using System.Linq;
using TerrainDiffusion.Water.Grid;

namespace TerrainDiffusion.Water.Valleys;

/// <summary>
/// Trunks: where each box's trunk leaves it, the way a trunk takes through the box it enters, and the terrain
/// squeezed to fit.
/// </summary>
public sealed partial class ValleyRivers
{
    /// <summary>
    /// The roughness a box's trunks are routed over: smooth noise between 1 and 1 + the wander, the same for
    /// everyone who asks about this box. A way of least effort over it winds around the rough patches, so a trunk
    /// crossing open ground does not run in a straight line.
    /// </summary>
    private float[] Roughness(BoxCoord box)
    {
        if (_roughness.TryGetValue(box, out float[]? field)) return field;
        int spacing = Math.Max(1, _settings.WanderCells), knots = _size / spacing + 2;
        var lattice = new float[knots * knots];
        for (int k = 0; k < lattice.Length; k++) lattice[k] = Unit(Hash(_settings.Seed, box.Row, box.Column, k));

        // Bilinear interpolation of the knots up to the box
        field = new float[_cells];
        for (int row = 0; row < _size; row++)
        {
            int r = row / spacing;
            float rowPart = row / (float)spacing - r;
            for (int column = 0; column < _size; column++)
            {
                int c = column / spacing;
                float columnPart = column / (float)spacing - c;
                float upper = lattice[r * knots + c] * (1f - columnPart) + lattice[r * knots + c + 1] * columnPart;
                float lower = lattice[(r + 1) * knots + c] * (1f - columnPart) + lattice[(r + 1) * knots + c + 1] * columnPart;
                field[row * _size + column] = 1f + _settings.Wander * (upper * (1f - rowPart) + lower * rowPart);
            }
        }
        _roughness[box] = field;
        return field;
    }

    /// <summary>
    /// How much more the way of a trunk entering by <paramref name="entrySide"/> pays, in distance and climb alike,
    /// for each cell of a box: 1 + the <see cref="ValleyRiverSettings.EdgeShyness"/> at the other three sides,
    /// falling off to 1 at <see cref="ValleyRiverSettings.EdgeShyCells"/> in. The same for every box.
    /// </summary>
    /// <remarks>
    /// <para>A trunk's way through a box is known to that box and the one it comes from (<see cref="Room"/>). The
    /// boxes beyond the other sides would know it only if they could work out the plans that make it, which the
    /// reach rarely allows. A way that runs along one of those sides, as over a ridge that is lowest at the seam,
    /// is then cut next to ground the neighbour leaves standing, and ends at the seam in a cliff. Charging the
    /// climb too keeps such ways far enough in for the squeeze to slope the ground back up to the seam.</para>
    /// <para>The side it enters by costs nothing extra: running along it does no harm, as the box beyond is the
    /// one it comes from, and keeping off it would only cut deeper further in.</para>
    /// </remarks>
    private float[] EdgeShy(int entrySide)
    {
        if (_edgeShy[entrySide] is { } known) return known;
        var field = new float[_cells];
        float band = Math.Max(1, _settings.EdgeShyCells);
        for (int row = 0; row < _size; row++)
        for (int column = 0; column < _size; column++)
        {
            int cell = row * _size + column, fromSide = int.MaxValue;
            for (int side = 0; side < BoxSide.Count; side++)
            {
                if (side != entrySide) fromSide = Math.Min(fromSide, BoxSide.DistanceFrom(side, cell, _size));
            }
            field[cell] = 1f + _settings.EdgeShyness * Math.Max(1f - fromSide / band, 0f);
        }
        return _edgeShy[entrySide] = field;
    }

    /// <summary>
    /// The way a trunk entering a box by a side takes to what it may join in that box's plan: D8 codes of the way
    /// of least effort to the nearest of <see cref="TrunkPlan.Joins"/>, shy of the box's other sides
    /// (<see cref="EdgeShy"/>). Null where there is nothing to join.
    /// </summary>
    private sbyte[]? RouteIn(BoxCoord box, TrunkPlan plan, int entrySide)
    {
        if (!plan.CanJoin) return null;
        return plan.Routes[entrySide] ??= LeastEffort.Route(RouteLevel(box), plan.Joins, _settings.ClimbCost,
                                                            Roughness(box), _size, shyness: EdgeShy(entrySide));
    }

    /// <summary>A well-mixed hash of a seed, a box and an index (SplitMix64's finaliser over their sum).</summary>
    private static ulong Hash(ulong seed, int row, int column, int index)
    {
        ulong z = seed + 0x9E3779B97F4A7C15UL * ((ulong)(uint)row + 1)
                  + 0xC2B2AE3D27D4EB4FUL * ((ulong)(uint)column + 1)
                  + 0x165667B19E3779F9UL * ((ulong)(uint)index + 1);
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    /// <summary>A hash as a number in [0, 1).</summary>
    private static float Unit(ulong hash) => (hash >> 40) * (1f / (1 << 24));

    /// <summary>
    /// The sides of a land box a trunk may leave by.
    /// </summary>
    /// <remarks>
    /// Any neighbour that ranks lower in the coarse order is a safe way down (water passed down the ranks cannot
    /// loop, and reaches the sea). By preference its trunk is also no smaller than this box's (a trunk passed to
    /// it does not narrow) or it is sea; the coarse parent is always one of those. With
    /// <paramref name="mayNarrow"/> the size is not asked about: a river that narrows looks wrong, but one that
    /// leaves against its own terrain is impossible (<see cref="Options"/>).
    /// </remarks>
    /// <param name="box">The box.</param>
    /// <param name="mayNarrow">Whether a neighbour with a smaller trunk will do.</param>
    private List<int> AllowedSides(BoxCoord box, bool mayNarrow = false)
    {
        var sides = new List<int>(BoxSide.Count);
        for (int side = 0; side < BoxSide.Count; side++)
        {
            BoxCoord there = box.Neighbour(side);
            if (!_order.RanksBelow(there, box)) continue;
            if (mayNarrow || _order.ParentSide(there) < 0 || _order.Discharge(there) >= _order.Discharge(box)) sides.Add(side);
        }
        return sides;
    }

    /// <summary>
    /// Where a box's trunk could naturally leave it, as (side, position along that side), largest first: on each
    /// allowed side (<see cref="AllowedSides"/>, with <paramref name="mayNarrow"/>), the largest stream the box's
    /// own terrain sends out by it. Empty where it sends no stream out by any of them (<see cref="ForcedExit"/>).
    /// </summary>
    private List<(int Side, int Position)> ExitCandidates(BoxCoord box, BoxFlood water, bool mayNarrow = false)
    {
        var candidates = new List<(float Leaving, int Side, int Position)>(BoxSide.Count);
        foreach (int side in AllowedSides(box, mayNarrow))
        {
            int best = 0;
            float most = water.Crossing(side, 0);
            for (int k = 1; k < _size; k++)
            {
                float leaving = water.Crossing(side, k);
                if (leaving > most)
                {
                    most = leaving;
                    best = k;
                }
            }
            if (most >= _settings.StreamCells) candidates.Add((most, side, best));
        }
        candidates.Sort((a, b) => b.CompareTo(a));
        var exits = new List<(int, int)>(candidates.Count);
        foreach ((_, int side, int position) in candidates) exits.Add((side, position));
        return exits;
    }

    /// <summary>
    /// On each side a box's trunk may leave by (narrowing too), the lowest place a stream crosses it: where the
    /// box's low ground (a basin lake, a broad valley) drains out, which need not be where its largest stream
    /// does. A trunk arriving down there would otherwise have to climb to the largest stream's exit, cut through
    /// whatever lies between.
    /// </summary>
    private List<(int Side, int Position)> LowestCrossings(BoxCoord box, BoxFlood water)
    {
        var exits = new List<(int, int)>(BoxSide.Count);
        float[] level = RouteLevel(box);
        foreach (int side in AllowedSides(box, mayNarrow: true))
        {
            int best = -1;
            for (int k = 1; k < _size - 1; k++)
            {
                if (!(water.Crossing(side, k) >= _settings.StreamCells)) continue;
                if (best < 0 || level[BoxSide.Cell(side, k, _size)] < level[BoxSide.Cell(side, best, _size)]) best = k;
            }
            if (best >= 0) exits.Add((side, best));
        }
        return exits;
    }

    /// <summary>
    /// Where the trunks that may arrive in a box (from its senders, by their drafts, and from the neighbours that
    /// may send theirs although their drafts do not) would leave it: down the box flooded toward the sides its
    /// trunk may leave by (narrowing too), from where each comes in. Water arriving in a hollow of the box leaves
    /// by that hollow's outlet, though the box's own streams there may be too small to offer it as an exit.
    /// </summary>
    private List<(int Side, int Position)> ArrivalExits(BoxCoord box, List<(BoxCoord Box, TrunkPlan Plan)> senders,
                                                        List<(BoxCoord Box, int ExitCell, int ExitSide)> relying)
    {
        var exits = new List<(int, int)>();
        if (senders.Count == 0 && relying.Count == 0) return exits;
        List<int> allowed = AllowedSides(box, mayNarrow: true);
        if (allowed.Count == 0) return exits;

        float[] surface = Surface(box)!;
        var outlet = new sbyte[_cells];
        foreach (int side in allowed)
        {
            for (int k = 1; k < _size - 1; k++) outlet[BoxSide.Cell(side, k, _size)] = BoxFlood.EdgeOutlet;
        }
        BoxFlood toward = BoxFlood.Flood(surface, outlet, _size, Height(box));

        IEnumerable<(int ExitCell, int ExitSide)> arriving = senders.Select(sender => (sender.Plan.ExitCell, sender.Plan.ExitSide))
            .Concat(relying.Select(neighbour => (neighbour.ExitCell, neighbour.ExitSide)));
        foreach ((int exitCell, int exitSide) in arriving)
        {
            int position = BoxSide.RunsAlongColumns(exitSide) ? exitCell % _size : exitCell / _size;
            int entry = BoxSide.Cell(BoxSide.Opposite(exitSide), position, _size);
            int end = EndOf(toward.Direction, entry);
            if (toward.Outlet[end] != BoxFlood.EdgeOutlet) continue;
            (int, int) exit = (BoxSide.Of(end, _size), BoxSide.PositionOf(end, _size));
            if (!exits.Contains(exit)) exits.Add(exit);
        }
        return exits;
    }

    /// <summary>
    /// A trunk exit for a land box whose terrain sends no stream out by an allowed side.
    /// </summary>
    /// <remarks>
    /// Inside the box the trunk is the box's largest stream for as long as that helps; then it turns off it and
    /// is cut across to an allowed side. Turn-off and exit are the pair with the way of least effort between
    /// them, over every point of the stream and every cell of the allowed sides, among the pairs whose exit lies
    /// no higher than the turn-off (from there the cut only has to go down; where the stream has none, the water
    /// has to be raised to the exit: <see cref="Passage.StepUp"/>).
    /// </remarks>
    /// <returns>The exit side and cell, the main stem from the turn-off up (the turn-off first), and the cut from
    /// the turn-off to the exit; null where the coarse order allows no side (it never does for a land box).</returns>
    private (int Side, int ExitCell, int[] Upper, int[] Cut)? ForcedExit(BoxCoord box, BoxFlood water)
    {
        var target = new bool[_cells];
        bool any = false;
        foreach (int side in AllowedSides(box))
        {
            for (int k = 1; k < _size - 1; k++) target[BoxSide.Cell(side, k, _size)] = true;
            any = true;
        }
        if (!any) return null;
        var effort = new float[_cells];
        float[] level = RouteLevel(box);
        sbyte[] route = LeastEffort.Route(level, target, _settings.ClimbCost, Roughness(box), _size, effort);

        // The box's largest stream, from where it leaves the box up to its source
        int mouth = 0;
        float most = -1f;
        for (int cell = 0; cell < _cells; cell++)
        {
            float leaving = water.Outlet[cell] == BoxFlood.EdgeOutlet ? water.Area[cell] : 0f;
            if (leaving > most)
            {
                most = leaving;
                mouth = cell;
            }
        }
        int[] stem = water.MainStem(mouth, _settings.StreamCells);

        // The turn-off with the least effort to an exit, among those lying no lower than the exit they reach
        int turn = -1, anyTurn = 0;
        for (int k = 0; k < stem.Length; k++)
        {
            if (effort[stem[k]] < effort[stem[anyTurn]]) anyTurn = k;
            bool downhill = level[stem[k]] >= level[EndOf(route, stem[k])];
            if (downhill && (turn < 0 || effort[stem[k]] < effort[stem[turn]])) turn = k;
        }
        if (turn < 0) turn = anyTurn;

        int[] cut = BoxFlood.Follow(route, _size, stem[turn]);
        int exitCell = cut[^1];
        return (BoxSide.Of(exitCell, _size), exitCell, stem[turn..], cut);
    }

    /// <summary>The cell a direction field leads to from a cell.</summary>
    private int EndOf(sbyte[] direction, int cell)
    {
        ReadOnlySpan<int> rowStep = D8.RowStep, columnStep = D8.ColumnStep;
        for (int steps = 0; steps < _cells; steps++)
        {
            int code = direction[cell];
            if (!D8.IsStep(code)) break;
            cell += rowStep[code] * _size + columnStep[code];
        }
        return cell;
    }

    /// <summary>
    /// A box's trunk plan for a given natural exit, or with <paramref name="choice"/> null for a box that has
    /// none. A land box with no sea of its own is then forced out. A box with sea in it (or sea by the coarse
    /// map) has no way out and needs none: its trunks end in its own sea, and its own water reaches it as valley
    /// streams. Forcing such a box out drew a second river to the sea beside the one that had already arrived.
    /// Reads the box alone.
    /// </summary>
    private TrunkPlan BuildPlan(BoxCoord box, (int Side, int Position)? choice)
    {
        BoxFlood water = Open(box)!;
        float[] height = Height(box)!;
        var down = (sbyte[])water.Direction.Clone();
        var joins = new bool[_cells];
        bool anyJoin = false;
        for (int cell = 0; cell < _cells; cell++)
        {
            joins[cell] = height[cell] <= 0f;
            anyJoin |= joins[cell];
        }

        int exitCell = -1, exitSide = BoxSide.None;
        bool natural = true;
        int[] stem = Array.Empty<int>(), forced = Array.Empty<int>();
        double[] share = Array.Empty<double>();
        if (choice is { } exit)
        {
            exitSide = exit.Side;
            exitCell = BoxSide.Cell(exit.Side, exit.Position, _size);
            stem = water.MainStem(exitCell, _settings.StreamCells);
            share = GatheredShare(water, stem, exitCell);
            // An entering trunk may join any stream that runs to the exit (and the exit itself, if no stream does)
            JoinStreams(water, exitCell, joins);
            joins[exitCell] = true;
            anyJoin = true;
        }
        else if (_order.ParentSide(box) >= 0 && !anyJoin && ForcedExit(box, water) is { } way)
        {
            natural = false;
            exitSide = way.Side;
            exitCell = way.ExitCell;
            forced = way.Cut;
            int turn = forced[0], above = way.Upper.Length - 1;
            stem = new int[above + forced.Length];
            share = new double[stem.Length];
            Array.Copy(way.Upper, 1, stem, 0, above);
            Array.Copy(GatheredShare(water, way.Upper, turn), 1, share, 0, above);
            for (int k = 0; k < forced.Length; k++)
            {
                stem[above + k] = forced[k];
                // Below a stream the cut carries all it gathered. Where the box has no stream to turn off, the
                // trunk gathers the box's water along the cut instead, so it does not begin at full size
                share[above + k] = above > 0 ? 1.0 : (k + 1.0) / forced.Length;
                // Down the cut the trunk goes the cut's way, whatever the open flood says there
                down[forced[k]] = k + 1 < forced.Length ? StepCode(forced[k], forced[k + 1]) : D8.Sink;
                joins[forced[k]] = true;
            }
            // An entering trunk may join the cut, or any stream that runs to the turn-off
            JoinStreams(water, turn, joins);
            anyJoin = true;
        }

        if (exitCell < 0 && anyJoin)
        {
            // The box's trunks end in its own sea: one that enters may join any stream that runs there
            JoinStreamsToSea(water, joins);
        }

        return new TrunkPlan
        {
            ExitCell = exitCell,
            ExitSide = exitSide,
            Natural = natural,
            Down = down,
            Joins = joins,
            CanJoin = anyJoin,
            Stem = stem,
            Share = share,
            Forced = forced,
        };
    }

    /// <summary>
    /// The part of the box's own discharge its trunk has gathered by each cell of its stem: none at the stem's
    /// head, all of it at <paramref name="mouth"/>, and between them by how much more of the box drains through
    /// the cell than through the head.
    /// </summary>
    /// <remarks>
    /// A stem starts where a valley stream does, so it starts as one: its trunk grows out of a stream along the
    /// stem instead of beginning at once with a good part of the box's discharge, which would draw a wide river
    /// from nothing.
    /// </remarks>
    /// <param name="water">The box's open flood.</param>
    /// <param name="stem">The stem's cells, downstream first.</param>
    /// <param name="mouth">The cell the stem ends at (its first).</param>
    /// <returns>Per stem cell, the share gathered, 0 to 1.</returns>
    private static double[] GatheredShare(BoxFlood water, int[] stem, int mouth)
    {
        var share = new double[stem.Length];
        double head = water.Area[stem[^1]], span = water.Area[mouth] - head;
        for (int k = 0; k < stem.Length; k++)
        {
            share[k] = span > 0.0 ? Math.Clamp((water.Area[stem[k]] - head) / span, 0.0, 1.0) : 1.0;
        }
        return share;
    }

    /// <summary>Adds to <paramref name="joins"/> the streams of a flood that run to the box's own sea.</summary>
    private void JoinStreamsToSea(BoxFlood water, bool[] joins)
    {
        // Per cell: 0 not looked at, 1 runs to the sea, 2 leaves by an edge
        var ends = new byte[_cells];
        ReadOnlySpan<int> rowStep = D8.RowStep, columnStep = D8.ColumnStep;
        var path = new List<int>();
        for (int cell = 0; cell < _cells; cell++)
        {
            if (!(water.Area[cell] >= _settings.StreamCells) || joins[cell]) continue;
            path.Clear();
            int at = cell;
            while (ends[at] == 0 && D8.IsStep(water.Direction[at]) && path.Count < _cells)
            {
                path.Add(at);
                at += rowStep[water.Direction[at]] * _size + columnStep[water.Direction[at]];
            }
            byte end = ends[at] != 0 ? ends[at] : water.Outlet[at] == BoxFlood.SeaOutlet ? (byte)1 : (byte)2;
            foreach (int passed in path) ends[passed] = end;
            if (end == 1) joins[cell] = true;
        }
    }

    /// <summary>Adds to <paramref name="joins"/> the streams of a flood that run to a cell.</summary>
    private void JoinStreams(BoxFlood water, int cell, bool[] joins)
    {
        bool[] catchment = water.DrainsTo(cell);
        for (int k = 0; k < _cells; k++)
        {
            if (catchment[k] && water.Area[k] >= _settings.StreamCells) joins[k] = true;
        }
    }

    /// <summary>
    /// A box's trunk plan as it would be from its own terrain alone: leaving on its largest candidate stream.
    /// Null where it has no terrain. What its neighbours judge their own exits against.
    /// </summary>
    private TrunkPlan? Draft(BoxCoord box)
    {
        BoxFlood? water = Open(box);                    // also the check that the box may be read
        if (_drafts.TryGetValue(box, out TrunkPlan? draft)) return draft;
        if (water != null)
        {
            List<(int, int)> candidates = _order.ParentSide(box) >= 0 ? ExitCandidates(box, water) : new();
            draft = BuildPlan(box, candidates.Count > 0 ? candidates[0] : null);
        }
        _drafts[box] = draft;
        return draft;
    }

    /// <summary>
    /// How bad a trunk's way through a box is, metres: its deepest cut, and several times over what water cannot
    /// do at all (standing over low ground, arriving below the level it has to leave at).
    /// </summary>
    private float Trouble(Passage? passage) => passage == null
        ? 0f
        : passage.DeepestCut + _settings.ImpossibleWeight * (passage.DeepestFill + passage.StepUp);

    /// <summary>
    /// The neighbours whose trunk leaves toward a box, with their plans, taking each neighbour's plan from
    /// <paramref name="planOf"/> (<see cref="Draft"/> or <see cref="Plan"/>).
    /// </summary>
    private List<(BoxCoord Box, TrunkPlan Plan)> Senders(BoxCoord box, Func<BoxCoord, TrunkPlan?> planOf)
    {
        var senders = new List<(BoxCoord, TrunkPlan)>(BoxSide.Count);
        for (int side = 0; side < BoxSide.Count; side++)
        {
            BoxCoord neighbour = box.Neighbour(side);
            if (_order.Discharge(neighbour) < _settings.TrunkCells) continue;
            TrunkPlan? plan = planOf(neighbour);
            if (plan != null && plan.ExitSide == BoxSide.Opposite(side)) senders.Add((neighbour, plan));
        }
        return senders;
    }

    /// <summary>
    /// A box's trunk plan; null where it has no terrain.
    /// </summary>
    /// <remarks>
    /// <para>With a reach of 2, each way out (<see cref="Options"/>) is judged by the trouble it gives: to the
    /// box's own trunk on its way through the box it enters (and through this box, for a forced way out), and to
    /// the trunks that neighbours send in, on their way to that exit. The box takes the first that gives no
    /// trouble to speak of, otherwise the one that gives the least. Water standing over low ground counts
    /// several times over a cut (<see cref="ValleyRiverSettings.ImpossibleWeight"/>), so an exit whose way on
    /// would hold a river above the land loses to one that cuts.</para>
    /// <para>The neighbours are taken at their draft plans, which their own terrain fixes, so this reads the box
    /// and its four neighbours and no further: a box two away from the one being solved is never asked for its
    /// plan, only for its terrain. A neighbour that ends up leaving its draft makes the judgement wrong, never
    /// the result inconsistent: everyone works out the same final plans. To keep such wrong judgements rare, a box
    /// also counts the trouble each way out gives the neighbours that may send their trunk in although their
    /// drafts do not (<see cref="Relying"/>).</para>
    /// </remarks>
    private TrunkPlan? Plan(BoxCoord box)
    {
        TrunkPlan? draft = Draft(box);
        if (_plans.TryGetValue(box, out TrunkPlan? plan)) return plan;
        plan = draft;
        if (_settings.Reach >= 2 && draft is { ExitCell: >= 0 })
        {
            List<(BoxCoord Box, TrunkPlan Plan)> senders = Senders(box, Draft);
            List<(BoxCoord Box, int ExitCell, int ExitSide)> relying = Relying(box, senders);
            float least = float.PositiveInfinity;
            foreach (TrunkPlan candidate in Options(box, draft, () => ArrivalExits(box, senders, relying)))
            {
                float trouble = Trouble(WayThrough(box, candidate.ExitCell, candidate.ExitSide,
                                                   Draft(box.Neighbour(candidate.ExitSide))));
                if (!candidate.Natural) trouble += Trouble(ForcedPassage(box, candidate));
                foreach ((BoxCoord sender, TrunkPlan senderPlan) in senders)
                {
                    trouble += Trouble(WayThrough(sender, senderPlan.ExitCell, senderPlan.ExitSide, candidate));
                }
                // And to the neighbours that may send their trunk here although their drafts do not
                foreach ((BoxCoord neighbour, int exitCell, int exitSide) in relying)
                {
                    trouble += Trouble(WayThrough(neighbour, exitCell, exitSide, candidate));
                }
                if (trouble < least)
                {
                    plan = candidate;
                    least = trouble;
                }
                // Options come best first: the first good one will do
                if (trouble <= _settings.TroubleTolerance) break;
            }
        }
        _plans[box] = plan;
        return plan;
    }

    /// <summary>
    /// The neighbours that may send their trunk into a box although their drafts do not: every exit by which one
    /// could naturally leave toward the box (<see cref="ExitCandidates"/>, narrowing too).
    /// </summary>
    /// <remarks>
    /// A neighbour chooses its exit with this box's draft in view (<see cref="Plan"/>), and may leave its own
    /// draft to send its trunk here. Should this box then leave by another exit than its draft, that trunk's way
    /// would lead somewhere else, perhaps over a ridge; should it keep a draft that is hard to reach from where
    /// that trunk comes in, the trunk is cut all the way to it. So a box weighs those ways too.
    /// </remarks>
    private List<(BoxCoord Box, int ExitCell, int ExitSide)> Relying(BoxCoord box,
                                                                   List<(BoxCoord Box, TrunkPlan Plan)> senders)
    {
        var relying = new List<(BoxCoord, int, int)>();
        for (int side = 0; side < BoxSide.Count; side++)
        {
            BoxCoord neighbour = box.Neighbour(side);
            if (_order.Discharge(neighbour) < _settings.TrunkCells || _order.ParentSide(neighbour) < 0) continue;
            if (senders.Exists(sender => sender.Box == neighbour)) continue;
            BoxFlood? water = Open(neighbour);
            if (water == null) continue;
            int toward = BoxSide.Opposite(side);
            foreach ((int exitSide, int position) in ExitCandidates(neighbour, water, mayNarrow: true))
            {
                if (exitSide == toward) relying.Add((neighbour, BoxSide.Cell(exitSide, position, _size), exitSide));
            }
        }
        return relying;
    }

    /// <summary>
    /// The ways a land box's trunk may leave it, best first: the draft; the other natural exits on sides whose
    /// trunk is as large, largest first; then the natural exits on sides that rank lower but carry a smaller
    /// trunk (the river narrows, but goes the way the land goes); then the lowest stream crossing of each side
    /// (<see cref="LowestCrossings"/>) and where arriving trunks drain out (<paramref name="arrivals"/>); then, for
    /// a box whose draft is natural, the forced way out over the least rise (<see cref="ForcedExit"/>).
    /// </summary>
    /// <param name="box">The box.</param>
    /// <param name="draft">Its draft plan (<see cref="Draft"/>), which leaves it.</param>
    /// <param name="arrivals">Further natural exits: where trunks that may arrive drain out
    /// (<see cref="ArrivalExits"/>); worked out only if the options get that far.</param>
    private IEnumerable<TrunkPlan> Options(BoxCoord box, TrunkPlan draft, Func<List<(int Side, int Position)>> arrivals)
    {
        yield return draft;
        BoxFlood water = Open(box)!;
        List<(int Side, int Position)> asLarge = ExitCandidates(box, water);
        foreach ((int Side, int Position) exit in asLarge)
        {
            if (BoxSide.Cell(exit.Side, exit.Position, _size) != draft.ExitCell) yield return BuildPlan(box, exit);
        }
        var offered = new List<(int Side, int Position)>(asLarge);
        foreach ((int Side, int Position) exit in ExitCandidates(box, water, mayNarrow: true))
        {
            if (!offered.Contains(exit) && BoxSide.Cell(exit.Side, exit.Position, _size) != draft.ExitCell)
            {
                offered.Add(exit);
                yield return BuildPlan(box, exit);
            }
        }
        foreach ((int Side, int Position) exit in LowestCrossings(box, water).Concat(arrivals()))
        {
            if (!offered.Contains(exit) && BoxSide.Cell(exit.Side, exit.Position, _size) != draft.ExitCell)
            {
                offered.Add(exit);
                yield return BuildPlan(box, exit);
            }
        }
        if (draft.Natural && BuildPlan(box, null) is { ExitCell: >= 0, Natural: false } forced) yield return forced;
    }

    /// <summary>
    /// The water surface of a trunk along a way through a box, and what the ground needs for it.
    /// </summary>
    /// <remarks>
    /// <para>The water arrives at one level and has to come down to the level it leaves at without climbing. Its
    /// surface is therefore the lowest ground met so far, held between those two levels: where the ground is
    /// higher it is cut, where lower the water stands over it.</para>
    /// <para>Water that has been through a basin lake cannot stand above it. A trunk that arrives carrying a
    /// lake's water (<paramref name="carried"/>, the level of the lowest lake it has been through, or positive
    /// infinity) is held at or below that level from the start; from the first cell under the box's own basin
    /// lake on, or from where it joins the box's own trunk where that carries the lake's water
    /// (<paramref name="joins"/>), it is held at or below the box's canyon level
    /// (<see cref="ICoarseOrder.CanyonLevel"/>). The ground is cut to it. A trunk on its way down into a lake is
    /// left as it is.</para>
    /// </remarks>
    private Passage Profile(BoxCoord box, int knownSide, int[] cells, float arriving, float leaving, float carried,
                            int joins = int.MaxValue)
    {
        float canyon = _order.CanyonLevel(box);
        int lakeFrom = -1;
        for (int k = 0; k < cells.Length && lakeFrom < 0 && canyon < carried; k++)
        {
            if (UnderBasinLake(box, cells[k]) || k >= joins) lakeFrom = k;
        }
        float lastCap = lakeFrom >= 0 ? canyon : carried;
        leaving = Math.Min(leaving, lastCap);
        arriving = Math.Min(arriving, carried);

        float[] level = RouteLevel(box);
        var water = new float[cells.Length];
        var cut = new float[cells.Length];
        var fill = new float[cells.Length];
        float lowest = float.PositiveInfinity, ceiling = Math.Max(arriving, leaving);
        for (int k = 0; k < cells.Length; k++)
        {
            float surface = level[cells[k]];
            float cap = k == 0 ? carried : k == lakeFrom ? canyon : float.PositiveInfinity;
            lowest = Math.Min(lowest, Math.Min(surface, cap));
            water[k] = Math.Clamp(lowest, leaving, ceiling);
            cut[k] = Math.Max(surface - water[k], 0f);
            fill[k] = Math.Max(water[k] - surface, 0f);
        }
        return new Passage(box, knownSide, cells, water, cut, fill, Math.Max(leaving - arriving, 0f));
    }

    /// <summary>
    /// The way a trunk leaving <paramref name="source"/> by an exit cell takes through the box beyond, given that
    /// box's plan: across to the nearest stream that runs to that box's exit (by the way of least effort), then
    /// down it. Null where that box has no terrain, or nothing for a trunk to join (sea by the coarse map, with no
    /// sea in it), or where the exit cell is itself sea, so there is no trunk left to take on.
    /// </summary>
    /// <param name="source">The box the trunk leaves.</param>
    /// <param name="exitCell">The cell it leaves by.</param>
    /// <param name="exitSide">The side it leaves by.</param>
    /// <param name="targetPlan">The plan of the box beyond.</param>
    /// <param name="settled">Whether both plans are the boxes' final ones: the trunk then arrives and leaves at
    /// the boxes' exit levels (<see cref="ExitLevel"/>); while plans are being chosen, at the routing level of
    /// the cells it leaves by.</param>
    private Passage? WayThrough(BoxCoord source, int exitCell, int exitSide, TrunkPlan? targetPlan, bool settled = false)
    {
        if (targetPlan is not { CanJoin: true }) return null;
        if (Height(source)![exitCell] <= 0f) return null;   // the exit lies in the sea: the trunk has already arrived
        BoxCoord target = source.Neighbour(exitSide);
        int position = BoxSide.RunsAlongColumns(exitSide) ? exitCell % _size : exitCell / _size;
        int entry = BoxSide.Cell(BoxSide.Opposite(exitSide), position, _size);
        int[] cells = BoxFlood.Follow(RouteIn(target, targetPlan, BoxSide.Opposite(exitSide))!, _size, entry);
        int joined = int.MaxValue;
        if (Height(target)![cells[^1]] > 0f)
        {
            // Joined a stream that runs to the exit: on down it
            int[] onward = BoxFlood.Follow(targetPlan.Down, _size, cells[^1]);
            joined = cells.Length - 1;
            Array.Resize(ref cells, joined + onward.Length);
            Array.Copy(onward, 1, cells, joined + 1, onward.Length - 1);
        }
        bool endsAtExit = targetPlan.ExitCell == cells[^1];
        // From where it joins the target's own trunk on, it carries the lake water that trunk carries: where the
        // trunk's stem runs under the target's basin lake. (Lake water brought in by another box's trunk is that
        // trunk's own cap; where the two share cells the lower water is the river's.)
        if (!CarriesOwnLake(target, targetPlan)) joined = int.MaxValue;
        float leaving = !endsAtExit ? 0f                                            // the sea
            : settled ? ExitLevel(target) : RouteLevel(target)[cells[^1]];
        float arriving = settled ? ExitLevel(source) : RouteLevel(source)[exitCell];
        // The trunk of a box with a basin lake upstream carries that lake's water
        return Profile(target, BoxSide.Opposite(exitSide), cells, arriving, leaving, _order.CanyonLevel(source),
                       endsAtExit ? joined : int.MaxValue);
    }

    /// <summary>
    /// The level a box's trunk leaves it at, metres, the same for every box that asks: the routing level of its
    /// exit cell, and no higher than the water that has to get there (NaN where it has no exit). That is the
    /// level of its forced way out's turn-off, and that of the exit of every neighbour whose draft
    /// (<see cref="Draft"/>) sends its trunk in.
    /// </summary>
    /// <remarks>
    /// <para>Water arriving lower than its box's exit cannot climb to it: the exit is cut down to it. The box
    /// beyond has to know, or the trunk would step up at the seam into it. It does, as far as its reach lets it:
    /// a box's plan needs the boxes two away from it, so the box beyond can work out this box's plan but not those
    /// of the boxes sending in, only their drafts. A sender that left its draft for this box, or a trunk lowered on
    /// its way through two boxes in a row, can still step up; both are rare (<see cref="Relying"/> keeps boxes
    /// near their drafts).</para>
    /// </remarks>
    private float ExitLevel(BoxCoord box)
    {
        TrunkPlan? plan = Plan(box);
        if (_exitLevels.TryGetValue(box, out float exit)) return exit;
        exit = float.NaN;
        if (plan is { ExitCell: >= 0 })
        {
            float[] level = RouteLevel(box);
            exit = level[plan.ExitCell];
            if (!plan.Natural) exit = Math.Min(exit, level[plan.Forced[0]]);
            foreach ((BoxCoord sender, TrunkPlan draft) in Senders(box, Draft))
            {
                if (Height(sender)![draft.ExitCell] > 0f) exit = Math.Min(exit, RouteLevel(sender)[draft.ExitCell]);
            }
        }
        _exitLevels[box] = exit;
        return exit;
    }

    /// <summary>Whether a box's own trunk carries the water of its basin lake: its stem runs under it.</summary>
    private bool CarriesOwnLake(BoxCoord box, TrunkPlan plan)
    {
        foreach (int cell in plan.Stem)
        {
            if (UnderBasinLake(box, cell)) return true;
        }
        return false;
    }

    /// <summary>
    /// The way the trunk of <paramref name="source"/> takes through the box it leaves toward
    /// (<see cref="WayThrough"/>, with both boxes' final plans). Null where it sends no trunk.
    /// </summary>
    private Passage? PassageOf(BoxCoord source)
    {
        TrunkPlan? plan = Plan(source);
        if (plan == null || plan.ExitCell < 0) return null;
        return WayThrough(source, plan.ExitCell, plan.ExitSide, Plan(source.Neighbour(plan.ExitSide)), settled: true);
    }

    /// <summary>A box's own forced way out, as a passage: from the level of the turn-off down to that of the exit
    /// (with <paramref name="settled"/>, for the box's final plan, its exit level: <see cref="ExitLevel"/>).</summary>
    private Passage ForcedPassage(BoxCoord box, TrunkPlan plan, bool settled = false)
    {
        float[] level = RouteLevel(box);
        // It carries lake water where a lower basin drains into the box, or its stem crossed the box's own lake
        float canyon = _order.CanyonLevel(box), own = _order.LakeLevel(box);
        float carried = canyon < own || float.IsNaN(own) ? canyon : float.PositiveInfinity;
        for (int k = 0; k < plan.Stem.Length && float.IsPositiveInfinity(carried); k++)
        {
            if (plan.Stem[k] == plan.Forced[0]) break;
            if (UnderBasinLake(box, plan.Stem[k])) carried = canyon;
        }
        float leaving = settled ? ExitLevel(box) : level[plan.ExitCell];
        return Profile(box, BoxSide.None, plan.Forced, level[plan.Forced[0]], leaving, carried);
    }

    /// <summary>
    /// The trunk of the box being solved: its discharge and cut per cell, and its passages (the trunks neighbours
    /// send in, and the box's own forced way out).
    /// </summary>
    private (double[] Discharge, float[] Cut, List<Passage> Passages) Trunk(BoxCoord home, TrunkPlan plan)
    {
        var discharge = new double[_cells];
        var cut = new float[_cells];

        // Trunks the neighbours send in, each carrying its coarse discharge down its passage
        var passages = new List<Passage>();
        foreach ((BoxCoord sender, _) in Senders(home, Plan))
        {
            Passage? passage = PassageOf(sender);
            if (passage == null) continue;
            passages.Add(passage);
            double carried = _order.Discharge(sender);
            foreach (int cell in passage.Cells) discharge[cell] += carried;
        }

        if (plan.ExitCell >= 0)
        {
            // The box's own share grows along its stem to the exit, so that what leaves is what the coarse order
            // promises the next box
            double promised = _order.Discharge(home);
            double own = Math.Max(promised - discharge[plan.ExitCell], 0.0);
            for (int k = 0; k < plan.Stem.Length; k++) discharge[plan.Stem[k]] += own * plan.Share[k];
            // Never more than that promise: what leaves here cannot exceed what arrives next door
            for (int cell = 0; cell < _cells; cell++) discharge[cell] = Math.Min(discharge[cell], promised);
            if (!plan.Natural) passages.Add(ForcedPassage(home, plan, settled: true));
        }

        foreach (Passage passage in passages)
        {
            for (int k = 0; k < passage.Cells.Length; k++)
            {
                cut[passage.Cells[k]] = Math.Max(cut[passage.Cells[k]], passage.Cut[k]);
            }
        }
        return (discharge, cut, passages);
    }

    /// <summary>
    /// Per cell of the box being solved with its margin (<paramref name="wide"/> cells a side, the box at
    /// <paramref name="pad"/>), how far it lies from ground outside the boxes that know a passage, cells (a
    /// chamfer distance): the room the passage's squeeze has.
    /// </summary>
    private float[] Room(int wide, int pad, BoxCoord home, IReadOnlyCollection<BoxCoord> known)
    {
        var room = new float[wide * wide];
        for (int row = 0; row < wide; row++)
        for (int column = 0; column < wide; column++)
        {
            // Which box the cell lies in, relative to the box being solved
            int boxRow = home.Row + FloorDiv(row - pad, _size), boxColumn = home.Column + FloorDiv(column - pad, _size);
            var box = new BoxCoord(boxRow, boxColumn);
            room[row * wide + column] = known.Contains(box) ? float.PositiveInfinity : 0f;
        }
        const float straight = 1f, diagonal = 1.41421356f;
        for (int row = 0; row < wide; row++)
        for (int column = 0; column < wide; column++)
        {
            int at = row * wide + column;
            float best = room[at];
            if (column > 0) best = Math.Min(best, room[at - 1] + straight);
            if (row > 0)
            {
                best = Math.Min(best, room[at - wide] + straight);
                if (column > 0) best = Math.Min(best, room[at - wide - 1] + diagonal);
                if (column < wide - 1) best = Math.Min(best, room[at - wide + 1] + diagonal);
            }
            room[at] = best;
        }
        for (int row = wide - 1; row >= 0; row--)
        for (int column = wide - 1; column >= 0; column--)
        {
            int at = row * wide + column;
            float best = room[at];
            if (column < wide - 1) best = Math.Min(best, room[at + 1] + straight);
            if (row < wide - 1)
            {
                best = Math.Min(best, room[at + wide] + straight);
                if (column < wide - 1) best = Math.Min(best, room[at + wide + 1] + diagonal);
                if (column > 0) best = Math.Min(best, room[at + wide - 1] + diagonal);
            }
            room[at] = best;
        }
        return room;
    }

    /// <summary>Integer division rounding toward negative infinity.</summary>
    private static int FloorDiv(int value, int divisor) => value >= 0 ? value / divisor : -((-value + divisor - 1) / divisor);

    /// <summary>
    /// The box's terrain squeezed to the trunks that have to cross it (<see cref="ValleyCarve"/>).
    /// </summary>
    /// <remarks>
    /// <para>A squeeze reaches some way from its river, across box edges too, so the box must also be squeezed
    /// for rivers next door, and its neighbours for its own. That only works for rivers both boxes can work
    /// out:</para>
    /// <list type="bullet">
    /// <item>a trunk's passage through the box it enters is known to that box and to the box it came from. Its
    /// mask may cross the edge between those two and fades out toward the others (<see cref="Room"/>);</item>
    /// <item>a box's own forced way out depends on that box alone, so every neighbour knows it. Its mask is
    /// free.</item>
    /// </list>
    /// <para>So the box is squeezed for: the passages through it, its own trunk's passage through the next box,
    /// and its neighbours' forced ways out.</para>
    /// </remarks>
    /// <returns>The box's squeezed terrain, and the same with a margin of <see cref="AroundMargin"/> cells of
    /// its neighbours' terrain as this box squeezes it (<see cref="BoxRivers.Around"/>).</returns>
    private (float[] Home, float[] Around) Squeezed(BoxCoord home, List<Passage> passages)
    {
        int size = _size, pad = Math.Max((int)Math.Ceiling(_settings.Carve.MaxReach), AroundMargin), wide = size + 2 * pad;
        var sources = new List<Passage>(passages);
        if (PassageOf(home) is { } own) sources.Add(own);
        for (int side = 0; side < BoxSide.Count; side++)
        {
            BoxCoord neighbour = home.Neighbour(side);
            TrunkPlan? plan = Plan(neighbour);
            if (plan is { Natural: false }) sources.Add(ForcedPassage(neighbour, plan, settled: true));
        }
        float[] height = Height(home)!;

        // The box with a margin of its neighbours' terrain around it (its own edge repeated where there is none)
        var ground = new float[wide * wide];
        for (int row = 0; row < wide; row++)
        {
            int r = Math.Clamp(row - pad, 0, size - 1);
            for (int column = 0; column < wide; column++)
            {
                ground[row * wide + column] = height[r * size + Math.Clamp(column - pad, 0, size - 1)];
            }
        }
        for (int side = 0; side < BoxSide.Count; side++)
        {
            float[]? beside = Height(home.Neighbour(side));
            if (beside == null) continue;
            int top = pad + BoxSide.RowStep[side] * size, left = pad + BoxSide.ColumnStep[side] * size;
            int r0 = Math.Max(top, 0), r1 = Math.Min(top + size, wide), c0 = Math.Max(left, 0), c1 = Math.Min(left + size, wide);
            for (int row = r0; row < r1; row++)
            {
                Array.Copy(beside, (row - top) * size + c0 - left, ground, row * wide + c0, c1 - c0);
            }
        }

        // Every source's cells that fall on the padded box, with the level each needs and the ground its mask must
        // keep out of. Cells under standing water the trunk crosses on its surface are kept as they are: the lake
        // carries the trunk there, and its bed stays. Where the trunk runs lower (held down by a canyon), the lake
        // drains into its cut, which goes through the bed like any other ground
        // The room each passage's squeeze has, one per set of boxes that know a passage: a passage through a box,
        // that box and the one it came from; a box's forced way out, that box and its neighbours (each works out
        // its plan)
        var rooms = new List<float[]?>();
        var roomIndex = new Dictionary<(BoxCoord, int), int>();
        var river = new List<int>();
        var water = new List<float>();
        var roomOf = new List<int>();
        var keep = new List<int>();
        foreach (Passage passage in sources)
        {
            int rowShift = (passage.Box.Row - home.Row) * size + pad, columnShift = (passage.Box.Column - home.Column) * size + pad;
            if (!roomIndex.TryGetValue((passage.Box, passage.KnownSide), out int known))
            {
                var knowing = new List<BoxCoord> { passage.Box };
                if (passage.KnownSide >= 0) knowing.Add(passage.Box.Neighbour(passage.KnownSide));
                else for (int side = 0; side < BoxSide.Count; side++) knowing.Add(passage.Box.Neighbour(side));
                known = rooms.Count;
                roomIndex[(passage.Box, passage.KnownSide)] = known;
                rooms.Add(Room(wide, pad, home, knowing));
            }
            for (int k = 0; k < passage.Cells.Length; k++)
            {
                int r = passage.Cells[k] / size + rowShift, c = passage.Cells[k] % size + columnShift;
                if ((uint)r >= (uint)wide || (uint)c >= (uint)wide) continue;
                if (CrossesOnSurface(passage, k))
                {
                    keep.Add(r * wide + c);
                    continue;
                }
                river.Add(r * wide + c);
                water.Add(passage.Water[k]);
                roomOf.Add(known);
            }
        }
        float[] squeezed = river.Count == 0
            ? ground
            : ValleyCarve.Squeeze(ground, wide, wide, river.ToArray(), water.ToArray(), _settings.Carve,
                                  roomOf.ToArray(), rooms, keep.ToArray());
        var result = new float[_cells];
        for (int row = 0; row < size; row++) Array.Copy(squeezed, (row + pad) * wide + pad, result, row * size, size);

        // And a margin around it, for what is drawn along its edges
        int margin = AroundMargin, around = size + 2 * margin, skip = pad - margin;
        var aroundGround = new float[around * around];
        for (int row = 0; row < around; row++) Array.Copy(squeezed, (row + skip) * wide + skip, aroundGround, row * around, around);
        return (result, aroundGround);
    }

    /// <summary>Cells of the neighbours' terrain around a box given with its result (<see cref="BoxRivers.Around"/>).</summary>
    public const int AroundMargin = 64;
}

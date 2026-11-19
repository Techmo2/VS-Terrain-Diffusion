using System;
using System.Collections.Generic;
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
    /// loop, and reaches the sea), provided its trunk is no smaller than this box's (a trunk passed to it cannot
    /// narrow) or it is sea. The coarse parent is always one of them.
    /// </remarks>
    private List<int> AllowedSides(BoxCoord box)
    {
        var sides = new List<int>(BoxSide.Count);
        for (int side = 0; side < BoxSide.Count; side++)
        {
            BoxCoord there = box.Neighbour(side);
            if (!_order.RanksBelow(there, box)) continue;
            if (_order.ParentSide(there) < 0 || _order.Discharge(there) >= _order.Discharge(box)) sides.Add(side);
        }
        return sides;
    }

    /// <summary>
    /// Where a box's trunk could naturally leave it, as (side, position along that side), largest first: on each
    /// allowed side, the largest stream the box's own terrain sends out by it. Empty where it sends no stream out
    /// by any of them (<see cref="ForcedExit"/>).
    /// </summary>
    private List<(int Side, int Position)> ExitCandidates(BoxCoord box, BoxFlood water)
    {
        var candidates = new List<(float Leaving, int Side, int Position)>(BoxSide.Count);
        foreach (int side in AllowedSides(box))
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
        sbyte[] route = LeastEffort.Route(water.Level, target, _settings.ClimbCost, Roughness(box), _size, effort);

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
            bool downhill = water.Level[stem[k]] >= water.Level[EndOf(route, stem[k])];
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

        sbyte[]? route = anyJoin
            ? LeastEffort.Route(water.Level, joins, _settings.ClimbCost, Roughness(box), _size)
            : null;
        return new TrunkPlan
        {
            ExitCell = exitCell,
            ExitSide = exitSide,
            Natural = natural,
            Down = down,
            Joins = joins,
            Route = route,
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
    /// <para>With a reach of 2, each candidate exit is judged by the trouble it gives: to the box's own trunk on
    /// its way through the box it enters, and to the trunks that neighbours send in, on their way to that exit.
    /// The box leaves on its largest candidate stream if that gives no trouble to speak of, otherwise on the
    /// candidate that gives the least.</para>
    /// <para>The neighbours are taken at their draft plans, which their own terrain fixes, so this reads the box
    /// and its four neighbours and no further: a box two away from the one being solved is never asked for its
    /// plan, only for its terrain. A neighbour that ends up leaving its draft makes the judgement wrong, never
    /// the result inconsistent: everyone works out the same final plans.</para>
    /// </remarks>
    private TrunkPlan? Plan(BoxCoord box)
    {
        TrunkPlan? draft = Draft(box);
        if (_plans.TryGetValue(box, out TrunkPlan? plan)) return plan;
        plan = draft;
        if (_settings.Reach >= 2 && draft is { Natural: true, ExitCell: >= 0 })
        {
            List<(BoxCoord Box, TrunkPlan Plan)> senders = Senders(box, Draft);
            float least = float.PositiveInfinity;
            List<(int Side, int Position)> candidates = ExitCandidates(box, Open(box)!);
            for (int index = 0; index < candidates.Count; index++)
            {
                TrunkPlan candidate = index == 0 ? draft : BuildPlan(box, candidates[index]);
                float trouble = Trouble(WayThrough(box, candidate.ExitCell, candidate.ExitSide,
                                                   Draft(box.Neighbour(candidate.ExitSide))));
                foreach ((BoxCoord sender, TrunkPlan senderPlan) in senders)
                {
                    trouble += Trouble(WayThrough(sender, senderPlan.ExitCell, senderPlan.ExitSide, candidate));
                }
                if (trouble < least)
                {
                    plan = candidate;
                    least = trouble;
                }
                // Candidates come largest first: the first good one will do
                if (trouble <= _settings.TroubleTolerance) break;
            }
        }
        _plans[box] = plan;
        return plan;
    }

    /// <summary>
    /// The water surface of a trunk along a way through a box, and what the ground needs for it.
    /// </summary>
    /// <remarks>
    /// The water arrives at one level and has to come down to the level it leaves at without climbing. Its
    /// surface is therefore the lowest ground met so far, held between those two levels: where the ground is
    /// higher it is cut, where lower the water stands over it.
    /// </remarks>
    private Passage Profile(BoxCoord box, int knownSide, int[] cells, float arriving, float leaving)
    {
        float[] level = Open(box)!.Level;
        var water = new float[cells.Length];
        var cut = new float[cells.Length];
        var fill = new float[cells.Length];
        float lowest = float.PositiveInfinity, ceiling = Math.Max(arriving, leaving);
        for (int k = 0; k < cells.Length; k++)
        {
            float surface = level[cells[k]];
            lowest = Math.Min(lowest, surface);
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
    private Passage? WayThrough(BoxCoord source, int exitCell, int exitSide, TrunkPlan? targetPlan)
    {
        if (targetPlan?.Route == null) return null;
        if (Height(source)![exitCell] <= 0f) return null;   // the exit lies in the sea: the trunk has already arrived
        BoxCoord target = source.Neighbour(exitSide);
        int position = BoxSide.RunsAlongColumns(exitSide) ? exitCell % _size : exitCell / _size;
        int entry = BoxSide.Cell(BoxSide.Opposite(exitSide), position, _size);
        int[] cells = BoxFlood.Follow(targetPlan.Route, _size, entry);
        if (Height(target)![cells[^1]] > 0f)
        {
            // Joined a stream that runs to the exit: on down it
            int[] onward = BoxFlood.Follow(targetPlan.Down, _size, cells[^1]);
            int joined = cells.Length;
            Array.Resize(ref cells, joined + onward.Length - 1);
            Array.Copy(onward, 1, cells, joined, onward.Length - 1);
        }
        bool endsAtExit = targetPlan.ExitCell == cells[^1];
        float leaving = endsAtExit ? Open(target)!.Level[cells[^1]] : 0f;           // else: the sea
        return Profile(target, BoxSide.Opposite(exitSide), cells, Open(source)!.Level[exitCell], leaving);
    }

    /// <summary>
    /// The way the trunk of <paramref name="source"/> takes through the box it leaves toward
    /// (<see cref="WayThrough"/>, with both boxes' final plans). Null where it sends no trunk.
    /// </summary>
    private Passage? PassageOf(BoxCoord source)
    {
        TrunkPlan? plan = Plan(source);
        if (plan == null || plan.ExitCell < 0) return null;
        return WayThrough(source, plan.ExitCell, plan.ExitSide, Plan(source.Neighbour(plan.ExitSide)));
    }

    /// <summary>A box's own forced way out, as a passage: from the level of the turn-off down to that of the exit.</summary>
    private Passage ForcedPassage(BoxCoord box, TrunkPlan plan)
    {
        float[] level = Open(box)!.Level;
        return Profile(box, BoxSide.None, plan.Forced, level[plan.Forced[0]], level[plan.ExitCell]);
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
            if (!plan.Natural) passages.Add(ForcedPassage(home, plan));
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
    /// The box's terrain squeezed to the trunks that have to cross it (<see cref="ValleyCarve"/>).
    /// </summary>
    /// <remarks>
    /// <para>A squeeze reaches some way from its river, across box edges too, so the box must also be squeezed
    /// for rivers next door, and its neighbours for its own. That only works for rivers both boxes can work
    /// out:</para>
    /// <list type="bullet">
    /// <item>a trunk's passage through the box it enters is known to that box and to the box it came from. Its
    /// mask may cross the edge between those two and is kept inside the other three;</item>
    /// <item>a box's own forced way out depends on that box alone, so every neighbour knows it. Its mask is
    /// free.</item>
    /// </list>
    /// <para>So the box is squeezed for: the passages through it, its own trunk's passage through the next box,
    /// and its neighbours' forced ways out.</para>
    /// </remarks>
    private float[] Squeezed(BoxCoord home, List<Passage> passages)
    {
        int size = _size, pad = (int)Math.Ceiling(_settings.Carve.MaxReach), wide = size + 2 * pad;
        var sources = new List<Passage>(passages);
        if (PassageOf(home) is { } own) sources.Add(own);
        for (int side = 0; side < BoxSide.Count; side++)
        {
            BoxCoord neighbour = home.Neighbour(side);
            TrunkPlan? plan = Plan(neighbour);
            if (plan is { Natural: false }) sources.Add(ForcedPassage(neighbour, plan));
        }
        float[] height = Height(home)!;
        if (sources.Count == 0) return (float[])height.Clone();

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

        // Every source's cells that fall on the padded box, with the level each needs and how far its mask may go
        var river = new List<int>();
        var water = new List<float>();
        var limits = new List<float>();
        foreach (Passage passage in sources)
        {
            int rowShift = (passage.Box.Row - home.Row) * size + pad, columnShift = (passage.Box.Column - home.Column) * size + pad;
            for (int k = 0; k < passage.Cells.Length; k++)
            {
                int row = passage.Cells[k] / size, column = passage.Cells[k] % size;
                int r = row + rowShift, c = column + columnShift;
                if ((uint)r >= (uint)wide || (uint)c >= (uint)wide) continue;

                // How far the cell lies from the sides of its box the mask must stay inside
                float limit = float.PositiveInfinity;
                if (passage.KnownSide >= 0)
                {
                    if (passage.KnownSide != BoxSide.North) limit = Math.Min(limit, row + 0.5f);
                    if (passage.KnownSide != BoxSide.South) limit = Math.Min(limit, size - row - 0.5f);
                    if (passage.KnownSide != BoxSide.West) limit = Math.Min(limit, column + 0.5f);
                    if (passage.KnownSide != BoxSide.East) limit = Math.Min(limit, size - column - 0.5f);
                }
                river.Add(r * wide + c);
                water.Add(passage.Water[k]);
                limits.Add(limit);
            }
        }
        if (river.Count == 0) return (float[])height.Clone();

        float[] squeezed = ValleyCarve.Squeeze(ground, wide, wide, river.ToArray(), water.ToArray(), _settings.Carve,
                                               limits.ToArray());
        var result = new float[_cells];
        for (int row = 0; row < size; row++) Array.Copy(squeezed, (row + pad) * wide + pad, result, row * size, size);
        return result;
    }
}

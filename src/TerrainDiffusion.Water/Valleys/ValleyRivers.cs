using System;
using System.Collections.Generic;
using TerrainDiffusion.Water.Grid;

namespace TerrainDiffusion.Water.Valleys;

/// <summary>
/// Rivers of a world of boxes, one box at a time, each worked out from that box and its neighbours alone
/// (RIVER_DESIGN.md: "coarse order, fine valleys").
/// </summary>
/// <remarks>
/// <para>Two kinds of river come out:</para>
/// <list type="bullet">
/// <item><b>Valley streams</b> follow the fine terrain's own valleys. Every box is flooded with its sides open, so
/// its streams run where its terrain sends them; where they reach a seam the gutter (<see cref="Seam"/>) carries
/// them on, and the stream is followed into the next box until it meets a stream there. They are all drawn at one
/// width: how much water a long valley has gathered cannot be known without every box upstream of it, and a river
/// that does not vary cannot narrow.</item>
/// <item><b>Trunks</b> carry the coarse discharge (<see cref="ICoarseOrder"/>), and so grow all the way to the
/// sea. A box's trunk leaves on the largest stream its terrain sends toward a neighbour the coarse order allows.
/// A trunk that enters the box joins the nearest stream that runs to that exit, and that stream is the trunk from
/// there on. Usually it is already in one; otherwise it is brought across by the way of least effort, through a
/// cut where the ground is in the way. A trunk is never dropped: every land box has a trunk exit, forced where
/// its terrain offers none. Valley streams that meet a trunk end in it.</item>
/// </list>
/// <para>A valley stream that would reach a second seam with nothing there to carry it on is turned aside to the
/// nearest stream of the box it is in, so no stream ever ends at a seam.</para>
/// <para><b>What a box depends on.</b> <see cref="Solve"/> reads the coarse order and the fine terrain of the
/// boxes within <see cref="ValleyRiverSettings.Reach"/>: the box and its four neighbours (5 boxes), or their
/// neighbours as well (13 boxes). Nothing else, and this is checked on every read. Whatever two neighbouring
/// boxes both draw along their seam comes from data both of them read, so they agree.</para>
/// <para>Not thread safe. Floods, gutters and plans are pure functions of one or two boxes and are kept between
/// solves; <see cref="Forget"/> drops those no longer wanted, and they come out the same when worked out
/// again.</para>
/// </remarks>
public sealed partial class ValleyRivers
{
    /// <summary>Gives a box's fine heights, metres, row-major; null where there is no terrain to be had.</summary>
    private readonly Func<BoxCoord, float[]?> _terrain;

    /// <summary>The coarse order.</summary>
    private readonly ICoarseOrder _order;

    /// <summary>Shown each step's grids of every box solved, if set (debugging; see <see cref="IValleyProbe"/>).</summary>
    public IValleyProbe? Probe { get; set; }

    /// <summary>Shows the probe, if any, one grid of the box being solved.</summary>
    private void Show(string stage, float[] values) => Probe?.Grid(_home, stage, values);

    /// <summary>Shows the probe, if any, a byte grid of the box being solved, as numbers.</summary>
    private void Show(string stage, byte[] values)
    {
        if (Probe == null) return;
        var grid = new float[values.Length];
        for (int cell = 0; cell < grid.Length; cell++) grid[cell] = values[cell];
        Probe.Grid(_home, stage, grid);
    }

    /// <summary>The world's settings.</summary>
    private readonly ValleyRiverSettings _settings;

    /// <summary>Box side, cells.</summary>
    private readonly int _size;

    /// <summary>Cells in a box.</summary>
    private readonly int _cells;

    /// <summary>Each box's heights, once read.</summary>
    private readonly Dictionary<BoxCoord, float[]?> _heights = new();

    /// <summary>Each box flooded with its sides open: its natural valleys.</summary>
    private readonly Dictionary<BoxCoord, BoxFlood?> _floods = new();

    /// <summary>Each seam's gutter.</summary>
    private readonly Dictionary<SeamKey, Seam?> _seams = new();

    /// <summary>Each seam's lakes, as far as they have been asked for.</summary>
    private readonly Dictionary<SeamKey, SeamLakes?> _seamLakes = new();

    /// <summary>Each box's trunk plan as its own terrain alone would have it.</summary>
    private readonly Dictionary<BoxCoord, TrunkPlan?> _drafts = new();

    /// <summary>Each box's final trunk plan.</summary>
    private readonly Dictionary<BoxCoord, TrunkPlan?> _plans = new();

    /// <summary>Each box's exit level (<see cref="ExitLevel"/>), once worked out.</summary>
    private readonly Dictionary<BoxCoord, float> _exitLevels = new();

    /// <summary>The roughness each box's trunks are routed over.</summary>
    private readonly Dictionary<BoxCoord, float[]> _roughness = new();

    /// <summary>Per side a trunk enters by, its shyness of the box's other sides (<see cref="EdgeShy"/>), once
    /// worked out.</summary>
    private readonly float[]?[] _edgeShy = new float[]?[BoxSide.Count];

    /// <summary>The box being solved: reads are refused beyond its reach.</summary>
    private BoxCoord _home;

    /// <summary>Whether a solve is in progress (reads outside one are refused).</summary>
    private bool _solving;

    /// <summary>Creates the rivers of one world.</summary>
    /// <param name="terrain">Gives a box's fine heights in metres (row-major, <see cref="ValleyRiverSettings.Size"/>
    /// squared; at or below 0 is sea), or null where there is no terrain to be had. The arrays are kept, not
    /// copied, and must not change.</param>
    /// <param name="order">The coarse order.</param>
    /// <param name="settings">The world's settings.</param>
    public ValleyRivers(Func<BoxCoord, float[]?> terrain, ICoarseOrder order, ValleyRiverSettings settings)
    {
        if (settings.Reach is not (1 or 2 or 3)) throw new ArgumentException("Reach must be 1, 2 or 3.", nameof(settings));
        if (settings.Size < 8) throw new ArgumentException("A box must be at least 8 cells a side.", nameof(settings));
        _terrain = terrain;
        _order = order;
        _settings = settings;
        _size = settings.Size;
        _cells = _size * _size;
    }

    /// <summary>The world's settings.</summary>
    public ValleyRiverSettings Settings => _settings;

    /// <summary>The boxes a solve of <paramref name="home"/> reads the fine terrain of: those within the reach.</summary>
    /// <param name="home">The box to be solved.</param>
    /// <returns>The boxes, <paramref name="home"/> included.</returns>
    public IEnumerable<BoxCoord> Reads(BoxCoord home)
    {
        int reach = _settings.Reach;
        for (int row = -reach; row <= reach; row++)
        for (int column = -reach; column <= reach; column++)
        {
            if (Math.Abs(row) + Math.Abs(column) <= reach) yield return new BoxCoord(home.Row + row, home.Column + column);
        }
    }

    /// <summary>Boxes whose flood is held.</summary>
    public int HeldBoxes => _floods.Count;

    /// <summary>
    /// Drops everything kept about the boxes <paramref name="keep"/> rejects (and the seams touching them), to
    /// bound memory. Worked out again later, it comes out the same.
    /// </summary>
    /// <param name="keep">Whether to keep a box.</param>
    public void Forget(Func<BoxCoord, bool> keep)
    {
        var drop = new List<BoxCoord>();
        foreach (BoxCoord box in _heights.Keys)
        {
            if (!keep(box)) drop.Add(box);
        }
        foreach (BoxCoord box in drop)
        {
            _heights.Remove(box);
            _surfaces.Remove(box);
            _routeLevels.Remove(box);
            _floods.Remove(box);
            _drafts.Remove(box);
            _plans.Remove(box);
            _exitLevels.Remove(box);
            _roughness.Remove(box);
            for (int side = 0; side < BoxSide.Count; side++)
            {
                _seams.Remove(SeamKey.Along(box, side));
                _seamLakes.Remove(SeamKey.Along(box, side));
            }
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // What a solve may read
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>Whether the solve in progress may read a box.</summary>
    private bool Visible(BoxCoord box) => _solving && box.DistanceTo(_home) <= _settings.Reach;

    /// <summary>
    /// A box's fine heights, or null where there are none. Refuses boxes the solve in progress may not read: the
    /// proof that a box's rivers depend on the boxes within its reach and no further.
    /// </summary>
    private float[]? Height(BoxCoord box)
    {
        if (!Visible(box)) throw new InvalidOperationException($"Box {box} is out of reach of the box being solved ({_home}).");
        if (!_heights.TryGetValue(box, out float[]? height))
        {
            height = _terrain(box);
            if (height != null && height.Length != _cells)
            {
                throw new ArgumentException($"Box {box} has {height.Length} heights; expected {_cells}.");
            }
            _heights[box] = height;
        }
        return height;
    }

    /// <summary>A box flooded with its sides open: its natural valleys, over its surface (basin lakes standing
    /// on it: <see cref="Surface"/>). Null where it has no terrain.</summary>
    private BoxFlood? Open(BoxCoord box)
    {
        float[]? surface = Surface(box);                // also the check that the box may be read
        if (!_floods.TryGetValue(box, out BoxFlood? flood))
        {
            flood = surface == null ? null : BoxFlood.Flood(surface, BoxFlood.OpenOutlets(surface, _size), _size, _heights[box]);
            _floods[box] = flood;
        }
        return flood;
    }

    /// <summary>The gutter of a seam; null where either box is out of reach or has no terrain.</summary>
    private Seam? SeamOf(SeamKey key)
    {
        if (!Visible(key.First) || !Visible(key.Second)) return null;
        if (!_seams.TryGetValue(key, out Seam? seam))
        {
            BoxFlood? first = Open(key.First), second = Open(key.Second);
            seam = first == null || second == null
                ? null
                : Seam.Route(key, first, Surface(key.First), second, Surface(key.Second));
            _seams[key] = seam;
        }
        return seam;
    }

    /// <summary>The lakes standing on a seam (<see cref="SeamLakes"/>); null where it has no gutter.</summary>
    private SeamLakes? LakesOf(SeamKey key)
    {
        if (_seamLakes.TryGetValue(key, out SeamLakes? lakes)) return lakes;
        Seam? seam = SeamOf(key);
        lakes = seam == null
            ? null
            : new SeamLakes(key, seam, Surface(key.First)!, Open(key.First)!, Surface(key.Second)!, Open(key.Second)!);
        _seamLakes[key] = lakes;
        return lakes;
    }

    // ------------------------------------------------------------------------------------------------------------
    // One box
    // ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The rivers and lakes of one box, from the terrain of the boxes within the reach and the coarse order.
    /// </summary>
    /// <param name="home">The box.</param>
    /// <returns>Its water.</returns>
    /// <exception cref="InvalidOperationException">The box has no terrain.</exception>
    public BoxRivers Solve(BoxCoord home)
    {
        _home = home;
        _solving = true;
        try
        {
            return SolveHome(home);
        }
        finally
        {
            _solving = false;
        }
    }

    /// <summary>Solves <paramref name="home"/> (see <see cref="Solve"/>), with reads opened to its reach.</summary>
    private BoxRivers SolveHome(BoxCoord home)
    {
        BoxFlood water = Open(home) ?? throw new InvalidOperationException($"Box {home} has no terrain.");
        float[] height = Height(home)!;
        TrunkPlan plan = Plan(home)!;
        (double[] discharge, float[] cut, List<Passage> passages) = Trunk(home, plan);
        var onTrunk = new bool[_cells];
        for (int cell = 0; cell < _cells; cell++) onTrunk[cell] = discharge[cell] >= _settings.TrunkCells;

        // The box's terrain as it will be: squeezed to the trunks that cross it, with its basin lake on it
        (float[] ground, float[] around) = Squeezed(home, passages);
        float[] basin = Surface(home)!;
        Show(ValleyStage.Height, height);
        Show(ValleyStage.Surface, basin);
        Show(ValleyStage.OpenLevel, water.Level);
        Show(ValleyStage.Squeezed, ground);
        var lakeGround = new float[_cells];
        for (int cell = 0; cell < _cells; cell++)
        {
            lakeGround[cell] = basin[cell] > height[cell] ? Math.Max(ground[cell], basin[cell]) : ground[cell];
        }

        // Valley streams end where they meet the trunk, and run over the squeezed terrain, so the box is flooded
        // again: on that terrain, with the trunk taking water on. Where the trunk crosses one of the box's lakes on
        // its surface it takes none: the terrain decides whether the lake still stands (a cut just downstream may
        // have drained it), and the trunk crosses it where it does. A trunk that runs below a lake drains it: it
        // takes water on at its own level there. The seams are still worked out on the terrain as it was, which is
        // all the neighbours can know of each other; the two differ only inside the squeeze's masks.
        var trunkWater = PassageLevels(passages);
        if (Probe != null)
        {
            var shown = (float[])trunkWater.Clone();
            for (int cell = 0; cell < _cells; cell++) if (float.IsPositiveInfinity(shown[cell])) shown[cell] = float.NaN;
            Show(ValleyStage.TrunkWater, shown);
        }
        var surface = new float[_cells];
        var takesWater = new bool[_cells];
        for (int cell = 0; cell < _cells; cell++)
        {
            bool untouched = ground[cell] >= height[cell] - UntouchedMetres;
            bool inLake = water.Level[cell] > height[cell] + StandingMetres;
            bool onSurface = inLake && untouched && trunkWater[cell] >= water.Level[cell] - StandingMetres;
            takesWater[cell] = onTrunk[cell] && !onSurface;
            surface[cell] = takesWater[cell] && untouched
                ? Math.Max(Math.Min(water.Level[cell], trunkWater[cell]), lakeGround[cell])
                : lakeGround[cell];
        }
        // Its corners drain too: the seams leave them out (each touches three other boxes), but water does not
        // stand in a corner beside lower ground across it
        sbyte[] outlets = BoxFlood.RiverOutlets(lakeGround, takesWater, edges: true, _size);
        foreach (int corner in stackalloc[] { 0, _size - 1, _cells - _size, _cells - 1 })
        {
            if (outlets[corner] == BoxFlood.NotOutlet) outlets[corner] = BoxFlood.EdgeOutlet;
        }
        BoxFlood merged = BoxFlood.Flood(surface, outlets, _size, ground);
        Show(ValleyStage.MergedLevel, merged.Level);

        // The streams that are certain before any is followed: the box's own, and its gutter cells that carry one
        var stream = new bool[_cells];
        for (int cell = 0; cell < _cells; cell++) stream[cell] = merged.Area[cell] >= _settings.StreamCells;
        var seams = new List<(SeamKey Key, Seam Seam)>(BoxSide.Count);
        // Gutter cells whose water comes back into the box (or stands in a pit): where it goes on is what following
        // the seam's streams works out, so they are no water a turned stream may end in
        var intoBox = new bool[_cells];
        for (int side = 0; side < BoxSide.Count; side++)
        {
            SeamKey key = SeamKey.Along(home, side);
            Seam? seam = SeamOf(key);
            if (seam == null) continue;
            seams.Add((key, seam));
            int gutterRow = key.GutterRow(home);
            for (int k = 0; k < _size; k++)
            {
                int at = gutterRow * _size + k, cell = BoxSide.Cell(side, k, _size);
                if (!(seam.Flow[at] >= _settings.StreamCells)) continue;
                stream[cell] = true;
                if (seam.NextKind[at] is Seam.Inward or Seam.Pit) intoBox[cell] = true;
            }
        }

        // The box's own streams that reach its edge where the seam carries no stream on: the neighbour draws
        // nothing there (it knows the seam, not this box's flood over its squeezed terrain), so they are turned
        // inside the box like a seam's streams that reach a seam that will not carry them. Until then they are
        // not water a turned stream may end in
        List<int> dangling = Dangling(merged, stream, seams, out bool[] toDangling);

        var targets = new bool[_cells];
        var lowered = new bool[_cells];
        for (int cell = 0; cell < _cells; cell++)
        {
            targets[cell] = (stream[cell] && !toDangling[cell] && !intoBox[cell]) || onTrunk[cell];
            lowered[cell] = ground[cell] < height[cell] - LoweredMetres;
        }
        var canvas = new Canvas(home, (float[])merged.Level.Clone(), stream, merged, lowered, targets, _cells);

        // Every stream that leaves a gutter, into either box or into a seam pit, followed to its end
        var outcomes = new int[Enum.GetValues<StreamOutcome>().Length];
        foreach ((SeamKey key, Seam seam) in seams)
        {
            for (int at = 0; at < 2 * _size; at++)
            {
                if (!(seam.Flow[at] >= _settings.StreamCells)) continue;
                if (seam.NextKind[at] != Seam.Inward && seam.NextKind[at] != Seam.Pit) continue;
                outcomes[(int)Follow(canvas, key, at / _size, at % _size)]++;
            }
        }

        foreach (int edge in dangling) Turn(canvas, edge);

        return Assemble(home, plan, passages, ground, around, water, merged, canvas, discharge, cut, onTrunk, outcomes);
    }

    /// <summary>
    /// The edge cells where the box's own streams (<paramref name="stream"/>, of its flood
    /// <paramref name="merged"/>) leave it by a seam whose gutter carries no stream there, and per cell whether
    /// its water runs to one of them.
    /// </summary>
    private List<int> Dangling(BoxFlood merged, bool[] stream, List<(SeamKey Key, Seam Seam)> seams, out bool[] toDangling)
    {
        var dangling = new List<int>();
        toDangling = new bool[_cells];
        foreach ((SeamKey key, Seam seam) in seams)
        {
            int side = SideOf(key), gutterRow = key.GutterRow(_home);
            for (int k = 0; k < _size; k++)
            {
                int cell = BoxSide.Cell(side, k, _size);
                if (BoxSide.Of(cell, _size) != side) continue;        // a corner belongs to the side its gutter step takes
                if (!stream[cell] || merged.Outlet[cell] != BoxFlood.EdgeOutlet) continue;
                if (seam.Flow[gutterRow * _size + k] >= _settings.StreamCells) continue;
                dangling.Add(cell);
            }
        }
        if (dangling.Count == 0) return dangling;

        // Per cell, where its water leaves: 0 not looked at, 1 at a dangling edge cell, 2 elsewhere
        var ends = new byte[_cells];
        foreach (int cell in dangling) ends[cell] = 1;
        var path = new List<int>();
        ReadOnlySpan<int> rowStep = Grid.D8.RowStep, columnStep = Grid.D8.ColumnStep;
        for (int cell = 0; cell < _cells; cell++)
        {
            if (!stream[cell]) continue;
            path.Clear();
            int at = cell;
            while (ends[at] == 0 && Grid.D8.IsStep(merged.Direction[at]) && path.Count < _cells)
            {
                path.Add(at);
                at += rowStep[merged.Direction[at]] * _size + columnStep[merged.Direction[at]];
            }
            byte end = ends[at] != 0 ? ends[at] : (byte)2;
            foreach (int passed in path) ends[passed] = end;
        }
        for (int cell = 0; cell < _cells; cell++) toDangling[cell] = ends[cell] == 1;
        return dangling;
    }

    /// <summary>The side of the box being solved that a seam of it runs along.</summary>
    private int SideOf(SeamKey key)
    {
        for (int side = 0; side < BoxSide.Count; side++)
        {
            if (SeamKey.Along(_home, side) == key) return side;
        }
        throw new ArgumentException($"Seam {key} is not one of {_home}'s.");
    }

    /// <summary>A trunk cell the squeeze lowered by less than this, metres, keeps the lake it crosses.</summary>
    private const float UntouchedMetres = 0.01f;

    /// <summary>How far the squeeze must lower a cell, metres, for a seam lake over it to count as drained.</summary>
    private const float LoweredMetres = 0.5f;

    /// <summary>
    /// Puts a solved box's results together: what each cell carries, where its water goes next, and its water
    /// surface (see <see cref="BoxRivers"/>). A trunk takes precedence over a turned stream, and that over a
    /// stream.
    /// </summary>
    private BoxRivers Assemble(BoxCoord home, TrunkPlan plan, List<Passage> passages, float[] ground, float[] around, BoxFlood water,
                               BoxFlood merged, Canvas canvas, double[] discharge, float[] cut, bool[] onTrunk,
                               int[] outcomes)
    {
        var kind = new byte[_cells];
        var next = new sbyte[_cells];
        var surface = new float[_cells];
        float[] passageLevel = PassageLevels(passages);
        var trunkNext = new sbyte[_cells];
        Array.Fill(trunkNext, (sbyte)-1);
        foreach (Passage passage in passages)
        {
            for (int k = 0; k + 1 < passage.Cells.Length; k++)
            {
                trunkNext[passage.Cells[k]] = StepCode(passage.Cells[k], passage.Cells[k + 1]);
            }
        }
        var trunkDischarge = new double[_cells];
        var trunkCut = new float[_cells];

        // Laid out from the canvas; again if mending dead ends turns more streams aside
        void Lay()
        {
            Array.Clear(kind);
            Array.Fill(next, (sbyte)-1);
            Array.Fill(surface, float.NaN);

            // Valley streams: down the box's flood, from its edge cells by the gutter, and where their way is set
            for (int cell = 0; cell < _cells; cell++)
            {
                if (!canvas.Stream[cell]) continue;
                kind[cell] = RiverKind.Stream;
                if (canvas.SetNext != null && canvas.SetNext[cell] >= 0)
                {
                    // A way set by hand: a seam lake's way out over its rim
                    next[cell] = canvas.SetNext[cell];
                    surface[cell] = canvas.SetSurface![cell];
                    continue;
                }
                next[cell] = merged.Outlet[cell] == BoxFlood.EdgeOutlet ? GutterStep(home, cell) : merged.Direction[cell];
                surface[cell] = canvas.Level[cell];
            }

            // Turned streams: down the flood toward the box's streams, cut through the rise on the way
            for (int cell = 0; cell < _cells; cell++)
            {
                if (!canvas.Turned[cell] || canvas.TurnNext == null) continue;
                kind[cell] = RiverKind.Turned;
                next[cell] = canvas.TurnNext[cell];
                surface[cell] = canvas.TurnSurface![cell];
            }

            // Trunks: along their passages, and down the plan elsewhere. Where passages share a cell they go the
            // same way on from it, and the lowest of their water levels is the river's.
            for (int cell = 0; cell < _cells; cell++)
            {
                if (!onTrunk[cell]) continue;
                kind[cell] = RiverKind.Trunk;
                trunkDischarge[cell] = discharge[cell];
                trunkCut[cell] = cut[cell];
                surface[cell] = float.IsPositiveInfinity(passageLevel[cell]) ? water.Level[cell] : passageLevel[cell];
                if (cell == plan.ExitCell)
                {
                    // On into the next box, straight across the side; a trunk that leaves in the sea has arrived
                    next[cell] = ground[cell] > 0f ? BoxSide.StepCode[plan.ExitSide] : D8.Sink;
                }
                else
                {
                    next[cell] = trunkNext[cell] >= 0 ? trunkNext[cell] : plan.Down[cell];
                }
            }
        }

        Lay();
        // Every river goes on: what does not is turned aside to water that does, or dropped
        (int mended, int dropped) = MendDeadEnds(canvas, Lay, kind, next, surface, ground);

        Show(ValleyStage.Level, canvas.Level);
        Show(ValleyStage.Kind, kind);
        Show(ValleyStage.RiverSurface, surface);

        // Nowhere does a river stand over its ground: a lake there, or a cut out of the hollow
        BankStats banks = HoldInBanks(kind, next, surface, canvas.Level, ground);
        // The box's own part of the ground around it is the box's final ground
        int margin = AroundMargin, wide = _size + 2 * margin;
        for (int row = 0; row < _size; row++) Array.Copy(ground, row * _size, around, (row + margin) * wide + margin, _size);
        float[] aroundLevel = StandingAround(home, margin);
        Show(ValleyStage.Ground, ground);
        Show(ValleyStage.FinalSurface, surface);

        return new BoxRivers
        {
            Banks = banks,
            Box = home,
            Size = _size,
            Ground = ground,
            Around = around,
            AroundLevel = aroundLevel,
            Level = canvas.Level,
            Kind = kind,
            Next = next,
            Surface = surface,
            Discharge = trunkDischarge,
            Area = merged.Area,
            Cut = trunkCut,
            Plan = plan,
            Passages = passages,
            Outcomes = outcomes,
            Mended = mended,
            Dropped = dropped,
        };
    }

    /// <summary>Per cell of the box being solved, the lowest water of the passages through it, metres; positive
    /// infinity where none runs.</summary>
    private float[] PassageLevels(List<Passage> passages)
    {
        var level = new float[_cells];
        Array.Fill(level, float.PositiveInfinity);
        foreach (Passage passage in passages)
        {
            for (int k = 0; k < passage.Cells.Length; k++)
            {
                level[passage.Cells[k]] = Math.Min(level[passage.Cells[k]], passage.Water[k]);
            }
        }
        return level;
    }

    /// <summary>
    /// Standing water over the box and a margin of <paramref name="margin"/> cells around it as every box that
    /// reads them sees it, metres (the ground's height where none stands): each box's routing level (its own
    /// flood's lakes, and at a reach of 3 the lakes on its seams). NaN beyond what may be read.
    /// </summary>
    private float[] StandingAround(BoxCoord home, int margin)
    {
        int wide = _size + 2 * margin;
        var standing = new float[wide * wide];
        for (int row = 0; row < wide; row++)
        for (int column = 0; column < wide; column++)
        {
            int r = row - margin, c = column - margin;
            int boxRow = r < 0 ? -1 : r >= _size ? 1 : 0, boxColumn = c < 0 ? -1 : c >= _size ? 1 : 0;
            int local = (r - boxRow * _size) * _size + c - boxColumn * _size;
            var box = new BoxCoord(home.Row + boxRow, home.Column + boxColumn);
            standing[row * wide + column] = Visible(box) && Height(box) != null ? RouteLevel(box)[local] : float.NaN;
        }
        return standing;
    }

    /// <summary>The D8 code of the step from a cell to a neighbouring cell of the same box.</summary>
    private sbyte StepCode(int from, int to) => CodeOf(to / _size - from / _size, to % _size - from % _size);

    /// <summary>The D8 code of a step of (−1..1, −1..1) rows and columns; <see cref="D8.Sink"/> for no step.</summary>
    private static sbyte CodeOf(int rowStep, int columnStep) => StepCodes[(rowStep + 1) * 3 + columnStep + 1];

    /// <summary>D8 codes by 3 × 3 offset, row-major; the centre is no step.</summary>
    private static readonly sbyte[] StepCodes = { 0, 1, 2, 3, D8.Sink, 4, 5, 6, 7 };

    /// <summary>
    /// Where the water of an edge cell of the box being solved goes next, by its seam's gutter: along the seam
    /// (perhaps across it, into the neighbour's edge row), back into the box, or nowhere further (the sea, or a
    /// pit, where a lake stands).
    /// </summary>
    private sbyte GutterStep(BoxCoord home, int cell)
    {
        int side = BoxSide.Of(cell, _size), position = BoxSide.PositionOf(cell, _size);
        SeamKey key = SeamKey.Along(home, side);
        Seam? seam = SeamOf(key);
        if (seam == null) return D8.Sink;
        int gutterRow = key.GutterRow(home), at = gutterRow * _size + position;
        sbyte kind = seam.NextKind[at];
        if (kind != Seam.Along && kind != Seam.Inward) return D8.Sink;

        // Steps out of the box across this side, and along it
        int along = seam.NextPosition[at] - position;
        int across = kind == Seam.Inward ? -1 : seam.NextRow[at] != gutterRow ? 1 : 0;
        int rowStep = across * BoxSide.RowStep[side], columnStep = across * BoxSide.ColumnStep[side];
        if (BoxSide.RunsAlongColumns(side)) columnStep += along;
        else rowStep += along;
        return CodeOf(rowStep, columnStep);
    }
}

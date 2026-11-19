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

    /// <summary>Each box's trunk plan as its own terrain alone would have it.</summary>
    private readonly Dictionary<BoxCoord, TrunkPlan?> _drafts = new();

    /// <summary>Each box's final trunk plan.</summary>
    private readonly Dictionary<BoxCoord, TrunkPlan?> _plans = new();

    /// <summary>The roughness each box's trunks are routed over.</summary>
    private readonly Dictionary<BoxCoord, float[]> _roughness = new();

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
        if (settings.Reach is not (1 or 2)) throw new ArgumentException("Reach must be 1 or 2.", nameof(settings));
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
            _floods.Remove(box);
            _drafts.Remove(box);
            _plans.Remove(box);
            _roughness.Remove(box);
            for (int side = 0; side < BoxSide.Count; side++) _seams.Remove(SeamKey.Along(box, side));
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

    /// <summary>A box flooded with its sides open: its natural valleys. Null where it has no terrain.</summary>
    private BoxFlood? Open(BoxCoord box)
    {
        float[]? height = Height(box);                  // also the check that the box may be read
        if (!_floods.TryGetValue(box, out BoxFlood? flood))
        {
            flood = height == null ? null : BoxFlood.Flood(height, BoxFlood.OpenOutlets(height, _size), _size);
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
                : Seam.Route(key, first, Height(key.First), second, Height(key.Second));
            _seams[key] = seam;
        }
        return seam;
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

        // The box's terrain as it will be: squeezed to the trunks that cross it
        float[] ground = Squeezed(home, passages);

        // Valley streams end where they meet the trunk, and run over the squeezed terrain, so the box is flooded
        // again: on that terrain, with the trunk taking water on (at the lake's surface where it crosses a lake,
        // so the lake stays). The seams are still worked out on the terrain as it was, which is all the
        // neighbours can know of each other; the two differ only inside the squeeze's masks.
        var surface = new float[_cells];
        for (int cell = 0; cell < _cells; cell++)
        {
            bool untouched = ground[cell] >= height[cell] - UntouchedMetres;
            surface[cell] = onTrunk[cell] && untouched ? water.Level[cell] : ground[cell];
        }
        BoxFlood merged = BoxFlood.Flood(surface, BoxFlood.RiverOutlets(ground, onTrunk, edges: true, _size), _size);

        // The streams that are certain before any is followed: the box's own, and its gutter cells that carry one
        var stream = new bool[_cells];
        for (int cell = 0; cell < _cells; cell++) stream[cell] = merged.Area[cell] >= _settings.StreamCells;
        var seams = new List<(SeamKey Key, Seam Seam)>(BoxSide.Count);
        for (int side = 0; side < BoxSide.Count; side++)
        {
            SeamKey key = SeamKey.Along(home, side);
            Seam? seam = SeamOf(key);
            if (seam == null) continue;
            seams.Add((key, seam));
            int gutterRow = key.GutterRow(home);
            for (int k = 0; k < _size; k++)
            {
                if (seam.Flow[gutterRow * _size + k] >= _settings.StreamCells) stream[BoxSide.Cell(side, k, _size)] = true;
            }
        }

        var targets = new bool[_cells];
        var lowered = new bool[_cells];
        for (int cell = 0; cell < _cells; cell++)
        {
            targets[cell] = stream[cell] || onTrunk[cell];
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

        return Assemble(home, plan, passages, ground, water, merged, canvas, discharge, cut, onTrunk, outcomes);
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
    private BoxRivers Assemble(BoxCoord home, TrunkPlan plan, List<Passage> passages, float[] ground, BoxFlood water,
                               BoxFlood merged, Canvas canvas, double[] discharge, float[] cut, bool[] onTrunk,
                               int[] outcomes)
    {
        var kind = new byte[_cells];
        var next = new sbyte[_cells];
        var surface = new float[_cells];
        Array.Fill(next, (sbyte)-1);
        Array.Fill(surface, float.NaN);

        // Valley streams: down the box's flood, and from its edge cells by the gutter
        for (int cell = 0; cell < _cells; cell++)
        {
            if (!canvas.Stream[cell]) continue;
            kind[cell] = RiverKind.Stream;
            next[cell] = merged.Outlet[cell] == BoxFlood.EdgeOutlet ? GutterStep(home, cell) : merged.Direction[cell];
            surface[cell] = canvas.Level[cell];
        }

        // Turned streams: down the flood toward the box's streams, cut through the rise on the way
        for (int cell = 0; cell < _cells; cell++)
        {
            if (!canvas.Turned[cell] || canvas.TurnWater == null) continue;
            kind[cell] = RiverKind.Turned;
            next[cell] = canvas.TurnWater.Direction[cell];
            surface[cell] = canvas.TurnSurface![cell];
        }

        // Trunks: along their passages, and down the plan elsewhere. Where passages share a cell they go the
        // same way on from it, and the lowest of their water levels is the river's.
        var passageLevel = new float[_cells];
        Array.Fill(passageLevel, float.PositiveInfinity);
        var trunkNext = new sbyte[_cells];
        Array.Fill(trunkNext, (sbyte)-1);
        foreach (Passage passage in passages)
        {
            for (int k = 0; k < passage.Cells.Length; k++)
            {
                int cell = passage.Cells[k];
                passageLevel[cell] = Math.Min(passageLevel[cell], passage.Water[k]);
                if (k + 1 < passage.Cells.Length) trunkNext[cell] = StepCode(cell, passage.Cells[k + 1]);
            }
        }
        var trunkDischarge = new double[_cells];
        var trunkCut = new float[_cells];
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

        return new BoxRivers
        {
            Box = home,
            Size = _size,
            Ground = ground,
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
        };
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

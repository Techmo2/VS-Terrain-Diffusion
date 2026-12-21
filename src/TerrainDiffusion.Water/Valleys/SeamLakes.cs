using System;
using System.Collections.Generic;
using TerrainDiffusion.Water.Grid;

namespace TerrainDiffusion.Water.Valleys;

/// <summary>
/// The lakes standing on one seam: each pit of its gutter (<see cref="Seam.Pit"/>) filled over the seam's two boxes
/// together until its water finds a way out that does not come back to it (<see cref="Lake"/>).
/// </summary>
/// <remarks>
/// <para>Each box's own flood stops at the seam, so ground that falls toward the seam from both sides looks drained
/// to both of them and yet holds water. A pit's lake is found by raising the water over the two boxes' surface,
/// lowest first, until it spills: until it reaches the sea, the outer ring of the two boxes (another seam; a lake
/// larger than two boxes is cut short there), or a cell beyond its rim whose own box drains it below the lake's
/// surface.</para>
/// <para><b>Where the spilled water goes.</b> A cell beyond the rim drains down its own box's flood, and that may
/// lead it back to this very seam, down the gutter and into a pit: the pit's water <em>ends</em> there
/// (<see cref="Fate"/>). Two pits side by side, each beyond the other's rim, would each spill into the other and
/// neither lake would ever leave. So a spill counts only where the water goes on: out of the two boxes' gutter
/// altogether (its <see cref="Fate"/> is <see cref="Away"/>), or into another pit whose own lake does go on. Where
/// the other pit's lake spills back (however many pits round), the pits are one depression: they are filled
/// together, one lake over all of them, until that lake spills somewhere that goes on. That is what a flood of the
/// two boxes joined into one would find, worked out over only the cells the lakes and their rims cover.</para>
/// <para>Depends on the two boxes' surfaces, open floods and the gutter alone, so both boxes (and every box that
/// reads them) find the same lakes. Lakes are kept once found.</para>
/// </remarks>
public sealed class SeamLakes
{
    /// <summary>The fate of water that leaves the seam's gutter for good (<see cref="Fate"/>).</summary>
    public const int Away = -1;

    /// <summary>A fate not yet worked out.</summary>
    private const int Unknown = -2;

    /// <summary>A gutter fate being worked out (met again only on a cycle the gutter cannot form; read as <see cref="Away"/>).</summary>
    private const int Working = -3;

    /// <summary>The seam.</summary>
    private readonly SeamKey _key;

    /// <summary>Box side, cells.</summary>
    private readonly int _size;

    /// <summary>The seam's gutter.</summary>
    private readonly Seam _seam;

    /// <summary>The two boxes' surfaces (index 0 the first box, 1 the second).</summary>
    private readonly float[][] _height;

    /// <summary>The two boxes' open floods.</summary>
    private readonly BoxFlood[] _flood;

    /// <summary>The side of each box the seam runs along.</summary>
    private readonly int[] _side;

    /// <summary>Per gutter cell (<c>gutterRow * size + position</c>), the fate of its water (<see cref="Fate"/>).</summary>
    private readonly int[] _gutterFate;

    /// <summary>Fates of the cells the fills have asked about, by joined index.</summary>
    private readonly Dictionary<int, int> _cellFate = new();

    /// <summary>Each pit's lake (by gutter index) once found; every pit of a merged lake holds the same one.</summary>
    private readonly Dictionary<int, SeamPit> _lakes = new();

    /// <summary>The lakes of a seam, found as they are asked for.</summary>
    /// <param name="key">The seam.</param>
    /// <param name="seam">Its gutter.</param>
    /// <param name="firstHeight">The first box's surface.</param>
    /// <param name="first">The first box's open flood.</param>
    /// <param name="secondHeight">The second box's surface.</param>
    /// <param name="second">The second box's open flood.</param>
    public SeamLakes(SeamKey key, Seam seam, float[] firstHeight, BoxFlood first, float[] secondHeight, BoxFlood second)
    {
        _key = key;
        _size = seam.Size;
        _seam = seam;
        _height = new[] { firstHeight, secondHeight };
        _flood = new[] { first, second };
        _side = new[] { key.SideOf(key.First), key.SideOf(key.Second) };
        _gutterFate = new int[2 * _size];
        Array.Fill(_gutterFate, Unknown);
    }

    /// <summary>
    /// The lake of the pit at a gutter cell: where it stands, which cells it covers and the cell its water leaves
    /// by, a cell whose water goes on (see the class remarks).
    /// </summary>
    /// <param name="gutterRow">The pit's gutter row.</param>
    /// <param name="position">Its position along the seam.</param>
    /// <returns>The lake.</returns>
    public SeamPit Lake(int gutterRow, int position)
    {
        int pit = gutterRow * _size + position;
        return _lakes.TryGetValue(pit, out SeamPit? lake) ? lake : Resolve(pit, new HashSet<int>(), out _)!;
    }

    /// <summary>
    /// Where the water of a cell of one of the seam's boxes ends, as far as the seam can tell: <see cref="Away"/>
    /// where it leaves the gutter for good (down its own box's flood to the sea or another side, or down the gutter
    /// to the sea, into the other box and on to another side), else the gutter index of the pit it runs into.
    /// </summary>
    /// <param name="box">0 for the seam's first box, 1 for the second.</param>
    /// <param name="cell">The cell, row-major within that box.</param>
    /// <returns>The fate.</returns>
    public int Fate(int box, int cell)
    {
        int joined = Join(box, cell);
        if (_cellFate.TryGetValue(joined, out int known)) return known;

        // Down the box's own flood to the outlet the cell drains by, remembering the way for those that ask again
        BoxFlood flood = _flood[box];
        ReadOnlySpan<int> rowStep = D8.RowStep, columnStep = D8.ColumnStep;
        var passed = new List<int>();
        int at = cell, fate = Unknown;
        while (passed.Count <= flood.Direction.Length)
        {
            if (_cellFate.TryGetValue(Join(box, at), out int ahead))
            {
                fate = ahead;
                break;
            }
            passed.Add(at);
            int code = flood.Direction[at];
            if (!D8.IsStep(code))
            {
                fate = OutletFate(box, at);
                break;
            }
            at += rowStep[code] * _size + columnStep[code];
        }
        if (fate == Unknown) fate = Away;       // a way that never ends: not a flood's
        foreach (int step in passed) _cellFate[Join(box, step)] = fate;
        return fate;
    }

    /// <summary>Where the water of a box's outlet cell ends: down the gutter where it lies on the seam, else away.</summary>
    private int OutletFate(int box, int cell)
    {
        if (_flood[box].Outlet[cell] != BoxFlood.EdgeOutlet) return Away;     // the sea
        int side = _side[box];
        if (BoxSide.DistanceFrom(side, cell, _size) != 0) return Away;          // another side: another seam
        int position = BoxSide.RunsAlongColumns(side) ? cell % _size : cell / _size;
        return GutterFate(box * _size + position);
    }

    /// <summary>Where the water of a gutter cell ends (see <see cref="Fate"/>).</summary>
    private int GutterFate(int at)
    {
        int known = _gutterFate[at];
        if (known == Working) return Away;
        if (known != Unknown) return known;
        _gutterFate[at] = Working;
        int fate = _seam.NextKind[at] switch
        {
            Seam.Pit => at,
            Seam.Along => GutterFate(_seam.NextRow[at] * _size + _seam.NextPosition[at]),
            Seam.Inward => Fate(_seam.NextRow[at], _key.Cell(_seam.NextRow[at], _seam.NextPosition[at], _size, depth: 1)),
            _ => Away,                                                          // the sea, or a corner
        };
        _gutterFate[at] = fate;
        return fate;
    }

    /// <summary>
    /// Finds the lake of a pit (see the class remarks): fills it, and where it spills into another pit, finds that
    /// one's lake too; where that comes back, fills the two together, and so on. Null where the lake spills into a
    /// pit <paramref name="resolving"/> is still finding the lake of (a cycle the caller merges), which is then
    /// <paramref name="into"/>.
    /// </summary>
    /// <param name="pit">The pit's gutter index.</param>
    /// <param name="resolving">The pits whose lakes are being found further up.</param>
    /// <param name="into">With null returned, the pit further up the lake spills into.</param>
    private SeamPit? Resolve(int pit, HashSet<int> resolving, out int into)
    {
        into = Away;
        if (_lakes.TryGetValue(pit, out SeamPit? known)) return known;

        var group = new HashSet<int> { pit };
        resolving.Add(pit);
        SeamPit lake;
        while (true)
        {
            lake = Fill(group, out int spillsInto);
            if (spillsInto == Away) break;
            if (resolving.Contains(spillsInto) && !group.Contains(spillsInto))
            {
                // Back into a lake further up: that one takes this one in
                resolving.ExceptWith(group);
                into = spillsInto;
                return null;
            }
            if (Resolve(spillsInto, resolving, out int further) != null) break;     // the next lake goes on
            if (!group.Contains(further))
            {
                resolving.ExceptWith(group);
                into = further;
                return null;
            }
            // The next lake comes back into this one: they are one, filled together
            group.Add(spillsInto);
            resolving.Add(spillsInto);
        }

        resolving.ExceptWith(group);
        foreach (int member in group) _lakes[member] = lake;
        return lake;
    }

    /// <summary>
    /// Fills the pits of a group together over the two boxes, lowest ground first, until the water spills: into
    /// the sea, onto the outer ring, or beyond its rim into a cell whose water does not end in the group
    /// (<paramref name="spillsInto"/> says where it ends: <see cref="Away"/>, or another pit).
    /// </summary>
    private SeamPit Fill(HashSet<int> group, out int spillsInto)
    {
        int rows = _key.Horizontal ? 2 * _size : _size, columns = _key.Horizontal ? _size : 2 * _size;
        // Each cell reached, by the cell it was reached from (the pits by themselves): the way the water came
        var from = new Dictionary<int, int>();
        var firstCells = new List<int>();
        var secondCells = new List<int>();
        var heap = new FloodHeap(256);
        float level = float.PositiveInfinity;
        foreach (int pit in group)
        {
            int gutterRow = pit / _size;
            int start = Join(gutterRow, _key.Cell(gutterRow, pit % _size, _size));
            from[start] = start;
            float height = Height(start);
            heap.Push(height, height, start);
            level = Math.Min(level, height);
        }

        ReadOnlySpan<int> rowStep = D8.RowStep, columnStep = D8.ColumnStep;
        while (heap.Count > 0)
        {
            int cell = heap.Pop(out float cellHeight);
            int row = cell / columns, column = cell % columns;
            level = Math.Max(level, cellHeight);
            (int box, int local) = Split(cell);
            bool onRing = row == 0 || column == 0 || row == rows - 1 || column == columns - 1;
            if (cellHeight <= 0f || onRing)
            {
                spillsInto = Away;
                return new SeamPit(level, _key.Box(box), local, onRing, firstCells, secondCells,
                                   Outflow(cell, level, from, columns));
            }
            if (_flood[box].Level[local] < level)
            {
                // Beyond the rim, where the cell's own box drains it lower: a spill, unless its water comes back
                int fate = Fate(box, local);
                if (!group.Contains(fate))
                {
                    spillsInto = fate;
                    return new SeamPit(level, _key.Box(box), local, false, firstCells, secondCells,
                                       Outflow(cell, level, from, columns));
                }
            }

            (box == 0 ? firstCells : secondCells).Add(local);
            for (int code = 0; code < D8.NeighbourCount; code++)      // never off the array: ring cells returned above
            {
                int neighbour = (row + rowStep[code]) * columns + column + columnStep[code];
                if (!from.TryAdd(neighbour, cell)) continue;
                float height = Height(neighbour);
                heap.Push(height, height, neighbour);
            }
        }

        // Unreachable: the flood always meets the ring. Kept so that the method is total.
        spillsInto = Away;
        int first = System.Linq.Enumerable.First(group);
        return new SeamPit(level, _key.Box(first / _size), _key.Cell(first / _size, first % _size, _size), true,
                           firstCells, secondCells, new List<SeamStep>());
    }

    /// <summary>
    /// The way a lake's water takes from under its surface to the cell it leaves by: back from that cell along the
    /// way the fill came, to the first cell standing under the water (or a pit), then in order downstream. Across
    /// the rim the lake's water runs over ground no higher than its surface, so the way is a stream at the
    /// lake's level all along. Without it the stream that leaves would start a few cells beyond the shore, the
    /// rim between them dry.
    /// </summary>
    /// <param name="exit">The joined index of the cell the water leaves by.</param>
    /// <param name="level">The lake's surface, metres.</param>
    /// <param name="from">Each cell the fill reached, by the cell it reached it from.</param>
    /// <param name="columns">Columns of the joined array.</param>
    private List<SeamStep> Outflow(int exit, float level, Dictionary<int, int> from, int columns)
    {
        var way = new List<int>();
        int at = exit;
        while (from.TryGetValue(at, out int back) && back != at)
        {
            way.Add(back);
            if (Height(back) < level - StandingMetres) break;      // under the water: the stream starts here
            at = back;
        }
        way.Reverse();

        var steps = new List<SeamStep>(way.Count);
        for (int k = 0; k < way.Count; k++)
        {
            int here = way[k], next = k + 1 < way.Count ? way[k + 1] : exit;
            (int box, int cell) = Split(here);
            sbyte code = StepCode(next / columns - here / columns, next % columns - here % columns);
            steps.Add(new SeamStep(_key.Box(box), cell, code, level));
        }
        return steps;
    }

    /// <summary>Depth from which a cell stands under a lake's water, metres.</summary>
    private const float StandingMetres = 0.01f;

    /// <summary>The D8 code of a step of (−1..1, −1..1) rows and columns.</summary>
    private static sbyte StepCode(int rowStep, int columnStep)
    {
        for (sbyte code = 0; code < D8.NeighbourCount; code++)
        {
            if (D8.RowStep[code] == rowStep && D8.ColumnStep[code] == columnStep) return code;
        }
        throw new ArgumentException($"({rowStep}, {columnStep}) is not a step to a neighbour.");
    }

    /// <summary>The joined index of a cell of one of the boxes (0 the first, 1 the second): the second box below
    /// the first (a horizontal seam) or to its right.</summary>
    private int Join(int box, int cell)
    {
        int row = cell / _size, column = cell % _size;
        return _key.Horizontal ? (row + box * _size) * _size + column : row * 2 * _size + column + box * _size;
    }

    /// <summary>The box (0 or 1) and cell within it of a joined index.</summary>
    private (int Box, int Cell) Split(int joined)
    {
        int columns = _key.Horizontal ? _size : 2 * _size;
        int row = joined / columns, column = joined % columns;
        int box = _key.Horizontal ? row / _size : column / _size;
        return (box, _key.Horizontal ? (row - box * _size) * _size + column : row * _size + column - box * _size);
    }

    /// <summary>The surface at a joined index.</summary>
    private float Height(int joined)
    {
        (int box, int cell) = Split(joined);
        return _height[box][cell];
    }
}

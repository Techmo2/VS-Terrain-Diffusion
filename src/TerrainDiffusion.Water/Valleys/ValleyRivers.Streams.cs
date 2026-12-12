using System;
using System.Collections.Generic;

namespace TerrainDiffusion.Water.Valleys;

/// <summary>
/// Valley streams across seams: every stream that leaves a gutter is followed to its end, and what lies in the
/// box being solved is drawn.
/// </summary>
public sealed partial class ValleyRivers
{
    /// <summary>What one <see cref="Solve"/> call is drawing: the box being solved and its arrays so far.</summary>
    private sealed class Canvas
    {
        /// <summary>The box being solved.</summary>
        public readonly BoxCoord Home;

        /// <summary>Standing water so far: the box's flood, and the seam lakes drawn over it.</summary>
        public readonly float[] Level;

        /// <summary>Valley stream cells so far.</summary>
        public readonly bool[] Stream;

        /// <summary>Cells of streams turned aside.</summary>
        public readonly bool[] Turned;

        /// <summary>The box flooded with its sides open and its trunk taking water on: what its valley streams
        /// follow.</summary>
        public readonly BoxFlood Water;

        /// <summary>Where the squeeze lowered the box's ground.</summary>
        public readonly bool[] Lowered;

        /// <summary>Where a turned stream may end: the box's streams, its trunk and its sea (fixed before any
        /// stream is followed; set again to the water that goes on when dead ends are mended).</summary>
        public readonly bool[] Targets;

        /// <summary>The box flooded toward <see cref="Targets"/>; made when the first stream is turned.</summary>
        public BoxFlood? TurnWater;

        /// <summary>The same, with the hollows it holds only against the box's edge walled off (null where there
        /// are none); made with <see cref="TurnWater"/>.</summary>
        public BoxFlood? TurnAround;

        /// <summary>Water surface of the turned streams' cells, metres; made with <see cref="TurnWater"/>.</summary>
        public float[]? TurnSurface;

        /// <summary>Where each turned stream cell's water goes next (D8 code); made with <see cref="TurnWater"/>.</summary>
        public sbyte[]? TurnNext;

        /// <summary>
        /// Stream cells whose way on is set rather than read off the box's flood (a seam lake's way over its rim,
        /// <see cref="SeamPit.Outflow"/>): where each one's water goes next (D8 code), −1 elsewhere. Made when the
        /// first is drawn.
        /// </summary>
        public sbyte[]? SetNext;

        /// <summary>The water's surface on the <see cref="SetNext"/> cells, metres.</summary>
        public float[]? SetSurface;

        /// <summary>Starts a canvas.</summary>
        public Canvas(BoxCoord home, float[] level, bool[] stream, BoxFlood water, bool[] lowered, bool[] targets, int cells)
        {
            Home = home;
            Level = level;
            Stream = stream;
            Turned = new bool[cells];
            Water = water;
            Lowered = lowered;
            Targets = targets;
        }
    }

    /// <summary>Marks stream cells, where they lie in the box being solved.</summary>
    private static void Draw(Canvas canvas, BoxCoord box, ReadOnlySpan<int> cells)
    {
        if (box != canvas.Home) return;
        foreach (int cell in cells) canvas.Stream[cell] = true;
    }

    /// <summary>
    /// Turns a stream away from a seam that would not carry it on: from a cell of the box being solved it is sent
    /// to the nearest water of that box that does go on (a stream, the trunk or the sea), down a flood of the box
    /// toward those (<see cref="TurnPath"/>). That follows the ground down where it can and crosses the lowest
    /// rise where it must; over a rise the stream is cut, its surface never climbing and never falling below the
    /// water it joins.
    /// </summary>
    private void Turn(Canvas canvas, int cell)
    {
        if (canvas.TurnWater == null)
        {
            // Worked out again when the targets change (mending dead ends); the streams turned so far stay
            (canvas.TurnWater, canvas.TurnAround) = TurnFloods(canvas);
            if (canvas.TurnSurface == null)
            {
                canvas.TurnSurface = new float[_cells];
                Array.Fill(canvas.TurnSurface, float.PositiveInfinity);
                canvas.TurnNext = new sbyte[_cells];
            }
        }

        int[] path = TurnPath(canvas, cell);
        float joined = canvas.Level[path[^1]], lowest = float.PositiveInfinity;
        for (int k = 0; k < path.Length - 1; k++)
        {
            lowest = Math.Min(lowest, canvas.Level[path[k]]);
            canvas.Turned[path[k]] = true;
            canvas.TurnSurface![path[k]] = Math.Min(canvas.TurnSurface[path[k]], Math.Max(lowest, joined));
            canvas.TurnNext![path[k]] = StepCode(path[k], path[k + 1]);
        }
    }

    /// <summary>
    /// The way a turned stream takes from a cell to the water it joins (the cell first, that water's cell last):
    /// down the turn flood, around the hollows it holds only against the box's edge where it can get round them
    /// (<see cref="TurnFloods"/>). Where that way drops below the water it leads to, the stream would have to
    /// climb out of a hollow to get there (a hollow there was no way round, or the one it starts in): it is cut
    /// through the rises instead, by the way of least effort, to the nearest water no higher than it starts at.
    /// </summary>
    private int[] TurnPath(Canvas canvas, int cell)
    {
        BoxFlood water = canvas.TurnAround != null && canvas.TurnAround.Level[cell] < Wall ? canvas.TurnAround : canvas.TurnWater!;
        int[] path = water.PathDown(cell);
        float start = canvas.Level[cell], joined = canvas.Level[path[^1]], lowest = start;
        foreach (int step in path) lowest = Math.Min(lowest, canvas.Level[step]);
        if (lowest >= joined - HeldAgainstEdgeMetres) return path;

        var lower = new bool[_cells];
        bool any = false;
        for (int k = 0; k < _cells; k++)
        {
            if (!(canvas.Targets[k] || water.Outlet[k] == BoxFlood.SeaOutlet) || canvas.Level[k] > start) continue;
            lower[k] = any = true;
        }
        if (!any) return path;
        sbyte[] route = LeastEffort.Route(canvas.Level, lower, _settings.ClimbCost, Roughness(canvas.Home), _size);
        return BoxFlood.Follow(route, _size, cell);
    }

    /// <summary>A height no ground reaches, metres: what the cells a turned stream must keep out of are raised to.</summary>
    private const float Wall = 1e6f;

    /// <summary>How deep, metres, the water a turned stream's flood holds against the box's edge must be before
    /// the stream is kept out of it.</summary>
    private const float HeldAgainstEdgeMetres = 2f;

    /// <summary>
    /// The floods turned streams follow: the box's surface flooded toward the water that goes on
    /// (<see cref="Canvas.Targets"/>, each at its water's level, and the sea); and the same with the stream kept
    /// out of the hollows that flood holds water in only because the box's edge is closed to it (null where there
    /// are none).
    /// </summary>
    /// <remarks>
    /// A turned stream may not leave the box, so its flood treats the edge as a wall. Ground that really drains
    /// out over the edge (lower in the box's own flood, <see cref="Canvas.Level"/>, than in this one) then fills
    /// up to wherever it spills toward a target, and the flood's way across it runs along the bottom of the
    /// hollow: the stream would drop into it and then have to climb out to the water it joins, held above the
    /// ground all the way. Kept out of such hollows it stays on the ground around them, crossing the rises
    /// between (where it is cut) instead.
    /// </remarks>
    private (BoxFlood Water, BoxFlood? Around) TurnFloods(Canvas canvas)
    {
        float[] height = Surface(canvas.Home)!, bed = Height(canvas.Home)!;
        var surface = (float[])height.Clone();
        var outlet = new sbyte[_cells];
        for (int k = 0; k < _cells; k++)
        {
            outlet[k] = height[k] <= 0f ? BoxFlood.SeaOutlet : canvas.Targets[k] ? BoxFlood.EdgeOutlet : BoxFlood.NotOutlet;
            // A stream joins the water at its surface, not the ground under it
            if (canvas.Targets[k]) surface[k] = Math.Max(surface[k], canvas.Level[k]);
        }
        BoxFlood water = BoxFlood.Flood(surface, outlet, _size, bed);

        float[]? walled = null;
        for (int k = 0; k < _cells; k++)
        {
            if (outlet[k] != BoxFlood.NotOutlet) continue;
            bool held = water.Level[k] > surface[k] + HeldAgainstEdgeMetres;
            bool drains = canvas.Level[k] < water.Level[k] - HeldAgainstEdgeMetres;
            if (held && drains) (walled ??= (float[])surface.Clone())[k] = Wall;
        }
        return (water, walled == null ? null : BoxFlood.Flood(walled, outlet, _size, bed));
    }

    /// <summary>
    /// A stream from the seam <paramref name="origin"/> arrives at an edge cell of <paramref name="box"/> that is
    /// not on a stream of that box. True where it is back on its own seam and carries on down the gutter from
    /// (<paramref name="gutterRow"/>, <paramref name="position"/>); else <paramref name="ending"/> says how it
    /// ends.
    /// </summary>
    private bool Arrive(Canvas canvas, SeamKey origin, BoxCoord box, int cell, out int gutterRow, out int position,
                        out StreamOutcome ending)
    {
        SeamKey key = SeamKey.Along(box, BoxSide.Of(cell, _size));
        gutterRow = key.GutterRow(box);
        position = BoxSide.PositionOf(cell, _size);
        ending = default;
        if (box != canvas.Home && key != origin)
        {
            ending = StreamOutcome.BeyondNeighbour;
            return false;
        }
        Seam? seam = SeamOf(key);
        if (seam == null)
        {
            ending = StreamOutcome.LeavesData;
            return false;
        }
        if (seam.Flow[gutterRow * _size + position] >= _settings.StreamCells)
        {
            ending = StreamOutcome.JoinsSeamStream;
            return false;
        }
        if (key != origin)
        {
            ending = StreamOutcome.TurnedAside;
            return false;
        }
        return true;
    }

    /// <summary>
    /// Follows a stream from a cell of a box down that box's flood. Returns as <see cref="Arrive"/>.
    /// </summary>
    /// <remarks>
    /// Where the stream goes on from the box is decided on the box's open flood (<see cref="Open"/>), which every
    /// box that follows the stream knows; the box being solved alone knows its terrain as squeezed to its trunks,
    /// and deciding on that made it carry streams on to places of a seam its neighbour did not, which then ended
    /// there or filled half a lake. The box being solved draws the stream over its own terrain
    /// (<see cref="DrawHome"/>).
    /// </remarks>
    private bool CrossBox(Canvas canvas, SeamKey origin, BoxCoord box, int cell, out int gutterRow, out int position,
                          out StreamOutcome ending)
    {
        gutterRow = position = 0;
        bool home = box == canvas.Home;
        BoxFlood water = Open(box)!;
        int[] path = water.PathDown(cell);
        for (int k = 0; k < path.Length; k++)
        {
            if (!(water.Area[path[k]] >= _settings.StreamCells)) continue;
            if (home) DrawHome(canvas, cell, -1);
            ending = StreamOutcome.JoinsBoxStream;
            return false;
        }

        int end = path[^1];
        if (water.Outlet[end] != BoxFlood.EdgeOutlet)
        {
            if (home) DrawHome(canvas, cell, -1);
            ending = StreamOutcome.ReachesSea;
            return false;
        }

        bool carriesOn = Arrive(canvas, origin, box, end, out gutterRow, out position, out ending);
        if (!carriesOn && ending == StreamOutcome.TurnedAside)
        {
            // The natural way on leads to a seam that would not carry it: leave that undrawn and turn aside
            Turn(canvas, cell);
        }
        else if (home)
        {
            DrawHome(canvas, cell, carriesOn ? end : -1);
        }
        return carriesOn;
    }

    /// <summary>
    /// Draws a stream down the flood of the box being solved (over its terrain as squeezed to its trunks) from a
    /// cell, to the first stream, trunk or sea it meets, or to the box's edge. Where it reaches the edge anywhere
    /// but at <paramref name="carriedOnFrom"/> (the edge cell the stream is carried on from, or −1) and the seam
    /// carries no stream there, nothing would carry it on: it is turned aside there (<see cref="Turn"/>).
    /// </summary>
    private void DrawHome(Canvas canvas, int cell, int carriedOnFrom)
    {
        BoxFlood water = canvas.Water;
        int[] path = water.PathDown(cell);
        for (int k = 0; k < path.Length; k++)
        {
            if (!(water.Area[path[k]] >= _settings.StreamCells)) continue;
            Draw(canvas, canvas.Home, path.AsSpan(0, k));
            return;
        }
        Draw(canvas, canvas.Home, path);
        int end = path[^1];
        if (water.Outlet[end] == BoxFlood.EdgeOutlet && end != carriedOnFrom && !GutterCarries(end)) Turn(canvas, end);
    }

    /// <summary>Whether the seam beside an edge cell of the box being solved carries a stream at that cell.</summary>
    private bool GutterCarries(int cell)
    {
        int side = BoxSide.Of(cell, _size);
        SeamKey key = SeamKey.Along(_home, side);
        Seam? seam = SeamOf(key);
        return seam != null && seam.Flow[key.GutterRow(_home) * _size + BoxSide.PositionOf(cell, _size)] >= _settings.StreamCells;
    }

    /// <summary>
    /// Fills the seam pit at a gutter cell and draws its lake (<see cref="SeamLakes"/>: pits that spill into each
    /// other are one lake, and its water leaves by a cell from which it goes on). True where the water runs on from
    /// <paramref name="fromCell"/> of <paramref name="fromBox"/>; else <paramref name="ending"/> says how the
    /// stream ends.
    /// </summary>
    private bool Spill(Canvas canvas, SeamKey key, int gutterRow, int position, out BoxCoord fromBox, out int fromCell,
                       out StreamOutcome ending)
    {
        SeamPit lake = LakesOf(key)!.Lake(gutterRow, position);
        fromBox = lake.ExitBox;
        fromCell = lake.ExitCell;
        ending = default;

        if (canvas.Home == key.First || canvas.Home == key.Second)
        {
            List<int> under = canvas.Home == key.First ? lake.FirstCells : lake.SecondCells;
            // The lake was found on the terrain as it was. Where a trunk has since been cut through it, it has
            // drained. Below a reach of 3 this box then leaves its part of it out (the neighbour, who cannot know,
            // keeps its own). From a reach of 3 trunks cross seam lakes on their surface (RouteLevel), and only a
            // trunk held below the lake drains it, which both boxes can tell (DrainedByTrunk)
            bool drained = false;
            if (_settings.Reach < SeamLakeReach)
            {
                foreach (int cell in under) drained |= canvas.Lowered[cell];
            }
            else
            {
                drained = DrainedByTrunk(key, lake);
            }
            if (!drained)
            {
                foreach (int cell in under) canvas.Level[cell] = Math.Max(canvas.Level[cell], lake.Level);
                DrawOutflow(canvas, lake);
            }
        }

        if (Height(lake.ExitBox)![lake.ExitCell] <= 0f)
        {
            ending = StreamOutcome.ReachesSea;
            return false;
        }
        if (!lake.OnRing) return true;

        bool carriesOn = Arrive(canvas, key, lake.ExitBox, lake.ExitCell, out _, out _, out ending);
        if (carriesOn)
        {
            // A ring cell at an end of its own seam: nothing carries it on from there
            ending = lake.ExitBox == canvas.Home ? StreamOutcome.TurnedAside : StreamOutcome.BeyondNeighbour;
        }
        if (ending == StreamOutcome.TurnedAside) Turn(canvas, lake.ExitCell);
        return false;
    }

    /// <summary>
    /// Draws the part in the box being solved of a seam lake's way over its rim to its exit
    /// (<see cref="SeamPit.Outflow"/>): stream cells whose way on is set, so the stream that leaves the lake starts
    /// at its shore. A cell already a stream keeps its way where that is already on the way out.
    /// </summary>
    private void DrawOutflow(Canvas canvas, SeamPit lake)
    {
        foreach (SeamStep step in lake.Outflow)
        {
            if (step.Box != canvas.Home) continue;
            if (canvas.SetNext == null)
            {
                canvas.SetNext = new sbyte[_cells];
                Array.Fill(canvas.SetNext, (sbyte)-1);
                canvas.SetSurface = new float[_cells];
            }
            canvas.Stream[step.Cell] = true;
            canvas.SetNext[step.Cell] = step.Next;
            canvas.SetSurface![step.Cell] = step.Surface;
        }
    }

    /// <summary>
    /// Follows the stream at a gutter cell of the seam <paramref name="origin"/> to its end, drawing what lies in
    /// the box being solved. Returns how it ends.
    /// </summary>
    private StreamOutcome Follow(Canvas canvas, SeamKey origin, int gutterRow, int position)
    {
        Seam seam = SeamOf(origin)!;
        var spilled = new HashSet<int>();
        var passed = new HashSet<int>();
        Span<int> one = stackalloc int[1];
        while (true)
        {
            // The gutter is worked out on the terrain as it was and the box is followed on its squeezed terrain,
            // so near a squeeze a stream can be sent back to a gutter cell it has left. It ends there.
            int at = gutterRow * _size + position;
            if (!passed.Add(at)) return StreamOutcome.Circles;
            one[0] = origin.Cell(gutterRow, position, _size);
            Draw(canvas, origin.Box(gutterRow), one);

            sbyte kind = seam.NextKind[at];
            if (kind == Seam.Sea) return StreamOutcome.ReachesSea;
            if (kind == Seam.Along)
            {
                gutterRow = seam.NextRow[at];
                position = seam.NextPosition[at];
                if (seam.Flow[gutterRow * _size + position] >= _settings.StreamCells) return StreamOutcome.JoinsSeamStream;
                continue;
            }

            BoxCoord box;
            int cell;
            StreamOutcome ending;
            if (kind == Seam.Pit)
            {
                if (!spilled.Add(at)) return StreamOutcome.ReturnsToLake;
                if (!Spill(canvas, origin, gutterRow, position, out box, out cell, out ending)) return ending;
            }
            else
            {
                // Inward: into the box behind this gutter row
                box = origin.Box(seam.NextRow[at]);
                cell = origin.Cell(seam.NextRow[at], seam.NextPosition[at], _size, depth: 1);
            }
            if (!CrossBox(canvas, origin, box, cell, out gutterRow, out position, out ending)) return ending;
        }
    }
}

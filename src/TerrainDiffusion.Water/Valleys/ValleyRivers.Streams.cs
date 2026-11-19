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
        /// stream is followed).</summary>
        public readonly bool[] Targets;

        /// <summary>The box flooded toward <see cref="Targets"/>; made when the first stream is turned.</summary>
        public BoxFlood? TurnWater;

        /// <summary>Water surface of the turned streams' cells, metres; made with <see cref="TurnWater"/>.</summary>
        public float[]? TurnSurface;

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
    /// toward those. That follows the ground down where it can and crosses the lowest rise where it must; over a
    /// rise the stream is cut, its surface never climbing and never falling below the water it joins.
    /// </summary>
    private void Turn(Canvas canvas, int cell)
    {
        if (canvas.TurnWater == null)
        {
            float[] height = Height(canvas.Home)!;
            var outlet = new sbyte[_cells];
            for (int k = 0; k < _cells; k++)
            {
                outlet[k] = height[k] <= 0f ? BoxFlood.SeaOutlet : canvas.Targets[k] ? BoxFlood.EdgeOutlet : BoxFlood.NotOutlet;
            }
            canvas.TurnWater = BoxFlood.Flood(height, outlet, _size);
            canvas.TurnSurface = new float[_cells];
            Array.Fill(canvas.TurnSurface, float.PositiveInfinity);
        }

        int[] path = canvas.TurnWater.PathDown(cell);
        float joined = canvas.Level[path[^1]], lowest = float.PositiveInfinity;
        for (int k = 0; k < path.Length - 1; k++)
        {
            lowest = Math.Min(lowest, canvas.Level[path[k]]);
            canvas.Turned[path[k]] = true;
            canvas.TurnSurface![path[k]] = Math.Min(canvas.TurnSurface[path[k]], Math.Max(lowest, joined));
        }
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
    private bool CrossBox(Canvas canvas, SeamKey origin, BoxCoord box, int cell, out int gutterRow, out int position,
                          out StreamOutcome ending)
    {
        gutterRow = position = 0;
        BoxFlood water = box == canvas.Home ? canvas.Water : Open(box)!;
        int[] path = water.PathDown(cell);
        for (int k = 0; k < path.Length; k++)
        {
            if (!(water.Area[path[k]] >= _settings.StreamCells)) continue;
            Draw(canvas, box, path.AsSpan(0, k));
            ending = StreamOutcome.JoinsBoxStream;
            return false;
        }

        int end = path[^1];
        if (water.Outlet[end] != BoxFlood.EdgeOutlet)
        {
            Draw(canvas, box, path);
            ending = water.Outlet[end] == BoxFlood.SeaOutlet ? StreamOutcome.ReachesSea : StreamOutcome.JoinsTrunk;
            return false;
        }

        bool carriesOn = Arrive(canvas, origin, box, end, out gutterRow, out position, out ending);
        if (!carriesOn && ending == StreamOutcome.TurnedAside)
        {
            // The natural way on leads to a seam that would not carry it: leave that undrawn and turn aside
            Turn(canvas, cell);
        }
        else
        {
            Draw(canvas, box, path);
        }
        return carriesOn;
    }

    /// <summary>
    /// Fills the seam pit at a gutter cell and draws its lake. True where the water runs on from
    /// <paramref name="fromCell"/> of <paramref name="fromBox"/>; else <paramref name="ending"/> says how the
    /// stream ends.
    /// </summary>
    private bool Spill(Canvas canvas, SeamKey key, int gutterRow, int position, out BoxCoord fromBox, out int fromCell,
                       out StreamOutcome ending)
    {
        SeamPit lake = SeamPit.Fill(key, Height(key.First)!, Open(key.First)!.Level, Height(key.Second)!,
                                    Open(key.Second)!.Level, _size, gutterRow, position);
        fromBox = lake.ExitBox;
        fromCell = lake.ExitCell;
        ending = default;

        if (canvas.Home == key.First || canvas.Home == key.Second)
        {
            List<int> under = canvas.Home == key.First ? lake.FirstCells : lake.SecondCells;
            // The lake was found on the terrain as it was. Where a trunk has since been cut through it, it has
            // drained; this box then leaves its part of it out (the neighbour, who cannot know, keeps its own)
            bool drained = false;
            foreach (int cell in under) drained |= canvas.Lowered[cell];
            if (!drained)
            {
                foreach (int cell in under) canvas.Level[cell] = Math.Max(canvas.Level[cell], lake.Level);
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

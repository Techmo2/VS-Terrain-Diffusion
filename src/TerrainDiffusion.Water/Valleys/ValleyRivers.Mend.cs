using System;
using System.Collections.Generic;
using TerrainDiffusion.Water.Grid;

namespace TerrainDiffusion.Water.Valleys;

/// <summary>
/// The check that every river of a solved box goes on: to a trunk, to the sea, into a lake that has a way out, or
/// across the box's edge into the neighbour that carries it on. Nowhere does a stream end on dry land, in a lake
/// with no way out, or come round to itself.
/// </summary>
/// <remarks>
/// <para>Each way a box's streams are laid out is meant to lead on, but they are laid out one after another
/// (the box's own streams, the streams followed from its seams, the streams turned aside), each over cells the
/// others may already hold: a turned stream may join a stream that runs back into its own start, and the two go
/// round for ever. Rather than trust every such case to have been foreseen, the box's rivers are followed as
/// assembled (<see cref="BoxRivers.Next"/>) and where one does not go on it is mended:</para>
/// <list type="number">
/// <item>its end is turned aside (<see cref="Turn"/>) to the nearest water that does go on, which no path through
/// a dead end can be part of, so the mend cannot close a loop of its own;</item>
/// <item>whatever still does not go on (there being no such water to turn to) is dropped, with every stream that
/// runs into it.</item>
/// </list>
/// <para>Only the box's own cells are looked at. A step across the box's edge goes on by the seam's gutter, which
/// both boxes know alike; a stream into a seam lake goes on by the lake's way out
/// (<see cref="SeamLakes"/>), which whichever box holds it draws.</para>
/// </remarks>
public sealed partial class ValleyRivers
{
    /// <summary>A river cell not yet followed (<see cref="Ends"/>).</summary>
    private const byte EndUnseen = 0;

    /// <summary>A river cell on the path being followed.</summary>
    private const byte EndFollowing = 1;

    /// <summary>A river cell whose water goes on.</summary>
    private const byte EndGoesOn = 2;

    /// <summary>A river cell whose water comes to a dead end (or round to itself).</summary>
    private const byte EndDead = 3;

    /// <summary>
    /// Mends the dead ends of a box's assembled rivers (see the class remarks), changing
    /// <paramref name="kind"/>, <paramref name="next"/> and <paramref name="surface"/> in place.
    /// </summary>
    /// <param name="canvas">The solve's canvas: what was drawn, and the turned streams' state.</param>
    /// <param name="lay">Lays the box's rivers out again from the canvas, into the three arrays.</param>
    /// <param name="kind">What each cell carries.</param>
    /// <param name="next">Where each cell's water goes next.</param>
    /// <param name="surface">Each river cell's water surface.</param>
    /// <param name="ground">The box's ground.</param>
    /// <returns>How many dead ends were turned and how many river cells were dropped.</returns>
    private (int Turned, int Dropped) MendDeadEnds(Canvas canvas, Action lay, byte[] kind, sbyte[] next, float[] surface,
                                                   float[] ground)
    {
        byte[] ends = Ends(kind, next, ground, out List<int> dead);
        if (dead.Count == 0) return (0, 0);

        // Turned to water that goes on: the turn floods are worked out again toward it
        for (int cell = 0; cell < _cells; cell++) canvas.Targets[cell] = ends[cell] == EndGoesOn;
        canvas.TurnWater = null;
        foreach (int end in dead) Turn(canvas, end);
        lay();

        ends = Ends(kind, next, ground, out List<int> still);
        if (still.Count == 0) return (dead.Count, 0);

        // Nothing to turn to: dropped, with everything that runs into them
        int dropped = 0;
        for (int cell = 0; cell < _cells; cell++)
        {
            if (ends[cell] != EndDead) continue;
            kind[cell] = RiverKind.None;
            next[cell] = -1;
            surface[cell] = float.NaN;
            dropped++;
        }
        return (dead.Count, dropped);
    }

    /// <summary>
    /// Follows every river cell of the box to where its water ends (see the class remarks): per cell
    /// <see cref="EndGoesOn"/> or <see cref="EndDead"/> (<see cref="EndUnseen"/> off the rivers), and one cell of
    /// each dead end: the last cell of a path that ends, or a cell of a loop.
    /// </summary>
    private byte[] Ends(byte[] kind, sbyte[] next, float[] ground, out List<int> dead)
    {
        var ends = new byte[_cells];
        dead = new List<int>();
        var path = new List<int>();
        ReadOnlySpan<int> rowStep = D8.RowStep, columnStep = D8.ColumnStep;
        for (int start = 0; start < _cells; start++)
        {
            if (kind[start] == RiverKind.None || ends[start] != EndUnseen) continue;
            path.Clear();
            int at = start;
            byte end;
            while (true)
            {
                if (ends[at] == EndFollowing)
                {
                    // Round to a cell of this very path: a loop
                    end = EndDead;
                    dead.Add(at);
                    break;
                }
                if (ends[at] != EndUnseen)
                {
                    end = ends[at];
                    break;
                }
                ends[at] = EndFollowing;
                path.Add(at);

                int code = next[at];
                if (kind[at] == RiverKind.Trunk)
                {
                    end = EndGoesOn;                    // a trunk always reaches the sea
                    break;
                }
                if (!D8.IsStep(code))
                {
                    end = EndsWell(at, code, ground) ? EndGoesOn : EndDead;
                    if (end == EndDead) dead.Add(at);
                    break;
                }
                int row = at / _size + rowStep[code], column = at % _size + columnStep[code];
                if ((uint)row >= (uint)_size || (uint)column >= (uint)_size)
                {
                    end = EndGoesOn;                    // across the edge: the neighbour carries it on
                    break;
                }
                int ahead = row * _size + column;
                if (kind[ahead] == RiverKind.None)
                {
                    end = ground[ahead] <= 0f ? EndGoesOn : EndDead;   // into the sea, or onto dry land
                    if (end == EndDead) dead.Add(at);
                    break;
                }
                at = ahead;
            }
            foreach (int passed in path) ends[passed] = end;
        }
        return ends;
    }

    /// <summary>
    /// Whether a river cell whose water goes nowhere further in the box (<paramref name="code"/> is no step) ends
    /// well: in the sea, or in a lake on a seam that the water leaves by its way out (a seam pit, not drained by a
    /// trunk: <see cref="SeamLakes"/>).
    /// </summary>
    private bool EndsWell(int cell, int code, float[] ground)
    {
        if (ground[cell] <= 0f) return true;
        if (code != D8.Sink) return false;
        int row = cell / _size, column = cell % _size;
        if (row != 0 && column != 0 && row != _size - 1 && column != _size - 1) return false;

        int side = BoxSide.Of(cell, _size), position = BoxSide.PositionOf(cell, _size);
        SeamKey key = SeamKey.Along(_home, side);
        Seam? seam = SeamOf(key);
        if (seam == null) return true;                  // beyond the terrain there is: nothing to tell
        int gutterRow = key.GutterRow(_home), at = gutterRow * _size + position;
        if (seam.NextKind[at] == Seam.Sea) return true;
        if (seam.NextKind[at] != Seam.Pit) return false;
        SeamPit lake = LakesOf(key)!.Lake(gutterRow, position);
        return _settings.Reach < SeamLakeReach || !DrainedByTrunk(key, lake);
    }
}

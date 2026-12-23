using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using TerrainDiffusion.Water.Valleys;
using static VSTerrainDiffusion.Core.IntMath;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Boxes: reading a box's terrain, solving it, and turning the solver's answer into the lakes and ground the
/// terrain pass places.
/// </summary>
public sealed partial class WorldWater
{
    /// <summary>What the solver reads of a box.</summary>
    /// <param name="Heights">Its heights, metres, row-major: hollows raised to <see cref="HollowMeters"/>, and
    /// lowered into Rivers' valleys with <see cref="_valleys"/>.</param>
    /// <param name="Runoff">Its runoff, mm/yr, row-major.</param>
    private sealed record BoxInput(float[] Heights, float[] Runoff);

    /// <summary>The heights of a box the solver may read, or null (the solver is only run once they are all
    /// held: <see cref="SolveBox"/>). Under <see cref="_solveGate"/>.</summary>
    private float[] BoxHeights(BoxCoord box) => _inputs.TryGetValue(box, out BoxInput input) ? input.Heights : null;

    /// <summary>The boxes holding any column of a chunk.</summary>
    private IEnumerable<BoxCoord> BoxesUnder(int chunkX, int chunkZ)
    {
        int x0 = chunkX * ChunkBlocks, z0 = chunkZ * ChunkBlocks;
        int x1 = x0 + ChunkBlocks - 1, z1 = z0 + ChunkBlocks - 1;
        (int i0, int j0) = _provider.CoarseCellOfBlock(x0, z0);
        (int i1, int j1) = _provider.CoarseCellOfBlock(x1, z1);
        for (int i = i0; i <= i1; i++)
        for (int j = j0; j <= j1; j++)
            yield return new BoxCoord(i, j);
    }

    /// <summary>
    /// Solves a box, unless it is solved: reads (generating if need be) the terrain of the boxes within reach, runs
    /// the solver and keeps the result.
    /// </summary>
    /// <param name="box">The box.</param>
    private void SolveBox(BoxCoord box)
    {
        if (_boxes.ContainsKey(box)) return;
        lock (_solveGate)
        {
            if (_boxes.ContainsKey(box)) return;
            if (_stopping) throw new OperationCanceledException("The world is closing.");

            foreach (BoxCoord read in _solver.Reads(box))
            {
                if (!_inputs.ContainsKey(read)) _inputs[read] = ReadInput(read);
            }

            long start = Stopwatch.GetTimestamp();
            BoxRivers rivers = _solver.Solve(box);
            if (DumpFolder != null)
            {
                Dump(box, rivers);
                Capture(box);
            }
            BoxWater water = Build(box, rivers, _inputs[box]);
            Interlocked.Add(ref _solveTicks, Stopwatch.GetTimestamp() - start);
            Interlocked.Increment(ref _boxesSolved);
            _boxes[box] = water;

            ForgetFarInputs(box);
            DropFarBoxes();
        }
    }

    /// <summary>Where each solved box is written for offline study (environment variable
    /// <c>TDIFF_WATER_DUMP</c>); null for none.</summary>
    private static readonly string DumpFolder = Environment.GetEnvironmentVariable("TDIFF_WATER_DUMP");

    /// <summary>
    /// Writes a solved box to <see cref="DumpFolder"/> as <c>box_{row}_{column}.bin</c> (little-endian): its
    /// first block X and Z and side, the coarse order's parent side and discharge (always none and 0: no trunks
    /// reach a box), the plan's exit cell, exit
    /// side and whether it is natural, then per cell the kind (byte), next step (sbyte), trunk discharge
    /// (double), ground, river surface and water level (floats; a lake stands where the level is above the ground).
    /// </summary>
    private void Dump(BoxCoord box, BoxRivers rivers)
    {
        try
        {
            System.IO.Directory.CreateDirectory(DumpFolder);
            (int x0, int z0) = _provider.CoarseCellBox(box.Row, box.Column);
            using var stream = System.IO.File.Create(System.IO.Path.Combine(DumpFolder, $"box_{box.Row}_{box.Column}.bin"));
            using var w = new System.IO.BinaryWriter(stream);
            w.Write(x0); w.Write(z0); w.Write(rivers.Size);
            w.Write(NoTrunks.Instance.ParentSide(box)); w.Write(NoTrunks.Instance.Discharge(box));
            w.Write(rivers.Plan.ExitCell); w.Write(rivers.Plan.ExitSide); w.Write(rivers.Plan.Natural);
            w.Write(rivers.Kind);
            foreach (sbyte next in rivers.Next) w.Write(next);
            foreach (double discharge in rivers.Discharge) w.Write(discharge);
            foreach (float ground in rivers.Ground) w.Write(ground);
            foreach (float surface in rivers.Surface) w.Write(surface);
            foreach (float level in rivers.Level) w.Write(level);
        }
        catch (System.IO.IOException)
        {
            // Study output only.
        }
    }

    /// <summary>
    /// A box's heights and runoff from the terrain tiles covering it, generating those not made yet. With
    /// <see cref="_valleys"/>, the heights are those of the ground Rivers' valleys leave.
    /// </summary>
    private BoxInput ReadInput(BoxCoord box)
    {
        (int x0, int z0) = _provider.CoarseCellBox(box.Row, box.Column);
        var heights = new float[_box * _box];
        var runoff = new float[_box * _box];
        if (_valleys == null)
        {
            ReadSquare(x0, z0, _box, heights, runoff);
            return new BoxInput(heights, runoff);
        }

        // Rivers' valleys are sampled chunk by chunk: lower the whole chunks the box lies in, then cut it out
        int cx0 = FloorDiv(x0, ChunkBlocks) * ChunkBlocks, cz0 = FloorDiv(z0, ChunkBlocks) * ChunkBlocks;
        int cover = (Math.Max(FloorDiv(x0 + _box - 1, ChunkBlocks) * ChunkBlocks - cx0,
                              FloorDiv(z0 + _box - 1, ChunkBlocks) * ChunkBlocks - cz0) / ChunkBlocks + 1) * ChunkBlocks;
        var wideHeights = new float[cover * cover];
        var wideRunoff = new float[cover * cover];
        ReadSquare(cx0, cz0, cover, wideHeights, wideRunoff);
        // The ground as built: Rivers' valleys lowered and its wet channels sea, so lakes drain into them.
        _valleys.Lower(cx0, cz0, cover, wideHeights);
        for (int row = 0; row < _box; row++)
        {
            int source = (row + z0 - cz0) * cover + x0 - cx0;
            Array.Copy(wideHeights, source, heights, row * _box, _box);
            Array.Copy(wideRunoff, source, runoff, row * _box, _box);
        }
        return new BoxInput(heights, runoff);
    }

    /// <summary>
    /// The height a land-locked hollow (<see cref="OpenSea.HollowsWithin"/>) is given for the solver: just above
    /// 0 m, the lowest height the water library takes for land rather than sea.
    /// </summary>
    /// <remarks>
    /// The library makes every cell at or below 0 m a sea outlet, so a hollow below 0 m would drain to
    /// nowhere and hold no lake. As land it floods to the level it spills at, which <see cref="LakeColumn"/>
    /// turns into a lake where that is at sea level or above; the terrain pass lays the water over the
    /// hollow's own ground. Its block (<see cref="Core.DiffusionWorldSettings.ElevationToBlockY"/>) is the
    /// sea's surface row, so a lake must stand at least a block above that.
    /// </remarks>
    private static readonly float HollowMeters = MathF.BitIncrement(0f);

    /// <summary>
    /// Copies a square of the terrain's heights and runoff,
    /// row-major, generating the terrain tiles under it that are not made yet. The land-locked hollows found
    /// within the square (<see cref="OpenSea.HollowsWithin"/>) are raised to <see cref="HollowMeters"/>.
    /// </summary>
    private void ReadSquare(int x0, int z0, int size, float[] heights, float[] runoff)
    {
        for (int tz = FloorDiv(z0, _terrainTile); tz <= FloorDiv(z0 + size - 1, _terrainTile); tz++)
        for (int tx = FloorDiv(x0, _terrainTile); tx <= FloorDiv(x0 + size - 1, _terrainTile); tx++)
        {
            TerrainTile part = _provider.GetTile(tx, tz);
            int fromX = Math.Max(x0, part.BlockX), toX = Math.Min(x0 + size, part.BlockX + part.Size);
            int fromZ = Math.Max(z0, part.BlockZ), toZ = Math.Min(z0 + size, part.BlockZ + part.Size);
            for (int z = fromZ; z < toZ; z++)
            {
                int target = (z - z0) * size + fromX - x0;
                int source = part.Index(fromX - part.BlockX, z - part.BlockZ);
                for (int x = fromX; x < toX; x++, target++, source++)
                {
                    heights[target] = part.ElevationMeters[source];
                    runoff[target] = Runoff.Turc(part.PrecipitationMm[source], part.TemperatureC[source]);
                }
            }
        }

        bool[] hollows = _provider.OpenSea.HollowsWithin(x0, z0, size, heights);
        if (hollows == null) return;
        for (int cell = 0; cell < hollows.Length; cell++)
        {
            if (hollows[cell]) heights[cell] = HollowMeters;
        }
    }

    /// <summary>
    /// Once the solver holds too many boxes, drops what it and <see cref="_inputs"/> keep of those far from the
    /// box just solved (under <see cref="_solveGate"/>). They are read and flooded again if needed, the same.
    /// </summary>
    private void ForgetFarInputs(BoxCoord last)
    {
        if (_solver.HeldBoxes <= _maxSolverBoxes) return;
        _solver.Forget(box => box.DistanceTo(last) <= _keepSolverBoxes);
        var far = new List<BoxCoord>();
        foreach (BoxCoord box in _inputs.Keys)
        {
            if (box.DistanceTo(last) > _keepSolverBoxes) far.Add(box);
        }
        foreach (BoxCoord box in far) _inputs.Remove(box);
    }

    /// <summary>Drops solved boxes far from every player once there are too many.</summary>
    private void DropFarBoxes()
    {
        if (_boxes.Count <= MaxSolvedBoxes) return;
        foreach (KeyValuePair<BoxCoord, BoxWater> entry in _boxes)
        {
            BoxWater water = entry.Value;
            long distance = _distanceToPlayers(water.BlockX + _box / 2, water.BlockZ + _box / 2);
            if (distance <= KeepBoxesNearPlayersBlocks) continue;
            if (_boxes.TryRemove(entry.Key, out _)) Interlocked.Increment(ref _boxesDropped);
            if (_boxes.Count <= MaxSolvedBoxes * 3 / 4) break;
        }
    }

    /// <summary>
    /// A column under a filled level: lakes fill to the brim, so the water stands at the block of the level it
    /// spills at, if that is above the ground and no lower than the sea. Returns the water surface block (the
    /// ground's where there is no lake) and whether the column holds lake water.
    /// </summary>
    /// <param name="level">The filled level, metres.</param>
    /// <param name="ground">The column's ground block Y.</param>
    /// <returns>The surface block and whether it is a lake.</returns>
    private (int Top, bool Lake) LakeColumn(float level, int ground)
    {
        int spill = _settings.ElevationToBlockY(level);
        return spill <= ground || spill < _seaLevel ? (ground, false) : (spill, true);
    }

    /// <summary>
    /// Turns a solved box into what the terrain pass places: every column's lake top, and the ground the solver
    /// moved by a block or more.
    /// </summary>
    /// <param name="box">The box.</param>
    /// <param name="solved">The solver's answer for it.</param>
    /// <param name="input">Its terrain as the solver read it.</param>
    /// <returns>The box's water.</returns>
    private BoxWater Build(BoxCoord box, BoxRivers solved, BoxInput input)
    {
        int cells = solved.Size * solved.Size;
        var lakeTop = new short[cells];
        bool anyLake = false;
        short[] shift = null;
        for (int cell = 0; cell < cells; cell++)
        {
            int groundY = _settings.ElevationToBlockY(solved.Ground[cell]);
            if (solved.Ground[cell] != input.Heights[cell])
            {
                int moved = groundY - _settings.ElevationToBlockY(input.Heights[cell]);
                if (moved != 0) (shift ??= new short[cells])[cell] = (short)moved;
            }
            if (!(solved.Level[cell] > solved.Ground[cell])) continue;
            (int top, bool lake) = LakeColumn(solved.Level[cell], groundY);
            if (!lake) continue;
            lakeTop[cell] = (short)top;
            anyLake = true;
        }

        (int x0, int z0) = _provider.CoarseCellBox(box.Row, box.Column);
        return new BoxWater(x0, z0, solved.Size, anyLake ? lakeTop : null, shift);
    }
}

/// <summary>
/// The water of one solved box, as the terrain pass places it. Arrays are row-major over the box's columns.
/// </summary>
/// <param name="BlockX">Block X of the box's first column.</param>
/// <param name="BlockZ">Block Z of the box's first column.</param>
/// <param name="Size">Columns per box edge.</param>
/// <param name="LakeTop">Top lake water block per column, 0 where none; null if the box has no lake.</param>
/// <param name="GroundShift">Blocks each column's ground is moved by where the solver reshaped it (negative: cut
/// down), 0 where it stays; null if no column moves.</param>
public sealed record BoxWater(int BlockX, int BlockZ, int Size, short[] LakeTop, short[] GroundShift);

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using TerrainDiffusion.Water.Valleys;
using static VSTerrainDiffusion.Core.IntMath;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Boxes: reading a box's terrain, filling its hollows, and turning the levels into the lake tops the terrain pass
/// places.
/// </summary>
public sealed partial class WorldWater
{
    /// <summary>The boxes holding any column of a chunk.</summary>
    private IEnumerable<BoxCoord> BoxesUnder(int chunkX, int chunkZ)
    {
        int x0 = chunkX * ChunkBlocks, z0 = chunkZ * ChunkBlocks;
        BoxCoord first = BoxOfBlock(x0, z0), last = BoxOfBlock(x0 + ChunkBlocks - 1, z0 + ChunkBlocks - 1);
        for (int row = first.Row; row <= last.Row; row++)
        for (int column = first.Column; column <= last.Column; column++)
            yield return new BoxCoord(row, column);
    }

    /// <summary>
    /// The box holding a block column: the one holding its coarse cell (<see cref="TerrainDiffusionProvider.CoarseCellOfBlock"/>),
    /// <see cref="_boxCells"/> cells to a box edge.
    /// </summary>
    private BoxCoord BoxOfBlock(int blockX, int blockZ)
    {
        (int row, int column) = _provider.CoarseCellOfBlock(blockX, blockZ);
        return new BoxCoord(FloorDiv(row, _boxCells), FloorDiv(column, _boxCells));
    }

    /// <summary>
    /// Block X and Z of a box's first column: those of its first coarse cell
    /// (<see cref="TerrainDiffusionProvider.CoarseCellBox"/>). Coarse cells are a whole number of blocks a side,
    /// so boxes tile the world, each <see cref="_box"/> on from the last.
    /// </summary>
    private (int X, int Z) BoxOrigin(BoxCoord box) =>
        _provider.CoarseCellBox(box.Row * _boxCells, box.Column * _boxCells);

    /// <summary>
    /// Solves a box, unless it is solved: reads (generating if need be) its terrain and that of the neighbours its
    /// seams need, fills its hollows and those on its seams, and keeps the lake tops.
    /// </summary>
    /// <param name="box">The box.</param>
    private void SolveBox(BoxCoord box)
    {
        if (_boxes.ContainsKey(box)) return;
        lock (_solveGate)
        {
            if (_boxes.ContainsKey(box)) return;
            if (_stopping) throw new OperationCanceledException("The world is closing.");

            long start = Stopwatch.GetTimestamp();
            _readTicks = 0;
            _lakes.Solve(box);
            if (DumpFolder != null) Dump(box);
            BoxWater water = Build(box);
            Interlocked.Add(ref _solveTicks, Stopwatch.GetTimestamp() - start - _readTicks);
            Interlocked.Increment(ref _boxesSolved);
            _boxes[box] = water;

            DropFarBoxes();
        }
    }

    /// <summary>Where each solved box is written for offline study (environment variable
    /// <c>TDIFF_WATER_DUMP</c>); null for none.</summary>
    private static readonly string DumpFolder = Environment.GetEnvironmentVariable("TDIFF_WATER_DUMP");

    /// <summary>
    /// Writes the box just solved to <see cref="DumpFolder"/> as <c>lakes_{row}_{column}.bin</c> (little-endian):
    /// its first block X and Z and side (int32), then per cell, row-major, the heights it was filled on and the
    /// water level (float32 metres; a lake stands where the level is above the height). Under
    /// <see cref="_solveGate"/>.
    /// </summary>
    private void Dump(BoxCoord box)
    {
        try
        {
            System.IO.Directory.CreateDirectory(DumpFolder);
            (int x0, int z0) = BoxOrigin(box);
            using var stream = System.IO.File.Create(System.IO.Path.Combine(DumpFolder, $"lakes_{box.Row}_{box.Column}.bin"));
            using var writer = new System.IO.BinaryWriter(stream);
            writer.Write(x0);
            writer.Write(z0);
            writer.Write(_box);
            writer.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(_lakes.Heights));
            writer.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(_lakes.Level));
        }
        catch (System.IO.IOException)
        {
            // Study output only.
        }
    }

    /// <summary>
    /// Reads a box's heights from the terrain tiles covering it, generating those not made yet (the solver's
    /// <see cref="BoxLakes"/> height source). With <see cref="_valleys"/>, the heights are those of the ground
    /// Rivers' valleys leave. Depends on the box alone. Under <see cref="_solveGate"/>.
    /// </summary>
    /// <param name="box">The box.</param>
    /// <param name="heights">Receives its heights, metres, row-major: hollows raised to <see cref="HollowMeters"/>,
    /// and lowered into Rivers' valleys with <see cref="_valleys"/>. Every cell is written.</param>
    private void ReadHeights(BoxCoord box, float[] heights)
    {
        long start = Stopwatch.GetTimestamp();
        try
        {
            ReadHeightsOf(box, heights);
        }
        finally
        {
            _readTicks += Stopwatch.GetTimestamp() - start;
        }
    }

    /// <summary>The work of <see cref="ReadHeights"/>.</summary>
    private void ReadHeightsOf(BoxCoord box, float[] heights)
    {
        (int x0, int z0) = BoxOrigin(box);
        if (_valleys == null)
        {
            ReadSquare(x0, z0, _box, heights);
            return;
        }

        // Rivers' valleys are sampled chunk by chunk: lower the whole chunks the box lies in, then cut it out
        int cx0 = FloorDiv(x0, ChunkBlocks) * ChunkBlocks, cz0 = FloorDiv(z0, ChunkBlocks) * ChunkBlocks;
        int cover = (Math.Max(FloorDiv(x0 + _box - 1, ChunkBlocks) * ChunkBlocks - cx0,
                              FloorDiv(z0 + _box - 1, ChunkBlocks) * ChunkBlocks - cz0) / ChunkBlocks + 1) * ChunkBlocks;
        var wideHeights = new float[cover * cover];
        ReadSquare(cx0, cz0, cover, wideHeights);
        // The ground as built: Rivers' valleys lowered and its wet channels sea, so lakes drain into them.
        _valleys.Lower(cx0, cz0, cover, wideHeights);
        for (int row = 0; row < _box; row++)
        {
            int source = (row + z0 - cz0) * cover + x0 - cx0;
            Array.Copy(wideHeights, source, heights, row * _box, _box);
        }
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
    /// Copies a square of the terrain's heights,
    /// row-major, generating the terrain tiles under it that are not made yet. The land-locked hollows found
    /// within the square (<see cref="OpenSea.HollowsWithin"/>) are raised to <see cref="HollowMeters"/>.
    /// </summary>
    private void ReadSquare(int x0, int z0, int size, float[] heights)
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
                Array.Copy(part.ElevationMeters, source, heights, target, toX - fromX);
            }
        }

        bool[] hollows = _provider.OpenSea.HollowsWithin(x0, z0, size, heights);
        if (hollows == null) return;
        for (int cell = 0; cell < hollows.Length; cell++)
        {
            if (hollows[cell]) heights[cell] = HollowMeters;
        }
    }

    /// <summary>Drops solved boxes far from every player once there are too many.</summary>
    private void DropFarBoxes()
    {
        if (_boxes.Count <= _maxSolvedBoxes) return;
        foreach (KeyValuePair<BoxCoord, BoxWater> entry in _boxes)
        {
            BoxWater water = entry.Value;
            long distance = _distanceToPlayers(water.BlockX + _box / 2, water.BlockZ + _box / 2);
            if (distance <= KeepBoxesNearPlayersBlocks) continue;
            if (_boxes.TryRemove(entry.Key, out _)) Interlocked.Increment(ref _boxesDropped);
            if (_boxes.Count <= _maxSolvedBoxes * 3 / 4) break;
        }
    }

    /// <summary>Whether a column under a lake at <paramref name="level"/> holds water (<see cref="LakeColumn"/>), for
    /// <see cref="SmallLakes"/> (<see cref="LakeWater"/>): a higher level never holds less.</summary>
    private bool HoldsWater(float level, float height) => LakeColumn(level, _settings.ElevationToBlockY(height)).Lake;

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
    /// Turns the box just solved (<see cref="BoxLakes.Heights"/>, <see cref="BoxLakes.Level"/>) into what the terrain
    /// pass places: every column's lake top. Under <see cref="_solveGate"/>.
    /// </summary>
    /// <param name="box">The box.</param>
    /// <returns>The box's water.</returns>
    private BoxWater Build(BoxCoord box)
    {
        ReadOnlySpan<float> levels = _lakes.Level, heights = _lakes.Heights;
        short[] lakeTop = null;     // made at the first lake: most boxes have none
        for (int cell = 0; cell < levels.Length; cell++)
        {
            float level = levels[cell], height = heights[cell];
            if (!(level > height)) continue;
            (int top, bool lake) = LakeColumn(level, _settings.ElevationToBlockY(height));
            if (lake) (lakeTop ??= new short[levels.Length])[cell] = (short)top;
        }

        (int x0, int z0) = BoxOrigin(box);
        return new BoxWater(x0, z0, _box, lakeTop);
    }
}

/// <summary>
/// The water of one solved box, as the terrain pass places it. Arrays are row-major over the box's columns.
/// </summary>
/// <param name="BlockX">Block X of the box's first column.</param>
/// <param name="BlockZ">Block Z of the box's first column.</param>
/// <param name="Size">Columns per box edge.</param>
/// <param name="LakeTop">Top lake water block per column, 0 where none; null if the box has no lake.</param>
public sealed record BoxWater(int BlockX, int BlockZ, int Size, short[] LakeTop);

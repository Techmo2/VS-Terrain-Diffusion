using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using TerrainDiffusion.Water.Valleys;
using static VSTerrainDiffusion.Core.IntMath;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Boxes: reading a box's terrain, solving it, and turning the solver's answer into the lakes, ground and river
/// cells the terrain pass places.
/// </summary>
public sealed partial class WorldWater
{
    /// <summary>How a river's water level is set in blocks: buffers below its banks, given up toward lakes and
    /// the sea (<see cref="RiverLevels"/>).</summary>
    private static readonly RiverLevelSettings Levels = new();

    /// <summary>What the solver reads of a box.</summary>
    /// <param name="Heights">Its heights, metres, row-major (lowered into Rivers' valleys with
    /// <see cref="_valleys"/>).</param>
    /// <param name="Runoff">Its runoff, mm/yr, row-major.</param>
    private sealed record BoxInput(float[] Heights, float[] Runoff);

    /// <summary>The heights of a box the solver may read, or null (the solver is only run once they are all
    /// held: <see cref="SolveBox"/>). Under <see cref="_solveGate"/>.</summary>
    private float[] BoxHeights(BoxCoord box) => _inputs.TryGetValue(box, out BoxInput input) ? input.Heights : null;

    /// <summary>The boxes holding any column of a chunk and the chunks within <paramref name="halo"/> of it.</summary>
    private IEnumerable<BoxCoord> BoxesUnder(int chunkX, int chunkZ, int halo)
    {
        int x0 = (chunkX - halo) * ChunkBlocks, z0 = (chunkZ - halo) * ChunkBlocks;
        int x1 = (chunkX + halo + 1) * ChunkBlocks - 1, z1 = (chunkZ + halo + 1) * ChunkBlocks - 1;
        (int i0, int j0) = _provider.CoarseCellOfBlock(x0, z0);
        (int i1, int j1) = _provider.CoarseCellOfBlock(x1, z1);
        for (int i = i0; i <= i1; i++)
        for (int j = j0; j <= j1; j++)
            yield return new BoxCoord(i, j);
    }

    /// <summary>
    /// Solves a box, unless it is solved: settles the coarse order around it, reads (generating if need be) the
    /// terrain of the boxes within reach, runs the solver and keeps the result.
    /// </summary>
    /// <param name="box">The box.</param>
    private void SolveBox(BoxCoord box)
    {
        if (_boxes.ContainsKey(box)) return;
        lock (_solveGate)
        {
            if (_boxes.ContainsKey(box)) return;
            if (_stopping) throw new OperationCanceledException("The world is closing.");

            // A box's plan asks about its neighbours, and theirs about their own
            int around = _reach + 1;
            _coarse?.Ensure(box.Row - around, box.Column - around, box.Row + around, box.Column + around);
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
            BoxWater water = new BoxBuild(this, box, rivers, _inputs[box]).Finish();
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
    /// first block X and Z and side, the coarse order's parent side and discharge, the plan's exit cell, exit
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
            w.Write(_coarse?.ParentSide(box) ?? -1); w.Write(_coarse?.Discharge(box) ?? 0.0);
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
            ReadSquare(x0, z0, _box, heights, runoff, null);
            return new BoxInput(heights, runoff);
        }

        // Rivers' valleys are sampled chunk by chunk: lower the whole chunks the box lies in, then cut it out
        int cx0 = FloorDiv(x0, ChunkBlocks) * ChunkBlocks, cz0 = FloorDiv(z0, ChunkBlocks) * ChunkBlocks;
        int cover = (Math.Max(FloorDiv(x0 + _box - 1, ChunkBlocks) * ChunkBlocks - cx0,
                              FloorDiv(z0 + _box - 1, ChunkBlocks) * ChunkBlocks - cz0) / ChunkBlocks + 1) * ChunkBlocks;
        var wideHeights = new float[cover * cover];
        var wideRunoff = new float[cover * cover];
        var modelY = new int[cover * cover];
        ReadSquare(cx0, cz0, cover, wideHeights, wideRunoff, modelY);
        // The ground as built: Rivers' valleys lowered and its wet channels sea, so lakes drain into them.
        _valleys.Lower(cx0, cz0, cover, wideHeights, modelY);
        for (int row = 0; row < _box; row++)
        {
            int source = (row + z0 - cz0) * cover + x0 - cx0;
            Array.Copy(wideHeights, source, heights, row * _box, _box);
            Array.Copy(wideRunoff, source, runoff, row * _box, _box);
        }
        return new BoxInput(heights, runoff);
    }

    /// <summary>
    /// Copies a square of the terrain's heights and runoff (and, where asked, the model's surface blocks),
    /// row-major, generating the terrain tiles under it that are not made yet.
    /// </summary>
    private void ReadSquare(int x0, int z0, int size, float[] heights, float[] runoff, int[] modelY)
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
                    runoff[target] = RiverGeometry.Runoff(part.PrecipitationMm[source], part.TemperatureC[source]);
                    if (modelY != null) modelY[target] = part.SurfaceY[source];
                }
            }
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
    /// One solved box being turned into what the terrain pass places: block heights, lake tops, river surfaces
    /// and river cells. Used once, under <see cref="_solveGate"/>.
    /// </summary>
    private sealed partial class BoxBuild
    {
        /// <summary>The world's water.</summary>
        private readonly WorldWater _owner;

        /// <summary>The solver's answer.</summary>
        private readonly BoxRivers _rivers;

        /// <summary>The box's river network.</summary>
        private readonly BoxNetwork _net;

        /// <summary>The box's terrain as the solver read it.</summary>
        private readonly BoxInput _input;

        /// <summary>Cells per box edge.</summary>
        private readonly int _size;

        /// <summary>Each column's ground block, on the squeezed terrain.</summary>
        private readonly int[] _groundY;

        /// <summary>Each column's lake surface block; 0 where it holds no lake.</summary>
        private readonly short[] _lakeTop;

        /// <summary>Whether the box has any lake column.</summary>
        private bool _anyLake;

        /// <summary>Starts building a box: works out every column's ground block and lake.</summary>
        /// <param name="owner">The world's water.</param>
        /// <param name="box">The box.</param>
        /// <param name="rivers">The solver's answer for it.</param>
        /// <param name="input">Its terrain as the solver read it.</param>
        public BoxBuild(WorldWater owner, BoxCoord box, BoxRivers rivers, BoxInput input)
        {
            _owner = owner;
            _rivers = rivers;
            _input = input;
            _size = rivers.Size;
            (int x0, int z0) = owner._provider.CoarseCellBox(box.Row, box.Column);
            _net = new BoxNetwork(rivers, x0, z0);

            int cells = _size * _size;
            _groundY = new int[cells];
            _lakeTop = new short[cells];
            for (int cell = 0; cell < cells; cell++)
            {
                _groundY[cell] = owner._settings.ElevationToBlockY(rivers.Ground[cell]);
                if (!(rivers.Level[cell] > rivers.Ground[cell])) continue;
                (int top, bool lake) = owner.LakeColumn(rivers.Level[cell], _groundY[cell]);
                if (!lake) continue;
                _lakeTop[cell] = (short)top;
                _anyLake = true;
            }
        }

        /// <summary>Whether a column holds lake water.</summary>
        private bool IsLake(int cell) => _lakeTop[cell] != 0;

        /// <summary>Most times the river levels are worked out again after lakes were fitted to them.</summary>
        private const int MaxFitPasses = 4;

        /// <summary>
        /// Settles the box's rivers and then its lakes, before anything is placed: the rivers' levels
        /// (<see cref="Tops"/>), then every lake standing above a river channel it touches lowered to that river's
        /// water (<see cref="LakeFit"/>), and again while lakes move, since a river under a lake takes its level
        /// and a channel's size follows the lakes on its river.
        /// </summary>
        /// <returns>The channel sizes and every river cell's water surface block.</returns>
        private (ChannelTaper Taper, int[] Tops) SettleRiversAndLakes()
        {
            WorldWater o = _owner;
            var taper = new ChannelTaper(this);
            float[] halfWidth = HalfWidths(taper);
            int[] tops = Tops(halfWidth);
            for (int pass = 0; pass < MaxFitPasses; pass++)
            {
                LakeFitStats fit = LakeFit.Fit(_size, _groundY, _lakeTop, _rivers.Kind, tops, halfWidth, o._seaLevel);
                if (fit.Lowered == 0) break;
                taper = new ChannelTaper(this);
                halfWidth = HalfWidths(taper);
                tops = Tops(halfWidth);
            }
            _anyLake = Array.Exists(_lakeTop, top => top != 0);
            return (taper, tops);
        }

        /// <summary>Each river cell's channel half-width, blocks; 0 off rivers.</summary>
        private float[] HalfWidths(ChannelTaper taper)
        {
            var halfWidth = new float[_size * _size];
            for (int cell = 0; cell < halfWidth.Length; cell++)
            {
                if (_net.IsRiver(cell)) halfWidth[cell] = (float)(0.5 * taper.Tapered(cell).WidthBlocks);
            }
            return halfWidth;
        }

        /// <summary>
        /// Every river cell's water surface block (<see cref="RiverLevels"/>): below the lowest ground its channel
        /// and banks cover, by a buffer given up toward lakes and the sea; level or falling downstream; the lake's
        /// own under a lake.
        /// </summary>
        /// <param name="halfWidth">Each river cell's channel half-width, blocks.</param>
        private int[] Tops(float[] halfWidth)
        {
            WorldWater o = _owner;
            int cells = _size * _size;
            var solved = new int[cells];
            for (int cell = 0; cell < cells; cell++)
            {
                if (!_net.IsRiver(cell)) continue;
                float surface = _rivers.Surface[cell];
                solved[cell] = float.IsFinite(surface) ? o._settings.ElevationToBlockY(surface) : _groundY[cell];
            }
            // The ground and lakes around the box: its own columns as built, its neighbours' as it squeezed and
            // flooded them; and the lakes as every box sees them (shared), which levels at seams are taken over
            int margin = ValleyRivers.AroundMargin, wide = _size + 2 * margin;
            var around = new int[wide * wide];
            var lakes = new short[wide * wide];
            var shared = new short[wide * wide];
            for (int at = 0; at < around.Length; at++)
            {
                around[at] = o._settings.ElevationToBlockY(_rivers.Around[at]);
                float level = _rivers.AroundLevel[at];
                if (!(level > _rivers.Around[at])) continue;
                (int top, bool lake) = o.LakeColumn(level, around[at]);
                if (!lake) continue;
                lakes[at] = shared[at] = (short)top;
            }
            for (int row = 0; row < _size; row++)
            {
                Array.Copy(_groundY, row * _size, around, (row + margin) * wide + margin, _size);
                Array.Copy(_lakeTop, row * _size, lakes, (row + margin) * wide + margin, _size);
            }
            return RiverLevels.Tops(_size, around, margin, lakes, shared, o._seaLevel - 1, _rivers.Kind, _rivers.Next,
                                    halfWidth, solved, Levels);
        }

        /// <summary>Builds the box's water.</summary>
        /// <returns>The lakes, squeezed ground and river cells of the box.</returns>
        public BoxWater Finish()
        {
            WorldWater o = _owner;
            int cells = _size * _size;

            // Where the squeeze moved the ground by a block or more
            short[] shift = null;
            for (int cell = 0; cell < cells; cell++)
            {
                if (_rivers.Ground[cell] == _input.Heights[cell]) continue;
                int moved = _groundY[cell] - o._settings.ElevationToBlockY(_input.Heights[cell]);
                if (moved != 0) (shift ??= new short[cells])[cell] = (short)moved;
            }

            var byChunk = new Dictionary<long, List<RiverCell>>();
            if (o.HasRivers)
            {
                (ChannelTaper taper, int[] tops) = SettleRiversAndLakes();
                for (int cell = 0; cell < cells; cell++)
                {
                    // Land may carry a river; under a lake it carries only the river's current.
                    if (!_net.IsRiver(cell) || !(_rivers.Ground[cell] > 0f)) continue;
                    bool inLake = IsLake(cell);
                    ChannelSize channel = taper.Tapered(cell);
                    RiverCell river = RiverGeometry.Cell(_net, cell, tops[cell], inLake ? taper.Raw(cell) : channel, inLake);
                    if (inLake)
                    {
                        // The current the lake carries comes from the river's own channel; the channel drawn
                        // through the lake, which cuts only land past its shore, is the tapered one.
                        (float flux, float reach) = LakeFlow(cell, river);
                        river = river with
                        {
                            LakeFlux = flux, LakeReach = reach, WidthBlocks = (float)channel.WidthBlocks,
                            DepthBlocks = (byte)channel.DepthBlocks, Speed = (float)channel.Speed,
                        };
                    }
                    long key = ChunkKey(FloorDiv(river.ColumnX, ChunkBlocks), FloorDiv(river.ColumnZ, ChunkBlocks));
                    if (!byChunk.TryGetValue(key, out List<RiverCell> list)) byChunk[key] = list = new List<RiverCell>();
                    list.Add(river);
                }
            }

            var rivers = new Dictionary<long, RiverCell[]>(byChunk.Count);
            foreach ((long key, List<RiverCell> list) in byChunk) rivers[key] = list.ToArray();
            return new BoxWater(_net.BlockX, _net.BlockZ, _size, _anyLake ? _lakeTop : null, shift, rivers);
        }
    }
}

/// <summary>
/// The water of one solved box, as the terrain pass places it. Arrays are row-major over the box's columns.
/// </summary>
/// <param name="BlockX">Block X of the box's first column.</param>
/// <param name="BlockZ">Block Z of the box's first column.</param>
/// <param name="Size">Columns per box edge.</param>
/// <param name="LakeTop">Top lake water block per column, 0 where none; null if the box has no lake.</param>
/// <param name="GroundShift">Blocks each column's ground is moved by to fit the trunk rivers (negative: cut
/// down), 0 where it stays; null if no column moves.</param>
/// <param name="Rivers">The box's river cells, by the chunk their column lies in
/// (<see cref="WorldWater.ChunkKey"/>).</param>
public sealed record BoxWater(int BlockX, int BlockZ, int Size, short[] LakeTop, short[] GroundShift,
                              Dictionary<long, RiverCell[]> Rivers);

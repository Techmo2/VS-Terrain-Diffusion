using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using TerrainDiffusion.Water.Valleys;
using Vintagestory.API.Common;
using PlayerDistance = System.Func<int, int, long>;
using VSTerrainDiffusion.Core;
using static VSTerrainDiffusion.Core.IntMath;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Lakes and rivers for the world, worked out one <em>box</em> at a time (a box is one coarse cell's square of
/// blocks, 512 at the default scale) by TerrainDiffusion.Water's <see cref="ValleyRivers"/>, and handed to the
/// terrain pass chunk by chunk.
/// </summary>
/// <remarks>
/// <para><b>Coarse order, fine valleys.</b> A flood from the sea over the coarse model's grid
/// (<see cref="CoarseOrder"/>) says which way the large rivers (trunks) may pass from box to box and how much
/// they carry. Inside a box the fine terrain decides everything: valley streams follow its own valleys, and a
/// trunk follows the largest of them out. So rivers always reach the sea and only widen on the way, yet run
/// where the model's valleys are.</para>
/// <para><b>What a chunk waits for.</b> A box's water comes from its own terrain and that of the boxes around it
/// (<see cref="ValleyRiverSettings.Reach"/>) and nothing further, so a chunk never waits for a watershed: only
/// for the terrain tiles of those boxes, which <see cref="Settle"/> generates if need be. A box's water is the
/// same whenever and in whatever order it is worked out, so boxes far from every player are dropped and solved
/// again if they are ever needed.</para>
/// <para><b>Locks.</b> One box is solved at a time, under <see cref="_solveGate"/>. Solved boxes are read without
/// it.</para>
/// </remarks>
public sealed partial class WorldWater : IDisposable
{
    /// <summary>Edge of a chunk, in blocks.</summary>
    private const int ChunkBlocks = 32;

    /// <summary>
    /// How many boxes out a box's water reads (<see cref="DiffusionWorldSettings.WaterReach"/>): 1, the box and its
    /// four neighbours (the fine terrain of 5 boxes); 2, 13 boxes; 3, 25 boxes.
    /// </summary>
    private readonly int _reach;

    /// <summary>Boxes the solver keeps between solves (<see cref="ForgetFarInputs"/>): at least two solves' worth
    /// of reads.</summary>
    private readonly int _maxSolverBoxes;

    /// <summary>How far from the box just solved the solver's boxes are kept, boxes.</summary>
    private readonly int _keepSolverBoxes;

    /// <summary>Solved boxes kept before those far from every player are dropped (they can be solved again).</summary>
    private const int MaxSolvedBoxes = 192;

    /// <summary>Solved boxes within this many blocks of a player are never dropped.</summary>
    private const long KeepBoxesNearPlayersBlocks = 4096;

    /// <summary>The fewest boxes whose floods the solver keeps before those far from the last solve are dropped
    /// (<see cref="_maxSolverBoxes"/>).</summary>
    private const int MinSolverBoxes = 48;

    /// <summary>The fewest boxes out from the last one solved whose floods the solver keeps when it drops the rest
    /// (<see cref="_keepSolverBoxes"/>).</summary>
    private const int KeepSolverBoxes = 3;

    /// <summary>Drainage, km², from which a trunk river is drawn (at typical runoff).</summary>
    public const double TrunkAreaKm2 = 25.0;

    /// <summary>The world's terrain.</summary>
    private readonly TerrainDiffusionProvider _provider;

    /// <summary>The world's settings, for heights and the water settings.</summary>
    private readonly DiffusionWorldSettings _settings;

    /// <summary>The server log.</summary>
    private readonly ILogger _logger;

    /// <summary>Distance in blocks from a position to the nearest player.</summary>
    private readonly PlayerDistance _distanceToPlayers;

    /// <summary>Edge of a terrain tile, in blocks.</summary>
    private readonly int _terrainTile;

    /// <summary>Edge of a box, in blocks: one coarse cell.</summary>
    private readonly int _box;

    /// <summary>The world's sea level, as a block Y.</summary>
    private readonly int _seaLevel;

    /// <summary>Local drainage, in cells, from which a valley stream is drawn; 0 for no rivers.</summary>
    private readonly double _streamCells;

    /// <summary>The world's river width multiplier.</summary>
    private readonly float _riverWidth;

    /// <summary>Width and depth factors applied to rivers after routing (<see cref="RiverGeometry.HumanScale"/>).</summary>
    private readonly (double Horizontal, double Vertical) _humanScale;

    /// <summary>
    /// Lowers the heights the water is worked out on into Rivers' valleys when Rivers cuts them
    /// (<see cref="UsesRiverValleys"/>); null otherwise, when the water sees the model's own heights.
    /// </summary>
    private readonly RiverValleyGround _valleys;

    /// <summary>The coarse order; null without rivers, when no box has a trunk.</summary>
    private readonly CoarseOrder _coarse;

    /// <summary>The box solver. Only touched under <see cref="_solveGate"/>.</summary>
    private readonly ValleyRivers _solver;

    /// <summary>Serialises solves: guards <see cref="_solver"/> and <see cref="_inputs"/>.</summary>
    private readonly object _solveGate = new();

    /// <summary>Heights and runoff of the boxes the solver holds. Under <see cref="_solveGate"/>.</summary>
    private readonly Dictionary<BoxCoord, BoxInput> _inputs = new();

    /// <summary>Solved boxes' water.</summary>
    private readonly ConcurrentDictionary<BoxCoord, BoxWater> _boxes = new();

    /// <summary>Set once the world is closing: chunks stop being settled.</summary>
    private volatile bool _stopping;

    /// <summary>Boxes solved, for <see cref="Describe"/>.</summary>
    private long _boxesSolved;

    /// <summary>Stopwatch ticks spent solving boxes (terrain generation not counted), for <see cref="Describe"/>.</summary>
    private long _solveTicks;

    /// <summary>Stopwatch ticks chunks spent waiting for their boxes, terrain generation included.</summary>
    private long _chunkWaitTicks;

    /// <summary>Solved boxes dropped to stay within <see cref="MaxSolvedBoxes"/>.</summary>
    private long _boxesDropped;

    /// <summary>Creates the world's water.</summary>
    /// <param name="provider">The world's terrain.</param>
    /// <param name="settings">The world's settings.</param>
    /// <param name="seed">The world seed, for the wandering of trunks across open ground.</param>
    /// <param name="rivers">False when another mod supplies the rivers.</param>
    /// <param name="distanceToPlayers">Distance in blocks from a position to the nearest player.</param>
    /// <param name="logger">The server log.</param>
    public WorldWater(TerrainDiffusionProvider provider, DiffusionWorldSettings settings, uint seed,
                      bool rivers, PlayerDistance distanceToPlayers, ILogger logger)
    {
        _provider = provider;
        _settings = settings;
        _logger = logger;
        _distanceToPlayers = distanceToPlayers;
        _terrainTile = provider.TileSize;
        _box = provider.CoarseCellBlocks;
        _reach = settings.WaterReach;
        int reads = 2 * _reach * _reach + 2 * _reach + 1;
        _maxSolverBoxes = Math.Max(MinSolverBoxes, 2 * reads + 16);
        _keepSolverBoxes = Math.Max(KeepSolverBoxes, _reach + 1);
        _seaLevel = settings.SeaLevel;
        RiverMode = rivers ? settings.RiverMode : RiverMode.Off;
        _streamCells = RiverGeometry.ThresholdCells(RiverMode, settings);
        _riverWidth = settings.RiverWidth;
        _humanScale = RiverGeometry.HumanScale(settings);
        _valleys = UsesRiverValleys ? new RiverValleyGround(provider, settings, logger) : null;

        double metres = settings.MetersPerBlock, cellKm2 = metres * metres / 1e6;
        TrunkCells = TrunkAreaKm2 / cellKm2;
        ICoarseOrder order = NoTrunks.Instance;
        if (HasRivers)
        {
            _coarse = new CoarseOrder(provider, settings, RiverGeometry.WidestAreaCells(settings, settings.RiverWidth),
                                      settings.BasinLakeDepthMetres, settings.BasinCanyonDepthMetres, logger);
            order = _coarse;
        }

        // The solver's distances were tuned on 30 m cells; they are kept the same on the ground at any scale
        double perLabCell = LabCellMetres / metres;
        Solver = new ValleyRiverSettings
        {
            Size = _box,
            // Without rivers no stream is ever drawn, and the boxes' own lakes are all the water there is
            StreamCells = HasRivers ? (float)_streamCells : float.MaxValue,
            TrunkCells = TrunkCells,
            ClimbCost = (float)(4.0 * perLabCell),
            WanderCells = Math.Max(2, (int)Math.Round(12.0 * perLabCell)),
            EdgeShyCells = Math.Max(1, (int)Math.Round(16.0 * perLabCell)),
            Seed = seed,
            Reach = _reach,
            Carve = new CarveSettings
            {
                CellMetres = (float)metres,
                MinReach = (float)(4.0 * perLabCell),
                MaxReach = (float)(48.0 * perLabCell),
            },
        };
        _solver = new ValleyRivers(BoxHeights, order, Solver);
    }

    /// <summary>Cell size, metres, the solver's distances were tuned at.</summary>
    private const double LabCellMetres = 30.0;

    /// <summary>
    /// Whether lakes are worked out on the ground Rivers' valleys leave: when Rivers cuts its valleys into
    /// this world and its network can be asked about ground not yet generated.
    /// </summary>
    public static bool UsesRiverValleys => RiversCompat.Installed && RiversCompat.CanSampleNetwork;

    /// <summary>The box solver's settings, derived from the world's.</summary>
    public ValleyRiverSettings Solver { get; }

    /// <summary>Discharge, in cells of drainage at typical runoff, from which a trunk river is drawn.</summary>
    public double TrunkCells { get; }

    /// <summary>The rivers cut into the land: the world's setting, or off when another mod has rivers.</summary>
    public RiverMode RiverMode { get; }

    /// <summary>Whether rivers are cut at all.</summary>
    private bool HasRivers => _streamCells > 0.0;

    /// <summary>
    /// The water of chunk column (chunkX, chunkZ), with the river cells of the chunks around it when there are
    /// rivers (<see cref="RiverGeometry.HaloChunks"/>: a channel reaches that far). Solves the boxes it lies
    /// in, generating the terrain tiles they need.
    /// </summary>
    /// <param name="chunkX">Chunk column.</param>
    /// <param name="chunkZ">Chunk row.</param>
    /// <returns>The chunk's water.</returns>
    public SettledWater Settle(int chunkX, int chunkZ)
    {
        int halo = HasRivers ? RiverGeometry.HaloChunks : 0;
        if (TryAssemble(chunkX, chunkZ, halo, out SettledWater water)) return water;

        long start = Stopwatch.GetTimestamp();
        try
        {
            foreach (BoxCoord box in BoxesUnder(chunkX, chunkZ, halo)) SolveBox(box);
            if (!TryAssemble(chunkX, chunkZ, halo, out water))
            {
                throw new InvalidOperationException($"The water of chunk ({chunkX}, {chunkZ}) could not be put together.");
            }
            return water;
        }
        finally
        {
            Interlocked.Add(ref _chunkWaitTicks, Stopwatch.GetTimestamp() - start);
        }
    }

    /// <summary>
    /// The lakes of a chunk if its boxes happen to be solved, for a throwaway peek: never waits, never
    /// generates, and has no rivers.
    /// </summary>
    /// <param name="chunkX">Chunk column.</param>
    /// <param name="chunkZ">Chunk row.</param>
    /// <returns>The chunk's lakes, or dry where they are not known.</returns>
    public SettledWater Peek(int chunkX, int chunkZ) =>
        TryAssemble(chunkX, chunkZ, 0, out SettledWater water)
            ? new SettledWater(water.LakeTop, Array.Empty<RiverCell>(), water.GroundShift)
            : SettledWater.Dry;

    /// <summary>Whether a column gets lake or river water. Solves its chunk's water.</summary>
    /// <param name="blockX">Column X.</param>
    /// <param name="blockZ">Column Z.</param>
    /// <returns>True for a column under a lake or in a river's channel.</returns>
    public bool IsWater(int blockX, int blockZ)
    {
        int chunkX = FloorDiv(blockX, ChunkBlocks), chunkZ = FloorDiv(blockZ, ChunkBlocks);
        SettledWater water = Settle(chunkX, chunkZ);
        int column = (blockZ - chunkZ * ChunkBlocks) * ChunkBlocks + blockX - chunkX * ChunkBlocks;

        TerrainTile tile = _provider.GetTileAt(blockX, blockZ);
        int index = tile.Index(blockX - tile.BlockX, blockZ - tile.BlockZ);
        int surface = tile.SurfaceY[index] + (water.GroundShift?[column] ?? 0);
        if (tile.ElevationMeters[index] < 0f) return false;   // the sea, not a lake or river
        if (_valleys != null) surface = _provider.BuiltSurfaceY(surface, blockX, blockZ);

        int lake = water.LakeTop?[column] ?? 0;
        if (lake >= _seaLevel && lake > surface) return true;

        foreach (RiverCell cell in water.Rivers)
        {
            if (cell.Dry) continue;
            if (cell.DistanceTo(blockX, blockZ) <= cell.Reach) return true;
        }
        return false;
    }

    /// <summary>One line on the water's state, for <c>/tdiff status</c>.</summary>
    /// <returns>The line.</returns>
    public string Describe()
    {
        long solved = Interlocked.Read(ref _boxesSolved);
        double solveSeconds = Interlocked.Read(ref _solveTicks) / (double)Stopwatch.Frequency;
        string text =
            $"rivers {RiverMode.ToString().ToLowerInvariant()}; {_boxes.Count} boxes ready, {solved} solved " +
            $"({(solved > 0 ? 1000.0 * solveSeconds / solved : 0):0} ms each), {Interlocked.Read(ref _boxesDropped)} dropped; " +
            $"chunks waited {Interlocked.Read(ref _chunkWaitTicks) / (double)Stopwatch.Frequency:0.#} s in all";
        if (_coarse != null) text += $"; {_coarse.TileCount} coarse squares read for the river order";
        return text;
    }

    /// <summary>Stops settling chunks' water for good: the world is closing.</summary>
    public void StopBackground() => _stopping = true;

    /// <summary>Stops the water.</summary>
    public void Dispose() => StopBackground();

    /// <summary>
    /// A coarse order with no trunks anywhere: every box counts as sea by the coarse map. For worlds whose rivers
    /// another mod supplies, or that have none.
    /// </summary>
    private sealed class NoTrunks : ICoarseOrder
    {
        /// <summary>The one instance.</summary>
        public static readonly NoTrunks Instance = new();

        /// <inheritdoc />
        public int ParentSide(BoxCoord box) => BoxSide.None;

        /// <inheritdoc />
        public double Discharge(BoxCoord box) => 0.0;

        /// <inheritdoc />
        public bool RanksBelow(BoxCoord box, BoxCoord than) => false;
    }
}

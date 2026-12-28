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
/// Lakes for the world, worked out one <em>box</em> at a time (a box is a square of
/// <see cref="DiffusionWorldSettings.WaterBoxCells"/> × that many coarse cells, each 256 native pixels a side) by
/// TerrainDiffusion.Water's <see cref="BoxLakes"/>, and handed to the terrain pass chunk by chunk.
/// </summary>
/// <remarks>
/// <para><b>Lakes only.</b> Each box's hollows, and those straddling its seams (filled over the two boxes joined),
/// are filled to where they spill, toward the edges and the sea: rivers come from other mods (Rivers, Watersheds).
/// Until 2026-12-27 the box was handed to the full valley solver (<see cref="ValleyRivers"/>) with its streams and
/// trunks off, which read and flooded every box within the water reach; with streams off it laid no seam lake, so
/// from 2026-12-16 (when this mod's rivers were switched off) its lakes were each box's own fill alone, which
/// <c>tools/LakeSolverCheck</c> showed bit for bit. Water version 8 lays the seam lakes again. This mod's own
/// rivers (the coarse order, channels, currents, banks) were moved out on 2026-12-19, to become a separate mod one
/// day (the VSDiffusionRivers project).</para>
/// <para><b>Small lakes.</b> A body of water over fewer than <see cref="MinLakeColumns"/> columns is not laid
/// (<see cref="SmallLakes"/>, water version 9): the ground's small hollows would hold puddles by the thousand.
/// Hollows below sea level, whose water the terrain pass lays at sea level, follow the same rule
/// (<see cref="ColumnSea.Puddle"/>). Vanilla's ponds are its own and are left alone.</para>
/// <para><b>Box size.</b> A box's own lakes stay inside it, and a lake on a seam spans the two boxes beside it, so
/// the box edge bounds a lake's size. Boxes are aligned to the coarse grid: box (row, column) starts at coarse cell
/// (row·k, column·k) for k cells a side (<see cref="BoxOrigin"/>, <see cref="BoxOfBlock"/>).</para>
/// <para><b>What a chunk waits for.</b> A box's water comes from its own terrain and its four neighbours'
/// (<see cref="BoxLakes.Reads"/>) and nothing further, so a chunk waits only for the terrain tiles under those,
/// which <see cref="Settle"/> generates if need be. A box's water is the same whenever and in whatever order it is
/// worked out, so boxes far from every player are dropped and solved again if they are ever needed.</para>
/// <para><b>Memory.</b> The solved boxes' lake tops (<see cref="_maxSolvedBoxes"/>), the solver's arrays for one
/// box and one pair of boxes, reused from solve to solve, and the lake cells of seams filled for boxes not yet
/// solved (<see cref="BoxLakes.MaxPendingHalves"/>).</para>
/// <para><b>Locks.</b> One box is solved at a time, under <see cref="_solveGate"/>. Solved boxes are read without
/// it.</para>
/// </remarks>
public sealed partial class WorldWater : IDisposable
{
    /// <summary>Edge of a chunk, in blocks.</summary>
    private const int ChunkBlocks = 32;

    /// <summary>Solved one-cell boxes kept before those far from every player are dropped (they can be solved
    /// again). Larger boxes keep as many columns: <see cref="_maxSolvedBoxes"/>.</summary>
    private const int MaxSolvedBoxes = 192;

    /// <summary>Solved boxes kept before those far from every player are dropped: <see cref="MaxSolvedBoxes"/>
    /// scaled to hold the same columns whatever the box size.</summary>
    private readonly int _maxSolvedBoxes;

    /// <summary>Solved boxes within this many blocks of a player are never dropped.</summary>
    private const long KeepBoxesNearPlayersBlocks = 4096;

    /// <summary>
    /// The fewest columns a body of water is laid over (columns holding lake water, 8-connected); smaller ones are
    /// left dry. Part of water version 9: changing it changes every world's lakes.
    /// </summary>
    public const int MinLakeColumns = 100;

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

    /// <summary>Coarse cells along each edge of a box (<see cref="DiffusionWorldSettings.WaterBoxCells"/>).</summary>
    private readonly int _boxCells;

    /// <summary>Edge of a box, in blocks: <see cref="_boxCells"/> coarse cells.</summary>
    private readonly int _box;

    /// <summary>The world's sea level, as a block Y.</summary>
    private readonly int _seaLevel;

    /// <summary>
    /// Lowers the heights the water is worked out on into Rivers' valleys when Rivers cuts them
    /// (<see cref="UsesRiverValleys"/>); null otherwise, when the water sees the model's own heights.
    /// </summary>
    private readonly RiverValleyGround _valleys;

    /// <summary>Works out each box's lakes and those on its seams. Only touched under <see cref="_solveGate"/>.</summary>
    private readonly BoxLakes _lakes;

    /// <summary>Dries the bodies of water under <see cref="MinLakeColumns"/> in each of <see cref="_lakes"/>' fills.
    /// Only touched under <see cref="_solveGate"/>.</summary>
    private readonly SmallLakes _smallLakes;

    /// <summary>Serialises solves: guards <see cref="_lakes"/> and <see cref="_readTicks"/>.</summary>
    private readonly object _solveGate = new();

    /// <summary>Solved boxes' water.</summary>
    private readonly ConcurrentDictionary<BoxCoord, BoxWater> _boxes = new();

    /// <summary>Set once the world is closing: chunks stop being settled.</summary>
    private volatile bool _stopping;

    /// <summary>Boxes solved, for <see cref="Describe"/>.</summary>
    private long _boxesSolved;

    /// <summary>Stopwatch ticks spent solving boxes (terrain generation not counted), for <see cref="Describe"/>.</summary>
    private long _solveTicks;

    /// <summary>Stopwatch ticks the solve under way has spent reading terrain (<see cref="ReadHeights"/>), which
    /// <see cref="_solveTicks"/> leaves out. Under <see cref="_solveGate"/>.</summary>
    private long _readTicks;

    /// <summary>Stopwatch ticks chunks spent waiting for their boxes, terrain generation included.</summary>
    private long _chunkWaitTicks;

    /// <summary>Solved boxes dropped to stay within <see cref="MaxSolvedBoxes"/>.</summary>
    private long _boxesDropped;

    /// <summary>Creates the world's water.</summary>
    /// <param name="provider">The world's terrain.</param>
    /// <param name="settings">The world's settings.</param>
    /// <param name="distanceToPlayers">Distance in blocks from a position to the nearest player.</param>
    /// <param name="logger">The server log.</param>
    public WorldWater(TerrainDiffusionProvider provider, DiffusionWorldSettings settings,
                      PlayerDistance distanceToPlayers, ILogger logger)
    {
        _provider = provider;
        _settings = settings;
        _logger = logger;
        _distanceToPlayers = distanceToPlayers;
        _terrainTile = provider.TileSize;
        _boxCells = settings.WaterBoxCells;
        _box = provider.CoarseCellBlocks * _boxCells;
        // The cap is set for one-cell boxes and divided by the cells a box holds, so larger boxes keep about as
        // many columns
        _maxSolvedBoxes = Math.Max(16, MaxSolvedBoxes / (_boxCells * _boxCells));
        _smallLakes = new SmallLakes(MinLakeColumns, HoldsWater);
        _lakes = new BoxLakes(_box, ReadHeights, box => !_boxes.ContainsKey(box), BoxLakes.DefaultMaxPendingHalves,
            _smallLakes);
        _seaLevel = settings.SeaLevel;
        _valleys = UsesRiverValleys ? new RiverValleyGround(provider, settings, logger) : null;
    }

    /// <summary>
    /// Whether lakes are worked out on the ground Rivers' valleys leave: when Rivers cuts its valleys into
    /// this world and its network can be asked about ground not yet generated.
    /// </summary>
    public static bool UsesRiverValleys => RiversCompat.Installed && RiversCompat.CanSampleNetwork;

    /// <summary>Edge of a box, in blocks: the largest a lake can be across.</summary>
    public int BoxBlocks => _box;

    /// <summary>
    /// The water of chunk column (chunkX, chunkZ). Solves the boxes it lies in, generating the terrain tiles they
    /// need.
    /// </summary>
    /// <param name="chunkX">Chunk column.</param>
    /// <param name="chunkZ">Chunk row.</param>
    /// <returns>The chunk's water.</returns>
    public SettledWater Settle(int chunkX, int chunkZ)
    {
        if (TryAssemble(chunkX, chunkZ, out SettledWater water)) return water;

        long start = Stopwatch.GetTimestamp();
        try
        {
            foreach (BoxCoord box in BoxesUnder(chunkX, chunkZ)) SolveBox(box);
            if (!TryAssemble(chunkX, chunkZ, out water))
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
    /// The lakes of a chunk if its boxes happen to be solved, for a throwaway peek: never waits and never
    /// generates.
    /// </summary>
    /// <param name="chunkX">Chunk column.</param>
    /// <param name="chunkZ">Chunk row.</param>
    /// <returns>The chunk's lakes, or dry where they are not known.</returns>
    public SettledWater Peek(int chunkX, int chunkZ) =>
        TryAssemble(chunkX, chunkZ, out SettledWater water) ? water : SettledWater.Dry;

    /// <summary>Whether a column gets lake water. Solves its chunk's water.</summary>
    /// <param name="blockX">Column X.</param>
    /// <param name="blockZ">Column Z.</param>
    /// <returns>True for a column under a lake.</returns>
    public bool IsWater(int blockX, int blockZ)
    {
        int chunkX = FloorDiv(blockX, ChunkBlocks), chunkZ = FloorDiv(blockZ, ChunkBlocks);
        SettledWater water = Settle(chunkX, chunkZ);
        int column = (blockZ - chunkZ * ChunkBlocks) * ChunkBlocks + blockX - chunkX * ChunkBlocks;

        TerrainTile tile = _provider.GetTileAt(blockX, blockZ);
        int index = tile.Index(blockX - tile.BlockX, blockZ - tile.BlockZ);
        if (_provider.OpenSea.IsOpen(tile, index)) return false;   // the sea, not a lake
        int surface = _valleys != null
            ? _provider.BuiltSurfaceY(_provider.ModelSurfaceY(tile, index), blockX, blockZ)
            : tile.SurfaceY[index];

        int lake = water.LakeTop?[column] ?? 0;
        return lake >= _seaLevel && lake > surface;
    }

    /// <summary>One line on the water's state, for <c>/tdiff status</c>.</summary>
    /// <returns>The line.</returns>
    public string Describe()
    {
        long solved = Interlocked.Read(ref _boxesSolved);
        double solveSeconds = Interlocked.Read(ref _solveTicks) / (double)Stopwatch.Frequency;
        string text =
            $"lakes ({_box}-block boxes): {_boxes.Count} ready, {solved} solved, {_lakes.PendingHalves} seam halves kept " +
            $"({(solved > 0 ? 1000.0 * solveSeconds / solved : 0):0} ms each), {Interlocked.Read(ref _boxesDropped)} dropped; " +
            $"chunks waited {Interlocked.Read(ref _chunkWaitTicks) / (double)Stopwatch.Frequency:0.#} s in all; " +
            $"bodies of water under {MinLakeColumns} columns left dry: {_smallLakes.BodiesDried} " +
            $"({_smallLakes.ColumnsDried} columns, counted in every seam fill)";
        return text;
    }

    /// <summary>Stops settling chunks' water for good: the world is closing.</summary>
    public void StopBackground() => _stopping = true;

    /// <summary>Stops the water.</summary>
    public void Dispose() => StopBackground();
}

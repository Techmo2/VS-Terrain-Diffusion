using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using TerrainDiffusion.Water.Grid;
using TerrainDiffusion.Water.Meander;
using TerrainDiffusion.Water.World;

namespace TerrainDiffusion.Water;

/// <summary>
/// Lakes, rivers and meandering for an unbounded world whose terrain arrives tile by tile, in any order, with
/// every river followed to the sea and every lake filled until it overflows, however far that takes.
/// </summary>
/// <remarks>
/// <para>The water is that of the whole world: no window, size or distance limits it, and it is the same in any
/// order tiles arrive in. Each tile goes through two stages, each as soon as what it needs is known:</para>
/// <list type="number">
/// <item><description><b>Levels</b>: the fill from the sea (<see cref="World.FillStage"/>). Each tile is reduced
/// to its perimeter ports (<see cref="Lakes.TileSpillGraph"/>) and one flood over the ports of every tile
/// (<see cref="Lakes.OceanFlood"/>) bounds their levels from above (known ways to the sea) and below (ways out
/// through ground not generated yet); a level is final where the two meet. A terminal basin fills until it
/// overflows, however large. Once a lake's cells and shore are all final, the distances across it are worked out
/// whole (<see cref="Lakes.FlatResolver"/>).</description></item>
/// <item><description><b>Directions and discharge</b> (<see cref="World.FlowStage"/>; needs the tile's levels and
/// lakes, and its neighbours' levels within the meander padding). Each cell's water steps to a neighbour strictly
/// downhill, aimed by the meander headings (<see cref="Routing.TileFlowInputs"/>, <see cref="MeanderField"/>);
/// every land cell has a way down, so every path ends in the sea. A cell is decided once every neighbour that
/// may step into it has decided: its discharge (upstream cells) is final then, and its direction is chosen with
/// the meander field at the wavelength for that discharge (<see cref="MeanderSettings.WavelengthGrowthAreaKm2"/>:
/// wide rivers meander in longer bends). Decisions spread downstream, tile to tile.</description></item>
/// </list>
/// <para>A cell is decided once everything that may flow into it is known (or once its known discharge reaches
/// <see cref="RiverGraphSettings.DischargeCap"/>, unlimited by default), and never changes after. A chunk is
/// released once all its cells, and those of its tile within <see cref="RiverGraphSettings.ReleaseMarginCells"/>,
/// are decided. <see cref="GetWantedTiles"/> names the tiles the unfinished water near a point is waiting on in
/// the order to generate them: down to the sea first, then up every river reaching the point until its whole
/// watershed is known.</para>
/// <para><b>Threads.</b> One caller at a time: <see cref="AddTile(TileCoord, ReadOnlySpan{float})"/> and the other members must not run
/// concurrently with each other. <see cref="Cancel"/> may be called from any thread at any time. Internally, the
/// tiles of one batch (<see cref="AddTiles"/>) are reduced, updated and prepared in parallel (up to
/// <see cref="RiverGraphSettings.MaxDegreeOfParallelism"/>); the result does not depend on it.</para>
/// <para><b>Coordinates.</b> Tile (Row, Column) covers world cells <c>[Row · T, (Row + 1) · T)</c> along Z by
/// <c>[Column · T, (Column + 1) · T)</c> along X, for tile size T. Every per-tile array is row-major.</para>
/// </remarks>
public sealed class RiverGraph
{
    /// <summary>Index tables shared by every tile.</summary>
    private readonly TileGeometry geometry;
    /// <summary>The tiles held.</summary>
    private readonly TileStore store;
    /// <summary>Stage 1: water levels and lakes.</summary>
    private readonly FillStage fill;
    /// <summary>Stage 2: directions, discharge and release.</summary>
    private readonly FlowStage flow;
    /// <summary>The search behind <see cref="GetWantedTiles"/>.</summary>
    private readonly WatershedDemand demand;
    /// <summary>Set by <see cref="Cancel"/>. Never disposed: it has no timer or wait handle to release.</summary>
    private readonly CancellationTokenSource cancellation = new();
    /// <summary>Runs per-tile work in parallel.</summary>
    private readonly ParallelWork work;
    /// <summary>Which cells are drawn as rivers.</summary>
    private readonly TributaryPruner pruner;

    /// <summary>Land cells prepared as sinks (never expected).</summary>
    private long landSinks;
    /// <summary>Target sinuosity summed over prepared land cells.</summary>
    private double sinuositySum;
    /// <summary>Prepared land cells counted in <see cref="sinuositySum"/>.</summary>
    private long sinuosityCells;
    /// <summary>Stopwatch ticks spent on levels and lakes.</summary>
    private long fillTicks;
    /// <summary>Stopwatch ticks spent preparing tiles' flow (headings included).</summary>
    private long routeTicks;
    /// <summary>Stopwatch ticks spent on meander headings, summed over threads.</summary>
    private long meanderTicks;
    /// <summary>Stopwatch ticks spent deciding directions and discharge, and releasing.</summary>
    private long dischargeTicks;
    /// <summary>Stopwatch ticks of the last <see cref="AddTiles"/>.</summary>
    private long lastAddTicks;
    /// <summary>Bumped when a tile is forgotten (invalidates the wanted-tiles cache).</summary>
    private int revision;
    /// <summary>The query the cached wanted tiles answer.</summary>
    private WantedQuery? wantedKey;
    /// <summary>The cached answer of <see cref="GetWantedTiles"/>.</summary>
    private IReadOnlyList<TileCoord> wantedTiles = Array.Empty<TileCoord>();

    /// <summary>An empty world with the meander field laid out from the seed.</summary>
    /// <param name="settings">Settings (validated).</param>
    /// <exception cref="ArgumentOutOfRangeException">A setting is out of range.</exception>
    public RiverGraph(RiverGraphSettings settings)
        : this(settings, null)
    {
    }

    /// <summary>An empty world with explicit meander tables (to match another implementation exactly).</summary>
    /// <param name="settings">Settings (validated).</param>
    /// <param name="meanderTables">The meander field's waves and sinuosity table; null lays them out from the
    /// seed. Ignored without meandering.</param>
    /// <exception cref="ArgumentOutOfRangeException">A setting is out of range.</exception>
    public RiverGraph(RiverGraphSettings settings, MeanderTables? meanderTables)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Validate();
        Settings = settings;
        geometry = new TileGeometry(settings.TileSize, settings.ChunksPerTileSide);
        store = new TileStore(settings.TileSize);
        if (settings.Meander is { } meander)
        {
            Meander = meanderTables is null
                ? new MeanderField(meander, settings.CellSizeMetres, settings.Seed)
                : new MeanderField(meander, settings.CellSizeMetres, settings.Seed, meanderTables);
        }
        work = new ParallelWork(settings.MaxDegreeOfParallelism, cancellation.Token);
        fill = new FillStage(store, geometry, settings.FlatGroundWeight, settings.MaxDegreeOfParallelism);
        flow = new FlowStage(store, geometry, Meander, settings.DischargeCap, settings.ReleaseMarginCells,
                             settings.MaxDegreeOfParallelism);
        demand = new WatershedDemand(store, geometry);
        pruner = new TributaryPruner(store);
    }

    /// <summary>The settings.</summary>
    public RiverGraphSettings Settings { get; }

    /// <summary>The meander field, or null without meandering.</summary>
    public MeanderField? Meander { get; }

    /// <summary>Tile arrivals so far. Each <see cref="AddTile(TileCoord, ReadOnlySpan{float})"/> is one step; chunks it releases carry
    /// <c>Step − 1</c>.</summary>
    public int Step { get; private set; }

    /// <summary>Tiles held.</summary>
    public int TileCount => store.Count;

    /// <summary>The pruning that decides which cells are drawn as rivers (<see cref="TileWater.IsRiver"/>), or
    /// null for none; see <see cref="SetRiverPruning"/>.</summary>
    public RiverPruning? RiverPruning => pruner.Pruning;

    /// <summary>Whether <see cref="Cancel"/> was called.</summary>
    public bool IsCancelled => cancellation.IsCancellationRequested;

    /// <summary>
    /// Abandons this world: the work in progress throws <see cref="OperationCanceledException"/> at its next
    /// check, and so does every later call that changes it. Safe from any thread. A world cancelled in the middle
    /// of <see cref="AddTile(TileCoord, ReadOnlySpan{float})"/> may be inconsistent and must be discarded.
    /// </summary>
    public void Cancel() => cancellation.Cancel();

    /// <summary>Whether <paramref name="tile"/> has arrived (and was not forgotten).</summary>
    /// <param name="tile">The tile.</param>
    /// <returns>True if held.</returns>
    public bool Contains(TileCoord tile) => store.Contains(tile);

    /// <summary>
    /// Adds a generated tile and does every stage it makes possible, here and anywhere else in the world.
    /// </summary>
    /// <param name="tile">The tile; must not be held already.</param>
    /// <param name="elevation">Its terrain height in metres per cell, row-major, <c>TileSize²</c> finite values
    /// (copied). Cells at or below 0 are sea.</param>
    /// <returns>The tiles whose water changed, and the chunks released.</returns>
    /// <exception cref="ArgumentException">The elevation has the wrong size or a non-finite value.</exception>
    /// <exception cref="InvalidOperationException">The tile is held already.</exception>
    /// <exception cref="OperationCanceledException">The world was cancelled.</exception>
    public TileUpdate AddTile(TileCoord tile, ReadOnlySpan<float> elevation)
        => AddTiles(new ReadOnlySpan<TileCoord>(in tile), elevation);

    /// <summary>
    /// Adds a generated tile with the water each cell gives its river (<see cref="TileWater.RiverFlow"/> sums it
    /// downstream), and does every stage it makes possible.
    /// </summary>
    /// <param name="tile">The tile; must not be held already.</param>
    /// <param name="elevation">As for <see cref="AddTile(TileCoord, ReadOnlySpan{float})"/>.</param>
    /// <param name="runoff">Per cell, row-major, <c>TileSize²</c> finite values (copied), e.g. runoff in mm/yr;
    /// empty for 1 per cell.</param>
    /// <returns>The tiles whose water changed, and the chunks released.</returns>
    public TileUpdate AddTile(TileCoord tile, ReadOnlySpan<float> elevation, ReadOnlySpan<float> runoff)
        => AddTiles(new ReadOnlySpan<TileCoord>(in tile), elevation, runoff);

    /// <summary>
    /// Adds several generated tiles at once and does every stage they make possible. The water is the same as
    /// adding them one by one (in any order); only the release steps differ (every chunk released carries the
    /// last arrival's step). Use it when tiles arrive faster than they are solved: the tiles are reduced and
    /// prepared in parallel, and the flood and the propagation of decisions run once.
    /// </summary>
    /// <param name="tiles">The tiles; distinct, none held already. They take steps in this order.</param>
    /// <param name="elevations">Their heights, one tile after the other, each as for
    /// <see cref="AddTile(TileCoord, ReadOnlySpan{float})"/> (<c>tiles.Length · TileSize²</c> values, copied).</param>
    /// <param name="runoff">The water each cell gives its river, laid out as <paramref name="elevations"/>
    /// (<see cref="TileWater.RiverFlow"/> sums it downstream); empty for 1 per cell.</param>
    /// <param name="channels">Per tile (in the order of <paramref name="tiles"/>), its channel cells
    /// (<see cref="ChannelCell"/>: trunk rivers decided outside the graph), or null for none; null for no channels
    /// anywhere. A channel cell must be land (height above 0), listed once.</param>
    /// <returns>The tiles whose water changed (every added tile among them), and the chunks released.</returns>
    /// <exception cref="ArgumentException">The elevations have the wrong size or a non-finite value, or a channel
    /// cell is out of range, repeated, in the sea, or has an invalid direction or value.</exception>
    /// <exception cref="InvalidOperationException">A tile is held already or listed twice. Nothing is added.</exception>
    /// <exception cref="OperationCanceledException">The world was cancelled.</exception>
    public TileUpdate AddTiles(ReadOnlySpan<TileCoord> tiles, ReadOnlySpan<float> elevations,
                               ReadOnlySpan<float> runoff = default, IReadOnlyList<ChannelCell[]?>? channels = null)
    {
        ThrowIfCancelled();
        int cells = geometry.CellCount;
        if (elevations.Length != (long)tiles.Length * cells)
        {
            throw new ArgumentException($"{tiles.Length} tiles need {(long)tiles.Length * cells} heights, not {elevations.Length}.",
                                        nameof(elevations));
        }
        if (!runoff.IsEmpty && runoff.Length != elevations.Length)
        {
            throw new ArgumentException($"The runoff must be empty or {elevations.Length} values, not {runoff.Length}.",
                                        nameof(runoff));
        }
        for (int i = 0; i < runoff.Length; i++)
        {
            if (!float.IsFinite(runoff[i]))
            {
                throw new ArgumentException($"Runoff {i % cells} of tile {tiles[i / cells]} is {runoff[i]}.", nameof(runoff));
            }
        }
        var arriving = new HashSet<TileCoord>();
        for (int k = 0; k < tiles.Length; k++)
        {
            ReadOnlySpan<float> elevation = elevations.Slice(k * cells, cells);
            for (int i = 0; i < elevation.Length; i++)
            {
                if (!float.IsFinite(elevation[i]))
                {
                    throw new ArgumentException($"Height {i} of tile {tiles[k]} is {elevation[i]}.", nameof(elevations));
                }
            }
            if (store.Contains(tiles[k]) || !arriving.Add(tiles[k]))
            {
                throw new InvalidOperationException($"Tile {tiles[k]} has arrived already.");
            }
        }
        ValidateChannels(tiles, elevations, channels);

        long start = Stopwatch.GetTimestamp();
        var changed = new HashSet<TileCoord>();
        var arrivals = new List<TileState>(tiles.Length);
        for (int k = 0; k < tiles.Length; k++)
        {
            var state = new TileState(tiles[k], elevations.Slice(k * cells, cells),
                                      geometry.ChunksPerSide * geometry.ChunksPerSide, Step,
                                      runoff.IsEmpty ? default : runoff.Slice(k * cells, cells), channels?[k]);
            store.Add(state);
            arrivals.Add(state);
            Step++;
            changed.Add(tiles[k]);
        }
        int releaseStep = Step - 1;
        var released = new List<ReleasedChunk>();

        long fillStart = Stopwatch.GetTimestamp();
        work.Map(arrivals, fill.BuildSpillGraph);
        var settled = new HashSet<TileCoord>();
        fill.Update(arrivals, work, changed, settled, ThrowIfCancelled);
        fillTicks += Stopwatch.GetTimestamp() - fillStart;

        List<TileState> prepared = PrepareReadyTilesAround(settled);
        pruner.Track(prepared);

        // Sweep the new tiles, and every prepared tile beside one or beside new final levels: a cell waiting on
        // a neighbour may be free now (it can see the neighbour's choices, or that its cells are lower)
        long dischargeStart = Stopwatch.GetTimestamp();
        var sources = new HashSet<TileCoord>(settled);
        foreach (TileState state in prepared)
        {
            sources.Add(state.Tile);
            changed.Add(state.Tile);
        }
        var sweep = new SortedSet<TileCoord>();
        foreach (TileCoord source in sources)
        {
            for (int dr = -1; dr <= 1; dr++)
            {
                for (int dc = -1; dc <= 1; dc++)
                {
                    TileCoord around = source.Offset(dr, dc);
                    if (store.Get(around)?.IsRouted == true)
                    {
                        sweep.Add(around);
                    }
                }
            }
        }
        flow.Propagate(sweep, releaseStep, changed, released, ThrowIfCancelled);
        pruner.Refresh(changed);
        dischargeTicks += Stopwatch.GetTimestamp() - dischargeStart;

        var changedTiles = new List<TileCoord>(changed);
        changedTiles.Sort();
        lastAddTicks = Stopwatch.GetTimestamp() - start;
        return new TileUpdate(changedTiles, released);
    }

    /// <summary>
    /// Sets which cells are drawn as rivers: long rivers with few branches (see <see cref="Water.RiverPruning"/>),
    /// given per cell by <see cref="TileWater.IsRiver"/> once <see cref="TileWater.IsRiverDecided"/>. It changes
    /// nothing else. Every held tile's verdicts are worked out afresh; a world whose rivers are baked must set it
    /// once, before its first tile, and keep it.
    /// </summary>
    /// <param name="pruning">The pruning, or null for none.</param>
    /// <returns>The tiles whose verdicts changed (no chunk is released).</returns>
    /// <exception cref="ArgumentOutOfRangeException">A setting is out of range.</exception>
    /// <exception cref="OperationCanceledException">The world was cancelled.</exception>
    public TileUpdate SetRiverPruning(RiverPruning? pruning)
    {
        ThrowIfCancelled();
        var changed = new HashSet<TileCoord>();
        pruner.Reset(pruning, changed);
        var changedTiles = new List<TileCoord>(changed);
        changedTiles.Sort();
        return new TileUpdate(changedTiles, Array.Empty<ReleasedChunk>());
    }

    /// <summary>The water of a held tile.</summary>
    /// <param name="tile">The tile.</param>
    /// <param name="water">Its arrays (live views: they change as the world grows, except where final).</param>
    /// <returns>Whether the tile is held.</returns>
    public bool TryGetTile(TileCoord tile, out TileWater water)
    {
        TileState? state = store.Get(tile);
        water = state is null ? default : new TileWater(state);
        return state is not null;
    }

    /// <summary>
    /// The ungenerated tiles that the not yet final water within <paramref name="radius"/> tiles of a point is
    /// waiting on, first to generate first: the tiles toward the sea (lowest way out first), then the point's own,
    /// then those around and upstream, breadth first from the point. Cached until the next change.
    /// </summary>
    /// <param name="focusRow">The point's row, in tiles (fractional).</param>
    /// <param name="focusColumn">The point's column, in tiles (fractional).</param>
    /// <param name="radius">Radius in tiles.</param>
    /// <returns>The tiles, in order.</returns>
    public IReadOnlyList<TileCoord> GetWantedTiles(double focusRow, double focusColumn, double radius)
    {
        var key = new WantedQuery(Step, revision, focusRow, focusColumn, radius);
        if (wantedKey != key)
        {
            wantedTiles = demand.Find(focusRow, focusColumn, radius, pruner.Pruning is not null);
            wantedKey = key;
        }
        return wantedTiles;
    }

    /// <summary>
    /// Forgets a tile (to bound memory far from the player). Its neighbours then treat it as not generated:
    /// water that came from it is unchanged where final, and adding it again later is allowed.
    /// </summary>
    /// <param name="tile">The tile.</param>
    /// <returns>Whether it was held.</returns>
    public bool ForgetTile(TileCoord tile)
    {
        TileState? state = store.Get(tile);
        if (state is null)
        {
            return false;
        }
        fill.Remove(state);
        pruner.Remove(tile);
        store.Remove(tile);
        revision++;
        return true;
    }

    /// <summary>A snapshot of the counters and timings.</summary>
    /// <returns>The statistics.</returns>
    public RiverGraphStatistics GetStatistics()
    {
        int filledCount = 0, routedCount = 0;
        long bytes = 0;
        foreach (TileState state in store.All)
        {
            filledCount += state.IsFilled ? 1 : 0;
            routedCount += state.IsRouted ? 1 : 0;
            bytes += state.ByteSize;
        }
        return new RiverGraphStatistics
        {
            Step = Step,
            TilesKnown = store.Count,
            TilesFilled = filledCount,
            TilesRouted = routedCount,
            OpenPorts = fill.OpenPorts,
            Lakes = fill.Lakes,
            LargestLakeCells = fill.LargestLakeCells,
            LandSinks = landSinks + fill.OutletlessLakes,
            Sweeps = flow.Sweeps,
            Violations = 0,
            MeanSinuosity = sinuosityCells > 0 ? sinuositySum / sinuosityCells : null,
            FillMilliseconds = Milliseconds(fillTicks),
            RouteMilliseconds = Milliseconds(routeTicks),
            MeanderMilliseconds = Milliseconds(meanderTicks),
            DischargeMilliseconds = Milliseconds(dischargeTicks),
            LastAddMilliseconds = Milliseconds(lastAddTicks),
            Bytes = bytes,
        };
    }

    /// <summary>Prepares the flow of the unprepared tiles within one tile of the settled ones that are now ready.
    /// Returns the tiles prepared, in row-major order.</summary>
    private List<TileState> PrepareReadyTilesAround(HashSet<TileCoord> settled)
    {
        var candidates = new SortedSet<TileCoord>();
        foreach (TileCoord tile in settled)
        {
            for (int dr = -1; dr <= 1; dr++)
            {
                for (int dc = -1; dc <= 1; dc++)
                {
                    candidates.Add(tile.Offset(dr, dc));
                }
            }
        }
        var ready = new List<TileState>();
        foreach (TileCoord candidate in candidates)
        {
            if (store.Get(candidate) is { } state && flow.IsReady(state))
            {
                ready.Add(state);
            }
        }

        long start = Stopwatch.GetTimestamp();
        PrepareOutcome[] outcomes = work.Map(ready, flow.Prepare);
        routeTicks += Stopwatch.GetTimestamp() - start;
        foreach (PrepareOutcome outcome in outcomes)
        {
            landSinks += outcome.LandSinks;
            sinuositySum += outcome.SinuositySum;
            sinuosityCells += outcome.LandCells;
            meanderTicks += outcome.MeanderTicks;
        }
        return ready;
    }

    /// <summary>Checks the channel cells given with a batch of tiles (see <see cref="AddTiles"/>).</summary>
    /// <exception cref="ArgumentException">A channel cell is invalid.</exception>
    private void ValidateChannels(ReadOnlySpan<TileCoord> tiles, ReadOnlySpan<float> elevations,
                                  IReadOnlyList<ChannelCell[]?>? channels)
    {
        if (channels is null)
        {
            return;
        }
        if (channels.Count != tiles.Length)
        {
            throw new ArgumentException($"{tiles.Length} tiles need {tiles.Length} channel lists, not {channels.Count}.",
                                        nameof(channels));
        }
        int cells = geometry.CellCount;
        var seen = new HashSet<int>();
        for (int k = 0; k < tiles.Length; k++)
        {
            if (channels[k] is not { } list)
            {
                continue;
            }
            seen.Clear();
            foreach (ChannelCell channel in list)
            {
                bool valid = (uint)channel.Cell < (uint)cells && D8.IsStep(channel.Direction)
                             && float.IsFinite(channel.Discharge) && channel.Discharge >= 0f
                             && float.IsFinite(channel.RiverFlow) && channel.RiverFlow >= 0f;
                if (!valid || !seen.Add(channel.Cell) || !(elevations[k * cells + channel.Cell] > 0f))
                {
                    throw new ArgumentException($"Channel cell {channel} of tile {tiles[k]} is out of range, repeated, " +
                                                "in the sea, or has an invalid direction or value.", nameof(channels));
                }
            }
        }
    }

    /// <summary>Throws <see cref="OperationCanceledException"/> once <see cref="Cancel"/> was called.</summary>
    private void ThrowIfCancelled() => cancellation.Token.ThrowIfCancellationRequested();

    /// <summary>Stopwatch ticks in milliseconds.</summary>
    private static double Milliseconds(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    /// <summary>A wanted-tiles query: the world's state and the point asked about.</summary>
    /// <param name="Step">Arrivals so far.</param>
    /// <param name="Revision">Forget count.</param>
    /// <param name="Row">Point row, tiles.</param>
    /// <param name="Column">Point column, tiles.</param>
    /// <param name="Radius">Radius, tiles.</param>
    private readonly record struct WantedQuery(int Step, int Revision, double Row, double Column, double Radius);
}

/// <summary>A read-only view of one tile's terrain and water (row-major arrays, one value per cell).</summary>
public readonly struct TileWater
{
    /// <summary>The tile viewed.</summary>
    private readonly TileState state;

    /// <summary>A view of <paramref name="state"/>.</summary>
    internal TileWater(TileState state)
    {
        this.state = state;
    }

    /// <summary>The tile.</summary>
    public TileCoord Tile => state.Tile;

    /// <summary>Index of the arrival that brought the tile.</summary>
    public int ArrivalStep => state.ArrivalStep;

    /// <summary>Terrain height, metres.</summary>
    public ReadOnlySpan<float> Elevation => state.Elevation;

    /// <summary>Water surface, metres: the lake level where there is a lake (water depth is
    /// <c>Level − Elevation</c>), exact where <see cref="IsLevelFinal"/>; elsewhere the level known to be reached so
    /// far (at least the ground).</summary>
    public ReadOnlySpan<float> Level => state.Level;

    /// <summary>Whether each cell's level is exact and final.</summary>
    public ReadOnlySpan<bool> IsLevelFinal => state.IsLevelFinal;

    /// <summary>River discharge: cells upstream (the cell included), capped at
    /// <see cref="RiverGraphSettings.DischargeCap"/> if one is set. Exact where <see cref="IsFinal"/>; elsewhere
    /// the part known so far (a lower bound; 0 before the tile is prepared).</summary>
    public ReadOnlySpan<float> Discharge => state.Discharge;

    /// <summary>Whether each cell is decided: its discharge and direction can no longer change.</summary>
    public ReadOnlySpan<bool> IsFinal => state.IsFinal;

    /// <summary>The runoff given at arrival summed over every cell upstream, the cell included (the discharge in
    /// cells when none was given): final where <see cref="IsFinal"/> (at least that where the discharge reached
    /// the cap), 0 before. It only grows downstream, and a confluence carries exactly what its inflows
    /// bring.</summary>
    public ReadOnlySpan<float> RiverFlow => state.RiverFlow;

    /// <summary>Per chunk of the tile (row-major), the step it was released at, or −1.</summary>
    public ReadOnlySpan<int> ChunkReleaseSteps => state.ChunkReleaseStep;

    /// <summary>Whether every chunk of the tile is released.</summary>
    public bool IsFullyReleased => state.IsFullyReleased;

    /// <summary>Whether every level of the tile is final.</summary>
    public bool IsFilled => state.IsFilled;

    /// <summary>Whether the tile's directions are being decided (it is prepared: see
    /// <see cref="Directions"/>).</summary>
    public bool IsRouted => state.IsRouted;

    /// <summary>Whether each cell is drawn as a river under <see cref="RiverGraph.RiverPruning"/> (final where
    /// <see cref="IsRiverDecided"/>, false elsewhere); empty without a pruning or before the tile is routed.</summary>
    public ReadOnlySpan<bool> IsRiver => state.Rivers is { } rivers ? rivers.IsRiver : ReadOnlySpan<bool>.Empty;

    /// <summary>Whether each cell's <see cref="IsRiver"/> is final; empty as <see cref="IsRiver"/> is.</summary>
    public ReadOnlySpan<bool> IsRiverDecided => state.Rivers is { } rivers ? rivers.IsDecided : ReadOnlySpan<bool>.Empty;

    /// <summary>Per cell, its channel direction where it is a channel cell (<see cref="ChannelCell"/>), −1
    /// elsewhere; empty when the tile has no channel cell.</summary>
    public ReadOnlySpan<sbyte> ChannelDirections => state.ChannelDirection;

    /// <summary>Direction codes (<see cref="D8"/>), −1 where not decided yet (see <see cref="IsFinal"/>); empty
    /// before the tile is prepared.</summary>
    public ReadOnlySpan<sbyte> Directions => state.Flow is { } flow ? flow.Directions : ReadOnlySpan<sbyte>.Empty;
}

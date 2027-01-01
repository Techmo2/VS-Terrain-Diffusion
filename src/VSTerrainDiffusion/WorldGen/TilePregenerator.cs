using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using Vintagestory.API.Common;
using VSTerrainDiffusion.Core;
using static VSTerrainDiffusion.Core.IntMath;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Fills a world's tile database ahead of play: every terrain tile over an area (a circle, square or
/// rectangle, <see cref="PregenArea"/>), nearest first, with no chunks generated. A server can then be handed the world and its database
/// and serve that ground - chunks, Algernon's Terrain Sampler in <c>stored</c> mode, translocators
/// with <c>TranslocatorStoredTerrainOnly</c> - without running the model.
///
/// Then the coarse model's windows, over a much wider copy of the same shape (<see cref="CoarseArea"/>): they
/// are cheap, and with them stored a <c>stored</c> sampler query beyond the tiles, or Rivers' coarse
/// sea test, does not run the model either.
///
/// Runs on a thread of its own, one tile at a time, behind every player's terrain in the inference
/// queue (<see cref="TerrainDiffusionProvider.Pregenerate"/>). Tiles and windows already stored are
/// passed over, so starting the same job again resumes it.
/// </summary>
public sealed class TilePregenerator : IDisposable
{
    /// <summary>How often <see cref="Progress"/> is raised while the job runs.</summary>
    public static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(10);

    /// <summary>The world's terrain, which stores what it generates.</summary>
    private readonly TerrainDiffusionProvider _provider;

    /// <summary>The server log.</summary>
    private readonly ILogger _logger;

    /// <summary>Tile coordinates to pregenerate, nearest first.</summary>
    private readonly (int X, int Z)[] _tiles;

    /// <summary>Block positions whose coarse windows are pregenerated, nearest first.</summary>
    private readonly (int X, int Z)[] _coarse;

    /// <summary>Cancelled by <see cref="Stop"/> and <see cref="Dispose"/>.</summary>
    private readonly CancellationTokenSource _stop = new();

    /// <summary>Runs the job.</summary>
    private readonly Thread _thread;

    /// <summary>Tiles passed so far, stored before or generated now.</summary>
    private int _done;

    /// <summary>Tiles the job generated, as opposed to found stored.</summary>
    private long _generated;

    /// <summary>Time spent generating those, in Stopwatch ticks.</summary>
    private long _generateTicks;

    /// <summary>Coarse areas passed so far.</summary>
    private int _coarseDone;

    /// <summary>Coarse areas the job computed.</summary>
    private long _coarseComputed;

    /// <summary>Time spent computing those, in Stopwatch ticks.</summary>
    private long _coarseTicks;

    /// <summary>Why the job failed, or null.</summary>
    private volatile string _failure;

    /// <summary>The area whose chunks the tiles cover.</summary>
    public PregenArea Area { get; }

    /// <summary>
    /// Where coarse windows are pregenerated: the same shape, each radius four times the tile
    /// area's and at least 16 km past it, up to 400 km. A 32 km window took about 2 s on a laptop
    /// RTX 3060 with TensorRT RTX, and with Rivers there are two pipelines' worth.
    /// </summary>
    public PregenArea CoarseArea { get; }

    /// <summary>Tiles the job covers.</summary>
    public int TileCount => _tiles.Length;

    /// <summary>Coarse areas the job covers after the tiles.</summary>
    public int CoarseAreaCount => _coarse.Length;

    /// <summary>Whether the job's thread is still running.</summary>
    public bool IsRunning => _thread.IsAlive;

    /// <summary>Asked to stop, and still finishing the tile it is on.</summary>
    public bool IsStopping => _stop.IsCancellationRequested && _thread.IsAlive;

    /// <summary>Everything the job covers is stored.</summary>
    public bool Completed => Volatile.Read(ref _done) == _tiles.Length &&
                             Volatile.Read(ref _coarseDone) == _coarse.Length && _failure == null;

    /// <summary>Raised on the job's own thread when it ends, however it ends.</summary>
    public event Action<TilePregenerator> Finished;

    /// <summary>
    /// Raised every <see cref="ProgressInterval"/> while the job runs, from a timer thread, so it
    /// keeps coming while a slow tile is being generated.
    /// </summary>
    public event Action<TilePregenerator> Progress;

    /// <summary>Plans a job; nothing runs until <see cref="Start"/>.</summary>
    /// <param name="provider">The world's terrain, which stores what it generates.</param>
    /// <param name="logger">The server log.</param>
    /// <param name="area">The area whose chunks the tiles cover.</param>
    /// <param name="regionSize">The world's map region size in blocks, 512 in Vintage Story.</param>
    /// <param name="water">The world's lakes, whose reads are stored too, or null.</param>
    public TilePregenerator(TerrainDiffusionProvider provider, ILogger logger, PregenArea area, int regionSize,
                            WorldWater water)
    {
        _provider = provider;
        _logger = logger;
        Area = area;
        _tiles = TilesFor(provider.TileSize, regionSize, area, water);
        CoarseArea = area.Scaled(CoarseRadius);
        _coarse = CoarsePoints(provider.CoarseCellBlocks, CoarseArea);
        _thread = new Thread(Run) { IsBackground = true, Name = "TerrainDiffusion pregeneration" };
    }

    /// <summary>
    /// The coarse radius for one tile radius: four times it, and at least 16 km past it, up to 400 km.
    /// </summary>
    private static int CoarseRadius(int radius) => (int)Math.Min(400_000L, Math.Max(4L * radius, radius + 16_384L));

    /// <summary>
    /// Every tile that finishing a chunk within the area can read (<see cref="TerrainFootprint"/>):
    /// the map regions within reach of it, neighbouring columns included, and their margins - 800 to
    /// 1,300 blocks past the edge. With a mod that plans across chunks, also every tile within its
    /// reach of them (<see cref="TerrainFootprint.PlanningReachBlocks"/>), 1,600 blocks past the edge
    /// for Interesting Ore Gen. With lakes, also every tile their solver reads for those columns
    /// (<see cref="WorldWater.TerrainReadForArea"/>), up to about 1,730 blocks past the edge with one-cell lake
    /// boxes at 10 m/block and 3,260 with two-cell ones.
    /// Nearest first in the area's own terms (<see cref="PregenArea.Rank"/>), so that a job stopped part
    /// way leaves a solid, smaller copy of the shape rather than scattered tiles - and consecutive tiles
    /// share the pipeline's cached windows.
    /// </summary>
    private static (int X, int Z)[] TilesFor(int tileSize, int regionSize, PregenArea area, WorldWater water)
    {
        int margin = TerrainFootprint.NeighbourReachBlocks;
        int reachX = area.RadiusX + margin, reachZ = area.RadiusZ + margin;
        int centreX = area.CentreX, centreZ = area.CentreZ;
        var keys = new HashSet<(int X, int Z)>();

        for (int rz = FloorDiv(centreZ - reachZ, regionSize); rz <= FloorDiv(centreZ + reachZ, regionSize); rz++)
        for (int rx = FloorDiv(centreX - reachX, regionSize); rx <= FloorDiv(centreX + reachX, regionSize); rx++)
        {
            if (!area.Reaches((long)rx * regionSize, (long)rz * regionSize,
                    (rx + 1L) * regionSize - 1, (rz + 1L) * regionSize - 1, margin)) continue;

            TerrainFootprint.Regions(rx * regionSize, rz * regionSize, (rx + 1) * regionSize, (rz + 1) * regionSize,
                regionSize, out int fromX, out int fromZ, out int toX, out int toZ);
            AddTiles(keys, tileSize, new BlockRect(fromX, fromZ, toX, toZ));
        }

        if (TerrainFootprint.PlanningReachBlocks > 0)
            AddTilesReadFrom(keys, tileSize, area, margin, TerrainFootprint.PlanningReachBlocks);

        if (water != null)
        {
            // The water is solved for every column given terrain: those within the neighbour reach.
            var bounds = new BlockRect(centreX - reachX, centreZ - reachZ, centreX + reachX + 1, centreZ + reachZ + 1);
            foreach (BlockRect read in water.TerrainReadForArea(bounds,
                         box => area.Reaches(box.MinX, box.MinZ, box.MaxX - 1, box.MaxZ - 1, margin)))
                AddTiles(keys, tileSize, read);
        }

        var tiles = new List<(int X, int Z, double Rank)>(keys.Count);
        foreach ((int x, int z) in keys)
        {
            long midX = x * (long)tileSize + tileSize / 2 - centreX;
            long midZ = z * (long)tileSize + tileSize / 2 - centreZ;
            tiles.Add((x, z, area.Rank(midX, midZ)));
        }

        tiles.Sort((a, b) => a.Rank != b.Rank ? a.Rank.CompareTo(b.Rank)
            : a.Z != b.Z ? a.Z.CompareTo(b.Z) : a.X.CompareTo(b.X));
        return tiles.ConvertAll(t => (t.X, t.Z)).ToArray();
    }

    /// <summary>
    /// Adds every tile that lies within <paramref name="reach"/> blocks, along each axis, of some column within
    /// <paramref name="margin"/> blocks of the area. A column reads a square around it, so past a circle's diagonals
    /// this is wider than the circle grown by both.
    /// </summary>
    private static void AddTilesReadFrom(HashSet<(int X, int Z)> keys, int tileSize, PregenArea area, int margin, int reach)
    {
        int reachX = area.RadiusX + margin + reach, reachZ = area.RadiusZ + margin + reach;
        for (int z = FloorDiv(area.CentreZ - reachZ, tileSize); z <= FloorDiv(area.CentreZ + reachZ, tileSize); z++)
        for (int x = FloorDiv(area.CentreX - reachX, tileSize); x <= FloorDiv(area.CentreX + reachX, tileSize); x++)
        {
            long minX = (long)x * tileSize, minZ = (long)z * tileSize;
            if (area.Reaches(minX - reach, minZ - reach, minX + tileSize - 1 + reach, minZ + tileSize - 1 + reach, margin))
                keys.Add((x, z));
        }
    }

    /// <summary>Adds the tiles overlapping a block rectangle.</summary>
    private static void AddTiles(HashSet<(int X, int Z)> keys, int tileSize, BlockRect rect)
    {
        for (int z = FloorDiv(rect.MinZ, tileSize); z <= FloorDiv(rect.MaxZ - 1, tileSize); z++)
        for (int x = FloorDiv(rect.MinX, tileSize); x <= FloorDiv(rect.MaxX - 1, tileSize); x++)
            keys.Add((x, z));
    }

    /// <summary>
    /// Points close enough together that every coarse window over the area is touched: a window is
    /// 64 cells wide on a stride of 48, so one point every 16 cells puts several in each. One spacing
    /// past the edge, so the windows straddling it are touched too. Nearest first, as the tiles are.
    /// </summary>
    private static (int X, int Z)[] CoarsePoints(int cellBlocks, PregenArea area)
    {
        int spacing = 16 * cellBlocks;
        int stepsX = area.RadiusX / spacing + 1, stepsZ = area.RadiusZ / spacing + 1;
        var points = new List<(int X, int Z, double Rank)>();
        for (int b = -stepsZ; b <= stepsZ; b++)
        for (int a = -stepsX; a <= stepsX; a++)
        {
            long dx = (long)a * spacing, dz = (long)b * spacing;
            if (!area.Contains(dx, dz, spacing)) continue;
            points.Add(((int)(area.CentreX + dx), (int)(area.CentreZ + dz), area.Rank(dx, dz)));
        }
        points.Sort((p, q) => p.Rank.CompareTo(q.Rank));
        return points.ConvertAll(p => (p.X, p.Z)).ToArray();
    }

    /// <summary>While this returns true the job waits before its next tile (the water catching up).</summary>
    public Func<bool> Hold { get; set; }

    /// <summary>Starts the job on its own thread.</summary>
    public void Start() => _thread.Start();

    /// <summary>Asks the job to stop after the tile it is on.</summary>
    public void Stop() => _stop.Cancel();

    /// <summary>
    /// The job: tiles, then coarse areas, logging the start and the end and raising <see cref="Finished"/>.
    /// </summary>
    private void Run()
    {
        _logger.Notification(
            "[{0}] Pregen started: {1} tiles over {2}, then coarse areas out to {3} blocks.",
            DiffusionPaths.ModId, Count(_tiles.Length), Area.Describe(), Count(CoarseArea.MaxRadius));

        using var progress = new Timer(_ => RaiseProgress(), null, ProgressInterval, ProgressInterval);
        try
        {
            for (int i = 0; i < _tiles.Length && !_stop.IsCancellationRequested; i++)
            {
                while (Hold?.Invoke() == true && !_stop.IsCancellationRequested) Thread.Sleep(50);
                long start = Stopwatch.GetTimestamp();
                if (_provider.Pregenerate(_tiles[i].X, _tiles[i].Z))
                {
                    Interlocked.Increment(ref _generated);
                    Interlocked.Add(ref _generateTicks, Stopwatch.GetTimestamp() - start);
                }
                Volatile.Write(ref _done, i + 1);
            }

            for (int i = 0; i < _coarse.Length && !_stop.IsCancellationRequested; i++)
            {
                long start = Stopwatch.GetTimestamp();
                if (_provider.PregenerateCoarse(_coarse[i].X, _coarse[i].Z))
                {
                    Interlocked.Increment(ref _coarseComputed);
                    Interlocked.Add(ref _coarseTicks, Stopwatch.GetTimestamp() - start);
                }
                Volatile.Write(ref _coarseDone, i + 1);
            }
        }
        catch (Exception e)
        {
            // The world itself carries on: chunks generate their own terrain as they always have.
            _failure = e.Message;
            _logger.Warning("[{0}] Pregen failed: {1}", DiffusionPaths.ModId, e.Message);
        }

        progress.Dispose();
        _logger.Notification("[{0}] Pregen {1}: {2}", DiffusionPaths.ModId,
            Completed ? "finished" : "stopped", Describe());

        try
        {
            Finished?.Invoke(this);
        }
        catch (Exception e)
        {
            _logger.Warning("[{0}] Pregen: the finish handler failed: {1}", DiffusionPaths.ModId, e.Message);
        }
    }

    /// <summary>Raises <see cref="Progress"/> from the timer, unless the job is stopping.</summary>
    private void RaiseProgress()
    {
        if (_stop.IsCancellationRequested) return;
        try
        {
            Progress?.Invoke(this);
        }
        catch (Exception e)
        {
            _logger.Warning("[{0}] Pregen: the progress report failed: {1}", DiffusionPaths.ModId, e.Message);
        }
    }

    /// <summary>Progress, and the time left at the pace so far.</summary>
    public string Describe()
    {
        int done = Volatile.Read(ref _done), coarseDone = Volatile.Read(ref _coarseDone);
        long generated = Interlocked.Read(ref _generated), computed = Interlocked.Read(ref _coarseComputed);
        long stored = done - generated;
        string line = $"{Count(done)}/{Count(_tiles.Length)} tiles " +
                      $"({100.0 * done / _tiles.Length:0}%{(stored > 0 ? $", {Count(stored)} already stored" : "")}), " +
                      $"{coarseDone}/{_coarse.Length} coarse areas";

        if (_failure != null) return line + ", failed: " + _failure;
        if (!IsRunning || _stop.IsCancellationRequested) return line;

        // At the pace so far, assuming the rest are unstored, which is what a fresh job is. Before the
        // first coarse window, guess half a tile's time for one.
        double tilePace = generated == 0 ? 0 : Interlocked.Read(ref _generateTicks) / (double)Stopwatch.Frequency / generated;
        double coarsePace = computed > 0
            ? Interlocked.Read(ref _coarseTicks) / (double)Stopwatch.Frequency / computed
            : tilePace / 2;
        double seconds = tilePace * (_tiles.Length - done) + coarsePace * (_coarse.Length - coarseDone);
        return seconds <= 0 ? line : line + ", about " + DescribeDuration(seconds) + " left";
    }

    /// <summary>A count with thousands separators, the same on every machine.</summary>
    public static string Count(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>A duration in the largest sensible unit: seconds, minutes, hours or days.</summary>
    public static string DescribeDuration(double seconds) => seconds switch
    {
        < 90 => $"{seconds:0} s",
        < 5400 => $"{seconds / 60:0} min",
        < 172800 => (seconds / 3600).ToString("0.#", CultureInfo.InvariantCulture) + " h",
        _ => (seconds / 86400).ToString("0.#", CultureInfo.InvariantCulture) + " days"
    };

    /// <summary>
    /// Stops the job and waits for the tile it is on, however long that takes, so the provider is never
    /// disposed under a tile that is still being generated.
    /// </summary>
    public void Dispose()
    {
        _stop.Cancel();
        if (_thread.IsAlive) _thread.Join();
    }
}

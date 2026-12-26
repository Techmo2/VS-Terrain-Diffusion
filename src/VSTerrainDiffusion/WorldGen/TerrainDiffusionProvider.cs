using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Vintagestory.API.Common;
using VSTerrainDiffusion.Api;
using VSTerrainDiffusion.Core;
using VSTerrainDiffusion.Native;
using VSTerrainDiffusion.Pipeline;
using VSTerrainDiffusion.Pipeline.Rivers;
using VSTerrainDiffusion.Scheduling;
using VSTerrainDiffusion.WorldGen.Device;
using static VSTerrainDiffusion.Core.IntMath;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>
/// Turns the diffusion pipeline into block-space terrain tiles, made on one device thread that owns the pipeline's
/// latent and decoder stages, and published for any thread to read without a lock.
/// </summary>
/// <remarks>
/// <para><b>Ownership.</b> The pipeline's tile store, the river drawing table and the queues of work are the device
/// thread's alone (<see cref="DeviceScheduler"/>); every other thread asks for products - tiles, draft blocks - through
/// consumers, and waits on a signal of its own while they are made. Nothing another mod runs ever runs on the device
/// thread or under anything it holds, so no caller can hold up a tile for anyone else.</para>
///
/// <para>Split by concern across partial files: this one holds construction and the tiles; <c>.Device</c> the
/// scheduler, its consumers and what the tile line asks of the provider; <c>.Storage</c> the tile database;
/// <c>.Generation</c> the statistics of tiles made; <c>.Draft</c> the model's draft; <c>.Coarse</c> and
/// <c>.Sampling</c> queries that do not need a tile; <c>.Calibration</c> and <c>.SpawnSearch</c> the start-of-world
/// surveys.</para>
/// </remarks>
public sealed partial class TerrainDiffusionProvider : IDisposable
{
    /// <summary>
    /// The diffusion pipeline every tile is sampled from. Its latent and decoder stages are the device thread's; its
    /// coarse stage has a lock of its own (<see cref="CoarseSlice"/>).
    /// </summary>
    private readonly WorldPipeline _pipeline;

    /// <summary>The rivers other mods draw for the pipeline's model, or null when it reads none. The device thread's.</summary>
    private readonly RiverInputDrawing _riverInputs;

    /// <summary>The world's settings: scale, origin, height mapping and climate corrections.</summary>
    private readonly DiffusionWorldSettings _settings;

    /// <summary>The server log.</summary>
    private readonly ILogger _logger;

    /// <summary>
    /// Edge of a tile in blocks: the tile database's, else 128 on CPU and 256 on GPU, unless configured.
    /// </summary>
    private readonly int _tileSize;

    /// <summary>
    /// Raised for each tile when it is generated or read back from the tile database, on a thread of its own
    /// (<see cref="TileEventRelay"/>), never on one that makes tiles. Nothing in world generation subscribes; this is
    /// for the debug map. A handler that falls far behind misses tiles rather than holding anything up.
    /// </summary>
    public event Action<TerrainTile> TileGenerated;

    /// <summary>
    /// How far a tile is from the nearest player, in blocks, which is what decides the order a consumer's tiles are
    /// made in. Supplied by the mod system, which is the part that can see the players. Until it is set everything
    /// ranks alike and the order is arrival order.
    /// </summary>
    public System.Func<int, int, long> TileUrgency { get; set; }

    /// <summary>
    /// How urgent a tile is among its consumer's requests: its centre's distance to the nearest player. Lower is made
    /// first.
    /// </summary>
    internal long UrgencyOf(int tileX, int tileZ)
    {
        System.Func<int, int, long> urgency = TileUrgency;
        if (urgency == null) return 0;

        try
        {
            return urgency(tileX * _tileSize + _tileSize / 2, tileZ * _tileSize + _tileSize / 2);
        }
        catch (Exception)
        {
            return 0;
        }
    }

    /// <summary>Builds the pipeline and the device that makes its tiles, and sizes the tile cache.</summary>
    /// <param name="seed">The world seed.</param>
    /// <param name="models">The loaded models.</param>
    /// <param name="settings">The world's settings.</param>
    /// <param name="logger">The server log.</param>
    /// <param name="landmask">The ocean map to condition on, or null to let the model draw the coast.</param>
    /// <param name="tileSize">
    /// The tile size the world's tile database holds, or null to pick one for this machine.
    /// </param>
    /// <param name="conditioningSites">Story structure conditioning, or null.</param>
    /// <param name="riverInputs">
    /// The rivers other mods draw for a base model that reads them (<see cref="Api.RiverInputs"/>), or null
    /// for none: the world's base model does not read rivers.
    /// </param>
    public TerrainDiffusionProvider(ulong seed, PipelineModels models, DiffusionWorldSettings settings,
                                    ILogger logger, ILandmaskSource landmask = null,
                                    int? tileSize = null, IReadOnlyList<CoarseConditioningSite> conditioningSites = null,
                                    Api.RiverInputSet riverInputs = null)
    {
        _settings = settings;
        _logger = logger;

        // Read through CoarseSlice, which needs nothing more than the pipeline built below. Every world's
        // drawing reads the coarse sea (rivers over it are lowered to its seabed).
        var coarseSea = new CoarseSea(CoarseSlice, CoarseCellNativePixels);
        CoarseSea = coarseSea;
        // Sources routing on the model's draft make the first latent step the draft, for every source
        // (IRoutedRiverSource: draft, route, draw, finalize). Their drawing workers read the draft from the device.
        IRoutedRiverSource[] routed = riverInputs?.Sources.OfType<IRoutedRiverSource>().ToArray() ?? Array.Empty<IRoutedRiverSource>();
        DraftRouting routing = routed.Length == 0
            ? null
            : new DraftRouting(routed, settings, WorldPipelineModelConfig.Instance.LatentCompression, ReadDraft, DraftBlock);
        _riverInputs = riverInputs is { IsEmpty: false }
            ? new RiverInputDrawing(riverInputs, settings, logger, coarseSea, routing)
            : null;
        _pipeline = new WorldPipeline(seed, models, landmask, settings.Climate, settings.Latitude,
                                      settings.CoarsePooling,
                                      settings.BaseRenoiseSigma, settings.CoarseHeightNoise,
                                      settings.AltitudeCooling, conditioningSites, settings.CoastFill)
        {
            RiverInputs = _riverInputs,
            Finish = routing == null ? null : riverInputs.Finish
        };
        _routingSurface = new Lazy<RoutingSurface>(() => new RoutingSurface(
            CoarseSlice, _pipeline.CoarseSpec.WeightChannel, () => _pipeline.Seed, settings,
            _pipeline.NativeResolution, CoarseCellNativePixels));
        _routingClimate = new Lazy<RoutingClimate>(() => new RoutingClimate(
            _pipeline, settings, RainfallScale.FromConfig(DiffusionConfig.Instance.WorldGen)));

        int configuredTileSize = DiffusionConfig.Instance.TerrainTileSizeBlocks;
        int machineTileSize = configuredTileSize > 0
            ? configuredTileSize
            : OnnxModel.ActiveProvider is InferenceProvider.Cpu or InferenceProvider.OpenVino ? 128 : 256;
        _tileSize = tileSize ?? machineTileSize;
        if (_tileSize != machineTileSize)
        {
            logger.Notification(
                "[{0}] Terrain tiles are {1} blocks, the size this world's tile database holds; this machine " +
                "would otherwise use {2}.", DiffusionPaths.ModId, _tileSize, machineTileSize);
        }

        long budget = (long)DiffusionConfig.Instance.TerrainTileCacheMegabytes * 1024 * 1024;
        int capacity = (int)Math.Max(16, budget / TerrainTile.EstimateBytes(_tileSize));
        StartDevice(capacity);

        logger.Notification("[{0}] Terrain tile cache: up to {1} tiles of {2}x{2} blocks ({3} MB budget)",
            DiffusionPaths.ModId, _tileLine.Capacity, _tileSize, DiffusionConfig.Instance.TerrainTileCacheMegabytes);
        logger.Notification("[{0}] Pipeline tensor cache: {1} MB total; latent batch size: {2}",
            DiffusionPaths.ModId, DiffusionConfig.Instance.TileCacheMegabytes, _pipeline.LatentBatchSize);
        OpenSea = new OpenSea(this);
    }

    /// <summary>
    /// Which columns below 0 m hold the open sea's salt water, and which are land-locked hollows or rivers
    /// holding fresh water.
    /// </summary>
    public OpenSea OpenSea { get; }

    /// <summary>The world's settings.</summary>
    public DiffusionWorldSettings Settings => _settings;

    /// <summary>Edge of a tile in blocks.</summary>
    public int TileSize => _tileSize;

    /// <summary>Windows the latent stage runs per model call.</summary>
    public int LatentBatchSize => _pipeline.LatentBatchSize;

    /// <summary>Bytes held by the pipeline's tensor caches.</summary>
    public long PipelineCachedBytes => _pipeline.CachedBytes;

    /// <summary>Pipeline windows computed this session, over all stages.</summary>
    public long PipelineComputedWindows => _pipeline.TotalComputedWindowCount;

    /// <summary>One line of per-model inference timings.</summary>
    public string ModelTimingSummary => _pipeline.ModelTimingSummary;

    /// <summary>Returns the tile covering the given block position, generating it if needed.</summary>
    public TerrainTile GetTileAt(int blockX, int blockZ)
    {
        int tileX = FloorDiv(blockX, _tileSize);
        int tileZ = FloorDiv(blockZ, _tileSize);
        return GetTile(tileX, tileZ);
    }

    /// <summary>
    /// Returns the tile covering a position, reusing <paramref name="current"/> when it already
    /// covers it. Callers that walk a chunk or a run of map pixels should thread the same variable
    /// through, so a whole chunk costs one lookup instead of one per block.
    /// </summary>
    public TerrainTile GetTileAt(int blockX, int blockZ, ref TerrainTile current)
    {
        if (current != null &&
            blockX >= current.BlockX && blockX < current.BlockX + current.Size &&
            blockZ >= current.BlockZ && blockZ < current.BlockZ + current.Size)
        {
            return current;
        }

        current = GetTileAt(blockX, blockZ);
        return current;
    }

    /// <summary>
    /// The tile at a tile coordinate: published, at once and without a lock; otherwise from the tile database or the
    /// model, asked for through the calling thread's consumer (<see cref="ConsumerForCaller"/>) and waited for on the
    /// thread's own signal.
    /// </summary>
    /// <param name="tileX">Tile X (block X / tile size, rounded down).</param>
    /// <param name="tileZ">Tile Z.</param>
    /// <returns>The tile; never null.</returns>
    /// <exception cref="ProductFailedException">It could not be made.</exception>
    /// <exception cref="ObjectDisposedException">The world is closing.</exception>
    /// <exception cref="InvalidOperationException">
    /// Asked from a thread that may not wait for a tile: one that makes them, or one drawing rivers
    /// (<see cref="SchedulerThreads"/>, <see cref="DrawingGuard"/>).
    /// </exception>
    public TerrainTile GetTile(int tileX, int tileZ)
    {
        long key = TileLine.KeyOf(tileX, tileZ);
        if (_tileLine.TryGetPublished(key, out TerrainTile tile)) return tile;
        return ConsumerForCaller().Get(key, UrgencyOf(tileX, tileZ));
    }

    /// <summary>
    /// The most tiles <see cref="MakeTilesAhead"/> asks for together: enough to keep a map region's tiles side by side
    /// in the drawing workers and on the device, few enough that the tiles held until all are made stay small.
    /// </summary>
    internal const int TilesAskedTogether = 32;

    /// <summary>
    /// Makes the tiles the next rows of a block of map pixels read, asking for all those not yet made at once, and says
    /// how many pixel rows they cover, so the caller reads those rows without waiting and then calls again for the
    /// rest. For map layers, which the game calls for a whole map region and which read pixel by pixel: asked for one
    /// at a time, the region's tiles would be made one after another, each waiting for its own river drawings and
    /// device round, and the calling consumer would never have more than one tile waiting for its share. Asked
    /// together, they are drawn and made side by side, in the consumer's share of the drawing workers and the device.
    /// </summary>
    /// <param name="xCoord">The first pixel's X, in pixels.</param>
    /// <param name="zCoord">The first row's Z, in pixels.</param>
    /// <param name="sizeX">Pixels along X.</param>
    /// <param name="sizeZ">Pixel rows left to read, at least 1.</param>
    /// <param name="blocksPerPixel">Blocks per pixel edge; pixel <c>x</c> reads block <c>x * blocksPerPixel</c>.</param>
    /// <returns>
    /// How many of the rows, from <paramref name="zCoord"/>, read only tiles now made: whole tile rows, as many as fit
    /// in <see cref="TilesAskedTogether"/> tiles and at least one. All of them inside a chunk peek, which reads only
    /// the few pixels around its column and asks for those itself.
    /// </returns>
    /// <exception cref="ProductFailedException">A tile could not be made.</exception>
    /// <exception cref="ObjectDisposedException">The world is closing.</exception>
    /// <exception cref="InvalidOperationException">
    /// Asked from a thread that may not wait for a tile (see <see cref="GetTile"/>).
    /// </exception>
    internal int MakeTilesAhead(int xCoord, int zCoord, int sizeX, int sizeZ, int blocksPerPixel)
    {
        if (ChunkPeekScope.Active || sizeX <= 0) return sizeZ;

        List<int> columns = MapPixelTiles.Along(xCoord, sizeX, blocksPerPixel, _tileSize);
        var tileRows = new List<int>();
        int rows = MapPixelTiles.NextBand(zCoord, sizeZ, columns, blocksPerPixel, _tileSize, TilesAskedTogether, tileRows);

        MakeTogether(columns, tileRows);
        return rows;
    }

    /// <summary>
    /// Makes every tile with a column in a block rectangle, asking for all those not yet made at once: for work that
    /// knows the ground it is about to read, so the reads then find their tiles made (<see cref="MapRegionTiles"/>).
    /// Does nothing inside a chunk peek, which reads only the few columns it inspects.
    /// </summary>
    /// <param name="blockX">The rectangle's first column's X.</param>
    /// <param name="blockZ">Its first column's Z.</param>
    /// <param name="sizeX">Columns along X.</param>
    /// <param name="sizeZ">Columns along Z.</param>
    /// <exception cref="ProductFailedException">A tile could not be made.</exception>
    /// <exception cref="ObjectDisposedException">The world is closing.</exception>
    /// <exception cref="InvalidOperationException">
    /// Asked from a thread that may not wait for a tile (see <see cref="GetTile"/>).
    /// </exception>
    internal void MakeTilesUnder(int blockX, int blockZ, int sizeX, int sizeZ)
    {
        if (ChunkPeekScope.Active || sizeX <= 0 || sizeZ <= 0) return;

        var columns = new List<int>();
        for (int tileX = FloorDiv(blockX, _tileSize); tileX <= FloorDiv(blockX + sizeX - 1, _tileSize); tileX++)
            columns.Add(tileX);
        var rows = new List<int>();
        for (int tileZ = FloorDiv(blockZ, _tileSize); tileZ <= FloorDiv(blockZ + sizeZ - 1, _tileSize); tileZ++)
            rows.Add(tileZ);
        MakeTogether(columns, rows);
    }

    /// <summary>
    /// Makes the tiles at every pair of <paramref name="columns"/> and <paramref name="rows"/>, asking for those not yet
    /// made together, <see cref="TilesAskedTogether"/> at a time, through the calling thread's consumer. A single tile
    /// is left to the read that needs it, which asks for it just the same.
    /// </summary>
    private void MakeTogether(IReadOnlyList<int> columns, IReadOnlyList<int> rows)
    {
        List<long> keys = null, urgencies = null;
        foreach (int tileZ in rows)
        {
            foreach (int tileX in columns)
            {
                long key = TileLine.KeyOf(tileX, tileZ);
                if (_tileLine.TryGetPublished(key, out _)) continue;
                (keys ??= new List<long>()).Add(key);
                (urgencies ??= new List<long>()).Add(UrgencyOf(tileX, tileZ));
            }
        }
        if (keys == null || keys.Count < 2) return;

        ConsumerHandle<TerrainTile> handle = ConsumerForCaller().ForCurrentThread();
        for (int first = 0; first < keys.Count; first += TilesAskedTogether)
        {
            int count = Math.Min(TilesAskedTogether, keys.Count - first);
            handle.GetAll(keys.GetRange(first, count), urgencies.GetRange(first, count));
        }
    }

    /// <summary>
    /// Says the world's metre-to-block mapping is final for this session (calibrated, or not to be), so the
    /// rivers other mods draw may begin (<see cref="RiverInputDrawing"/>). Anything the model made before,
    /// without them - the spawn search's tiles, the calibration's probes - is dropped along with every
    /// window it was made from, so it cannot seam against what is made with them. Call once, before the
    /// tile database is attached and before anything else generates.
    /// </summary>
    public void HeightsSettled()
    {
        if (_riverInputs == null) return;

        int dropped = -1;
        _device.Run(() =>
        {
            if (!_riverInputs.Open()) return;
            _pipeline.ClearCaches();
            _draftLine?.Clear();
            dropped = _tileLine.Invalidate();
        });
        if (dropped < 0) return;

        _logger.Notification(
            "[{0}] Dropped the terrain made before the height mapping was settled ({1} tiles), which other mods' " +
            "rivers are drawn by: it is made again with them.", DiffusionPaths.ModId, dropped);
    }

    /// <summary>
    /// Drops every generated tile, for when the metre-to-block mapping changes underneath them.
    ///
    /// A tile stores block heights, not metres - <c>SurfaceY</c> is
    /// <see cref="DiffusionWorldSettings.ElevationToBlockY"/> applied at the moment it was built -
    /// so a tile that survives a change to that mapping records a different landscape from its
    /// neighbours, and the join between them is a cliff. The pipeline's own windows are in metres
    /// and are not affected, so this throws away the cheap half of the work and keeps the model
    /// inference that produced it. Tiles being finished as this runs still reach whoever asked, but are
    /// not kept.
    /// </summary>
    public void InvalidateTiles()
    {
        int dropped = 0;
        _device.Run(() => dropped = _tileLine.Invalidate());

        // Coarse windows are in metres, so they stay.
        _store?.Clear(coarse: false);

        if (dropped > 0)
        {
            _logger.Notification(
                "[{0}] Dropped {1} terrain tile(s) generated before the height mapping was settled.",
                DiffusionPaths.ModId, dropped);
        }
    }

    /// <summary>
    /// Stops the device - every thread still waiting is told the world is closing - drops the caches, and flushes and
    /// closes the tile database.
    /// </summary>
    public void Dispose()
    {
        // Stops the device thread and the finishing workers and waits for them; the drawing workers are told to stop
        // but not waited for (they run other mods' code).
        _device.Dispose();
        _events.Stop();
        _absent.Clear();

        // Up to TileCacheMegabytes of tensors. Released here rather than left to the collector,
        // because something outside this mod can keep a closed world reachable - VSImGui 1.2.7's
        // mouse wheel handler on the game window holds every world loaded since the game started -
        // and then this would go with it. The device thread has ended, so nothing else touches them.
        _pipeline.ClearCaches();

        // After the device, so nothing more is generated; this writes out what is still queued.
        _store?.Dispose();
        _store = null;
    }
}

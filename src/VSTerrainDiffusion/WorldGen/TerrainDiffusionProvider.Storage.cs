using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using VSTerrainDiffusion.Pipeline;
using static VSTerrainDiffusion.Core.IntMath;

namespace VSTerrainDiffusion.WorldGen;

/// <summary>The tile database side of the provider: reading, writing and pregenerating stored tiles.</summary>
public sealed partial class TerrainDiffusionProvider
{
    /// <summary>This world's tiles on disk, when it keeps them; see <see cref="AttachStore"/>.</summary>
    private TerrainTileStore _store;

    /// <summary>
    /// Tiles looked for in the tile database and not found, so a caller that only wants stored
    /// terrain - a sampler query per column, a translocator candidate - asks the file once per tile.
    /// A tile leaves the set when it is generated.
    /// </summary>
    private readonly ConcurrentDictionary<long, byte> _absent = new();

    /// <summary>Tiles generated so far, so a lookup that raced one does not record it as absent.</summary>
    private long _generatedForStore;

    /// <summary>Set on the thread running <see cref="Pregenerate"/>.</summary>
    [ThreadStatic] private static bool _pregenerating;

    /// <summary>Backs <see cref="TilesGeneratedOutsideStore"/>.</summary>
    private long _generatedOutsideStore;

    /// <summary>When the last of those was logged, in <see cref="Environment.TickCount64"/> milliseconds.</summary>
    private long _outsideStoreLoggedMs = long.MinValue / 2;

    /// <summary>The fewest milliseconds between two log lines about tiles generated outside the store.</summary>
    private const long OutsideStoreLogIntervalMs = 60_000;

    /// <summary>
    /// Tiles the model generated this session while <c>WorldGen.ChunksStoredTerrainOnly</c> held
    /// chunks (<see cref="StoredTerrainGate.CountsGeneration"/>), other than for <c>/tdiff pregen</c>:
    /// what still reached the model past the stored area. A
    /// blocking chunk load, a chunk peek, a command such as <c>/tdiff render</c> or <c>here</c>,
    /// or another mod asking for terrain.
    /// </summary>
    public long TilesGeneratedOutsideStore => Interlocked.Read(ref _generatedOutsideStore);

    /// <summary>
    /// Keeps this world's tiles in <paramref name="store"/> from now on: a tile missing from memory
    /// is read from it before the model is asked, and every tile generated is written to it. Only
    /// once the height mapping is settled, since a tile stores block heights. Tiles already in
    /// memory are written too.
    /// </summary>
    public void AttachStore(TerrainTileStore store)
    {
        _store = store;
        _pipeline.CoarseWindowStore = store.CoarseWindows(CoarseVariant);

        foreach (TerrainTile tile in _tiles.MadeTiles)
        {
            store.Save(FloorDiv(tile.BlockX, _tileSize), FloorDiv(tile.BlockZ, _tileSize), tile);
        }
    }

    /// <summary>Tile database key of the world's coarse windows (<see cref="TerrainTileStore.CoarseWindows"/>).</summary>
    private const int CoarseVariant = 0;

    /// <summary>Coarse windows the coarse model was run for this session.</summary>
    public long CoarseWindowsComputed => _pipeline.CoarseWindowsComputed;

    /// <summary>
    /// Makes sure the coarse windows over a position are stored. Takes a turn on the device behind every
    /// player's terrain, though the coarse stage does not need one (<see cref="CoarseSlice"/>), so that
    /// pregeneration never competes with it for the device. Returns true if the coarse model ran.
    /// </summary>
    public bool PregenerateCoarse(int blockX, int blockZ)
    {
        long before = CoarseWindowsComputed;
        _pregenerating = true;
        try
        {
            _scheduler.Run(UrgencyOf(0, 0), () => CoarseElevationRoot(blockX, blockZ));
        }
        finally
        {
            _pregenerating = false;
        }
        return CoarseWindowsComputed != before;
    }

    /// <summary>
    /// Empties the tile database and drops the tiles in memory, for when something they were built
    /// from has changed without the database noticing. Returns how many stored tiles went.
    /// </summary>
    public long ClearStoredTiles()
    {
        _tiles.Clear();
        return _store?.Clear(coarse: true) ?? 0;
    }

    /// <summary>The tile database this world keeps, or null.</summary>
    public TerrainTileStore Store => _store;

    /// <summary>Tiles read back from the tile database this session.</summary>
    public long TilesLoaded => _store?.TilesLoaded ?? 0;

    /// <summary>
    /// Whether a tile can be had without running the model: it is in memory, or in the tile
    /// database (written or queued). Never generates anything.
    /// </summary>
    public bool HasTile(int tileX, int tileZ)
    {
        long key = TileKey(tileX, tileZ);
        if (_tiles.IsMade(key)) return true;

        TerrainTileStore store = _store;
        if (store == null || _absent.ContainsKey(key)) return false;
        long generated = Interlocked.Read(ref _generatedForStore);
        if (store.Contains(tileX, tileZ)) return true;
        MarkAbsent(key, generated);
        return false;
    }

    /// <summary>
    /// Whether every tile overlapping a block rectangle (maximum exclusive) can be had without
    /// running the model.
    /// </summary>
    public bool HasTilesCovering(int minX, int minZ, int maxX, int maxZ)
    {
        for (int tileZ = FloorDiv(minZ, _tileSize); tileZ <= FloorDiv(maxZ - 1, _tileSize); tileZ++)
        for (int tileX = FloorDiv(minX, _tileSize); tileX <= FloorDiv(maxX - 1, _tileSize); tileX++)
        {
            if (!HasTile(tileX, tileZ)) return false;
        }
        return true;
    }

    /// <summary>
    /// The tile covering a position if it can be had without running the model - see
    /// <see cref="HasTile"/> - or null. A tile read from the database is cached like a peeked one,
    /// so a far-reaching caller does not push a player's terrain out of memory.
    /// </summary>
    public TerrainTile TryGetStoredTileAt(int blockX, int blockZ)
    {
        int tileX = FloorDiv(blockX, _tileSize);
        int tileZ = FloorDiv(blockZ, _tileSize);
        long key = TileKey(tileX, tileZ);

        if (_tiles.TryGetMade(key, out TerrainTile cached)) return cached;

        TerrainTileStore store = _store;
        if (store == null || _absent.ContainsKey(key)) return null;

        long generated = Interlocked.Read(ref _generatedForStore);
        TerrainTile stored = store.TryLoad(tileX, tileZ);
        if (stored == null)
        {
            MarkAbsent(key, generated);
            return null;
        }

        // If another thread cached the tile first, its copy (made or on its way) is the same tile.
        _tiles.Add(key, new Lazy<TerrainTile>(stored), peeked: true, out bool added);
        if (added) TileGenerated?.Invoke(stored);

        _tiles.Trim(key);
        return stored;
    }

    /// <summary>
    /// The tile at a tile coordinate, as <see cref="GetTile"/> has it, but made as pregeneration makes it:
    /// behind every player's terrain in the queue, and cached so that it is evicted first. For terrain asked
    /// for well ahead of need (<see cref="Api.RequestPriority.Background"/>).
    /// </summary>
    /// <param name="tileX">Tile X.</param>
    /// <param name="tileZ">Tile Z.</param>
    internal TerrainTile GetTileInBackground(int tileX, int tileZ)
    {
        _pregenerating = true;
        try
        {
            return GetTile(tileX, tileZ);
        }
        finally
        {
            _pregenerating = false;
        }
    }

    /// <summary>
    /// Makes sure a tile is in the tile database, generating it if it is not. Behind every player's
    /// terrain in the queue, and cached so that it is evicted first. Returns true if the model ran.
    /// </summary>
    public bool Pregenerate(int tileX, int tileZ)
    {
        if (HasTile(tileX, tileZ)) return false;

        _pregenerating = true;
        try
        {
            GetTile(tileX, tileZ);
        }
        finally
        {
            _pregenerating = false;
        }
        return true;
    }

    /// <summary>
    /// Counts a tile generated although only stored terrain was asked for, logging it at most once a
    /// minute, so a leak is found without flooding the log.
    /// </summary>
    private void CountOutsideStore(int tileX, int tileZ)
    {
        long count = Interlocked.Increment(ref _generatedOutsideStore);
        long now = Environment.TickCount64;
        long last = Interlocked.Read(ref _outsideStoreLoggedMs);
        if (now - last < OutsideStoreLogIntervalMs ||
            Interlocked.CompareExchange(ref _outsideStoreLoggedMs, now, last) != last) return;

        _logger.Warning(
            "[{0}] Generating the tile at block {1}, {2} although ChunksStoredTerrainOnly is on ({3} this " +
            "session): something other than a chunk asked for terrain past the stored area.",
            Core.DiffusionPaths.ModId, tileX * _tileSize, tileZ * _tileSize, count);
    }

    /// <summary>
    /// Records a tile as not stored, unless a tile was generated since <paramref name="generatedBefore"/>
    /// was read: that one may be this one, saved after the lookup missed it. Generation saves, counts,
    /// then clears the mark, so either the count has moved or the mark is cleared after this.
    /// </summary>
    private void MarkAbsent(long key, long generatedBefore)
    {
        _absent[key] = 0;
        if (Interlocked.Read(ref _generatedForStore) != generatedBefore) _absent.TryRemove(key, out _);
    }

    /// <summary>
    /// A tile from the tile database if it is stored, else generated and written to it. Runs once per tile
    /// inside its cache entry's <see cref="Lazy{T}"/>.
    /// </summary>
    private TerrainTile LoadOrGenerateTile(int tileX, int tileZ)
    {
        TerrainTileStore store = _store;
        TerrainTile stored = store?.TryLoad(tileX, tileZ);
        if (stored != null)
        {
            TileGenerated?.Invoke(stored);
            return stored;
        }

        if (!_pregenerating && StoredTerrainGate.CountsGeneration) CountOutsideStore(tileX, tileZ);

        TerrainTile tile = GenerateTile(tileX, tileZ);
        store?.Save(tileX, tileZ, tile);
        Interlocked.Increment(ref _generatedForStore);
        _absent.TryRemove(TileKey(tileX, tileZ), out _);
        return tile;
    }
}

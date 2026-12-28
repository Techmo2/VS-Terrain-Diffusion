using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using VSTerrainDiffusion.WorldGen;
using static VSTerrainDiffusion.Core.IntMath;

namespace VSTerrainDiffusion.Api;

/// <summary>
/// A world's terrain, column by column, at full resolution: the elevation the model generated and the
/// height each column is built to. The terrain is kept in tiles, a few hundred blocks across, and a tile
/// is always taken from the first place that has it: memory, then the world's tile database, and only
/// then the model (the base model and decoder), in turn with chunk generation, which goes first near
/// players.
///
/// <para><b>Reading or requesting.</b> <see cref="Read"/> and <see cref="Column"/> answer on the calling
/// thread, which waits for whatever the model has to make: call them from world generation or a thread of
/// your own. <see cref="ReadAsync(BlockArea, RequestPriority, CancellationToken)"/> requests instead: it
/// takes the tiles in memory at once, reads those in the tile database on the thread pool, and queues only
/// the rest for the model, with every other mod's requests and without a thread waiting on them
/// (<see cref="RequestPriority"/>). <see cref="Request"/> does the same and calls back on the server's main
/// thread, where most mods want the answer.</para>
///
/// <para>The terrain waits for the rivers other mods draw for it, so it may not be read or requested while
/// drawing rivers (use <see cref="DiffusionWorld.Coarse"/> or <see cref="DiffusionWorld.Routing"/> there);
/// and it stores block heights, so it may not be read before the world is set up and its heights settled
/// (<see cref="DiffusionWorld.Ready"/>). A request made before then waits for it.</para>
///
/// <para>For a rough answer that never generates anything, <see cref="EstimateSurfaceY"/> reads the coarse
/// map instead.</para>
/// </summary>
public sealed class TerrainMap
{
    /// <summary>The most columns a <see cref="Read"/> may cover along each side.</summary>
    public const int MaxBlocksPerSide = 2048;

    /// <summary>What reading the terrain needs.</summary>
    private const QueryNeeds Needs = QueryNeeds.BuiltTerrain | QueryNeeds.ReadyWorld;

    /// <summary>The world it belongs to.</summary>
    private readonly DiffusionWorld _world;

    /// <summary>A world's terrain.</summary>
    /// <param name="world">The world.</param>
    internal TerrainMap(DiffusionWorld world)
    {
        _world = world;
    }

    /// <summary>One column, generating its tile if need be.</summary>
    /// <param name="blockX">The column's X.</param>
    /// <param name="blockZ">The column's Z.</param>
    /// <exception cref="TerrainQueryException">The model failed.</exception>
    /// <exception cref="InvalidOperationException">Asked while drawing rivers, or before the world is ready.</exception>
    public TerrainColumn Column(int blockX, int blockZ)
    {
        TerrainDiffusionProvider provider = _world.Admit(Needs, "The terrain");
        try
        {
            TerrainTile tile = provider.GetTileAt(blockX, blockZ);
            int index = tile.Index(FloorMod(blockX - tile.BlockX, tile.Size), FloorMod(blockZ - tile.BlockZ, tile.Size));
            return new TerrainColumn(tile.ElevationMeters[index], provider.BuiltSurfaceY(tile, index, blockX, blockZ));
        }
        catch (Exception e) when (DiffusionWorld.IsFailure(e))
        {
            throw _world.Failure($"The terrain at ({blockX}, {blockZ})", e);
        }
    }

    /// <summary>
    /// The terrain over an area, on this thread, generating whatever of it is not generated yet, tile by tile.
    /// </summary>
    /// <param name="area">The columns; 1 to <see cref="MaxBlocksPerSide"/> a side.</param>
    /// <param name="cancellation">Stops the read between tiles.</param>
    /// <exception cref="ArgumentOutOfRangeException">The area is empty or too large.</exception>
    /// <exception cref="TerrainQueryException">The model failed.</exception>
    /// <exception cref="InvalidOperationException">Asked while drawing rivers, or before the world is ready.</exception>
    public TerrainPatch Read(BlockArea area, CancellationToken cancellation = default)
    {
        CheckArea(area);
        TerrainDiffusionProvider provider = _world.Admit(Needs, "The terrain");
        try
        {
            return CopyColumns(provider, area, null, cancellation);
        }
        catch (Exception e) when (DiffusionWorld.IsFailure(e))
        {
            throw _world.Failure($"The terrain over {area}", e);
        }
    }

    /// <summary>
    /// The top solid block of every column of an area (<see cref="TerrainColumn.SurfaceY"/>), on this thread,
    /// written into <paramref name="surfaceYs"/>: <see cref="Read"/> without the elevations and without
    /// allocating, for callers that read areas often, such as a chunk's surroundings during world generation.
    /// </summary>
    /// <param name="area">The columns; 1 to <see cref="MaxBlocksPerSide"/> a side.</param>
    /// <param name="surfaceYs">
    /// Receives the heights, row-major with rows along Z as <see cref="TerrainPatch"/> orders them; at least
    /// <c>area.SizeX * area.SizeZ</c> long.
    /// </param>
    /// <param name="cancellation">Stops the read between tiles.</param>
    /// <exception cref="ArgumentOutOfRangeException">The area is empty or too large.</exception>
    /// <exception cref="ArgumentException"><paramref name="surfaceYs"/> is too short.</exception>
    /// <exception cref="TerrainQueryException">The model failed.</exception>
    /// <exception cref="InvalidOperationException">Asked while drawing rivers, or before the world is ready.</exception>
    public void ReadSurfaceYs(BlockArea area, Span<int> surfaceYs, CancellationToken cancellation = default)
    {
        CheckArea(area);
        if (surfaceYs.Length < area.SizeX * area.SizeZ)
            throw new ArgumentException($"needs room for {area.SizeX * area.SizeZ} columns", nameof(surfaceYs));
        TerrainDiffusionProvider provider = _world.Admit(Needs, "The terrain");
        try
        {
            CopyColumns(provider, area, null, Span<float>.Empty, surfaceYs, cancellation);
        }
        catch (Exception e) when (DiffusionWorld.IsFailure(e))
        {
            throw _world.Failure($"The terrain over {area}", e);
        }
    }

    /// <summary>
    /// Requests the terrain over an area (see the class remarks): what is in memory or the tile database is
    /// taken as soon as it is read, and the rest is queued for the model at <paramref name="priority"/>, with
    /// no thread waiting on it. A request made before the world is <see cref="DiffusionWorld.Ready"/> waits
    /// for it.
    /// </summary>
    /// <param name="area">The columns; 1 to <see cref="MaxBlocksPerSide"/> a side.</param>
    /// <param name="priority">How soon whatever the model has to make is wanted.</param>
    /// <param name="cancellation">Cancels the request; tiles no other request waits on are then not made.</param>
    /// <returns>
    /// The terrain; or fails with <see cref="TerrainQueryException"/> if the model failed, or
    /// <see cref="ObjectDisposedException"/> if the world ended first.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">The area is empty or too large.</exception>
    /// <exception cref="InvalidOperationException">Asked while drawing rivers.</exception>
    /// <exception cref="ObjectDisposedException">The world has ended.</exception>
    public Task<TerrainPatch> ReadAsync(BlockArea area, RequestPriority priority = RequestPriority.Normal,
                                        CancellationToken cancellation = default)
    {
        CheckArea(area);
        TerrainDiffusionProvider provider = _world.Admit(QueryNeeds.BuiltTerrain, "The terrain");
        return Requested(provider, area, priority, cancellation);
    }

    /// <summary>A normal-priority <see cref="ReadAsync(BlockArea, RequestPriority, CancellationToken)"/>.</summary>
    /// <param name="area">The columns.</param>
    /// <param name="cancellation">Cancels the request.</param>
    public Task<TerrainPatch> ReadAsync(BlockArea area, CancellationToken cancellation) =>
        ReadAsync(area, RequestPriority.Normal, cancellation);

    /// <summary>
    /// <see cref="ReadAsync(BlockArea, RequestPriority, CancellationToken)"/>, with the answer handed to
    /// <paramref name="onResult"/> on the server's main thread, or why there is none to
    /// <paramref name="onFailure"/>: a <see cref="TerrainQueryException"/> if the model failed, an
    /// <see cref="ObjectDisposedException"/> if the world ended first, an
    /// <see cref="OperationCanceledException"/> if the request was cancelled. Without
    /// <paramref name="onFailure"/>, a failure is logged.
    /// </summary>
    /// <param name="area">The columns; 1 to <see cref="MaxBlocksPerSide"/> a side.</param>
    /// <param name="onResult">Gets the terrain, on the main thread.</param>
    /// <param name="onFailure">Gets the failure, on the main thread; or null.</param>
    /// <param name="priority">How soon whatever the model has to make is wanted.</param>
    /// <param name="cancellation">Cancels the request.</param>
    /// <exception cref="ArgumentOutOfRangeException">The area is empty or too large.</exception>
    /// <exception cref="InvalidOperationException">Asked while drawing rivers.</exception>
    /// <exception cref="ObjectDisposedException">The world has ended.</exception>
    public void Request(BlockArea area, Action<TerrainPatch> onResult, Action<Exception> onFailure = null,
                        RequestPriority priority = RequestPriority.Normal, CancellationToken cancellation = default) =>
        _world.OnMainThread(ReadAsync(area, priority, cancellation), onResult, onFailure, $"The terrain over {area}");

    /// <summary>
    /// A column's top solid block estimated from the coarse map: blurred across a coarse cell (768 blocks at
    /// 10 m/block), so hills and valleys are missing, but it never generates terrain. Brought down
    /// into Rivers' channels like <see cref="TerrainColumn.SurfaceY"/>.
    /// </summary>
    /// <param name="blockX">The column's X.</param>
    /// <param name="blockZ">The column's Z.</param>
    /// <exception cref="TerrainQueryException">The model failed.</exception>
    /// <exception cref="InvalidOperationException">Asked while drawing rivers, or before the world is ready.</exception>
    public int EstimateSurfaceY(int blockX, int blockZ)
    {
        TerrainDiffusionProvider provider = _world.Admit(Needs, "The estimated surface");
        try
        {
            return provider.SampleSurfaceY(blockX, blockZ, SurfaceSampleMode.Coarse);
        }
        catch (Exception e) when (DiffusionWorld.IsFailure(e))
        {
            throw _world.Failure($"The estimated surface at ({blockX}, {blockZ})", e);
        }
    }

    /// <summary>
    /// A request's work: waits for the world to be ready, takes the tiles memory and the tile database have,
    /// asks the device for the rest, and copies the area out of them all. A device that stopped under it is the
    /// world's end, or a failure.
    /// </summary>
    private async Task<TerrainPatch> Requested(TerrainDiffusionProvider provider, BlockArea area,
                                               RequestPriority priority, CancellationToken cancellation)
    {
        try
        {
            await _world.WhenReady(cancellation).ConfigureAwait(false);

            // On the thread pool, never the caller's (it may be the server's main thread): a tile in the
            // database takes a read, and a lookup in memory is too cheap to be worth a hop of its own.
            (Dictionary<(int X, int Z), TerrainTile> tiles, List<(int X, int Z)> missing) =
                await Task.Run(() => KnownTiles(provider, area), cancellation).ConfigureAwait(false);

            // Behind the world's own chunks as each kind's share allows (TerrainCallerKind), with no thread waiting.
            TerrainCallerKind kind = priority == RequestPriority.Background
                ? TerrainCallerKind.BackgroundRequests
                : TerrainCallerKind.TerrainRequests;
            TerrainTile[] made = await provider.RequestTiles(missing, kind, cancellation).ConfigureAwait(false);
            for (int i = 0; i < made.Length; i++) tiles[missing[i]] = made[i];

            return CopyColumns(provider, area, tiles, cancellation);
        }
        catch (Exception e) when (DiffusionWorld.IsFailure(e) || e is ObjectDisposedException)
        {
            throw _world.Failure($"The terrain over {area}", e);
        }
    }

    /// <summary>
    /// The tiles under an area that memory or the tile database has, and those only the model can make. Never
    /// runs the model.
    /// </summary>
    private static (Dictionary<(int X, int Z), TerrainTile> Known, List<(int X, int Z)> Missing) KnownTiles(
        TerrainDiffusionProvider provider, BlockArea area)
    {
        var known = new Dictionary<(int X, int Z), TerrainTile>();
        var missing = new List<(int X, int Z)>();
        int size = provider.TileSize;
        for (int tileZ = FloorDiv(area.MinZ, size); tileZ <= FloorDiv(area.MaxZ - 1, size); tileZ++)
        {
            for (int tileX = FloorDiv(area.MinX, size); tileX <= FloorDiv(area.MaxX - 1, size); tileX++)
            {
                TerrainTile tile = provider.TryGetStoredTileAt(tileX * size, tileZ * size);
                if (tile != null) known[(tileX, tileZ)] = tile;
                else missing.Add((tileX, tileZ));
            }
        }
        return (known, missing);
    }

    /// <summary>Copies an area's columns out of the tiles that hold them into a new patch.</summary>
    /// <param name="provider">The world's terrain, for the tile size and the heights as built.</param>
    /// <param name="area">The columns.</param>
    /// <param name="known">The tiles by tile coordinate, or null to take each from the provider on this thread.</param>
    /// <param name="cancellation">Stops the copy between tiles.</param>
    private static TerrainPatch CopyColumns(TerrainDiffusionProvider provider, BlockArea area,
                                            Dictionary<(int X, int Z), TerrainTile> known, CancellationToken cancellation)
    {
        var elevations = new float[area.SizeX * area.SizeZ];
        var surfaceYs = new int[elevations.Length];
        CopyColumns(provider, area, known, elevations, surfaceYs, cancellation);
        return new TerrainPatch(area, elevations, surfaceYs);
    }

    /// <summary>
    /// Copies an area's columns out of the tiles that hold them, a tile at a time, into spans the caller owns,
    /// row-major with rows along Z. Allocates nothing of its own.
    /// </summary>
    /// <param name="provider">The world's terrain, for the tile size and the heights as built.</param>
    /// <param name="area">The columns.</param>
    /// <param name="known">The tiles by tile coordinate, or null to take each from the provider on this thread.</param>
    /// <param name="elevations">Receives the elevations, metres; empty to skip them.</param>
    /// <param name="surfaceYs">Receives the surface heights as built.</param>
    /// <param name="cancellation">Stops the copy between tiles.</param>
    private static void CopyColumns(TerrainDiffusionProvider provider, BlockArea area,
                                    Dictionary<(int X, int Z), TerrainTile> known,
                                    Span<float> elevations, Span<int> surfaceYs, CancellationToken cancellation)
    {
        int width = area.SizeX, size = provider.TileSize;
        bool withElevations = !elevations.IsEmpty;

        for (int tileZ = FloorDiv(area.MinZ, size); tileZ <= FloorDiv(area.MaxZ - 1, size); tileZ++)
        {
            for (int tileX = FloorDiv(area.MinX, size); tileX <= FloorDiv(area.MaxX - 1, size); tileX++)
            {
                cancellation.ThrowIfCancellationRequested();
                TerrainTile tile = known != null ? known[(tileX, tileZ)] : provider.GetTile(tileX, tileZ);
                if (tile.BlockX != tileX * size || tile.BlockZ != tileZ * size || tile.Size != size)
                    throw new InvalidOperationException($"tile ({tileX}, {tileZ}) is not where its columns are");

                int x0 = Math.Max(area.MinX, tile.BlockX), x1 = Math.Min(area.MaxX, tile.BlockX + size);
                int z0 = Math.Max(area.MinZ, tile.BlockZ), z1 = Math.Min(area.MaxZ, tile.BlockZ + size);
                for (int bz = z0; bz < z1; bz++)
                {
                    for (int bx = x0; bx < x1; bx++)
                    {
                        int from = tile.Index(bx - tile.BlockX, bz - tile.BlockZ);
                        int to = (bz - area.MinZ) * width + (bx - area.MinX);
                        if (withElevations) elevations[to] = tile.ElevationMeters[from];
                        surfaceYs[to] = provider.BuiltSurfaceY(tile, from, bx, bz);
                    }
                }
            }
        }
    }

    /// <summary>Throws unless an area is one column or more, and no more than <see cref="MaxBlocksPerSide"/>, a side.</summary>
    private static void CheckArea(BlockArea area)
    {
        if (area.IsEmpty) throw new ArgumentOutOfRangeException(nameof(area), "the area holds no column");
        if (area.SizeX > MaxBlocksPerSide || area.SizeZ > MaxBlocksPerSide)
            throw new ArgumentOutOfRangeException(nameof(area), $"at most {MaxBlocksPerSide} columns a side can be read at once");
    }
}

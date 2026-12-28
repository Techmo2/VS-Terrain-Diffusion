# Terrain API

Namespace `VSTerrainDiffusion.Api`, server side only. To supply rivers to the model, see
[River inputs](river-inputs.md).

## World lifecycle

| Member | Description |
| --- | --- |
| `TerrainDiffusion.World` | The `DiffusionWorld` being generated; null if the mod is not generating the loaded world. |
| `TerrainDiffusion.WorldStarted` | Raised in `InitWorldGenerator`, after every mod's `StartServerSide` and before the spawn search and the first chunk. `World` is already set. A world is announced once: a late subscriber should check `World`. |
| `TerrainDiffusion.WorldEnded` | Raised on unload or generator reinitialisation (`/wgen regen`). `World` is already null. |
| `DiffusionWorld.Ready` | Completes when the generator is initialised and the metre-to-block height mapping is final (after the spawn search on worlds that calibrate heights to spawn). Cancelled if the world ends first. |

Handlers run on the world-generation thread, which completes `Ready` after they return. Keep them short
and never block on `Ready` inside one; continue from it instead.

To keep Terrain Diffusion an optional dependency, reference its types only from a class that is loaded
when the mod is enabled:

```csharp
public override void StartServerSide(ICoreServerAPI api)
{
    if (api.ModLoader.IsModEnabled("vsterraindiffusion")) TerrainDiffusionHook.Watch();
}

internal static class TerrainDiffusionHook
{
    public static void Watch() =>
        TerrainDiffusion.WorldStarted += world =>
            world.Ready.ContinueWith(_ => PlanHarbours(world), TaskContinuationOptions.OnlyOnRanToCompletion);
}
```

## Queries

| Member | Returns | Source | Inside a river drawing | Before `Ready` |
| --- | --- | --- | --- | --- |
| `Grid` | Block ↔ coarse-cell and metre ↔ block-height conversions | Settings | Allowed | Allowed; height mapping not final |
| `Coarse` | Elevation and climate channels per 7.68 km cell | Coarse map | Allowed | Allowed |
| `Sea.IsSea`, `Sea.FindNearest` | Sea test per column; nearest sea column | Coarse map | Allowed | Allowed |
| `Routing.ElevationAt`, `Routing.ReadElevations` | Routing surface, metres, 90 m cells | Coarse map | Allowed | Allowed |
| `Routing.BlockYAt` | Routing surface as a block height | Coarse map | Allowed | Throws |
| `Routing.RainfallAt` | Rainfall (0–1) to route rivers by, from the coarse map alone | Coarse map | Allowed | Allowed |
| `Terrain.Column`, `Terrain.Read` | Elevation and surface Y per column | Terrain tiles | Throws | Throws |
| `Terrain.ReadAsync`, `Terrain.Request` | Same, without blocking | Terrain tiles | Throws | Waits for `Ready` |
| `Terrain.ReadSurfaceYs` | Surface Y per column into a caller-owned span; allocates nothing | Terrain tiles | Throws | Throws |
| `Terrain.EstimateSurfaceY` | Surface Y from the coarse map; never generates | Coarse map | Throws | Throws |
| `Draft.ElevationAt` | The model's draft (first latent step, no rivers), metres, latent resolution | Draft blocks | Allowed | Allowed |
| `Draft.BlockYAt`, `Draft.ExactBlockYAt` | Same, as a block height | Draft blocks | Allowed | Throws |
| `Climate.TryGetClimate` | Per-column climate ([Climate API](other-mods.md#climate-api)) | Terrain tiles | Throws | Returns false |

- **Coarse map:** produced by the coarse model in overlapping windows and cached in memory and in the
  world's tile database. Cached cells read in microseconds; an uncached window costs one coarse-model
  pass. The coarse stage has its own lock and bypasses the device thread, so these queries never wait for
  terrain generation.
- **Terrain tiles:** each tile comes from memory, then the tile database, then the base model and
  decoder. Only generation is slow: seconds or more per tile.
- **Draft blocks:** the base model's first latent step without rivers, in blocks of 64 × 64 latent pixels
  kept in memory, shared with draft routing ([river inputs](river-inputs.md#routing-on-the-draft)). A block
  not kept costs one first-step pass over its windows, on the inference device. Only for a base model that
  reads rivers (`Draft.Exists`).

## Calling conventions

| Form | Members | Thread |
| --- | --- | --- |
| Blocking | `Terrain.Column`, `Terrain.Read`, `Draft.*`, `Coarse.Read`, `Coarse.Sample`, `Sea.IsSea`, `Sea.FindNearest`, `Routing.*` | Blocks the caller. Call from world generation or a dedicated thread, never the server main thread. |
| Task | `Terrain.ReadAsync`, `Coarse.ReadAsync`, `Sea.FindNearestAsync` | Completes on the thread pool. |
| Callback | `Terrain.Request`, `Coarse.Request` | `onResult` and `onFailure` run on the server main thread. |

`onFailure` receives a `TerrainQueryException`, an `ObjectDisposedException` (world ended) or an
`OperationCanceledException` (cancelled). Without `onFailure`, failures are logged and cancellations
ignored. Exceptions thrown by either callback are logged.

Terrain tasks and callbacks:

- return tiles already in memory at once and read stored tiles on the thread pool;
- ask the device for the rest without blocking any thread: each tile's request completes a task when the
  tile is made;
- generate a tile once, however many requests, mods or chunks need it;
- withdraw a cancelled request's tiles; a tile nobody else waits for is not generated;
- wait for `Ready` if issued before it.

### Priority and fair shares

The device is shared among consumers (kinds of work asking for tiles): world generation, Watersheds' work
items, the terrain sampler, commands, pregeneration, chunk peeks, the two request priorities below, and
"Other mods" for any other thread. Every round, each consumer with tiles waiting is served its share by
weight (world generation and Watersheds 2, the rest 1); a consumer with nothing waiting gives its share to
the others. The river drawings tiles wait on are shared the same way. No consumer can hold up another's
tiles, however much it asks.

| `RequestPriority` | Consumer | Order | Use |
| --- | --- | --- | --- |
| `Normal` (default) | Terrain requests | Nearest a player first | Terrain needed now |
| `Background` | Background requests | As asked; held in memory only until the space is needed (kept in the tile database) | Prefetching, maps of unexplored areas |

All mods' requests at one priority share its consumer. Blocking calls (`Terrain.Column`, `Terrain.Read`,
`Climate`) count against the calling thread's consumer: world generation while the game generates a chunk
column (on its chunk threads, or the main thread for a new world's spawn area), "Other mods" otherwise on
the server main thread and mods' own threads. `/tdiff status` lists each consumer's share and queue.

## River drawings

A tile is made only once the river windows steering it are drawn (`IRiverInputSource.Draw`), so a
`Terrain` or `Climate` query from inside a drawing would wait on itself. Such queries throw
`InvalidOperationException` instead. `Grid`, `Coarse`, `Sea`, `Routing` and `Draft` never wait on a drawing:
`Draft` waits only for the device, which never waits for a drawing.

The check follows the execution context into tasks and `Parallel` loops started by `Draw`. It cannot see
other threads a drawing waits on, such as a river network another mod builds under its own lock. That
code must also restrict itself to `Grid`, `Coarse`, `Sea` and `Routing`.

## Types and units

- **`BlockArea(MinX, MinZ, MaxX, MaxZ)`:** block columns, max exclusive. `BlockArea.Around(x, z, radius)`.
- **`TerrainPatch`:** immutable snapshot. `patch[x, z]` returns `TerrainColumn(ElevationMetres, SurfaceY)`.
  `Elevations` and `SurfaceYs` are row-major: index `(z − MinZ) · SizeX + (x − MinX)`. `SurfaceY` is the
  top solid block as built, including Rivers' valley lowering.
- **`CoarseCell(Row, Column)`, `CoarseArea(FirstRow, FirstColumn, Rows, Columns)`:** rows run along Z,
  columns along X. A cell spans 7.68 km: `Grid.CoarseCellBlocks`, 768 blocks at 10 m/block. Convert with
  `Grid.CoarseCellAt`, `CoarseCellBox`, `CoarseCellCentre` and `CoarseAreaCovering`.
- **`CoarseTile`:** immutable snapshot of every channel in physical units:
  - `At(channel, cell)`;
  - `Channel(channel)`, row-major;
  - `ElevationMetres(cell)`;
  - `IsSea(cell)`, true when the elevation at the cell centre is below 0;
  - `Sample(channel, x, z)`, bilinear between cell centres, clamped at the tile edge.

  `Coarse.Read(BlockArea)` adds a one-cell margin, so `Sample` matches the world across the area. Cells
  of a failed window read NaN.
- **Channels:** `CoarseChannels` constants. The seasonal coarse model has 13, the annual one 6
  (`Coarse.ChannelCount`, `Coarse.ChannelNames`).
- **Elevations:** metres relative to sea level; negative is sea. `Grid.ElevationToBlockY` and
  `BlockYToElevation` apply the world's height mapping, final at `Ready`.
- **Positions** passed as `double` are in blocks; a column's centre is at `x + 0.5`.

## Sea and routing surface

- **`Sea.IsSea(x, z)`:** true where the coarse elevation, interpolated bilinearly between cell centres, is
  below 0. This coastline is the one Rivers routes from. It is smooth at the 7.68 km cell size and can
  lie several hundred blocks from the generated shoreline.
- **`Sea.FindNearest(x, z, maxDistance)`:** finds the nearest sea cells by scanning rings of coarse
  cells, then steps toward each to the first sea column. The result lies within about one cell of the
  nearest coarse-map shore. Returns null if there is none within `maxDistance`. For the exact
  shoreline, read `Terrain` around the result.
- **`Routing`:** the coarse map with relief added at 90 m, scaled to each coarse cell's terrain
  roughness.
  - Deterministic for a given world.
  - `ElevationAt` interpolates bilinearly between 90 m cell centres.
  - `ReadElevations(area, step)` returns ⌈SizeZ / step⌉ rows of ⌈SizeX / step⌉ values, row-major.
  - `RainfallAt(x, z)` is the rainfall to route rivers by (byte / 255, as `ClimateCondition.Rainfall`),
    from the coarse map alone: the coarse climate interpolated between cells, story locations blended in,
    the world's climate settings and latitude bands, and the climate map's rainfall mapping. Temperature is
    the coarse map's (each cell's mean elevation) where the climate map has the finished ground's, so the
    byte differs from the map's only where the rainfall mapping weighs precipitation by temperature.
    Constant over each native pixel. The climate map is read from terrain tiles, so a source routing by
    rainfall must use this instead; anything that is not routing should read the climate map.
  - `TerrainDiffusion.RoutingIdentity` (also `Routing.Identity`) changes whenever a mod version or the
    config's rainfall mapping changes the surface or its rainfall. A river input source whose rivers follow
    either should include it in its own `Identity`, so stored terrain is regenerated instead of seaming. It
    is static: identities are read as the world's tile database opens, before `TerrainDiffusion.World` is
    set.

## Errors

| Exception | Cause |
| --- | --- |
| `TerrainQueryException` | The model failed; `InnerException` holds the cause. Failed coarse windows are not cached, so a retry can succeed. |
| `ObjectDisposedException` | The world has ended. Get the current one from `TerrainDiffusion.World`. |
| `InvalidOperationException` | A `Terrain` or `Climate` query inside a river drawing, or a block-height query before `Ready`. |
| `ArgumentOutOfRangeException` | An empty area, or one over the limits below. |

## Limits

| Call | Maximum |
| --- | --- |
| `Coarse.Read` | 512 cells per side (`CoarseMap.MaxCellsPerSide`, ≈3,900 km) |
| `Terrain.Read`, `ReadAsync`, `Request` | 2,048 columns per side (`TerrainMap.MaxBlocksPerSide`) |
| `Routing.ReadElevations` | 4,096 columns per side |
| `Sea.FindNearest` | 128 cells search radius (`SeaMap.MaxSearchCells`, ≈980 km) |

## Examples

Nearest sea:

```csharp
SeaPoint? sea = TerrainDiffusion.World?.Sea.FindNearest(x, z, maxDistance: 20_000);
if (sea is { } s)
    api.Logger.Notification($"Shore at {s.X}, {s.Z}, {s.Distance:0} blocks; sea cell {s.Cell}");
```

Coarse climate over an area:

```csharp
CoarseTile tile = world.Coarse.Read(new BlockArea(x0, z0, x1, z1));
for (int row = 0; row < tile.Rows; row++)
for (int col = 0; col < tile.Columns; col++)
{
    var cell = new CoarseCell(tile.Area.FirstRow + row, tile.Area.FirstColumn + col);
    float rainMm = tile.At(CoarseChannels.Precipitation, cell);   // mm/year
    bool sea = tile.IsSea(cell);
}
float rainHereMm = tile.Sample(CoarseChannels.Precipitation, x + 0.5, z + 0.5);
```

Surface height for a structure, delivered on the main thread:

```csharp
world.Terrain.Request(BlockArea.Around(x, z, radius: 32),
    patch => PlaceStructure(x, patch[x, z].SurfaceY, z),
    failure => api.Logger.Warning($"Terrain request failed: {failure.Message}"));
```

The same, awaited:

```csharp
TerrainPatch patch = await world.Terrain.ReadAsync(BlockArea.Around(x, z, radius: 32));
```

Background prefetch, cancelled when a map closes:

```csharp
TerrainPatch page = await world.Terrain.ReadAsync(pageArea, RequestPriority.Background, mapClosed.Token);
```

Inside a river input source:

```csharp
float metres = world.Routing.ElevationAt(x, z);
CoarseTile map = world.Coarse.Read(CoarseArea.Around(world.Grid.CoarseCellAt(x, z), radius: 8));
```

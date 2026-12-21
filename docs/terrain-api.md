# Terrain API

Other mods can ask the model about the world it is generating: where the sea is, what the coarse map
says, what ground to route rivers over, and the terrain and climate themselves. This page covers
asking. Giving the model rivers is the other half of the API: see [River inputs](river-inputs.md).

Everything is in the `VSTerrainDiffusion.Api` namespace, server side only.

## Getting the world

`TerrainDiffusion.World` is the world being generated, a `DiffusionWorld`. It is null on a world the mod
isn't generating. `TerrainDiffusion.WorldStarted` and `WorldEnded` announce worlds. A world starts
when its generator initialises: after every mod's `StartServerSide`, before the spawn search and
before any chunk.

`world.Ready` is a task that completes at the end of that initialisation, once the generator is set
up and block heights are final. A world that calibrates its heights to its spawn settles them only
after the spawn search. The terrain, the climate and anything in block heights wait for `Ready`. The
sea, the routing ground and the coarse maps can be asked before it.

To keep Terrain Diffusion an optional dependency, touch its types only from a class used when it is
loaded:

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

Handlers run on the thread that starts the world, which marks the world ready only after they return.
Keep handlers short, and never wait for `Ready` inside one: continue from it, as above.

## What can be asked

| Member | Answers | Cost | While drawing rivers | Before `Ready` |
| --- | --- | --- | --- | --- |
| `Grid` | Blocks ↔ coarse cells, metres ↔ block heights | Instant | Yes | Heights may still change |
| `Sea.IsSea(x, z)` | Whether a column is sea | Microseconds once made | Yes | Yes |
| `Sea.FindNearest(x, z, max)` | The nearest shore, its distance and the sea cell beyond | Milliseconds once made | Yes | Yes |
| `Coarse` | The coarse map the terrain is built on: elevation and climate in 7.68 km cells | Cheap | Yes | Yes |
| `Routing.ElevationAt(x, z)`, `ReadElevations` | Ground to route rivers over, 90 m cells, metres | Cheap | Yes | Yes |
| `Routing.BlockYAt(x, z)` | The same as a block height | Cheap | Yes | No |
| `Terrain.Column`, `Read` | Elevation and surface height per column, on this thread | A tile's generation if new | No | No |
| `Terrain.ReadAsync`, `Request` | The same, requested: queued, no thread waits | A tile's generation if new | No | Waits for it |
| `Terrain.EstimateSurfaceY` | Surface height from the coarse map; never generates | Cheap | No | No |
| `Climate` | The climate the world uses ([details](other-mods.md#climate-api)) | A tile's generation if new | No | No (returns false) |

A coarse map read (`Read`) returns a `CoarseTile`: every channel of every cell in real units
(`CoarseChannels`), plus `IsSea`, `ElevationMetres` and bilinear `Sample`. "Once made" means the coarse
windows exist. They are kept, in the tile database too, so the first question about a new area runs the
coarse model once and the rest cost microseconds.

### Reading or requesting

Everything the model makes is kept. Terrain is kept in tiles a few hundred blocks across, in memory and in
the world's tile database, and every question takes a tile from the first place that has it: memory, then
the database, then the model. Only the model is slow.

- **Read** (`Terrain.Read`, `Terrain.Column`, `Coarse.Read`) answers on the calling thread, which waits
  for whatever the model has to make. Use it from world generation or a thread of your own.
- **Request** (`Terrain.ReadAsync`, `Coarse.ReadAsync`) returns a task. A terrain request takes the tiles
  in memory at once and reads those in the database on the thread pool. It queues only the tiles the
  model has to make, together with every other mod's requests, and no thread waits on them. A tile two
  requests want is made once. A tile whose every request is cancelled is never made. A request made
  before `Ready` waits for it.
- **Request with a callback** (`Terrain.Request`, `Coarse.Request`) does the same and calls you back on
  the server's main thread, where you can touch the world. `onFailure` gets a `TerrainQueryException`,
  an `ObjectDisposedException` if the world ended first, or an `OperationCanceledException` if you
  cancelled. Without `onFailure`, failures are logged.

A terrain request's `RequestPriority` says how soon the tiles the model has to make are wanted:

| Priority | Made | For |
| --- | --- | --- |
| `Normal` | In turn with the world's chunks, nearest a player first | Something waiting now: a structure being placed, a player walking towards it |
| `Background` | Only when nothing nearer anyone is waiting | Terrain wanted ahead of need, such as a map of places nobody has visited |

Each priority has its own queue, so a background request never holds up a normal one. A normal request
for a tile still queued in the background moves it up. The coarse map needs no queue: it never waits
behind terrain generation.

### Two kinds of question

The terrain waits for the rivers other mods draw for it. So:

- **Never waits on a drawing:** `Grid`, `Coarse`, `Sea` and `Routing`. They are answered from the
  coarse map, which is made before any river is drawn. The coarse stage has a lock of its own and
  never takes the inference scheduler. They can be asked from anywhere, including a river input
  source's `Draw` and a river network that a drawing waits on.
- **The terrain as built:** `Terrain` and `Climate`. Asked from inside a drawing, the drawing would
  wait for the device and the device for the drawing, for ever. They throw `InvalidOperationException`
  there instead. The check follows the tasks and `Parallel` loops a source starts while drawing. It
  cannot see threads a drawing waits on that were started elsewhere, such as a network built under
  another mod's lock. Those must keep to `Coarse`, `Sea` and `Routing` too.

## Examples

The nearest sea, for a river mouth or a harbour:

```csharp
DiffusionWorld world = TerrainDiffusion.World;
SeaPoint? sea = world?.Sea.FindNearest(x, z, maxDistance: 20_000);
if (sea is { } s)
    api.Logger.Notification($"Shore at {s.X}, {s.Z}, {s.Distance:0} blocks away; open water in cell {s.Cell}");
```

The search scans rings of coarse cells for the nearest whose centre is sea. It then walks towards each
of them, narrowing down to the first sea column. That column is the shore along the way to the nearest
sea cells, within a cell or so of the nearest of all. The coast is the coarse map's, smooth at 7.68 km
cells. It is the coast Rivers routes from, and up to a few hundred blocks from the generated shore. Read
`Terrain` near the shore for that shore exactly.

The coarse map around an area, for climate or landform planning:

```csharp
CoarseTile tile = world.Coarse.Read(new BlockArea(x0, z0, x1, z1));
foreach (int row in Enumerable.Range(0, tile.Rows))
foreach (int col in Enumerable.Range(0, tile.Columns))
{
    var cell = new CoarseCell(tile.Area.FirstRow + row, tile.Area.FirstColumn + col);
    float rain = tile.At(CoarseChannels.Precipitation, cell);   // mm a year
    bool sea = tile.IsSea(cell);
}
float rainHere = tile.Sample(CoarseChannels.Precipitation, x + 0.5, z + 0.5);   // blended like the world
```

Ground for a structure, answered on the main thread:

```csharp
world.Terrain.Request(BlockArea.Around(x, z, radius: 32),
    patch => PlaceStructure(x, patch[x, z].SurfaceY, z),
    failure => api.Logger.Warning($"No ground for the structure: {failure.Message}"));
```

Or awaited, from code that is already asynchronous:

```csharp
TerrainPatch patch = await world.Terrain.ReadAsync(BlockArea.Around(x, z, radius: 32));
```

A map of unexplored land, made only when the world has nothing better to do, and dropped if the player
closes the map:

```csharp
var closed = new CancellationTokenSource();
TerrainPatch page = await world.Terrain.ReadAsync(pageArea, RequestPriority.Background, closed.Token);
```

Routing a river before the terrain exists (in a river input source, or for one):

```csharp
float metres = world.Routing.ElevationAt(x, z);              // ground water would run over
CoarseTile map = world.Coarse.Read(CoarseArea.Around(world.Grid.CoarseCellAt(x, z), 8));
```

## Coordinates

- **Columns** are block X, Z. `BlockArea` is a rectangle of them, max exclusive.
- **Coarse cells** (`CoarseCell`, `CoarseArea`) are the coarse map's: 7.68 km of terrain, 768 blocks at
  the default scale (`Grid.CoarseCellBlocks`). Rows run along Z, columns along X. `Grid.CoarseCellAt`,
  `CoarseCellBox`, `CoarseCellCentre` and `CoarseAreaCovering` convert. `CoarseMap.Read(BlockArea)`
  adds a ring of cells, so `Sample` blends like the world anywhere in the area.
- **Elevations** are metres above sea level; below 0 is sea. `Grid.ElevationToBlockY` and
  `BlockYToElevation` convert by the world's height mapping, final once `Ready`.

## Rules

- **Threads.** Everything is thread safe. A read blocks until it is answered. That takes microseconds
  for what the model has made, seconds or more for new terrain. Never read from the server's main
  thread: request instead (above).
- **Failures.** A question the model cannot answer throws `TerrainQueryException`, with the cause
  inside. Asking again may succeed, since failed windows are not kept. A question asked of an ended
  world throws `ObjectDisposedException`: ask `TerrainDiffusion.World` again for the current one.
- **Limits.** `CoarseMap.Read` takes at most 512 cells a side, `Terrain.Read` 2,048 columns a side and
  `Routing.ReadElevations` 4,096. `FindNearest` looks at most 128 cells (about 980 km) away.
- **Identity.** A river input source whose rivers follow the routing surface should put
  `Routing.Identity` in its own `Identity`. Then a change to the surface regenerates stored terrain
  rather than seaming against it.

# River inputs

The river base model (`riveraware-fp16`; [River base model](river-control.md)) shapes valleys along
supplied rivers and brings their floors to the supplied water levels. Rivers are supplied by
**river input sources** registered through `VSTerrainDiffusion.Api.RiverInputs`. The `original` base
models read no rivers. A river base model with no source produces the terrain it would without rivers.

Built-in sources:

| Mod | Drawn | Level |
| --- | --- | --- |
| sneeze's Rivers | Every channel's water, from its network | Sea level; coarse seabed offshore |
| Algernon's Watersheds | Every stream bed pixel (bed alpha ≥ 0.5) | Routing surface − carve depth |

## Drawing

The model runs in windows of 512 × 512 native 30 m pixels (64 latent pixels × 8; 15.36 km). Each window
gets a `RiverCanvas` with a 32 px margin, so rivers crossing the edge are measured identically from both
sides. Sources draw in id order, independent of load order. Then:

- **Width → Strahler order**, matching the training data:
  `order = clamp(round(4 + log2(width_m / 12)), 4, 10)`. A 12 m stream is order 4; a 1.5 km river is 10.
  Painted water is measured by local thickness, so a source need only mark where water is.
- **Levels** are metres above sea level; where sources overlap, the lowest wins. Over the coarse map's
  sea, a level is lowered to the coarse seabed (lower levels are kept). The model reads a level relative
  to the coarse map: water drawn at sea level over a seabed 40 m down reads as a river 40 m above ground,
  and the model raises land to hold it, closing the mouth. At the seabed the mouth opens into an estuary
  (`tools/RiverMouthCheck`: 6 of 6 test mouths open).
- **Cover** marks where the drawing is authoritative: by default a 24 px corridor around each painted
  pixel. Inside cover, no river means none; outside, the model decides, as in training on partially
  labelled tiles. A source that knows every river in an area extends cover with `CoverBlocks` or
  `CoverAll`.

**The sea is not drawn.** The river models have a sea channel, but drawing the ocean map into it (one
pixel per 32 blocks) only deepened the sea where drawn; the shore stayed where the coarse map put it.
Rivers therefore end at the coarse map's sea, which the model's shore follows: Rivers routes to it, and
new Watersheds worlds drain to it.

### Scheduling

- One device thread owns the models and their caches. A tile claims the windows it is steered by and
  joins a device round only once they are drawn; the device never waits for a drawing.
- Windows are drawn by two drawing threads, shared among terrain consumers by the device's weights
  (stride scheduling, charged by drawing time). A window is queued for every consumer whose tiles wait on
  it, in that consumer's order (nearest a player, or as asked), and drawn once. A flood of one
  consumer's tiles cannot hold another's behind its drawings. A slow or stuck drawing holds up only the
  tiles that need its window.
- A tile keeps its windows until made; 24 further windows are cached.
- Windows are drawn concurrently on separate canvases, so `Draw` must be thread safe.
- **Layering.** Drawing sits below terrain: a drawing may wait for the draft and the coarse map (made by
  the device, which waits for nothing), never for a terrain tile. Asking for a tile from a drawing throws
  (`DrawingGuard`). A source must not wait on anything a terrain consumer may hold while it waits for a
  tile: a lock shared with map layers or chunk generation, another mod's region cache. Such a cycle
  stalls every tile that needs the window, and Terrain Diffusion cannot break it.
- A source that throws gets the window redrawn from scratch, up to 3 tries; then the game stops. A
  window is never drawn without one of its sources: the stored tile would lack those rivers for good.
- Nothing is drawn while a new world's height calibration can still change the block-to-metre mapping.
  Terrain generated before then (spawn search, calibration probes) is discarded and regenerated with
  rivers.
- A window drawing for 30 s is logged with the source drawing it and the consumers whose tiles wait for
  it, and again each time its time doubles. Report only: a slow drawing finishes on its own, and a stuck
  one is the source's to fix.
- `/tdiff status` reports windows drawn, drawing and waiting, each consumer's part of the drawing time,
  source failures a retry recovered, a long drawing in progress, and each terrain consumer's share of the
  device and queue.

## Writing a source

Reference `VSTerrainDiffusion.dll` (copy-local off) and implement `IRiverInputSource`:

```csharp
using VSTerrainDiffusion.Api;

internal sealed class CanalSource : IRiverInputSource
{
    public string Id => "mymod:canals";

    // Changes whenever the drawing changes (version, settings). Part of the tile database fingerprint.
    public string Identity => "canals2:width8";

    public void Draw(RiverCanvas canvas)
    {
        foreach (Canal canal in MyCanals.Overlapping(canvas.MinBlockX, canvas.MinBlockZ, canvas.MaxBlockX, canvas.MaxBlockZ))
        {
            // World blocks; width in blocks; level in metres above sea (NaN for none).
            var points = new List<RiverPoint>();
            foreach (var p in canal.Points)
                points.Add(new RiverPoint(p.X, p.Z, WidthBlocks: 8f, LevelMetres: canvas.ElevationOfBlockY(p.WaterY)));
            canvas.DrawPath(points);
        }
    }
}
```

Register from `StartServerSide`, before the world generator initialises. To keep Terrain Diffusion an
optional dependency, reference its types only from a class loaded when the mod is enabled:

```csharp
public override void StartServerSide(ICoreServerAPI api)
{
    if (api.ModLoader.IsModEnabled("vsterraindiffusion")) TerrainDiffusionHook.Register();
}

internal static class TerrainDiffusionHook
{
    public static void Register() => RiverInputs.Register(new CanalSource());
}
```

### `RiverCanvas`

| Member | Use |
| --- | --- |
| `DrawPath`, `DrawSegment` | Capsules; width, level and order interpolated along the path |
| `PaintWater(row, col, level)` | River water pixel; width measured from the painted shape |
| `PaintRiver(row, col, widthBlocks, level)` | Pixel of a river of known width |
| `PaintOrder(row, col, order, level)` | Pixel of a river of known Strahler order |
| `Cover`, `CoverBlocks`, `CoverAll` | Extend "no river" cover beyond the corridor |
| `CorridorPixels` | Cover radius around this source's pixels (default 24, max 32) |
| `BlockXOf(col)`, `BlockZOf(row)`, `ColumnAt(x)`, `RowAt(z)` | Pixel ↔ block; rows run along Z |
| `ElevationOfBlockY(y)` | Block height → model metres |
| `OrderForWidth(metres)` | Width → order rule above |

### Requirements

- **Deterministic:** identical drawing for an area regardless of order or thread; otherwise tiles seam.
  To check, set `TDIFF_RIVER_DUMP=<dir>` and generate the same world twice: every window is written per
  source (`r{row}_c{column}_s{side}.{source}.canvas`) and as the model reads it (`.final`), with hashes in
  the log. A window drawn twice in one run is compared on the spot; a differing redraw is kept as `.redraw`.
- **Thread safe:** one thread draws a canvas at a time. A source may paint one canvas from several
  threads if no two paint the same pixel.
- **Independent of the terrain:** terrain generation waits for the drawing. Never query `Terrain`,
  `Climate` or block heights from `Draw` or from code it waits on: the API members throw
  `InvalidOperationException`; block heights deadlock. Use `Grid`, `Coarse`, `Sea` and `Routing`
  ([Terrain API](terrain-api.md)) or data of your own.
- **Identified:** change `Identity` whenever the drawing changes. The tile database is keyed on it, so a
  change regenerates stored tiles instead of seaming against them.

`RiverInputs.RegisteredIds` and `ActiveIds` list sources; `/tdiff status` shows them under "River inputs".

### Routing

A source routing its own rivers can query ground that exists before any river is drawn: `Sea.FindNearest`
for the coast, `Coarse.Read` for the coarse map, `Routing.ElevationAt` for the 90 m routing surface used
for Watersheds, `Routing.RainfallAt` for rainfall from the coarse map alone. If the rivers follow the
routing surface or its rainfall, include `TerrainDiffusion.RoutingIdentity` in `Identity`.

These surfaces are not the model's terrain: rivers routed on them may cross ridges the model then has to
cut. To route on the model's own terrain, use the draft workflow.

### Routing on the draft

A source implementing `IRoutedRiverSource` (or deriving from `RoutedRiverSource<TRoute>`) routes on the
model's **draft**. Four steps:

1. **Draft** (Terrain Diffusion): the base model's first latent step runs without rivers. Its low-frequency
   channel, at latent resolution (8 native px, 240 m), is the draft (`RiverDraft`).
2. **Route** (source): `Route(draft, region)` routes one square region of a fixed grid over the draft of
   the region plus a margin. Each region is routed once and kept.
3. **Draw** (source): `Draw(canvas, routes)` draws the routes of the regions within reach of the window.
4. **Finalize** (Terrain Diffusion): the latent steps the source's `Finish` names run steered along the
   drawing, then the decoder.

```csharp
internal sealed class Streams : RoutedRiverSource<Piece[]>
{
    public override string Id => "mymod:streams";
    public override string Identity => "streams1";
    public override RouteLayout Layout { get; } = new(RegionBlocks: 1536, DraftMarginBlocks: 1536, ReachBlocks: 64);
    public override DraftFinish Finish => DraftFinish.Redraw;   // the default

    public override Piece[] Route(RiverDraft draft, RouteRegion region)
    {
        // Route over draft.ElevationAt / BlockYAt within draft.MinBlockX..MaxBlockX, MinBlockZ..MaxBlockZ.
        // Keep the pieces whose midpoints lie in the region.
    }

    public override void Draw(RiverCanvas canvas, IReadOnlyList<(RouteRegion Region, Piece[] Route)> routes)
    {
        foreach ((_, Piece[] pieces) in routes)
            foreach (Piece p in pieces) canvas.DrawSegment(p.From, p.To);
    }
}
```

| `RouteLayout` | Meaning |
| --- | --- |
| `RegionBlocks` | Region side; regions tile the world from block (0, 0) |
| `DraftMarginBlocks` | Draft read ahead around a region; reads beyond are computed as they come (same values) |
| `ReachBlocks` | How far a region's rivers extend beyond it; a window gets every region within this |
| `CachedRegions` | Routes kept per source (default 64) |

| `Finish` | Steered along the drawing | Base-model runs per window |
| --- | --- | --- |
| `Redraw` (default) | Both latent steps, run again from the draft's noise | 3 |
| `Refine` | The second step; the draft is the first | 2 |

- The source chooses its finish, so its widths and levels are tuned against one behaviour. A world
  finishes one way: `Redraw` if any active routed source asks for it, else `Refine`. Every source's
  drawing, routed or not, steers the steps the finish runs. The workflow, the finish and each layout are
  part of the river inputs' identity.
- The draft is the same whatever the finish, and depends on no drawing. The region and its margin are read
  ahead on the thread that claims a window, which holds the scheduler; routing and drawing then run on a
  drawing thread without the device. A route may read the draft anywhere: blocks beyond the margin are
  computed as they are first read, at the window's urgency, or by the tile waiting for the window. The
  margin changes speed, not routes, and is not part of the identity. The draft has its own cache
  (64 × 64 latent px blocks, 16 KB each, 1024 kept).
- `Route` follows the drawing rules: deterministic, no terrain queries, immutable results. Give each
  river piece to one region (by midpoint) so neighbouring regions do not draw it twice.
- A route that throws is routed again when the window is redrawn (3 tries, then the game stops).
- `/tdiff status` reports draft blocks computed and regions routed, with their times.

**Building on the draft.** A mod that plans its rivers again as chunks generate (to carve and fill them)
must plan on the same ground. `TerrainDiffusion.World.Draft` (`DraftMap`) reads the draft anywhere:
`ElevationAt`, `BlockYAt` and `ExactBlockYAt` equal `RiverDraft`'s, bit for bit, at every column. It
computes draft blocks not kept, on the device, so it blocks the caller; never call it from the server's
main thread. Block heights wait for `Ready`.

### Building the rivers

The drawing only shapes the terrain; the source's mod builds its own channels and water.

- Terrain Diffusion fills each chunk column in the Terrain pass, in vanilla GenTerra's slot. Carve beds
  and place water in a handler that runs after it (later in the Terrain pass, or a later pass), reading
  the chunk's heightmaps. Use the water levels the source drew.
- Valley floors land near the drawn level, not on it: rivers are conditioned to within a 240 m latent
  cell. Cut the bed to the drawn level and lower, never raise, the ground toward it. The Watersheds
  support lowers valley walls with a 45° cone per bed pixel, flat for 3 blocks ([Watersheds](#watersheds)).
- Do not replace GenTerra. If its slot holds another mod's handler, the game stops: two generators would
  fill the same columns. Harmony patches on GenTerra's handler never run, since Terrain Diffusion's
  handler takes its place.
- A mod that must generate terrain itself needs a companion mod implementing the internal
  `ITerrainTakeover`, as `vstdwatershedscompat` does for Watersheds.
- After `DiffusionWorld.Ready`, `Terrain.Request` and `Terrain.ReadAsync` give built surface heights for
  placing structures along rivers ([Terrain API](terrain-api.md)).
- A source routed on the draft that plans again while building reads `Draft` ([Routing on the
  draft](#routing-on-the-draft)), so it builds what it drew.

## Rivers

Drawn when its network is readable and its channels are cut: by this mod when Rivers generates the world's
rivers, or by Watersheds, which incorporates Rivers when both are installed.

- Every chunk under the canvas is checked for segments; pixels whose centre column lies in a channel are
  painted as water at sea level. Channels are 28–100 blocks wide: order 9–10.
- River mouths are extended up to two zones (512 blocks) into open sea, so every river reaches the
  model's shore; that stretch is drawn at the coarse seabed.
- Rivers routes from the ocean map, not the terrain, so drawing never waits on the model.

**Inside Watersheds.** Watersheds cuts Rivers' channels between absolute heights: from
`sea level + heightBoost − bank` to `sea level + heightBoost + bank × topFactor`, where `bank` is Rivers'
bank factor (≤ ~0.16 mid-channel) times the world's height above sea level. Below sea level the cut fills
with water. Without a valley, a channel through ground 20 blocks above sea level is a 20-block sheer
trench (in a 512-high world the cut reaches 46–68 blocks above sea level). The valley is made in two
steps:

1. The channel is drawn for the model, which shapes the valley.
2. At chunk build, every height answer given to Watersheds is lowered with Rivers' own valley curve
   (`RiversCompat.ValleyHeightAt`, as without Watersheds). The curve is applied to the unrounded height
   (`DiffusionWorldSettings.ElevationToBlockYExact`), then rounded once; rounding before and after
   produced a lattice of one-block zigzags on gentle valley sides.

## Watersheds

Implemented by the companion mod `vstdwatershedscompat`. Watersheds routes streams over terrain heights,
but here the terrain waits for its streams, so while drawing its network is routed over the **routing
surface**: the coarse map with relief added at 90 m cells, scaled to each 7.68 km cell's terrain
roughness, bilinear between cells.

- **Network building:** sampler, pre-Watersheds and post-erosion heights come from the routing surface,
  lowered into Rivers' valleys where Rivers runs (as Watersheds' own sampler does). Everything else the
  network reads is owned by the routing or never waits, so Watersheds' workers cannot deadlock against a
  tile waiting on them (the layering rule under [Scheduling](#scheduling)):
  - **Rainfall:** `Routing.RainfallAt` at each small chunk's centre, times the slope magnitude clamped to
    15, as Watersheds weighs it. Watersheds' own read was the game's climate where the region was loaded
    (terrain tiles), else vanilla's climate noise with an altitude bonus.
  - **Landforms:** the routing erosion's erodable-landform weight comes from a private copy of
    Watersheds' landform map: vanilla's map computed per thread, with the generator state and weights
    local, checked against the layer at world start. Watersheds' terrain context (its region maps, behind
    its region locks and other mods' layer locks) is not built. If the landform layer is not vanilla's,
    routing erodes nothing.
  - **Sea:** the coarse sea (below), in every world with drawn streams.
  - **Rivers:** Rivers' network, whose regions are built from the coarse sea and Rivers' own data.
- **Drawing:** every Watersheds chunk under the canvas is advanced to the stage Watersheds reaches for the
  chunks it builds. Each bed pixel is painted as water at `routing surface − carve` metres.
- **Pauses:** during a world generation pause (pause menu, autosave, chunk peeks, `/wgen regen`),
  Watersheds advances chunks only for threads building a chunk column. Drawing threads carry Watersheds'
  chunk-generation mark so their chunks proceed. Without the mark (another Watersheds version),
  Watersheds' streams are not drawn.
- **Failed chunks:** a chunk Watersheds gives up on (a work unit failing three times) stops the game.
- **Chunk build:** each column takes the lower of two grounds, from the model ground `F` (lowered into
  Rivers valleys) and the Watersheds carve depth `d`:
  - **Channel:** `F − max(0, d)`. Beds a few blocks wide are narrower than a model pixel, so the model's
    valley floor is flat near the drawn level; this cut places the bed 6–8 blocks (Watersheds defaults)
    below its 1-block banks.
  - **Valley ceiling:** minimum over bed pixels `p` within 64 blocks of `bed(p) + max(0, |x − p| − 3)`,
    `bed(p)` the drawn level: a 45° cone per bed pixel, flat for 3 blocks. Where the model's valley stands
    above or beside the bed (rivers are conditioned to within a 240 m latent cell), this lowers the ground
    to the bed in valley walls. Computed once per chunk from the bed pixels of the surrounding 5 × 5
    chunks and cached.

  Neither raises the ground. Watersheds sets its water from these heights, so water sits in the bed.

**Sea.** Worlds created from 2026-12-19 drain Watersheds' streams to the coarse map's sea (world value
`terraindiffusionModelSea`, fixed at creation); the ocean map's coast matches the model's only to within a
coarse cell. Every sea query Watersheds makes while building its network reads the coarse sea: 0 on land,
rising to 255 at 1 m below sea level. The stored ocean map and the model's conditioning are unchanged.
Older worlds keep the ocean map their streams were routed to, unless their streams are drawn into the
model: drawn streams always drain to the coarse sea, since Watersheds' ocean layer is a vanilla map layer
other threads lock.

Without a river base model, or if Watersheds' streams cannot be read, Watersheds routes over the model
terrain.

## Limitations

- **Existing Watersheds worlds** keep their routed network. Switching a world to a river base model mixes
  streams routed over the model terrain with new ones. Start a new world.
- **First windows are slow with Watersheds.** A window advances ~2,900 Watersheds chunks (54 × 54
  including margin, at 10 m/block): Watersheds' routing for the area, done earlier. Windows overlap by
  half each way; each chunk's bed pixels are cached for neighbouring windows (up to 65,536 chunks, a few
  MB). `/tdiff status` shows found and reused chunks (~2 of 3 reused in a pregen) and time per window.
- **Failed sources:** the window is made without that source's rivers; the first failure is logged.
- **Rivers valleys are applied after the model,** not drawn for it. The model receives only each channel's
  water; the valley shape is Rivers' curve (150 blocks either side by default).
- Rivers are constrained only where a source draws; elsewhere the model generates its own valleys.

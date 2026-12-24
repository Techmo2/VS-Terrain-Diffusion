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

- Windows are drawn ahead of inference by two drawing threads, most urgent tile first. A tile whose
  windows are not drawn yet steps aside, the device serves other tiles, and the tile is requeued at the
  same position once they are drawn. After 4 step-asides a tile draws the rest itself.
- A tile keeps its windows until done; 24 further windows are cached.
- Windows are drawn concurrently on separate canvases, so `Draw` must be thread safe.
- A source that throws gets the window redrawn from scratch, up to 3 tries; then the game stops. A
  window is never drawn without one of its sources: the stored tile would lack those rivers for good.
- Nothing is drawn while a new world's height calibration can still change the block-to-metre mapping.
  Terrain generated before then (spawn search, calibration probes) is discarded and regenerated with
  rivers.
- `/tdiff status` reports windows drawn ahead, drawing and waiting, tiles that stepped aside, and source
  failures a retry recovered.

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
for Watersheds. If the rivers follow the routing surface, include `Routing.Identity` in `Identity`.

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

Watersheds routes streams over terrain heights, but here the terrain waits for its streams. While
drawing, its network is therefore routed over the **routing surface**: the coarse map with relief added
at 90 m cells, scaled to each 7.68 km cell's terrain roughness (the conditioning lab's "coarse" routing
terrain), bilinear between cells.

- **Network building:** sampler, pre-Watersheds and post-erosion heights come from the routing surface,
  lowered into Rivers' valleys where Rivers runs (as Watersheds' own sampler does), so tributaries
  descend into Rivers valleys. The coarse stage has its own lock and never takes the inference scheduler,
  so Watersheds' workers cannot deadlock against a tile waiting on them.
- **Drawing:** every Watersheds chunk under the canvas is advanced to the stage Watersheds reaches for the
  chunks it builds. Each bed pixel is painted as water at `routing surface − carve` metres.
- **Pauses:** the pause menu, autosave, chunk peeks and `/wgen regen` pause world generation, during which
  Watersheds only advances chunks for threads building a chunk column. Drawing threads carry Watersheds'
  chunk-generation mark so their chunks proceed through pauses; otherwise a window drawn during a pause
  loses its streams and the tile is stored without valleys. A Watersheds version without the mark is
  logged at world load.
- **Chunk build:** each column takes the lower of two grounds, from the model ground `F` (lowered into
  Rivers valleys) and the Watersheds carve depth `d`:
  - **Channel:** `F − max(0, d)`. A bed a few blocks wide is narrower than a model pixel, so the model's
    valley floor is flat at about the drawn level with no bed; this cut places the bed 6–8 blocks
    (Watersheds defaults) below its 1-block banks.
  - **Valley ceiling:** minimum over bed pixels `p` within 64 blocks of `bed(p) + max(0, |x − p| − 3)`,
    with `bed(p)` the drawn level: a 45° cone on each bed pixel, flat for 3 blocks, forming a continuous
    floor along the bed. Where the model's valley stands above the stream or beside the bed (rivers are
    conditioned to within a 240 m latent cell), this lowers the ground to the bed in valley walls.
    Computed once per chunk from the bed pixels of the surrounding 5 × 5 chunks and cached.

  Neither raises the ground. Watersheds sets its water from these heights, so water sits in the bed.

**Sea.** Worlds created from 2026-12-19 drain Watersheds' streams to the coarse map's sea (world value
`terraindiffusionModelSea`, fixed at creation). The ocean map's coast is only within a coarse cell of the
model's: on a test coast the model shore lay a median 614 blocks from the ocean map's coast and 128 from
the coarse map's. Every sea query Watersheds makes while building its network reads the coarse sea: 0 on
land, rising to 255 at 1 m below sea level. The stored ocean map and the model's conditioning are
unchanged. Older worlds keep the ocean map their streams were routed to.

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

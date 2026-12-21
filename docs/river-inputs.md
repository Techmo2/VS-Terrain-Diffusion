# River inputs

A base model that reads rivers (`rivers-fp16` or `riveraware-fp16`, the world's **Base model**
setting) makes its terrain around rivers it is given: valleys where they run, and their floors brought
to the levels they flow at. Other mods supply the rivers through a small API, the **river inputs**.

Two are built in:

| Mod | What is drawn | Level |
| --- | --- | --- |
| sneeze's Rivers | Every channel's water, from its river network | Sea level (Rivers' water is) |
| Algernon's Watersheds | Every stream's bed (bed alpha ≥ 0.5) | The bed Watersheds lays there |

With the `original` base models nothing is read and nothing changes. With a river base model and no
source at all, the model makes the terrain it would without rivers.

## How a drawing becomes the model's input

The model works in windows of 512 × 512 native pixels (64 latent pixels × 8; 7.7 km at 15 m a block).
For each window a `RiverCanvas` is laid over it with a 32 px margin, so rivers crossing the edge are
measured the same from both sides. Each source draws in turn, in id order, so load order does not
matter. Then:

- **Width becomes Strahler order**, as the model was trained on real rivers:
  `order = clamp(round(4 + log2(width_m / 12)), 4, 10)`. A 12 m stream is order 4; a 1.5 km river is 10.
  Painted water is measured by its local thickness, so a source only has to say where the water is.
- **Levels** are metres above sea. Where sources disagree, the lowest wins. Over the coarse map's sea a
  river's level is lowered to the coarse seabed (a level already below it is kept). The model reads a
  level as height above the coarse map, so water drawn at sea level out over a seabed 40 m down reads as
  a river 40 m above the ground, and the model builds land to hold it: a kilometre of it around a Rivers
  mouth, closing the river off from the sea. Drawn at the seabed, the same river opens into an estuary
  (tools/RiverMouthCheck: open at 6 of 6 test mouths, against land closing it at sea level).
- **Cover** is where the drawing speaks. A source covers a 24 px corridor around what it paints by
  default. Inside cover, no river means "no river here". Outside it the model decides for itself,
  which is how it was trained on partly labelled tiles. A source that knows every river in an area can
  say so (`CoverAll`, `CoverBlocks`).

**The sea is not drawn.** The river base models have a sea channel, but the model's shore does not follow
it: drawing the world's ocean map (a pixel every 32 blocks) into it deepened the sea where it was drawn and
left the shore where the coarse map put it. So rivers end at the coarse map's sea instead, the coast the
model's own shore follows: Rivers is routed to it, and in new worlds Watersheds drains to it (see
Watersheds below).

Windows are drawn ahead, away from the device. Before a tile runs, it works out which of its windows
are not drawn yet and steps aside while two drawing threads draw them, most urgent tile first. The
device serves other tiles meanwhile, and the tile is queued again, at the same place, once they are
drawn. A tile keeps its windows until it is done; 24 more are kept besides. After stepping aside 4
times, a tile draws what is left itself. `/tdiff status` counts the windows drawn ahead, the ones
drawing and waiting, and the tiles that stepped aside. Several windows are drawn at once, each on its
own canvas, so a source's `Draw` must be thread safe (it already had to be; see below). A source that
throws is dropped from that window and logged once. Nothing is drawn while a new world's height
calibration may still change what a block is worth.
The terrain made before then (spawn search, calibration probes) is dropped and made again with the
rivers.

## Writing a source

Reference `VSTerrainDiffusion.dll` (copy-local off) and implement `VSTerrainDiffusion.Api.IRiverInputSource`:

```csharp
using VSTerrainDiffusion.Api;

internal sealed class CanalSource : IRiverInputSource
{
    public string Id => "mymod:canals";

    // Anything that changes what is drawn: version and settings. Part of the tile database's fingerprint.
    public string Identity => "canals2:width8";

    public void Draw(RiverCanvas canvas)
    {
        foreach (Canal canal in MyCanals.Overlapping(canvas.MinBlockX, canvas.MinBlockZ, canvas.MaxBlockX, canvas.MaxBlockZ))
        {
            // Points in world blocks: width in blocks, level in metres above sea (NaN for none).
            var points = new List<RiverPoint>();
            foreach (var p in canal.Points)
                points.Add(new RiverPoint(p.X, p.Z, WidthBlocks: 8f, LevelMetres: canvas.ElevationOfBlockY(p.WaterY)));
            canvas.DrawPath(points);
        }
    }
}
```

Register it before the world's generator initialises, from `StartServerSide`. To keep Terrain Diffusion
an optional dependency, do it from a class that is only touched when the mod is there:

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

The canvas offers, besides `DrawPath`/`DrawSegment` (capsules with width, level and order interpolated):

| Member | Use |
| --- | --- |
| `PaintWater(row, col, level)` | Mark a pixel as river water; width is measured from the shape |
| `PaintRiver(row, col, widthBlocks, level)` | A pixel of a river of known width |
| `PaintOrder(row, col, order, level)` | A pixel of a river of known Strahler order |
| `Cover`, `CoverBlocks`, `CoverAll` | Say "no river" over more than the default corridor |
| `CorridorPixels` | The corridor around this source's rivers (default 24, max 32) |
| `BlockXOf(col)`, `BlockZOf(row)`, `ColumnAt(x)`, `RowAt(z)` | Pixel ↔ block (rows run along Z) |
| `ElevationOfBlockY(y)` | A block height in the model's metres |
| `OrderForWidth(metres)` | The width → order rule above |

### Rules

- **Deterministic.** The same area must get the same drawing every time, in any order and on any
  thread, or tiles seam.
- **Thread safe.** One canvas is drawn by one thread at a time. A source may paint one canvas from its
  own threads if no two of them paint the same pixel.
- **Independent of the terrain it shapes.** The terrain waits on the drawing, so never ask about it
  while drawing: not `Terrain`, `Coarse` or `Climate`, and not the world's block heights. The API's own
  members throw `InvalidOperationException` if asked; block heights would hang. Route over
  `TerrainDiffusion.World.Routing` and `.Sea` instead, which never wait on a drawing (see
  [Terrain API](terrain-api.md)), or over something of your own. The same goes for anything the
  drawing waits on, such as a network your source builds on its own threads.
- **Identified.** Change `Identity` whenever what is drawn changes. The tile database is kept under it,
  so a change regenerates stored tiles instead of seaming against them.

`RiverInputs.RegisteredIds` and `ActiveIds` list sources; `/tdiff status` shows them as "River inputs".

### Asking the model while routing

A source that routes its own rivers can ask the model for ground that exists before any river: the
[Terrain API](terrain-api.md)'s `Coarse`, `Sea` and `Routing`. Find the coast with `Sea.FindNearest`,
read the coarse map with `Coarse.Read`, and route over `Routing.ElevationAt`, the roughened 90 m surface
Watersheds is routed over. The model then makes the valleys where the rivers were routed.
Put `Routing.Identity` in your source's `Identity` if your rivers follow the surface.

## Rivers

Drawn when its network can be read and something cuts its channels: this mod when Rivers generates the
world's rivers itself, or Watersheds, which takes Rivers in when both are installed. Every chunk the
canvas covers is checked for segments. Pixels whose centre column is inside a channel are painted as
water at sea level. Rivers' channels are 28 to 100 blocks wide, so they come out order 9 to 10. This mod
moves Rivers' mouths up to two zones (512 blocks) out to open sea, so a river reaches the sea wherever the
model's shore falls; that stretch is drawn at the coarse seabed (see Levels above). Rivers
routes from the ocean map, not from the terrain, so drawing never waits on the model.

**Inside Watersheds** this matters most. Watersheds cuts Rivers' channels between absolute heights:
from `sea level + heightBoost − bank` up to `sea level + heightBoost + bank × topFactor`, where `bank` is
Rivers' bank factor (up to about 0.16 in a channel's middle) times the world's height above the sea.
Below sea level the cut fills with water. Rivers' own terrain generator, and Watersheds' copy of it,
bring the ground down into a valley first. Here that takes two steps: the channel is drawn for the
model, which makes the valley, and at chunk build the ground is brought down the rest of the way with
Rivers' own valley curve (`RiversCompat.ValleyHeightAt`, the same curve used without Watersheds),
in every height answer Watersheds asks (see Watersheds below). The curve lowers the ground before it is
cut to whole blocks (`DiffusionWorldSettings.ElevationToBlockYExact`) and the result is cut once. Lowering
whole-block heights and rounding again laid the valley's steps across the ground's own, a lattice of
one-block zigzags over every gentle valley side (fixed 2026-12-20). Without them, a channel through ground 20
blocks above the sea is a 20-block sheer-walled trench (in a 512-tall world the cut reaches 46 to 68
blocks above sea level). Rivers is routed to the coarse model's sea, so its rivers end at the model's
coast.

## Watersheds

Watersheds routes its streams by the ground's heights, but here the ground waits on its streams. So
while its streams are drawn, its network is routed over a surface that exists before any terrain: the
**routing surface**. That is the coarse map, roughened as rough as each 7.7 km cell says its
terrain is (the lab's "coarse" routing terrain), at 90 m cells, bilinear between them.

- **Network building** (its sampler, pre-Watersheds and post-erosion heights) is answered from the
  routing surface, brought down into Rivers' valleys where Rivers runs, as Watersheds' own sampler
  does. So its tributaries descend into a Rivers valley rather than reaching it at the coarse map's
  height. The routing surface reads the coarse map, whose stage has a lock of its own and
  never takes the scheduler, so Watersheds' worker threads cannot deadlock against a tile waiting on
  them.
- **Drawing**: every Watersheds chunk under the canvas is advanced as far as Watersheds does for the
  chunks it builds. Each pixel in a stream's bed is painted as water at level
  `routing surface − carve`, in metres (the routing surface brought into Rivers' valleys, as above).
- **Through the game's pauses**: the pause menu, an autosave, a chunk peek and `/wgen regen` pause
  world generation, and Watersheds then stops advancing its chunks for any thread that is not building a
  chunk column. Drawing is chunk generation's work, so its threads carry Watersheds' own mark for that,
  and Watersheds routes their chunks through the pause. Without the mark, a window drawn during a pause
  lost its streams, and the tile made from it was stored without its valleys. If a Watersheds version
  does not have the mark, the log says so when the world loads.
- **Chunk build**: each column is the lower of two grounds, from the model's ground `F` (brought into
  Rivers' valleys) and Watersheds' carve `d` there:
  - **The channel**, `F − max(0, d)`: the carve cut into the model's ground, as Watersheds cuts it into
    its own terrain. A bed a few blocks wide is narrower than a model pixel, so the model's valley floor
    is flat at about the level it was told, with no bed in it. This cut is what puts the bed 6 to 8 blocks
    (Watersheds' defaults) below its 1-block banks.
  - **The valley ceiling**: the lowest over the bed pixels `p` within 64 blocks of
    `bed(p) + max(0, |x − p| − 3)`, where `bed(p)` is the level drawn for the model there. A cone of
    45° stands on each bed pixel, flat for 3 blocks around it, so the chain along a bed makes an unbroken
    floor. Where the model did not bring its valley down to a stream, or put it beside the bed (it is
    told rivers to within a 240 m latent cell), this brings the ground down to the bed in valley walls.
    Each chunk's ceiling is worked out once, from the bed pixels of the 5 × 5 chunks around it, and kept.

  Neither ever raises the ground. Watersheds sets its water from these same heights, so its water sits
  in the bed. Before 2026-12-19 only a lowering to the stream's carved surface was used: wherever the
  model laid its floor at or below the told level, a stream had no bed, and Watersheds laid a one-block
  sheet of water over the floor. Until the valley ceiling replaced it the same day, that lowering
  covered Watersheds' whole stream zone, whose influence ends within a block at the valley's edge, so
  the ground dropped there in sheer walls as high as the model stood above the stream (10 to 45 blocks
  in a player's world, beside streams and at their heads).

**Its sea** is the model's in worlds made from 2026-12-19 on (the world value `terraindiffusionModelSea`,
pinned when a world is created). Watersheds drains its streams to the world's ocean map, which the model's
coast follows only to within a coarse cell: in a test on a coast the model's shore lay a median 614 blocks
from the ocean map's, against 128 from the coarse map's. Streams ended on dry land short of the shore, in a
pit where Watersheds cut their mouths down to the sea, or ran on into the model's sea. Every question
Watersheds asks about the sea while building its network now reads the coarse map's sea, 0 on land and
rising to 255 a metre below sea level. The ocean map the game stores, and the one the model is conditioned
on, are unchanged. Older worlds keep the ocean map, as their streams were routed to it.

Without a river base model (or if Watersheds' streams cannot be read), Watersheds routes over the
model's own terrain as before.

## Limitations

- **Existing Watersheds worlds.** Watersheds keeps the network it has routed. A world started with
  another base model keeps streams routed over the model's terrain where they were already worked out.
  Switching such a world to a river base model mixes the two. Start a new world.
- **First windows are slow with Watersheds.** Drawing a window advances about 2,900 Watersheds chunks
  (54 × 54 with the margin, at 10 m per block), which is Watersheds' routing work for that area done
  earlier. Windows overlap by half each way, so each chunk's bed pixels are found once and kept for the
  windows beside it (up to 65,536 chunks, a few MB); `/tdiff status` shows how many were found and how many
  reused (about 2 of every 3 in a pregen), and the time per window.
- **A source that fails** is left out of that window, and the terrain there is made without its rivers.
  The first failure is logged; `/tdiff status` counts the windows drawn without a failed source.
- **Rivers' valleys are applied after the model, not drawn for it.** The model is told only each
  Rivers channel's water; the valley curve that then brings the ground down to it is Rivers' (150
  blocks either side by default), not the model's own valley shape.
- Only where a source speaks: the model still makes valleys of its own elsewhere, as real terrain has.

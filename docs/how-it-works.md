# How it works

## Height mapping

Blocks are as tall as they are wide (10 m by default), so slopes keep their true grade. Model land
reaches ~3,000 m at the 95th percentile and ~5,000 m at the extreme.

| World height | Blocks above sea (Y 128) | True scale up to (10 m/block) |
| ------------ | ------------------------ | ----------------------------- |
| 256          | 128                      | ~1,050 m                      |
| **512**      | 384                      | ~3,200 m                      |
| 1024         | 896                      | ~7,550 m                      |

Above the true-scale limit heights compress towards the ceiling (`u / (1 + u)`) rather than clip.
`worldGen.heightMode: "auto"` instead scales the terrain once per world so the peaks around spawn fill
the world height.

With sea level at 128, vanilla values defined as a fraction of world height (block layers, lake and
ocean beds, tree altitude bands) are remapped to keep their height above sea level. Clouds sit 146 blocks
above sea level unless the world sets `cloudypos`.

### Flat ground

A block is a fixed height step, so plains with 1–2 m of relief round to one level over kilometres. Two
mechanisms counter this:

- **Shore detail** (`ShoreDetail`, `ShoreFade`): more block rows per metre near sea level, fading with
  elevation.
- **Slope Dependent Detail Amplification** (`DetailAmplification*`): increases the amplitude of detail
  on flat ground at any elevation.

Both operate in model units (signed √m, the model's output space). The amplification runs on the native
30 m grid before upsampling:

1. **Decompose.** An undecimated Laplacian pyramid splits elevation into octave bands (crest-to-crest
   wavelengths of ~4, 8, 16, … native pixels, up to `DetailAmplificationLargestBlocks`) over a smooth
   trend. Bands and trend sum exactly to the input. Each level depends only on the neighbourhood of a
   pixel, so tiles join without seams.
2. **Convert to blocks.** Band amplitudes are converted through the local blocks-per-model-unit of the
   height mapping, so shore rows, ceiling compression and vertical scale are included.
3. **Gate by tilt.** Tilt is the slope of a Gaussian-weighted least-squares plane fitted to the trend,
   so detail does not register as tilt. Where tilt rises one block across the band's wavelength (or
   across `DetailAmplificationAreaBlocks`, if wider), the ground already forms terraces and the band is
   left unchanged. Gate: `2^(-rise⁴)`: open below 0.5 blocks, 0.5 at 1 block, closed by 2.
4. **Gain (Wallis filter).** `gain = max(1, (q⁴ + 1/factor⁴)^(-1/4))`, where `q` is the band's
   `DetailAmplificationPercentile` amplitude in blocks, estimated from its RMS assuming a normal
   distribution (1.645 × RMS at the 90th). Each band's statistics are taken over a neighbourhood of its
   own size, so the gain varies more slowly than the detail and fades out over one wavelength.
5. **Rebuild.** Gated bands are multiplied by their gain, summed onto the unchanged trend and squared
   back to metres. Dips that would cross sea level are eased towards it (`g·e^(-d/g)` for land `g` units
   up lowered by `d`) rather than clipped, so land stays land.

Within ~1 m of sea level dips cannot go below the sea, so the shore detail, not the amplification,
breaks up the ground. Share of level ground on a synthetic coastal plain (0.18 m elevation, ±0.12 model
units of relief):

| `ShoreDetail` | 1 | 2 | 3 | 4 |
| ------------- | - | - | - | - |
| Factor 6      | 92 % | 63 % | 46 % | 36 % |
| Factor 12     | 77 % | 53 % | 40 % | 33 % |

Defaults: shore detail 3, factor 12.

### Upsampling

Native pixels are 30 m (3 blocks at 10 m/block). Elevation is interpolated to blocks in model units with
a Mitchell–Netravali cubic (B = C = 1/3).

- **Model units:** shore-detail rows are evenly spaced in them. Interpolating metres placed the blocks
  between a pixel just below and one just above sea level at the waterline, where rows are densest,
  producing multi-block walls on even slopes.
- **Cubic:** bilinear interpolation is piecewise linear between pixel centres, so wherever shore detail
  or amplification creates block-scale differences between pixels, each pixel shows as a 3 × 3-block
  facet. The cubic keeps the slope continuous. It smooths slightly: a one-pixel islet a few centimetres
  above sea level can submerge.

On eight coastal windows (`tools/CoastlineCheck`), shoreline walls ≥ 4 blocks fell from 26 % to 4 % and
excess curvature at pixel centres from 13 % to 2 %; the share of level ground was unchanged.

Ground lowered after the model (Rivers valleys, chunk-edge tapers) is computed on the unrounded height
and rounded to blocks once.

## Tile scheduling

Terrain is made in tiles by one **device thread**, which owns the models and their caches. It never waits
for anyone: everything else asks it for tiles and is told when they are made.

- **Consumers.** Every request comes from a consumer, a kind of work asking for tiles:

  | Consumer | Who | Weight | Order |
  | --- | --- | --- | --- |
  | World generation | Chunk generation on any thread (the spawn area is built on the main thread); spawn search and placement | 2 | Nearest a player |
  | Watersheds | Algernon's Watersheds' work items (its stream network) | 2 | Nearest a player |
  | Terrain sampler | Algernon's Terrain Sampler (Fast Map, ChunkLOD, GhostChunks) | 1 | Nearest a player |
  | Terrain requests, Background requests | Other mods' `Terrain.ReadAsync` and `Request` ([API](terrain-api.md#priority-and-fair-shares)) | 1 | Nearest a player; as asked |
  | Commands | `/tdiff` commands | 1 | As asked |
  | Pregeneration | `/tdiff pregen` | 1 | As asked |
  | Chunk peeks | Chunk previews | 1 | Nearest a player |
  | Other mods | Any other thread, the server main thread included | 1 | Nearest a player |

- **Rounds.** Each round, every consumer with tiles waiting is served its share by weight, charged by the
  model work its tiles actually cost (deficit round robin); a consumer with nothing waiting gives its share
  to the others. Tiles from several consumers share model windows and batches. No consumer can hold up
  another's tiles, however much it asks.
- **Areas asked together.** A map region's tiles (the region and the layers' padding) are asked for
  together before the game runs its map layers, so they are drawn and made side by side in the consumer's
  share, and no thread waits for terrain inside the locks other mods wrap map layers in (GhostChunks' turn).
  A layer called on its own asks for its area's tiles together, a band of tile rows at a time. A thread
  reading tile by tile has one tile waiting at a time, and a share helps it little.
- **Notices, not callbacks.** A request names a slot in the asking thread's own result buffer. The device
  fills the slot and posts its index to that thread; no code of the asker runs on the device's threads.
  Other mods' API requests complete tasks instead, so nothing waits on the device at all. A cancelled
  request is withdrawn, and a tile nobody else wants is never made.
- **Inputs first.** A tile joins a round only once the river windows steering it are drawn
  ([river inputs](river-inputs.md#scheduling)) and the tile database has been read. Drawings run other
  mods' code on drawing threads, shared among consumers by the same weights, charged by drawing time. A
  slow or stuck drawing holds up only the tiles that need it, and one drawing for 30 s is logged with the
  consumers waiting for it.
- **Memory.** Made tiles are published for every thread without locks. Speculative tiles (pregeneration,
  peeks, background requests, the terrain sampler) are evicted first.

`/tdiff status` lists each consumer's share of the device, what it has asked for, what is in flight and
what is queued.

## Climate

The model predicts four WorldClim variables alongside elevation; `seasonal` worlds also get the shape of
the annual cycle.

| Variable | Meaning |
| -------- | ------- |
| BIO1     | Annual mean temperature, °C |
| BIO4     | Temperature seasonality |
| BIO12    | Annual precipitation, mm |
| BIO15    | Precipitation seasonality |

Climate map:

- **Temperature** is stored at sea level; the game's altitude correction is replaced by 6.5 °C/km.
- **Rainfall** is quantile-mapped from the model's tree moisture (precipitation against
  evapotranspiration) to vanilla's uniform 0–255 byte. `worldGen.rainfallBasis: "precipitation"` maps
  annual millimetres instead.
- **Forest and shrub cover** derive from moisture and growing season, are zero on slopes too steep for
  soil, and are opened into clearings by vanilla's forest and shrub noise. Shrub cover is scaled ×1.5
  into the game's shrub map, so that spawn thresholds (chickens ≥ 0.5, foxes and hares ≤ 0.75) fall
  within its range as in vanilla.
- **Geologic activity** is vanilla's.

## Seasons

The annual temperature range comes from BIO4 rather than latitude alone, so a coast and an interior with
the same mean temperature have different years. BIO15 gives monsoon climates a dry season.

`seasonal` worlds also use the model's summer length, wet-season timing and diurnal range (BIO2), stored
as map region data and sent to clients. Clients without the mod show vanilla seasons.

`/tdiff season <x> <z>` prints the year at a position.

## Bare rock and talus

Vanilla surface layers ignore slope. After they are placed, ground steeper than the bare-slope threshold
is stripped to rock. The threshold runs from 35° (no vegetation) to 50° (closed forest), following model
moisture.

Talus (scree) is placed below bare faces using the field model: aprons at 31–37°, straight near the
angle of repose, concave at the toe, sorted by fall (coarsest at the toe, with outliers beyond). It is
computed on the model terrain so chunks agree at their edges:

1. **Foot:** a face column whose steepest descent leaves the face (the apex).
2. **Supply:** the steepest ascent from the foot, while on the face; its rise is the shedding height.
3. **Runout:** debris reaches columns no higher than the foot, out to `face height / tan(TalusRunoutDegrees)`
   (the rockfall energy line, or cone method), capped at `TalusLengthMeters` and 64 blocks.

Debris rests only on ground below `TalusReposeDegrees` that is not bare; steeper soil-covered ground
(35–50° in humid climates) is passed over.

Each column's position on its apron, 0 at the foot to 1 at the reach, sets its dressing:

| Dressing | Distribution |
| -------- | ------------ |
| Gravel (local rock) | Replaces loose layers over the inner half; thins to none over the outer half |
| Loose boulders | Peak at 0.7 (the toe); ¼ of the peak at the foot; none at the reach |
| Big boulders | Same profile, sharper peak. Three sizes, weighted to the smallest: 1 block; 5 columns × 2 high; 13 columns × 3 high |
| Loose stones | On the gravel |

All choices hash the world position, so features crossing chunk edges match.

Sources: Evans and Hungr (1993), 27.5° minimum shadow angle. Jaboyedoff and Labiouse (2011, *NHESS* 11,
819), cone method and 27–37° cone angles. Statham (1976), 35–37° upper and 31–34° lower talus slopes.
Kirkby and Statham (1975), fall sorting and exponential runout.

## Lakes

`TerrainDiffusion.Water` fills lakes into the model heights per **box** (`BoxLakes`): a square of
`WaterBoxCells` coarse cells a side (1 by default: 768 blocks at 10 m/block). A box's lakes depend only
on its own terrain and its four neighbours', so chunks generated in any order join without seams and no chunk
waits for a whole watershed. A lake stays inside its box, or two boxes across a seam, so the box edge bounds
lake size.

- **Hollows.** Priority flood (`LakeFill`) from the outer ring and every sea cell. Hollows fill to their spill
  level, if that is above the ground and not below the sea.
- **Seams.** Each seam is filled over its two boxes joined, with the pair's outer ring as outlets; a box takes
  the highest of its four seam fills. A cell is raised above its box's own fill by at most one seam, and cells
  along a seam only by that seam, so a lake crossing it has one level on both sides. A lake larger than two
  boxes spills at the pair's outer edge. Filling a seam also gives the neighbour's half, kept for it as lake
  cells. `tools/LakeSolverCheck` checks that next to a lake nothing stands lower, across seams too, and that
  solve order changes nothing.
- **Rivers.** With sneeze's Rivers, lakes are solved on the ground left by its valleys, with every channel
  treated as sea, so they drain into its rivers and never lie on one. With Algernon's Watersheds, lakes and
  streams are Watersheds'; this mod adds none.
- **Small lakes.** A body of water (columns holding water, 8-connected) under `MinLakeColumns` (100) is left dry
  (`SmallLakes`, water version 9): the ground's small hollows hold puddles by the thousand. Hollows below sea
  level follow the same rule ([Salt and fresh water](#salt-and-fresh-water)). Each seam fill
  dries its own small bodies before the box takes it; a body of water in the result is one fill's, whole, so
  the result is the water less its smaller bodies, the same on both sides of a seam. `tools/LakeSolverCheck`
  checks this against bodies counted over a whole block of boxes.
- **Other mods' rivers.** River Atlas plans rivers 4 blocks wide or more from the ground without these lakes, so
  one reaching a lake above sea level mostly runs a few blocks below it. Its narrower streams follow the lake
  levels from River Atlas 1.22.806 on ([Other mods](other-mods.md#river-atlas)).
- **Dependencies.** A chunk waits for the terrain of its box and its four neighbours: at 10 m/block, ~45
  terrain tiles of 256 blocks for one-cell boxes, ~180 for two-cell boxes.
- **Memory.** Solved boxes keep their lake tops (2 bytes per column, none for a box without lakes) for up
  to 192 one-cell boxes' worth of columns. The solver reuses seven box-sized float arrays and a pair-sized flag
  array, and keeps the lake cells of up to 32 seam halves for boxes not yet solved. Evicted boxes are re-solved
  from the [tile database](servers.md#tile-database).

### Salt and fresh water

Only the open sea is salt (`OpenSea`). Columns below 0 m outside river zones (Rivers channels plus 96
blocks, which covers the model's wider river valleys) form 8-connected bodies:

- **Open sea.** The columns of a body at least 128 blocks across on either axis that lie within one coarse
  cell of the coarse model's sea, measured through the body's own water in 8-connected steps. Salt. The model
  draws its coast to within about a coarse cell of the coarse map's.
- **Inland water.** The rest of such a body: a lake below sea level where the coarse model has no sea, or the
  far end of a long inlet. Fresh, at sea level.
- **Hollow.** A smaller body. Fresh. The lake solver reads it as land just above 0 m, so it fills to its
  spill level, or to sea level when that is lower. A hollow cut by the outer edge of the box, or pair of
  boxes, it is filled over fills to sea level. A hollow whose water at sea level would cover under
  `MinLakeColumns` columns (8-connected) is left dry, as small lakes are, unless a lake large enough covers it.
- **River zones.** Fresh, except where most non-zone columns in the 385-block square around a column are
  open sea. Rivers turn salt at the coastline.

Each tile is classified over a window reaching one coarse cell plus 192 blocks past its edges, and the coarse
sea is read at the centre of each world-aligned 8-block square, so every column gets the same answer from any
tile. Watersheds' water follows the same rule. Other mods still see every column below 0 m as sea (the ocean
map and the heights are the model's): to River Atlas and Watersheds a large inland lake is a sea they can end
rivers in. `/tdiff here` names the water at the player.

### Rivulets

Vanilla's rivulets are kept off hillsides (`HillsideRivuletCompat`):

- **Springs.** A rivulet that would open above the terrain surface of the column beside it is not placed;
  the block stays rock. Springs opening into caves, water and lava, are placed as in vanilla.
- **Mountainside streams.** Not dug.

Every remaining spring is where vanilla puts it. Chunks generated earlier keep their rivulets.

### Older worlds

| Created with | Result |
| ------------ | ------ |
| Salt for every body 128 blocks across (before 2026-12-28) | Generated chunks keep their salt lakes; new chunks follow the current rule. A lake crossing the edge of old ground can be half salt |
| Water version 8 or earlier (before 2026-12-28) | Generated chunks keep their small lakes; new chunks have none under `MinLakeColumns`. A small lake crossing the edge of old ground ends at that edge |
| Salt below every 0 m column (before 2026-12-22) | Generated chunks keep their salt ponds and rivers; new chunks follow the current rule. A pond crossing the edge of old ground can be half salt |
| No lakes | Dry |
| Earlier lake versions | Current lakes |
| This mod's own rivers (before 2026-12-16) | Current lakes. Built rivers remain; new chunks get none. `vsterraindiffusion:riverwater-*` blocks show as unknown |
| Another water version | Current water; new chunks meet old ones with a seam (logged on load) |
| Water version 7 (before 2026-12-27) | Hollows on box edges were dry; new chunks get seam lakes |

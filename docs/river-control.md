# River control (experimental)

> **Switched off in this build (2026-12-16).** The mod's own rivers - the routing and valley shaping
> below, and the water solver's rivers (`RiverMode`) - are off in code (`Core/OwnRivers.cs`), and no
> setting turns them back on. The river base models (`rivers-fp16`, `riveraware-fp16`) still run: they
> now read the rivers other mods draw for them, sneeze's Rivers and Algernon's Watersheds built in, any
> other mod through an API. See [River inputs](river-inputs.md). New worlds default to `original-fp16`,
> and the mod adds lakes only.

River control steers the base model along rivers so that their valleys come out crisp and fall all the
way to the sea. It uses a control adapter trained on real rivers: terrain-diffusion's 30 m adapter,
run 4b of the conditioning lab, 2026-12-08. The adapter is told three things about each river:
- where it runs;
- how big it is (its Strahler order, as in Hydrography90m);
- at what level its water lies.

It then carves the river's valley into the terrain the base model makes.

The rivers come from the world itself, routed the way the conditioning lab routes them. With the
default routing, the draft, this is the lab's "draft" mode:

1. **The draft.** The bare base model's first sampling step, decoded. This is the whole terrain the
   model was going to make from the tile's noise.
2. **The rivers.** They are routed on the draft the way Hydrography90m routes real terrain:
   - on a ~90 m grid;
   - with a channel wherever 0.05 km² drains;
   - with each river given its Strahler order and a water level fitted to the draft's valley floor
     that never rises downstream.

   Each river is then drawn as a smooth curve along its routed course, not cell by cell. Routing
   moves water between cells in eight directions, so a river drawn on the cells runs dead straight at
   multiples of 45° and turns in sharp corners, and the adapter carves exactly that. Instead, every
   cell of a course gives a vertex, and the vertices are shaped so the river can neither run straight
   nor turn sharply:
   - **smoothed:** the course is relaxed along itself (a Gaussian of about two cells), which irons out
     the grid's staircase;
   - **meandering:** each vertex is pushed across the course by up to ~135 m by a smooth noise field
     fixed in the world (lattice ~720 m), so a straight course swings from side to side about once
     a kilometre;
   - **relaxed:** wherever the course still bends tighter than a 225 m radius (2.5 cells, by the circle
     through a vertex and its neighbours), it is smoothed again until it does not. A sharp corner is
     rounded off and a hairpin too narrow for the radius closes up.

   A tributary ends on the river it joins where that river was shaped to. A centripetal Catmull-Rom
   spline joins the vertices as cubic Bézier curves, so the river is smooth through every vertex. The
   shaped river stays within about two cells (~200 m) of its routed course, further only where it
   rounds a sharp corner. Every vertex moves only with its neighbours along the course and with the
   fixed field, so neighbouring routing regions draw the same river where they meet
   (`Pipeline/Rivers/RiverCurves.cs`).
3. **The terrain.** Both sampling steps run again from the same noise, steered along those rivers.
4. **The valleys.** The adapter carves a valley along each river, but does not keep it to the level it
   was given: in places it leaves the river's ground tens to hundreds of metres above it, which would dam
   the river, elsewhere it cuts a narrow groove below it, and nowhere does it leave a floor as wide as the
   game draws the river. So before the slope detail is added, each tile shapes a valley along every river
   within reach (`Pipeline/Rivers/RiverValleys.cs`):
   - **the floor** is flat land two river widths wide: the river, and its own width of flat land shared
     between its two sides. It stands at the lower of the river's level (half a metre above the water) and
     the model's ground at the floor's lower edge, averaged along the river over a few hundred metres. So
     the floor is never above the river's level, and where the model's valley is lower, it is kept and the
     groove at its bottom is filled up to a floor (a flat-floored mountain valley is a V partly filled);
   - **the walls** are only ever let down. Next to the floor, they are cut to a hyperbola,
     `A(√(1 + (s/B)²) − 1)` at `s` metres out: parabolic at the foot, as a glacial trough's cross-section
     is (exponents of 1.5 to 2.5 fit real ones), steepening towards 35°, the threshold angle mountain
     hillslopes stand at, over a footslope `B` of one river width (60 to 240 m), and never above a
     second one steepening towards 45°, so every wall rises from its floor. Further out, the land is
     let down by the cut the floor needed at its edge, tapering away smoothly over at least two
     footslopes, and further for deep cuts so the taper adds no more than 15° to the land's own slope
     (up to 1 km out), so the model's own relief is kept, only lowered. A valley cut through a plateau
     gets a foot, straight sides and a rounded shoulder. (Until 2026-12-14 the bound was 60° and the
     taper could add 35°: where the game's wide channels cut their floors far into the model's valley
     sides, that read as walls. The remarks of `RiverValleys.cs` give the measurements.);
   - **along a river**: each river is shaped as a whole along its course. A point beside a reach takes that
     reach's floor, so a river's lower reaches never cut into its steeper upper ones; further from the river
     the floor, width and cuts are averaged along a stretch of the river that widens with the distance, so the
     walls turn smoothly around bends rather than breaking into a fan of facets where the valley deepens
     quickly (steep reaches, heads). Under the river itself the floor is kept to the level at its nearest
     point, so the average never lifts it at a knickpoint;
   - **rivers together**: the deepest cut of any river's valley is made, and floors and banks are filled but
     never above any other valley's floor and walls, so a tributary's floor runs down into the valley it
     joins and never dams it;
   - **heads**: a river's valley fades in over its first kilometre, so it opens out of the hillside
     rather than ending in a bowl. The sea is left alone.

   The flat floors get no slope detail (it scales with slope), so they stay flat for the game's rivers to
   run on. A tile reads the model's heights for a window around it to lay the floors (up to about three
   kilometres beyond the tile for the widest rivers), which neighbouring tiles need anyway. Shaping takes a
   few milliseconds a tile.

The world keeps the draft's layout, with river valleys carved in. No pooled water (lakes) is ever
given to the model; rivers cross depressions to their spill points.

**Coarse-map routing.** The other routing, the lab's "coarse" mode, needs no draft. The rivers are
routed on the coarse map instead: the 7.7 km cells' mean elevation, interpolated by a cubic spline,
roughened with fractal noise as rough as each cell's own relief (its mean less its fifth percentile;
without the noise, water runs straight down the smooth slopes and the adapter carves straight
trenches). No model runs for the rivers, and both sampling steps are steered from the start. The
rivers follow the coarse map's large valleys, but within a cell they follow the noise, so the adapter
carves valleys the model did not plan and reshapes the land more than with the draft
(`Pipeline/Rivers/CoarseRoutingTerrain.cs`; the same as the lab's `CoarseElevation` to float32
rounding, and its rivers and levels identical).

## Turning it on

1. **Put the model in place.** It has no download location yet, so copy it into the model folder
   (`VintagestoryData/TerrainDiffusionModels/`) under this name:

   | File | Size | SHA-256 |
   |---|---|---|
   | `base_model.rivers.fp16.onnx` | 717282435 bytes | `7114bf0825120645667cb589c2327d1482dc867152eceb0e27f869e193619261` |
   | `base_model.riveraware.fp16.onnx` (experimental) | 508203697 bytes | `07a3619bd0ae8364e7aea7147587f6152dd59b84e2e7351fce8bd5c1595040c1` |

   It is terrain-diffusion's `onnx/export_controlled.py` export of the released 30 m base and the
   adapter: `controlled.fp16.64.base_351d1b1a77cf32e1.adapter_d21a5a728efe3ed6.onnx`. If the file is
   missing or its hash differs, the mod tries to download it, fails, and does not start.

   The second file is only needed for the `riveraware-fp16` base model (2026-12-15): the released
   base taught to read the rivers itself, with no adapter (terrain-diffusion's RIVER_AWARE_STACK.md,
   stage 1, run 3: the base frozen, a river convolution beside its first layer and a level anchor
   after it; the epoch-20 EMA, exported by `onnx/export_river_aware.py`). It takes the same inputs as
   the rivers model and is run the same way, at the base's own cost plus ~0.4 %. In validation it
   held river levels about twice as closely as the adapter (45 % of river pixels within 2 m, MAE
   6 m, against 22 % and 13 m) with less fine detail beside the rivers. Its fp16 graph matches the
   fp32 model to 0.02 m on the rivers (`util_scripts/experiments/verify_river_aware_graph.py`).

2. **Choose it for the world.** It is the world setting **Base model** (`terraindiffusionBaseModel`)
   in the Terrain Diffusion tab, and `rivers-fp16` is the default for new worlds. `riveraware-fp16`
   carves the rivers too (above). The other choices, `original-fp32` and `original-fp16`, are the
   released base model without the adapter. A world made
   before the setting existed keeps the original model at its old base precision. The river model
   is FP16, so like `original-fp16` it needs a GPU provider: a world set to it on a machine without
   one does not load.

3. **Choose its routing and strength.** Two more world settings in the same tab, read only by
   `rivers-fp16` and `riveraware-fp16` worlds (for `riveraware-fp16` the strength scales the river
   inputs and the level anchor's pull, and 0 is the released base exactly):
   - **River routing** (`terraindiffusionRiverControlRouting`): `draft` (Draft terrain, the default)
     or `coarse` (Coarse map), as described above;
   - **River adapter strength** (`terraindiffusionRiverControlStrength`): 0 to 2 in steps of 0.05,
     stored in hundredths (100 is 1). 0 is the bare model, 1 the strength the adapter was trained at
     (the lab's default). At 2 it carves 77 m below the levels and lifts the land between rivers by
     93 m on average.

   A world made before these settings existed routes on the draft at strength 1, as it always did.

4. **Choose them when the world is created.** River control changes the terrain, so the base model,
   the routing and the strength are part of the tile database's fingerprint, and an existing world's
   stored tiles are dropped when one changes (`/worldconfig terraindiffusionBaseModel` and the like).
   Chunks already generated keep the old terrain, so there would be seams where new chunks meet them.

With river control on, the river model replaces the base model, which is then neither loaded nor
needed on disk. The river model is the whole base with the adapter attached, and at strength 0 it
computes exactly the base, since the strength multiplies everything the adapter adds. The draft runs
through it that way (`RiverModel.Bare`), so the base's weights are held once. The river model only
comes in FP16.

## Settings

The routing and the strength are the world's own (above). The rest of how it carves is set in
`ModConfig/vsterraindiffusion.json`, under `RiverControl`, for every world on the machine whose base
model is `rivers-fp16`. (`RiverControl.Strength` there is no longer read: the strength is a world
setting.)

| Setting | Default | What it does |
|---|---|---|
| `MinOrder` | `5` | The smallest Strahler order given. Lower orders are hillside runoff. |
| `Stroke` | `1` | Pixels the rivers are thickened by on each side, as in training (0-3). |
| `Levels` | `true` | Also give each river's water level. |
| `Curves` | `true` | Draw rivers as smoothed, meandering curves along their courses that never bend tighter than 225 m. Off draws them cell by cell, as training and the conditioning lab do. |
| `Valleys` | `true` | Shape a flat-floored valley along every river, never above its level, before the slope detail (above). Needs `Curves` and `Levels`. |
| `RegionPixels` | `1536` | Side of the regions rivers are routed in, in native pixels (a multiple of 3). |
| `HaloPixels` | `1536` | Terrain (the draft or the coarse map) routed around each region, so that a river's order counts catchment beyond the region's edge. |
| `CachedRegions` | `64` | Routed regions kept in memory (about 1.3 MB each). |

Every setting except `CachedRegions` changes the terrain, and so the tile fingerprint.

## Cost

Each latent tile costs, with draft routing:
- a third model call, for the draft (the river model with its adapter off);
- the river model for both steps, with its adapter on;
- a second decoder pass over the draft.

With coarse-map routing only the second item remains: no draft is made, and the rivers are routed on
the coarse map, which the world has already generated.

The rivers of a region are routed on the draft over the region and its halo: with the defaults, 4608
pixels square, three regions by three. The first tiles in a new area therefore wait for that whole
draft. Neighbouring regions share most of it: the draft is kept in region-sized blocks, enough for
one region and a row more.

Measured on an RTX 3060 laptop GPU (6 GB) with TensorRT RTX and the FP16 models, one world per
process, for a 1024² request in new land:

| | Bare world | Rivers, draft routing | Rivers, coarse-map routing |
|---|---|---|---|
| First request | 3.5 s | 94 s (9 regions routed, 5 s of it routing) | 8.8 s (9 regions routed: coarse map 1.6 s, routing 4.4 s) |
| Model call (batch 4) | base: 35 ms | draft: 51 ms; steered: 46-57 ms | steered: 46-57 ms |
| Peak VRAM | 0.96 GB | 1.26 GB | 1.26 GB |

Drawing the rivers as curves adds nothing measurable: shaping a region's rivers and filing their
curves takes 10-35 ms.

Each graph loaded alone (load / working memory at the pipeline's shapes):
- coarse: 151 / 64 MiB;
- decoder: 185 / 164 MiB;
- base: 635 / 136 MiB;
- river model: 829 / 278 MiB.

`tools/VramProfile` measures these. Loading the base model beside the river model, as the first
version did, cost 1.75 GB at peak. ONNX Runtime's CUDA provider is much worse here: 4.3 GB with both,
growing to 5.1 GB as its arenas fragment, and 3-7 times slower.

## How it fits the pipeline

The code is in `src/VSTerrainDiffusion/Pipeline/Rivers/` and `WorldPipeline.Rivers.cs`. It ports
terrain-diffusion's Python and, with `Curves` off, must give the same rivers (`tools/RiverControlCheck`):

| C# | Python (terrain-diffusion) |
|---|---|
| `StreamRouting` | `inference/stream_routing.py`: priority flood, Strahler orders, directions |
| `RiverLevels` | `stream_field.river_cell_levels` and `data/river_profiles.py`: monotone profile fit |
| `StreamField` | `inference/stream_field.py`: regions with a halo, thickened windows |
| `RiverCurves` | (the mod's own: rivers drawn as curves; the lab draws cells) |
| `ControlImage` | `data/control_channels.encode_maps` |
| `DraftTerrain` | (the lab routes the draft without caching it) |

The pipeline's stages:

| Map | What it is |
|---|---|
| `draft_latent_map` | The base's first step (noise seed offset 5819), through the river model with its adapter off. |
| `draft_residual_map` | The draft decoded. |
| `init_latent_map`, `step_latent_map_0` | Both steps, steered through the river model with its adapter on. Its inputs are the base's plus `control` [B, 6, 512, 512] and `control_scale` [B]. |
| `init_residual_map` | Decodes the steered latents as before. |

**Checking the port.** terrain-diffusion's `util_scripts/experiments/mod_river_parity.py` writes
reference data from the Python, and `tools/RiverControlCheck` compares the port against it:
- routing orders, upstream areas and directions;
- levels;
- field windows across region edges and at negative coordinates;
- control images.

All must match bit for bit.

`tools/RiverTerrain` runs the whole pipeline offline, one world per process: `--world steered` (base
model `rivers-fp16`), then `--world bare` (`original-fp16`) in a fresh process (the game keeps memory
between worlds, a known bug). Pass `--device tensorrt-rtx`. terrain-diffusion's `util_scripts/experiments/mod_river_view.py` renders and
measures the two runs' output.

# River base models (experimental)

Two base models carve rivers into the terrain they make: `rivers-fp16` and `riveraware-fp16`. They
do not find rivers themselves. Other mods draw the rivers for them: sneeze's Rivers and Algernon's
Watersheds are built in, and any other mod can use the river input API. See [River inputs](river-inputs.md).
With no source, a river base model makes the terrain it would make without rivers.

- **`rivers-fp16`** is the released 30 m base with a control adapter trained on real rivers
  (terrain-diffusion's conditioning lab, 30 m run 4b, 2026-12-08). For each river the adapter is told:
  - where it runs;
  - how big it is (its Strahler order, as in Hydrography90m);
  - at what level its water lies.

  It then carves the river's valley into the terrain the base model makes.
- **`riveraware-fp16`** is the released base taught to read the rivers itself, with no adapter (see
  below). It takes the same inputs and is run the same way.

This mod used to route rivers of its own on the model's draft or on the coarse map, and steer the model
along them. That code was moved out on 2026-12-19, to become a separate mod one day. Such a mod would draw
its rivers through the river input API like any other.

## Turning it on

1. **Put the model in place.** It has no download location yet, so copy it into the model folder
   (`VintagestoryData/TerrainDiffusionModels/`) under this name:

   | File | Size | SHA-256 |
   |---|---|---|
   | `base_model.rivers.fp16.onnx` | 717282435 bytes | `7114bf0825120645667cb589c2327d1482dc867152eceb0e27f869e193619261` |
   | `base_model.riveraware.fp16.onnx` (experimental) | 508203697 bytes | `07a3619bd0ae8364e7aea7147587f6152dd59b84e2e7351fce8bd5c1595040c1` |

   The first file is terrain-diffusion's `onnx/export_controlled.py` export of the released 30 m base
   and the adapter: `controlled.fp16.64.base_351d1b1a77cf32e1.adapter_d21a5a728efe3ed6.onnx`. If a
   file is missing or its hash differs, the mod tries to download it, fails, and does not start.

   The second file is only needed for `riveraware-fp16` (2026-12-15). That model comes from
   terrain-diffusion's RIVER_AWARE_STACK.md, stage 1, run 3: the base was frozen, and a river convolution
   beside its first layer and a level anchor after it were trained. This file is the epoch-20 EMA,
   exported by `onnx/export_river_aware.py`. It costs the base's own time plus ~0.4 %.

   In validation it held river levels about twice as closely as the adapter: 45 % of river pixels
   within 2 m and 6 m mean error, against 22 % and 13 m. It keeps less fine detail beside the rivers.
   Its fp16 graph matches the fp32 model to 0.02 m on the rivers
   (`util_scripts/experiments/verify_river_aware_graph.py`).

2. **Choose it for the world.** It is the world setting **Base model** (`terraindiffusionBaseModel`)
   in the Terrain Diffusion tab. New worlds default to `riveraware-fp16` (since 2026-12-19; before
   then `original-fp16`, which reads no rivers). A world made before the setting existed keeps the
   original model at its old base precision. The river models are FP16, so like `original-fp16` they
   need a GPU provider: a world set to one on a machine without one does not load.

3. **Choose its strength.** **River adapter strength** (`terraindiffusionRiverControlStrength`) runs
   from 0 to 2 in steps of 0.05. It is stored in hundredths (100 is 1).
   - 0 is the bare model, and 1 the strength the adapter was trained at (the lab's default).
   - At 2 the adapter carves 77 m below the levels and lifts the land between rivers by 93 m on average.
   - For `riveraware-fp16` it scales the river inputs and the level anchor's pull, and 0 is exactly the
     released base.

4. **Choose them when the world is created.** These choices change the terrain, so they are part of the
   tile database's fingerprint. So are the world's river input sources and how each one draws. An
   existing world's stored tiles are dropped when one changes (`/worldconfig terraindiffusionBaseModel`
   and the like). Chunks already generated keep the old terrain, so there would be seams where new
   chunks meet them.

With `rivers-fp16` the river model replaces the base model, which is then neither loaded nor needed
on disk. The river model is the whole base with the adapter attached. The strength multiplies
everything the adapter adds, so at strength 0 the model computes exactly the base (`RiverModel.Bare`).
The base's weights are therefore held once.

## Cost

Both latent steps run through the river model, with the control image of each window. Drawing the
rivers is the river sources' cost: see [River inputs](river-inputs.md).

Measured on an RTX 3060 laptop GPU (6 GB) with TensorRT RTX and the FP16 models:

| | Bare world | Rivers |
|---|---|---|
| Model call (batch 4) | base: 35 ms | steered: 46-57 ms |
| Peak VRAM | 0.96 GB | 1.26 GB |

Each graph loaded alone (load / working memory at the pipeline's shapes):
- coarse: 151 / 64 MiB;
- decoder: 185 / 164 MiB;
- base: 635 / 136 MiB;
- river model: 829 / 278 MiB.

`tools/VramProfile` measures these. ONNX Runtime's CUDA provider is much worse here: 3-7 times slower,
and its arenas fragment.

## How it fits the pipeline

The code is in `src/VSTerrainDiffusion/Pipeline/WorldPipeline.Rivers.cs` and `Pipeline/Rivers/`:

| C# | What it does |
|---|---|
| `IRiverControlSource` | The river inputs' drawing, as the pipeline reads it (`WorldGen/RiverInputDrawing.cs`) |
| `ControlImage` | The adapter's condition image: a port of terrain-diffusion's `data/control_channels.encode_maps`, bit for bit |
| `RiverModel` | The river model, run steered or bare |
| `CoarseRoutingTerrain` | The roughened coarse map Watersheds' streams are routed over (`WorldGen/RoutingSurface.cs`) |

The pipeline's stages:

| Map | What it is |
|---|---|
| `init_latent_map`, `step_latent_map_0` | Both steps, steered through the river model. Its inputs are the base's plus `control` [B, 6, 512, 512] and `control_scale` [B]. |
| `init_residual_map` | Decodes the steered latents as before. |

# River base model (experimental)

`riveraware-fp16` shapes terrain around rivers supplied by other mods. It does not find rivers itself;
sources are sneeze's Rivers, Algernon's Watersheds and any mod using the [river input API](river-inputs.md).
With no source, output equals the terrain without rivers.

Released 30 m base with river conditioning built in, no adapter (RIVER_AWARE_STACK.md stage 1, run 3,
epoch-20 EMA, 2026-12-15): base frozen; river convolution beside the first layer and level anchor after it
trained. Inputs per river: course, Strahler order (as in Hydrography90m), water level. Default for new worlds
since 2026-12-19.

Development builds of 0.12.0 also offered `rivers-fp16`: the base plus a control adapter
(terrain-diffusion conditioning lab, 30 m run 4b), less accurate and 30–60 % slower. Removed 2026-12-22,
before any release; a world made with it is refused.

## Installation

Downloaded on first use into `TerrainDiffusionModels/` from the
[`base-riveraware-fp16-v1`](https://github.com/Techmo2/VS-Terrain-Diffusion/releases/tag/base-riveraware-fp16-v1)
release:

| File | Bytes | SHA-256 |
| ---- | ----- | ------- |
| `base_model.riveraware.fp16.onnx` | 508203697 | `07a3619bd0ae8364e7aea7147587f6152dd59b84e2e7351fce8bd5c1595040c1` |

terrain-diffusion `onnx/export_river_aware.py`. FP16 graph matches FP32 to 0.02 m on rivers
(`util_scripts/experiments/verify_river_aware_graph.py`). A file with a different hash is downloaded again.

## World settings

| Code | Default | Effect |
| ---- | ------- | ------ |
| `terraindiffusionBaseModel` | `riveraware-fp16` | Base model. Worlds created before the setting existed keep the original model at their original precision. FP16 models require a GPU device. |
| `terraindiffusionRiverControlStrength` | 100 | Hundredths, 0–200. 0: the bare base (`RiverModel.Bare`); 100: trained strength. Scales the river inputs and the level anchor's pull. Above 100 untested. |

Both settings, the active river input sources and each source's `Identity` are part of the tile
database fingerprint: changing any of them empties the stored tiles. Chunks already generated keep their
terrain, so new chunks meet them with seams. Set them at world creation.

The river model contains the whole base, so the base model is neither loaded nor required on disk. At
strength 0 the graph computes the base exactly, so the base weights are held once.

## Accuracy

Validation, river pixels:

| Model | Within 2 m of the level | Mean level error |
| ----- | ----------------------- | ---------------- |
| `riveraware-fp16` | 45 % | 6 m |
| Released base | 6 % | 60 m |

`riveraware-fp16` retains less fine detail beside rivers.

## Cost

Both latent steps run through the river model with each window's control image. Drawing rivers is the
sources' cost ([River inputs](river-inputs.md)).

`riveraware-fp16` costs ~0.4 % over the base: on an RTX 3060 laptop (6 GB, TensorRT RTX, FP16 models) a
base model call at batch 4 takes 35 ms, and peak VRAM is 0.96 GB.

Per graph, loaded alone (load / working memory at pipeline shapes; `tools/VramProfile`):

| Graph | Load | Working |
| ----- | ---- | ------- |
| Coarse | 151 MiB | 64 MiB |
| Decoder | 185 MiB | 164 MiB |
| Base | 635 MiB | 136 MiB |

ONNX Runtime's CUDA provider is 3–7× slower here and fragments its arenas.

## Implementation

`src/VSTerrainDiffusion/Pipeline/WorldPipeline.Rivers.cs` and `Pipeline/Rivers/`:

| Type | Role |
| ---- | ---- |
| `IRiverControlSource` | River drawing as read by the pipeline (`WorldGen/RiverInputDrawing.cs`) |
| `ControlImage` | Condition image; bit-exact port of terrain-diffusion `data/control_channels.encode_maps` |
| `RiverModel` | River model, run steered or bare |
| `CoarseRoutingTerrain` | Routing surface (`WorldGen/RoutingSurface.cs`) |

| Stage | Change |
| ----- | ------ |
| `init_latent_map`, `step_latent_map_0` | Run through the river model. Inputs: the base's plus `control` [B, 6, 512, 512] and `control_scale` [B]. |
| `init_residual_map` | Unchanged; decodes the steered latents. |

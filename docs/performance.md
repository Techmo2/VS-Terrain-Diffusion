# Performance

## Backends

Each world runs ONNX Runtime in its own worker process, which exits when the world closes. Backend changes
take effect on the next world load without restarting the game. Only the runtime for the selected backend
is downloaded. The setting is still coded `InferenceDevice`.

| Backend        | Requirements |
| -------------- | ------------ |
| `auto`, `cpu`  | Windows or Linux on x64 or arm64; macOS on Apple silicon |
| `cuda`         | 64-bit Windows or Linux, NVIDIA GPU. CUDA 12: compute 5.0+, driver 525+. CUDA 13: compute 7.5+, driver 580+. Linux: system CUDA toolkit and cuDNN 9. Windows: downloaded if missing (~1 GB). |
| `tensorrt-rtx` | 64-bit Windows or Linux, RTX 30xx or newer (compute 8.6/8.9/12.0/12.1), driver 580+. Runtime 105–140 MB. Builds and caches an engine per model. |
| `migraphx`     | 64-bit Linux, AMD GPU, ROCm 7 and MIGraphX, user in the `render` group. Named `rocm` before 0.12.0-dev.4, still accepted. Compiles each model on first use (minutes), then caches it. If a model fails to compile, turn off `MigraphxFusion`. |
| `openvino`     | 64-bit Linux, SSE4.2 CPU. Accelerates the decoder; other stages run on the CPU. |
| `directml`     | Windows 10 1903+, Direct3D 12 GPU |
| `coreml`       | macOS 10.15+ |

A world set to a backend this machine cannot run stops loading and lists the usable backends. A backend is
never swapped for another, since each makes slightly different terrain. If the runtime cannot be prepared,
the worker fails, or a model will not load or run, the mod tries once more, restarting the worker; a second
failure stops the game with both causes in the log. `/tdiff status` counts restarts.

## Inference settings

World settings in the Terrain Diffusion tab; codes omit the `terraindiffusion` prefix. Fix the backend,
base model and decoder precision once a world is explored: a different backend or precision shifts new
terrain by a few metres against existing chunks; a different base model changes it entirely.

| Code                    | Default         | Effect |
| ----------------------- | --------------- | ------ |
| `InferenceDevice`       | auto            | Inference backend. See [Backends](#backends). |
| `BaseModel`             | riveraware-fp16 | See [Models](#models). |
| `DecoderPrecision`      | fp16            | See [Models](#models). Worlds created before fp16 became the default keep fp32. |
| `RiverControlStrength`  | 100             | `riveraware-fp16` only ([River base model](river-control.md)). |
| `GpuUtilizationPercent` | 100             | Share of time generation may occupy the GPU. See [Stutter](#stutter). |
| `CpuThreads`            | auto            | CPU inference threads. Auto: one per physical core. |
| `OffloadModels`         | off             | One model on the GPU at a time: ~1 GB less VRAM, ~3× tile time. |
| `MigraphxFusion`        | on              | MIGraphX only. Off: the worker sets `MIGRAPHX_DISABLE_REDUCE_FUSION=1` and `MIGRAPHX_DISABLE_POINTWISE_FUSION=1` (unless already set), for GPUs whose MIGraphX compile fails with them. Slower compile; separate compile cache. After restart. |
| `ModelLoadMode`         | file            | `memory`: reads graphs into RAM first (~1 GB more). |
| `ValidateModelHashes`   | on              | Verifies model SHA-256 on load. |
| `DownloadRuntime`       | on              | Downloads ONNX Runtime, OpenVINO and, on Windows, the VC++ runtime if missing. |
| `TileDatabase`          | on              | Stores generated tiles on disk ([Servers](servers.md#tile-database)). |

## Models

Only the selected models are fetched, into `TerrainDiffusionModels/`. FP16 and quantized models require a
GPU device. Unpublished files must be copied by hand; a missing one fails its download and the world does
not load.

| Setting | File | Notes | Source |
| ------- | ---- | ----- | ------ |
| `BaseModel: original-fp32` | `base_model.onnx` | Released model | Download |
| `BaseModel: original-fp16` | `base_model.fp16.onnx` | Largest speed-up; ~4 m mean difference from fp32 | Download |
| `BaseModel: riveraware-fp16` | `base_model.riveraware.fp16.onnx` | Reads supplied rivers at ~0.4 % over the base; without rivers matches `original-fp16` | Download |
| `DecoderPrecision: fp32` | `decoder_model.onnx` | Full precision | Download |
| `DecoderPrecision: fp16` | `decoder_model.fp16.fusable.256.onnx` | | Download |
| `DecoderPrecision: int8` | `decoder_model.int8.onnx` | CPU and OpenVINO | Download |
| `DecoderPrecision: fp8`, `int8-w8a8`, `int8w`, `modelopt-3m` | `decoder_model.<precision>.256.onnx` | Quantization study, for testing | By hand |
| `ClimateModel: seasonal` | `coarse_model.seasonal.onnx` | | Download |
| `ClimateModel: annual` | `coarse_model.onnx` | | Download |

Quantized graphs come from terrain-diffusion `onnx/quantization/`: the FP32 model with
QuantizeLinear/DequantizeLinear pairs; `int8w` quantizes weights only, `modelopt-*` are ModelOpt
mixed-precision searches. Recipes for the published files are in `scripts/`. The FP16 base is the v1
release (`base-fp16-v1`). The FP16 decoder is v1 rewritten by terrain-diffusion `onnx/fusable.py`
(identical maths, fusable by TensorRT, ~8 % faster), published as `decoder-fp16-256-v2`; the release
workflows still build v1. River model files and hashes:
[River base model](river-control.md#installation).

## Memory

[Mod config](configuration.md) keys:

| Key                         | Default | Effect |
| --------------------------- | ------- | ------ |
| `TileCacheMegabytes`        | 256     | Decoded tensor windows across all pipeline stages. |
| `TerrainTileCacheMegabytes` | 256     | Finished terrain tiles. Raise if the log warns of thrashing. |
| `TerrainTileSizeBlocks`     | 0       | Blocks per model run. 0: 128 on CPU, 256 on GPU. Larger tiles raise throughput and first-visit latency. |
| `LatentBatchSize`           | 0       | Base model batch. 0: 1 on CPU, 4 on GPU. |

Building a tile needs large temporary arrays. They are kept and reused for the next tile (at most 384 MB,
released when the world closes) instead of being left to the garbage collector, whose pauses stop every
thread, the renderer included. `/tdiff status` shows them under "Scratch arrays".

## Stutter

In single player the model shares the GPU with the renderer; bursts of chunk generation can drop frames
without blocking the game thread.

`GpuUtilizationPercent` below 100 idles the GPU between runs; generation time scales by its inverse (50 %
doubles tile time). Start at 50 and lower only as needed; too low and generation falls behind a walking
player. `/tdiff gpulimit <percent>` changes it live and saves it to the world.

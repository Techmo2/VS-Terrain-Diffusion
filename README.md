# VS Terrain Diffusion

Vintage Story world generator built on [Terrain Diffusion](https://github.com/xandergos/terrain-diffusion),
a diffusion model trained on Earth elevation and WorldClim climate data. The model supplies terrain,
temperature, precipitation, seasonality and vegetation cover. Lakes are solved from its heights. Rivers
drawn by other mods are carved into the terrain by a river base model.

## Install

Place the release zip in `Mods`. Required on the server; optional on clients, where it keeps the weather
display consistent with the server. Requires Vintage Story 1.22. With Algernon's Watersheds, also install
`vstdwatershedscompat` ([Other mods](docs/other-mods.md#algernons-watersheds)).

ONNX Runtime and the selected models download on first launch, with progress on the loading screen. The
fp32 base and decoder total ~2.3 GB and need ~6 GB of GPU memory. The new-world defaults, the
`riveraware-fp16` base and `fp16` decoder ([River base model](docs/river-control.md)), total ~0.56 GB.

| Platform              | Device (`auto`) | Requires                        |
| --------------------- | --------------- | ------------------------------- |
| Linux + NVIDIA        | CUDA            | CUDA 12 or 13 runtime, cuDNN 9  |
| Windows               | DirectML        | —                               |
| macOS (Apple silicon) | CoreML          | —                               |
| Other                 | CPU             | 10–20× slower than a GPU        |

ROCm, OpenVINO and TensorRT RTX are opt-in; see [Performance](docs/performance.md).

## Quick start

1. In Customize, set **World height** to 512. Lower heights compress terrain above ~1,050 m (256) or
   ~3,200 m (512).
2. Set **Landcover** to 40–60 %. Vanilla's 97.5 % produces a single continent.
3. Create the world. The **Terrain Diffusion** tab defaults need no changes.

## Replaced systems

| System                | Source                                                          |
| --------------------- | --------------------------------------------------------------- |
| Terrain               | Model heightmap, conditioned on the world's ocean map           |
| Climate map           | Model temperature and precipitation, 6.5 °C/km lapse rate, latitude bands |
| Forest and shrub maps | Model moisture and growing season                               |
| Seasons               | Per-location temperature and precipitation seasonality          |
| Lakes                 | Basins filled to their spill level on the model heights         |
| Rivers                | Drawn by Rivers or Watersheds, carved by a river base model      |
| Surface               | Bare rock on steep slopes, talus below them, glacier ice where summers stay below 0 °C |
| Spawn                 | Land matching the world's starting climate                      |

Ores, caves, rock strata, structures and temporal stability are unchanged. **Landform scale** and
**Upheaval rate** have no effect: the generator that reads them is replaced.

## Documentation

| Page                                        | Contents                                                    |
| ------------------------------------------- | ----------------------------------------------------------- |
| [World settings](docs/world-settings.md)    | Terrain Diffusion tab; interaction with vanilla settings    |
| [How it works](docs/how-it-works.md)        | Height mapping, detail amplification, climate, seasons, talus, lakes |
| [Other mods](docs/other-mods.md)            | Rivers, Terrain Sampler, Watersheds; climate API            |
| [River base model](docs/river-control.md)   | `riveraware-fp16`: installation and cost                    |
| [River inputs](docs/river-inputs.md)        | River input API; Rivers and Watersheds sources              |
| [Terrain API](docs/terrain-api.md)          | Sea, coarse map, routing surface and terrain queries        |
| [Performance](docs/performance.md)          | Devices, models, precisions, memory, stutter                |
| [Servers](docs/servers.md)                  | Tile database; pregenerating on another machine             |
| [Commands](docs/commands.md)                | `/tdiff`; debug map                                         |
| [Configuration](docs/configuration.md)      | `ModConfig/vsterraindiffusion.json`                         |

## Building

```bash
./build.sh [configuration]     # Linux, macOS
build.bat [configuration]      # Windows
./install.sh                   # Linux: build and install into the game
```

- Requires the .NET 10 SDK and a Vintage Story install at `/opt/vintagestory`, `~/Vintagestory` or
  `%APPDATA%\Vintagestory`, or at `VINTAGE_STORY`.
- Output: `dist/vsterraindiffusion_<version>.zip` and `dist/vstdwatershedscompat_<version>.zip`.
  Configuration defaults to `Release`.
- `install.sh` deletes every copy of the mod in `~/.config/VintagestoryData/Mods` (matched by the
  `modinfo.json` id, any version or file name), then copies the new zip. It does the same for
  `vstdwatershedscompat` when Watersheds is installed, and removes it otherwise. `VINTAGE_STORY_DATA`
  overrides the data folder. A running game keeps its loaded build until restarted.
- `doxygen` in the repository root builds the code reference into `docs/api/html`.

## Credits

- [xandergos](https://github.com/xandergos): the Terrain Diffusion model, its reference implementation
  and the original Minecraft mod.
- The mixed-precision decoders derive from that MIT-licensed model. Recipes and the upstream copyright
  notice are in [`scripts/`](scripts/).

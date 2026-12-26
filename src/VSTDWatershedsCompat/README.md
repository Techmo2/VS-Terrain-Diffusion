# VS Terrain Diffusion: Watersheds Compatibility

Server-side companion to VS Terrain Diffusion (`vsterraindiffusion`) for Algernon's Watersheds 7.0.6.
Required with Watersheds: a world with Watersheds but without this mod stops at start.

Behaviour: [Other mods](../../docs/other-mods.md#algernons-watersheds) (patches),
[River inputs](../../docs/river-inputs.md#watersheds) (river base models).

## Layout

| Folder         | Contents |
| -------------- | -------- |
| (root)         | `WatershedsCompatModSystem`: installs all patches at `StartPre`, removes them after the chunk thread stops. `WatershedsTakeover`: the main mod's `ITerrainTakeover` for Watersheds (river inputs, hand-over, `/tdiff status` lines). |
| `Terrain/`     | Model heights for Watersheds' terrain, bed valleys, coarse sea, coast fix, dry shallows. |
| `Rivers/`      | Stream reads for the river base models. |
| `Routing/`     | What the network reads while its streams are drawn into the model, owned by the routing: coarse rainfall (`WatershedsRoutingRainfall`), a private landform map (`WatershedsRoutingLandforms`, `VanillaLandformMap`). |
| `WorldClimate/` | What Watersheds reads the climate from outside its routing: the world's climate map, which the model fills. Stream decorations (`WatershedsDecorationClimate`: the chunk's map region); lake ice and terrain sampler answers (`WatershedsTerrainClimate`: any region's map, `WorldClimateRegions`, checked against the game's); shared IL lookups (`RegionMapCalls`). |
| `Scheduling/`  | Database contention, chunk pins, reads through pauses, given-up-chunk guard, column mark. |
| `Determinism/` | Independence from process and worker order: stable hashes, large-chunk flow, path scores, pathing reach, stream validation (`WatershedsValidation`, `WatershedsValidationReach`; built on `PathedStreamGraph` and `WatershedsStreamScale`), stream combination order (`WatershedsStreamOrder`). |

## Coupling to the main mod

- The main mod finds the takeover through `TerrainTakeovers` (`WorldGen/TerrainTakeover.cs`). This mod
  registers it before the main mod's `StartPre` (execute order 0.45 vs 0.5).
- The main mod grants this assembly its internals (`InternalsVisibleTo`). Both build from this repository
  and release together; `modinfo.json` pins the main mod's version.
- Patches resolve Watersheds' types and members by name and check their shapes before patching. A
  mismatch is logged and skips the patch, or stops the world where its terrain cannot be built without it.

## Build

`build.sh` / `build.bat` in the repository root pack `dist/vstdwatershedscompat_<version>.zip`.

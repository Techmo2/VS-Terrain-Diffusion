# Commands

`/terraindiffusion` or `/tdiff`. Requires `controlserver`. Positions are absolute block coordinates.

| Subcommand | Function |
| ---------- | -------- |
| `status` | Device, world scaling, tiles generated, time per pipeline stage, river input sources. |
| `gpulimit [percent]` | Shows the GPU limit and time yielded to it; with a value, sets it and saves it to the world. |
| `here` | Elevation, slope, bioclimate, cover and latitude at the player. |
| `season <x> <z>` | `here` at a position, plus the annual temperature and precipitation cycle. Console-safe. |
| `climate [x z]` | [Climate API](other-mods.md#climate-api) output, including the Köppen class. |
| `column <x> <z>` | Generated block column against the model's values. |
| `rivers [x z]` | Rivers network around a position. |
| `coast [x z]` | Nearest coarse-model sea within ~490 km (64 coarse cells) and a land block on its shore. Defaults to the player, then spawn. |
| `tiles [clear]` | [Tile database](servers.md#tile-database): file, tile count, size, reads, writes. `clear` empties it. |
| `pregen [circle\|square] <radius> [x z]` | Stores every tile within `radius` blocks of `x z` (default spawn). Bare radius: circle. See [Pregenerating](servers.md#pregenerating). |
| `pregen rect <north/south> <east/west> [x z]` | Rectangle with a radius per axis. |
| `pregen [stop]` | Progress; `stop` halts after the current tile. |
| `render <size> [x z] [name]` | Top-down render of the built world over a `size`-block square centred on `x z` (default spawn), generating missing chunks. Output: `z1.png`, `z2.png`, … and `info.json` in `TerrainDiffusionRenders/<name>/`. |
| `render [stop]` | Progress; `stop` halts it. |
| `map` | Debug map address. |

`here` and `season` also report:

- latitude, hemisphere and the calendar season there;
- sea-level temperature (altitude removed) and local lapse rate;
- the latitude band's target temperature and precipitation, and the column's deviation from it.
  Individual columns deviate by several degrees; a consistent offset across many columns indicates a bug.

`here` also names the water the player stands at: the open sea (salt), water below sea level cut off from it
(fresh), a hollow below sea level too small to hold water (dry), or neither, and whether the coarse model has
sea there ([Salt and fresh water](how-it-works.md#salt-and-fresh-water)).

## Debug map

Live, read-only web map of the model output. Enabled by `DebugMapPort` in the
[mod config](configuration.md); listens on loopback unless `DebugMapBindAddress` is changed
(`"0.0.0.0"` exposes the world's terrain to the network). Drag to pan, scroll to zoom, hover for every
layer at a column.

| Group               | Layers |
| ------------------- | ------ |
| Coarse model input  | Requested elevation, temperature, precipitation, seasonality |
| Coarse model output | Elevation, temperature, precipitation, seasonality |
| Full resolution     | Elevation, slope, temperature, precipitation, seasonality, Köppen class, diurnal range, rainfall byte, forest and shrub cover |
| Vanilla             | Built surface height, ocean map, forest map, shrub map |

The map keeps its own history of `DebugMapHistoryTiles` tiles, ~28 KB each.

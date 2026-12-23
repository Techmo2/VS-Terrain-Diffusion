# Other mods

## Map mods

Mods that only replace a map (e.g. Continental World's ocean map) need no integration; the model is
conditioned on the installed map.

## sneeze's Rivers

Rivers generates the rivers; this mod adds lakes only.

- Lakes are solved on the ground left by Rivers' valleys, with every channel, and every chunk Rivers
  cannot answer for, treated as sea. They drain into its rivers and never lie on one; chunk generation
  also rejects (and logs) lake water in any channel column.
- If Rivers is installed but its network cannot be read, no lakes are placed.
- Rivers routes from the coarse model's coast, not the ocean map. It caches each world's zones in
  `RiverCache/`, so a world keeps the coast its rivers were first routed from.
- With the river base model (`riveraware-fp16`), Rivers' channels are drawn for the model,
  which shapes their valleys down to sea level ([River inputs](river-inputs.md#rivers)). With the
  `original` base models, Rivers cuts its own valleys into the terrain.

## Algernon's Terrain Sampler

Height queries from other mods are answered from the model, at the sampler's entry points. Fast Map's
Pregen layer, which draws unexplored land from the sampler, therefore shows this world's terrain. The
sampler's climate and vegetation are unchanged. With Watersheds installed the sampler forwards its samples
to Watersheds, which answers from its own terrain.

Fast Map caches Pregen pages. After updating, delete `ModData/FastMap/<world>/terrain-fallback-*` to
redraw pages drawn from other terrain.

`TerrainSamplerHeight` in the [mod config](configuration.md) selects the source:

| Mode     | Speed   | Source |
| -------- | ------- | ------ |
| `full`   | Slowest | Full-resolution terrain: memory, then [tile database](servers.md#tile-database), then the model |
| `stored` | Medium  | Full resolution from memory or the tile database; coarse model output otherwise |
| `coarse` | Fastest | Coarse model output |

## Algernon's Watersheds

Watersheds replaces terrain generation; this mod supplies it the model heights. Streams and lakes are
Watersheds'; this mod's lakes are disabled. The first load of a new world takes a few minutes while
Watersheds surveys the area around spawn.

With a river base model, Watersheds' streams are drawn for the model, which shapes their valleys.
Watersheds then routes over the routing surface instead of the finished terrain, and its stream beds are
cut into the model ground at chunk build, with valley walls down to them where the model ground stands
higher. Requires a new world: existing worlds keep their routed streams.
See [River inputs](river-inputs.md#watersheds).

### Patches (Watersheds 7.0.6)

| Patch | Effect |
| ----- | ------ |
| Private SQLite caches | Watersheds opens its databases in shared-cache mode, where connections lock whole tables and each conflict sleeps ≥ 150 ms (retrying for up to 30 s). With private caches its WAL databases allow concurrent readers and writers wait in SQLite's busy handler. Fixed multi-minute chunk-generation stalls with idle CPU and GPU. |
| No locks on this mod's map layers | Watersheds locks a map layer while building a region from it, on the chunk thread and for Fast Map pages via Terrain Sampler. This mod's climate, forest and ocean layers read model tiles, so a distant Fast Map page could hold a lock for a full tile generation and block the chunk thread. These layers are thread safe and are no longer locked; vanilla layers still are. |
| Sea-draining streams kept | Building a stream curve, Watersheds traced the coast at its mouth before storing the curve, read the missing curve, threw, and dropped the stream after three retries ("Failed to build ... stream map; falling back to no influence"). The heading now comes from the base curve until the curve exists. |
| Streams drain to the coarse sea | Watersheds ends streams at the ocean map's coast, which the model shore follows only to within one coarse cell (7.68 km). New worlds read the coarse map's sea instead ([River inputs](river-inputs.md#watersheds)). |
| Dry coasts keep their sea | Watersheds' block layer pass raises sub-sea ground in dry climates by up to 20 blocks of rock, as vanilla's does, filling the model's shallow seas. New worlds disable both raises; older worlds keep them. Measured on a desert coast: seabed a median 12 blocks above the model's, over a band 100–250 blocks offshore. |

## Terrain API

Sea, coarse map, routing surface, terrain and climate queries: [Terrain API](terrain-api.md).

## River input API

Drawing rivers for the river base models: [River inputs](river-inputs.md).

## Climate API

`TerrainDiffusion.World.Climate` (also `api.ModLoader.GetModSystem<TerrainDiffusionModSystem>().Climate`)
answers per block column, generating the tile if needed. Server side; null on worlds the mod is not
generating. Call from world generation or a background thread once the world is `Ready`
([Terrain API](terrain-api.md)).

| Member | Returns |
| ------ | ------- |
| `TryGetClimate(x, z, out ClimateRecord)` | Annual temperature, BIO4, precipitation and BIO15 as used by the game; ground elevation; seasonal-cycle channels; diurnal range. False before `Ready`, after the world ends, or on failure. |
| `ClimateRecord.Months()` | Twelve monthly temperatures and precipitation totals. Month 0 follows midsummer. |
| `ClimateRecord.KoppenClass` | Köppen–Geiger class: index into `Koppen.Classes`, or `Koppen.Water` at sea. |
| `ClimateRecord.KoppenMemberships(softness)` | Class weights summing to 1, blended across boundaries. |
| `TryGetCoarseChannels(x, z, span)` | Raw coarse model output (`TerrainClimate.ChannelNames`). |

On `annual` worlds `HasSeasonalCycle` is false, the cycle is approximated and the diurnal range is NaN.
`/tdiff climate [x z]` prints the API output.

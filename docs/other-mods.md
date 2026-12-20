# Other mods

## Map mods

Mods that only replace a map (for example Continental World's ocean map) need nothing special. The
model is conditioned on whatever map is installed.

## sneeze's Rivers

Rivers keeps its own rivers, and this mod adds only its lakes. In new worlds the lakes sit on the
ground Rivers' valleys leave and drain into its rivers. No lake is ever placed on one of its rivers:
lakes are worked out with every channel as sea, a chunk Rivers cannot answer for counts as sea too,
and chunk generation refuses lake water in any channel column (logging it if that ever happens). If
Rivers is installed but its network cannot be read, there are no lakes. Rivers routes from the coast the model
draws, not from the ocean map. It caches each world's zones under `RiverCache/`, so a world keeps the
coast its rivers were first routed from.

With a base model that reads rivers (`rivers-fp16`, `riveraware-fp16`), Rivers' channels are drawn for
the model, which makes their valleys down to sea level. See [River inputs](river-inputs.md). The
`original` base models know nothing of Rivers' rivers: Rivers cuts its own valleys into their terrain.

## Algernon's Terrain Sampler

Other mods' height queries are answered from the model. Fast Map's Pregen layer, which draws
undiscovered land from the sampler, then shows this world's terrain. The answer is taken at the
sampler's own entry points. With Watersheds installed the sampler hands its samples to Watersheds,
whose answers come from Watersheds' own terrain noise. The sampler's climate and vegetation are kept.
Fast Map saves Pregen pages: after updating, delete
`ModData/FastMap/<world>/terrain-fallback-*` so pages drawn from the wrong terrain are made again.

`TerrainSamplerHeight` in the [mod config](configuration.md) picks the source. `full` and `stored` take
a tile from memory, then the [tile database](servers.md#tile-database); only `full` runs the model for
one that is in neither.

| Mode     | Speed      | Source |
| -------- | ---------- | ------ |
| `full`   | Slowest    | Full-resolution decoder output |
| `coarse` | Fastest    | Coarse model output |
| `stored` | Compromise | Full resolution if the tile is in the [tile database](servers.md#tile-database), coarse otherwise |

## Algernon's Watersheds

Watersheds replaces terrain generation, so this mod gives it the model's heights instead of generating
terrain itself. Streams and lakes come from Watersheds, and this mod's lakes are turned off. The first
load of a new world takes a few minutes while Watersheds surveys the area around spawn.

With a base model that reads rivers, Watersheds' streams are drawn for the model, which makes their
valleys. Watersheds then routes over a roughened coarse map instead of the finished terrain, and its
streams' beds are cut into the model's ground at build, with the ground brought down to them in valley
walls where the model stood above them. Start a new world for this: an existing one keeps the streams it
already routed. See [River inputs](river-inputs.md#watersheds).

Five patches to Watersheds 7.0.6. The first two keep it from stalling chunk generation (found
2026-12-19, when it stopped for minutes with the CPU and GPU idle):

- **Its databases open with private caches.** Watersheds opens its SQLite databases in shared-cache
  mode, where connections lock whole tables against each other and a conflict costs at least 150 ms
  (the game's SQLite library sleeps that long before retrying, for up to 30 s). With a dozen threads,
  its threads spent most of their time asleep. With private caches its WAL databases let readers
  run beside the writer, and writers wait in SQLite's own busy handler.
- **This mod's map layers are not locked.** Watersheds locks a map layer while it builds a region's
  map from it: the chunk thread does this, and so do Fast Map's pages, through Terrain Sampler. This
  mod's climate, forest and ocean layers read model tiles, so a far-away Fast Map page could hold a
  layer's lock while a tile was made for it, and the chunk thread waited behind it. These layers are
  thread safe, so Watersheds no longer locks them; vanilla's layers are locked as before.
- **Streams that drain into the sea are kept.** Building a stream's curve, Watersheds traces the coast
  at its mouth before the curve is stored, reads the missing curve and throws; it then logs "Failed to
  build ... stream map; falling back to no influence", retries three times, and leaves the stream out.
  The heading is now taken from the stream's base curve until the curve exists. Every headless test
  world hit this a few hundred times; with the patch none do.
- **Streams drain to the model's sea.** Watersheds ends its streams where the world's ocean map has the
  coast, which the model's shore follows only to within a coarse cell (7.7 km), so streams stopped short of
  the shore or ran on into the sea. In new worlds it reads the coarse map's sea instead, the one the model's
  shore follows. See [River inputs](river-inputs.md#watersheds).
- **Dry coasts keep their sea.** Watersheds replaces vanilla's block layer pass with its own, which raises
  ground below sea level in dry climates by up to 20 blocks of rock, as vanilla's does. New worlds turn
  vanilla's raise off (it filled the model's shallow seas along dry coasts with flat rock), and now
  Watersheds' copy with it; older worlds keep both, as they were generated. Found on a desert coast where
  the sea floor stood a median 12 blocks above the model's, in a band 100 to 250 blocks wide offshore.

## Terrain API

Any mod can ask the model about the world it is generating: where the sea is and the nearest shore,
the coarse map, ground to route rivers over, and the terrain and climate column by column. See
[Terrain API](terrain-api.md).

## River input API

Any mod can draw rivers for the river base models. See [River inputs](river-inputs.md).

## Climate API

On the server, `TerrainDiffusion.World.Climate` answers for any block column, generating its tile if
needed. `api.ModLoader.GetModSystem<TerrainDiffusionModSystem>().Climate` is the same object. It is
null on worlds the mod isn't generating. Call it from world generation or a background thread, once
the world is `Ready` ([Terrain API](terrain-api.md)).

| Member | Returns |
| ------ | ------- |
| `TryGetClimate(x, z, out ClimateRecord)` | Annual temperature, BIO4, rainfall and BIO15 as the game uses them, plus ground elevation, the seasonal-cycle channels and the diurnal range. |
| `ClimateRecord.Months()` | Twelve monthly temperatures and rainfalls. Month 0 is the first after midsummer. |
| `ClimateRecord.KoppenClass` | Köppen–Geiger class, an index into `Koppen.Classes`, or `Koppen.Water` at sea. |
| `ClimateRecord.KoppenMemberships(softness)` | Class weights summing to 1, blended across boundaries. |
| `TryGetCoarseChannels(x, z, span)` | The coarse model's raw output (`TerrainClimate.ChannelNames`). |

On `annual` worlds, `HasSeasonalCycle` is false, the cycle is approximated, and the diurnal range is
NaN. `/tdiff climate [x z]` prints what the API returns.

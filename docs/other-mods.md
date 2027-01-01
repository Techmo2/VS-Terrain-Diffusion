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
sampler reads climate and vegetation from the world's map layers, which the model fills. With Watersheds
installed the sampler forwards its samples to Watersheds; the height is still answered here, and the
companion hands Watersheds the world's climate map for the rest (see the Watersheds patches).

Fast Map caches Pregen pages. After updating, delete `ModData/FastMap/<world>/terrain-fallback-*` to
redraw pages drawn from other terrain.

`TerrainSamplerHeight` in the [mod config](configuration.md) selects the source:

| Mode     | Speed   | Source |
| -------- | ------- | ------ |
| `full`   | Slowest | Full-resolution terrain: memory, then [tile database](servers.md#tile-database), then the model |
| `stored` | Medium  | Full resolution from memory or the tile database; coarse model output otherwise |
| `coarse` | Fastest | Coarse model output |

## Interesting Ore Gen

Deposits are planned for the model's terrain instead of vanilla's (Interesting Ore Gen 3.1.0). Before this, ores of
sedimentary rock such as coal were scarce or missing. Coal is rare by Interesting Ore Gen's own design, about one
large seam per 15 km².

- Planning reads full-resolution terrain up to 1,408 blocks around each chunk, and is never cut off for
  taking too long.
- Chunk previews (translocator searches) skip ores.
- With `ChunksStoredTerrainOnly`, chunks need this wider area stored. Run `/tdiff pregen` with Interesting Ore Gen
  installed to include it.
- Ore in chunks generated before this version stays as it is. A deposit crossing into new chunks can be
  cut off at the edge.

## Algernon's Watersheds

Requires the companion mod `vstdwatershedscompat` (server only), released with this mod. A world with
Watersheds but without the companion stops at start with a message naming it. The companion holds all
Watersheds-specific code: the takeover below and the patches in the table.

Watersheds replaces terrain generation; this mod supplies the model heights. Streams and lakes are
Watersheds'; this mod's lakes are disabled. A new world's first load waits for Watersheds' survey around
spawn.

With a river base model, Watersheds' streams are drawn for the model, which shapes their valleys.
Watersheds routes over the routing surface instead of the finished terrain; its stream beds are cut into
the model ground at chunk build, with valley walls down to them where the ground stands higher. New worlds
only: existing worlds keep their routed streams. See [River inputs](river-inputs.md#watersheds).

### Patches (Watersheds 7.0.6)

| Patch | Effect |
| ----- | ------ |
| Private SQLite caches | Shared-cache mode locks whole tables; each conflict sleeps ≥ 150 ms and retries for up to 30 s. With private caches the WAL databases allow concurrent readers, and writers wait in SQLite's busy handler. Removes chunk-generation stalls with idle CPU and GPU. |
| Database locks waited for | A lock held past the command timeout failed its statement; three failed statements failed the work item, three failed items gave up the chunk, so outcomes depended on machine load. Statements now wait for their lock. Watersheds writes in `BEGIN IMMEDIATE` transactions, so waiting cannot deadlock. |
| No locks on this mod's map layers | Watersheds locks a map layer while building a region from it (chunk thread; Fast Map via Terrain Sampler). This mod's climate, forest and ocean layers read model tiles, so a Fast Map page could block the chunk thread for a full tile generation. These layers are thread safe and no longer locked; vanilla layers still are. |
| Sea-draining streams kept | Watersheds traced the coast at a stream's mouth before storing its curve, read the missing curve, threw, and dropped the stream after three retries ("Failed to build ... stream map; falling back to no influence"). The heading comes from the base curve until the curve exists. |
| Streams drain to the coarse sea | Watersheds ends streams at the ocean map's coast, which the model shore follows only to within one coarse cell (7.68 km). New worlds, and every world whose streams are drawn into the model, use the coarse map's sea ([River inputs](river-inputs.md#watersheds)). |
| Drawn streams routed by the coarse rainfall | With streams drawn into the model, Watersheds weighed each chunk's flow by the game's climate where the region was loaded (terrain tiles, which wait for those streams) or vanilla's climate noise where not. The flow is weighed by `Routing.RainfallAt`, the model's rainfall from the coarse map. |
| Drawn streams eroded by a private landform map | With streams drawn into the model, Watersheds' routing erosion built its region maps behind its region locks from vanilla map layers that other mods lock (GhostChunks), while a terrain tile waited for the result. The erodable-landform weight comes from a private, per-thread copy of vanilla's landform map, checked against it at world start; the region maps are not built. |
| Chunks pinned per work item | A work item pinned only its own chunk and its loaded neighbours. A chunk evicted mid-item was reloaded as a second copy, losing the item's writes; later items threw (`LargeMainStreamPathingData` null) until Watersheds gave up on the chunk and its dependents. Every chunk an item fetches or creates is pinned until the item ends. |
| Reads independent of pauses | During a world generation pause, chunk requests from threads not building a chunk column returned chunks as they stood. Half-built chunk types and drain areas entered permanent caches. Work items wait through pauses; other callers (Terrain Sampler, Fast Map) get no chunk. |
| Erosion sampling independent of process | Erosion slope sample columns came from `HashCode.Combine`, seeded per process, so eroded heights and the streams routed over them changed across server restarts. The hash has a fixed seed. |
| Large-chunk flow independent of worker order | Flow accumulates over iterations, each from the neighbours' previous iteration. Large chunks read the neighbours' current iteration, present only if a worker had reached them. They now iterate as small chunks do. |
| Stream paths independent of worker order | Each path step scores a few chunks ahead. Scores depend on the stream (drain, path so far) but were memoised in one cache shared by all streams. Each step has its own cache. |
| Stream pathing waits for what it reads | The lookahead reads chunks several steps out, but the scheduler waited only for a chunk's four neighbours. Pathing waits for flow in every chunk within its lookahead, and for the large chunks above them. |
| Stream validation independent of worker order | Streams within two chunks conflict: the weaker is truncated or removed, outright if the stronger heads a long enough conflict chain. Watersheds gathered conflicts in hash-set order from the streams still standing, compared current flows, cached chain depths as first computed, and skipped streams another worker was validating. Conflicts are settled from the streams as pathing left them, strongest first; each stronger stream is validated before comparison; validation waits for every chunk it reads. Buffer scans for coarser streams run in a fixed order. |
| Streams combined in a fixed order | A chunk's influencing streams are kept in hash sets ordered by worker timing. A column takes its shape and water surface from the stream lowering it most; ties went to the first in the set. Ties resolve by influence, then width, bed, bank and valley weights (water: by drain). Water and bank blocks are placed in a fixed order; the block layer pass reads streams sorted by drain. |
| Given-up chunks stop the game | A work unit failing three times made Watersheds build the chunk and its dependents from vanilla terrain, permanently. The game stops instead, with Watersheds' error in the log. |
| Dry coasts keep their sea | Watersheds' block layer pass, like vanilla's, raises sub-sea ground in dry climates by up to 20 blocks, filling the model's shallow seas. New worlds disable both raises; older worlds keep them. |
| Stream decorations by the world's climate | Watersheds chose stream-bed stones and plants, bank vegetation and debris, and bed layer blocks by a region climate map it built from vanilla's climate noise, whatever the world's climate. They read the chunk's own region climate map, which the model fills, as vanilla's decoration passes do. |
| Lake ice and terrain sampler by the world's climate | Model climate only. Watersheds built its terrain climate from vanilla's climate noise: lake ice, and the climate colour, temperature and rainfall it answers Terrain Sampler with. It reads the world's climate map of the region instead, computed for regions not yet generated, compared with the game's map as chunks generate (a difference is logged once and shown in `/tdiff status`). Lake ice decodes the temperature at the water's height rather than sea level, as this mod's own water does, so high streams freeze by their own climate. Forest and shrub densities were already the model's; their climate input no longer builds a vanilla map. |

## River Atlas

River Atlas reads this mod's terrain itself and lays its rivers after it, in a chunk pass of its own. No
companion is needed.

- **Streams and lakes.** River Atlas 1.22.806 reads this mod's lake levels in worlds created or adopted with it.
  Streams under 4 blocks wide are routed by them, and can start at a lake's shore or run through a lake.
  River Atlas 1.22.804 and worlds set up with it do not read the lakes, and their streams behave as rivers do below.
- **Rivers and lakes.** Rivers 4 blocks wide or more are planned from this mod's ground without its lakes, so a
  river that reaches a lake above sea level mostly runs a few blocks below the lake's level. Beside the river the
  lake stands behind its own rim, a ring of ground. Where the channel crosses it, the lake is drained. River Atlas
  lowers a river into water it finds standing when the river is at most a few blocks above it, so where a river
  comes down to a lake from above, it ends in the lake.
- **Lakes at sea level.** The large inland ones below 0 m are sea to River Atlas, and its rivers end in them.
- **Mouths.** River Atlas reads every column below 0 m as sea and salts its channels where they meet it, so a
  river ending in a fresh inland lake below sea level has a few salt columns at its mouth.
- **Binding.** River Atlas finds the lakes by reflection, and fails with "could not bind Terrain Diffusion's lake
  solver" when a member is missing. It needs `TerrainDiffusionModSystem._water`, `WorldWater.Settle(int, int)`,
  `SettledWater.LakeTop` and `SettledWater.GroundShift`. `GroundShift` is dead code, always null, and will be
  removed in a future version. Treat a missing `GroundShift` as no shift.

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
| `Cover(record, evaporativeDemandFactor, temperatureShiftC)` | Forest and shrub cover (0–1, map scale) from the forest and shrub map curves, without their noise, clearings or bare-slope rule. The factor scales potential evapotranspiration (1 = open level ground). |
| `MonthMidpointYearRel(month, latitude)` | Calendar `YearRel` of a month's midpoint, following the world's hemisphere setting. |
| `MonthlyClimate.ReconstructInto(…, t, p)` | `Reconstruct` into caller-owned arrays of 12. |
| `MonthlyClimate.FromMonths(t, p)` | Wraps adjusted months (e.g. a slope microclimate) for `Koppen.Classify` and `Koppen.Memberships`. Arrays are not copied. |

On `annual` worlds `HasSeasonalCycle` is false, the cycle is approximated and the diurnal range is NaN.
`/tdiff climate [x z]` prints the API output.

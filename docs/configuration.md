# Configuration

`ModConfig/vsterraindiffusion.json` in the data folder; per machine, not per world. Written on first start.
On every start, missing keys are added, out-of-range values clamped, non-numeric values reset to the
default, and unrecognised enum strings (`HeightMode`, `RainfallBasis`, `OceanMap`, `ClimateMode`,
`TerrainSamplerHeight`) reset to the default. [ConfigLib](https://mods.vintagestory.at/configlib) provides
an in-game editor.

Applied on save: `TerrainSamplerHeight`, `VerboseInference`, `WorldGen.TranslocatorStoredTerrainOnly`,
`WorldGen.ChunksStoredTerrainOnly`. Bare-rock and talus settings: see [Surface](#surface). Everything else
is read when the world generator starts. Keep `WorldGen` fixed once a world is explored; it is part of the
tile database fingerprint, and new chunks would not match old ones.

Per-world settings (terrain, water, device, precision): [World settings](world-settings.md),
[Performance](performance.md).

## Top level

| Key | Default | Range | Effect |
| --- | --- | --- | --- |
| `TerrainSamplerHeight` | `full` | `full`, `stored`, `coarse` | Source for Algernon's Terrain Sampler ([Other mods](other-mods.md#algernons-terrain-sampler)). |
| `TileCacheMegabytes` | 256 | 32–4096 | Decoded tensor windows across all pipeline stages. |
| `LatentBatchSize` | 0 | 0–16 | Base model batch. 0: 1 on CPU, 4 on GPU. |
| `TerrainTileCacheMegabytes` | 256 | 32–4096 | Finished terrain tiles. Must cover everything world generation touches at once (a spawn area spans ~100 tiles), or tiles are evicted in use and regenerated. |
| `TerrainTileSizeBlocks` | 0 | 0, or 64–1024 rounded down to a multiple of 32 | Blocks per model run. 0: 128 on CPU, 256 on GPU. Larger tiles raise throughput and first-visit latency. |
| `DebugMapPort` | 0 | 0, or 1024–65535 (else 0) | [Debug map](commands.md#debug-map) port; 0 disables it. |
| `DebugMapBindAddress` | `127.0.0.1` | | `0.0.0.0` exposes the world's terrain and climate to the network (logged as a warning). |
| `DebugMapHistoryTiles` | 2048 | 64–65536 | Tiles kept by the debug map, ~28 KB each. |
| `VerboseInference` | false | | Logs every tile at notification level. Off: tiles go to the debug log; the main log gets tiles taking ≥ 1 s and ≥ 4× the session average. |

## `WorldGen`

### Height mapping

| Key | Default | Range | Effect |
| --- | --- | --- | --- |
| `HeightMode` | `isotropic` | `isotropic`, `manual`, `auto` | `isotropic`: block height = block width. `manual`: `MetersPerBlockVertical`. `auto`: scales the terrain once per world so the peaks around spawn fill the world height. |
| `MetersPerBlockVertical` | 0 | ≥ 0 | `manual` only. 0 falls back to isotropic. |
| `LinearKneeFraction` | 0.85 | 0.1–0.99 | Share of the height above sea mapped linearly; above it heights compress towards the ceiling. |
| `OceanDepthFraction` | 0.9 | 0.05–1 | Share of the depth below sea level reached by the deepest ocean. The first column past the shore is always one block of water. |
| `SlopeDetailStrength` | 1 | 0–8 | Perlin detail added to slopes. |

`auto` calibration (`HeightMode: "auto"` only):

| Key | Default | Range | Effect |
| --- | --- | --- | --- |
| `TargetPeakFillFraction` | 0.92 | 0.2–1 | Share of the space between sea level and ceiling occupied by the peaks. |
| `PeakQuantile` | 0.995 | 0.5–1 | Elevation quantile treated as the peaks. Lower raises the terrain and clips more summits. |
| `CalibrationRadiusBlocks` | 4096 | 512–4,000,000 | Half-width of the area surveyed around spawn. |
| `CalibrationProbes` | 8 | 0–64 | Full-resolution probes of the tallest coarse cells, each costing ~1 tile. 0 uses `ReliefFactor`. |
| `ReliefFactor` | 1.6 | 1–5 | Assumed peak height over the coarse value when probing is off or fails. |
| `MinAutoExaggeration`, `MaxAutoExaggeration` | 1, 20 | 0.05–100; max ≥ min | Bounds on the calibrated exaggeration. |

### Flat ground

See [Flat ground](how-it-works.md#flat-ground). Changes apply to chunks generated afterwards.

| Key | Default | Range | Effect |
| --- | --- | --- | --- |
| `ShoreDetail` | 3 | 0–8 | Extra block rows per model unit (√m) at sea level, on land and seabed. 0 disables. Recorded per world at creation. |
| `ShoreFade` | 3 | 0.5–20 | e-folding distance of the shore detail, in √m (9 m at 3). High ground and deep sea are offset by `ShoreDetail × ShoreFade` blocks, not reshaped. |
| `DetailAmplification` | 12 | 1–32 | Maximum gain. 1 disables. |
| `DetailAmplificationPercentile` | 90 | 50–99.5 | Percentile of each band's detail raised to one block. |
| `DetailAmplificationAreaBlocks` | 24 | 4–256 | Narrowest flat amplified, in blocks. |
| `DetailAmplificationLargestBlocks` | 192 | 8–1024 | Longest wavelength amplified, crest to crest. Each doubling doubles the terrain read around each tile (192 at 10 m/block: ~2.9 km). |

### Climate and vegetation

| Key | Default | Range | Effect |
| --- | --- | --- | --- |
| `RainfallBasis` | `moisture` | `moisture`, `precipitation` | Source of the 0–255 rainfall byte. `moisture`: precipitation against evaporative demand, discounted for a dry season. `precipitation`: annual mm. |
| `MoistureMedian` | 0.62 | 0.01–100 | `moisture`: tree moisture mapped to mid-scale (measured median over model land). |
| `MoistureSpread` | 1 | 0.1–4 | `moisture`: spread of log tree moisture. |
| `RainfallMedianMm` | 540 | 10–10,000 | `precipitation`: annual mm mapped to mid-scale. |
| `RainfallSpread` | 0.8 | 0.1–4 | `precipitation`: spread of log precipitation. |
| `RainfallBias` | 0 | −1–1 | Added to the final rainfall as a fraction of full scale; shifts every column equally. Vanilla's altitude wetness bonus is cancelled (the model handles orography); 0.05 restores its average. |
| `TemperatureOffsetC` | 0 | −40–40 | Added to every model temperature. |
| `ForestClearings` | 0.8 | 0–1 | Thinning of trees inside vanilla forest-noise clearings (~⅓ of the map, ~1 km patches), squared like density. 0 disables; 1 clears them. |
| `ShrubClearings` | 0.8 | 0–1 | Same for shrubs, from vanilla shrub noise. |

### Seasons

| Key | Default | Range | Effect |
| --- | --- | --- | --- |
| `SeasonalTemperature` | true | | Annual temperature cycle from BIO4 instead of latitude alone. |
| `SeasonalTemperatureStrength` | 1 | 0–4 | Cycle amplitude multiplier. 0: no seasons. |
| `SeasonalPrecipitation` | true | | Annual precipitation cycle from BIO15 (wet and dry seasons). |
| `SeasonalPrecipitationStrength` | 1 | 0–4 | Wet/dry contrast multiplier. |
| `SeasonalPrecipitationFloor` | 0.4 | 0–1 | Minimum dry-season share of a location's rainfall. Binds only where BIO15 exceeds ~100 %. 0 allows rainless months, stalling unirrigated crops. |
| `SeasonHemispheres` | true | | Reverses the cycle south of the equator, matching the game calendar's hemisphere. Off, southern foliage falls in spring. |

### Translocators

| Key | Default | Range | Effect |
| --- | --- | --- | --- |
| `TranslocatorSearchTimeoutSeconds` | 120 | 0–1800 | Restarts a search whose chunk peek never returned. A repaired translocator peeks 9 chunk columns up to 8,000 blocks away 4× per second; the server drops a peek if it cannot pause worldgen within 3.6 s, and the translocator stays on "Warping spacetime..." until its chunk reloads. 0 disables the watchdog. |
| `TranslocatorPeekPauseSeconds` | 30 | 0–120 | Worldgen pause allowed before a peek; 0 keeps the game's 3.6 s. Threads pause only between columns, and columns wait on the model. |
| `TranslocatorMaxRangeBlocks` | 0 | 0–8000 | Search radius cap; 0 keeps the game's 8,000. Smaller links sooner over shorter hops and changes which translocators pair; existing links are kept. |
| `TranslocatorStoredTerrainOnly` | false | | Inspects only candidates whose map region is in memory or the tile database; never runs the model. With pregenerated terrain, translocators link only inside the stored area. |
| `ChunksStoredTerrainOnly` | false | | Holds chunks without stored terrain ungenerated ([Servers](servers.md#beyond-the-stored-area)). |

### Surface

Change only surface dressing, not the terrain, so they apply without a restart: immediately from ConfigLib,
or from the file on the next `/wgen regen`. They affect chunks generated afterwards. `/wgen regenk 2`
regenerates the 5 × 5 chunks around the player; tree placement is decided per map region, which only
`/wgen regen 2` rebuilds (with its structures). `/tdiff here` shows the local slope and bare-rock threshold.

| Key | Default | Range | Effect |
| --- | --- | --- | --- |
| `RescaleBlockLayerAltitudes` | true | | Scales vanilla block layer altitude bands with vertical exaggeration. No effect at isotropic scale. Not reloaded. |
| `BareSlopeRock` | true | | Strips slopes too steep for soil to rock. |
| `BareSlopeDryDegrees` | 35 | 5–85 | Bare-rock threshold where nothing grows. True slope, not exaggerated. |
| `BareSlopeHumidDegrees` | 50 | 5–85 | Bare-rock threshold under closed forest; intermediate climates are blended. |
| `TalusGravel` | true | | Talus below bare faces ([Bare rock and talus](how-it-works.md#bare-rock-and-talus)). Requires `BareSlopeRock`. |
| `TalusReposeDegrees` | 35 | 15–60 | Talus rests only below this slope. |
| `TalusRunoutDegrees` | 27.5 | 5–repose angle | Runout (shadow) angle. Lower reaches further. |
| `TalusLengthMeters` | 500 | 20–5000; ≤ 64 blocks | Maximum runout. |
| `TalusStoneDensity` | 1 | 0–5 | Stone and boulder density multiplier. 0: gravel only. |
| `GlacierIce` | true | | Glacier ice where the warmest month stays below 0 °C. Not reloaded. |

### Structures

| Key | Default | Range | Effect |
| --- | --- | --- | --- |
| `StructureConditioning` | true | | Conditions the coarse model on the climate story structures force (`forceTemperature`, `forceRain`), faded into the surroundings, instead of vanilla overwriting the climate map in a disc. Changes terrain around those structures. |
| `StructureFlatten` | false | | Experimental: also flattens coarse relief where a structure requests flat land. |
| `StructureBasinDepth` | 1 | 0–1 | Experimental: pulls the requested coarse elevation towards sea level where a structure requests flat ground, so the model draws level lowland. Structures vanilla places at sea level are placed on the ground. 0 disables. |
| `StructureElevationNoise` | 0.02 | | Experimental: elevation conditioning noise inside those sites; lower binds tighter; 0 uses the world's. |

### Ocean map and climate conditioning

| Key | Default | Range | Effect |
| --- | --- | --- | --- |
| `OceanMap` | `input` | `input`, `output` | `input`: the model is conditioned on the installed ocean map (vanilla or a mod's), which stays unchanged. `output`: the model generates the continents and the ocean map is rewritten, ignoring landcover, ocean scale and other mods' maps. |
| `LandmaskStrength` | 1 | 0–1 | `input`: weight of the ocean map against the model's own land placement. Below 1 it biases the coastline. |
| `LandmaskNoiseLevel` | 0.1 | 0, or 0.01–8 | `input`: noise level the model is told the landmask carries. **Lower binds tighter** (mixed as `cos(atan n)` conditioning, `sin(atan n)` noise; the inverse of the model's `cond_snr`). Model default 0.5 matches the ocean map over ~88 % of the world; 0.1 reaches 95 %; below 0.1 gains < 2 % and flattens land. 0 uses the model's value. |
| `GlobalClimateStrength` | 1 | 0–1 | Share of the world's global temperature and precipitation applied to the model's conditioning; the rest is applied to its output. 1: an arid world is generated as arid, with matching drainage, vegetation and soil. 0: vanilla behaviour. |
| `ClimateNoiseLevel` | 0 | 0, or 0.01–8 | Noise level for the shifted climate conditioning; lower binds tighter. Used only when global temperature or precipitation is off default. 0 uses the model's value. |
| `LatitudeStrength` | 1 | 0–1 | Strength of the zonal climate conditioning (equatorial rain belt, subtropical deserts, storm track, ice caps) at the game's latitudes. 0: no north–south gradient. |

### Spawn

| Key | Default | Range | Effect |
| --- | --- | --- | --- |
| `StartingClimateSearch` | true | | Places the spawn on land in the world's starting-climate band ([Starting climate](world-settings.md#starting-climate)). False: nearest land. |
| `StartingClimateSearchRadiusBlocks` | 65536 | 512–4,000,000 | Search limit; the closest temperature found is used beyond it. A full search costs a few seconds once per world. |
| `StartingClimateNorthSouthCost` | 2 | 1–100 | Distance penalty along Z (latitude) relative to X. |
| `SpawnMaxBlocksAboveSea` | 10 | 1–256 | Maximum spawn height above sea level; the climate is judged there. |

### Overrides

Override the world's own settings on every world this machine loads. Defaults defer to the world.

| Key | Default | Range | Effect |
| --- | --- | --- | --- |
| `ClimateMode` | `""` | `""`, `full`, `off` | Overrides **Climate**. |
| `ScaleOverride` | 0 | 0, or 1–16 | Overrides **Scale**: divisor of the 30 m native pixel (3 = 10 m/block). Values above 6 are only available here. |
| `VerticalExaggerationOverride` | 0 | 0, or 0.05–20 | Overrides **Vertical exaggeration**. In `auto` height mode, multiplies the calibrated value. |

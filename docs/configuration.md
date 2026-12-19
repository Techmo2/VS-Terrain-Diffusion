# Configuration

`ModConfig/vsterraindiffusion.json` in the data folder. The mod writes it on first start, then on every
start fills in missing keys and pulls out-of-range values back into range. With
[ConfigLib](https://mods.vintagestory.at/configlib) installed, the same fields get an in-game screen.

`TerrainSamplerHeight`, `VerboseInference`, `WorldGen.TranslocatorStoredTerrainOnly` and
`WorldGen.ChunksStoredTerrainOnly` apply on save.
Everything else is read when the world generator starts. Keep `WorldGen` fixed once a world is
explored, or new chunks won't match old ones.

Per-world settings (terrain, water, device, precision) aren't in this file. See
[World settings](world-settings.md) and [Performance](performance.md).

Below is the default file with a comment on every field. JSON doesn't allow comments, so copy values
from it rather than the whole file.

## The file

```jsonc
{
  // How this mod answers Algernon's Terrain Sampler. Can be "full", "coarse" or "stored". 
  // Full (Slowest) - Using the full resolution decoder output. 
  // Coarse (Fastest) - Using the low resolution coarse model output.
  // Stored (Compromise) - Using full resolution decoder output if it already exists in the tile database, coarse otherwise.
  "TerrainSamplerHeight": "full",

  // Total megabytes of decoded tensor windows kept across all pipeline stages.
  "TileCacheMegabytes": 256,

  // Number of latent windows sent through the base model together. Zero chooses one on CPU and
  // four on GPU. Larger batches improve GPU utilisation but need more working memory.
  "LatentBatchSize": 0,

  // Megabytes of finished terrain tiles to keep. This has to cover everything world generation
  // touches at once - a spawn area alone can span a hundred tiles - or tiles get evicted while
  // still in use and have to be rebuilt from scratch.
  "TerrainTileCacheMegabytes": 256,

  // Side length, in blocks, of the terrain generated per model query. Zero chooses 128 on CPU and
  // 256 on GPU. Larger values spread the model's latency over more chunks at the cost of a longer
  // stall on first visit. Explicit values are rounded down to a multiple of 32 and clamped to
  // 64-1024.
  "TerrainTileSizeBlocks": 0,

  // Port for the debug map: a small read-only web page showing the model's heightmap and climate
  // maps as tiles are generated, with a layer picker, a pannable view and a per-column readout.
  // 0, the default, opens no port at all. See /tdiff map for the address once it is running.
  "DebugMapPort": 0,

  // Address the debug map listens on. Loopback by default, so only this machine can reach it.
  // "0.0.0.0" exposes the world's terrain and climate to anything that can reach the port; the
  // server logs a warning if you do.
  "DebugMapBindAddress": "127.0.0.1",

  // How many generated tiles the debug map remembers, at about 28 KB each; the oldest are dropped
  // past this. It keeps its own record because the generator's tile cache drops a tile as soon as
  // it has moved on, which is exactly when you want to look at it.
  "DebugMapHistoryTiles": 2048,

  // Log a line at notification level for every terrain tile generated. Very noisy; useful when
  // profiling. With this off those lines still go to the debug log, and the main log gets one only
  // when a tile takes at least a second and at least four times the session's average - a stall
  // worth explaining, rather than the model doing its job.
  "VerboseInference": false,

  "WorldGen": {

    // ---- Height and scale -------------------------------------------------------------------

    // How elevation in metres becomes blocks of height.
    //   "isotropic" - a block is as tall as it is wide, so the landscape is at true scale in
    //                 every direction. This is the default and what the Minecraft mod does.
    //   "manual"    - use MetersPerBlockVertical below.
    //   "auto"      - measure the region's peaks once per world and stretch the terrain to fill
    //                 the world height. Suits short worlds, at the cost of exaggerated relief.
    "HeightMode": "isotropic",

    // manual: metres of elevation per block of height. Zero falls back to isotropic.
    "MetersPerBlockVertical": 0.0,

    // ---- Height calibration (only used when HeightMode is "auto") ---------------------------

    // How much of the space between sea level and the world ceiling the region's tall peaks
    // should occupy. Leave a little room, or the summits flatten against the ceiling.
    "TargetPeakFillFraction": 0.92,

    // Which elevation quantile counts as a "tall peak". 0.995 means the top half percent of the
    // surveyed area reaches the ceiling; lowering it makes the whole landscape taller and clips
    // more summits.
    "PeakQuantile": 0.995,

    // Half-width, in blocks, of the area surveyed around spawn. This should cover the part of the
    // world you expect to explore: surveying a whole continent lets a distant mountain range
    // decide the scale and leaves your own surroundings flat.
    "CalibrationRadiusBlocks": 4096,

    // How many full-detail probes to run on the tallest surveyed cells. The survey itself only
    // sees terrain averaged over several kilometres, so peaks need measuring at full resolution.
    // Each probe costs about as much as one terrain tile, once per world. Zero skips probing and
    // falls back to ReliefFactor.
    "CalibrationProbes": 8,

    // Assumed ratio of true peak height to the coarse survey's value, used when probing is
    // disabled or fails.
    "ReliefFactor": 1.6,

    // Bounds on the vertical exaggeration calibration is allowed to choose.
    "MinAutoExaggeration": 1.0,
    "MaxAutoExaggeration": 20.0,

    // ---- Terrain shape ----------------------------------------------------------------------

    // Fraction of the available height mapped perfectly linearly. Above the knee the curve bends
    // over so that arbitrarily tall model peaks still fit under the ceiling; the closer this is
    // to 1 the more faithful the summits and the harder they clip.
    "LinearKneeFraction": 0.85,

    // Fraction of the space below sea level that the deepest ocean reaches. It scales the whole
    // sea-floor curve except its shallow end, which is pinned to the waterline so that the first
    // column past the shore is one block of water at any world height.
    "OceanDepthFraction": 0.9,

    // Multiplies the Perlin detail added to sloped ground. The model resolves features down to
    // one native pixel, so hillsides need roughness of their own; raise for craggier slopes.
    "SlopeDetailStrength": 1.0,

    // Extra block rows per unit of the model's own height (the square root of metres) at the
    // waterline, on land and sea floor alike. The model squares its heights on output, which
    // crushes the first few metres of every coast into one wide flat row with a lip behind it;
    // rows spaced in its own units give coasts an even slope and shelving shallows instead. 0 turns
    // it off. Recorded in a world when it is created; existing worlds keep what they were
    // generated with.
    "ShoreDetail": 3.0,

    // How far the shore detail reaches, in square-root-of-metres: it falls by a factor of e every
    // this many units (9 m at 3) and is mostly gone by 60 m. High ground and deep sea end up moved
    // by ShoreDetail x ShoreFade blocks, 9 at the defaults, not reshaped.
    "ShoreFade": 3.0,

    // Slope Dependent Detail Amplification. On flat ground the model's bumps, dips and swells are
    // often too small to make a block of difference, so wide plains come out dead level. The detail
    // is split into sizes an octave apart, and where the ground would come out flat each size is
    // multiplied, by at most this factor, until the chosen percentile of the detail reaches one
    // block; larger detail grows by the same factor and ends up taller than a block. Ground keeps
    // its average height and tilt. 1 turns it off. Changes the chunks generated after the change.
    "DetailAmplification": 12.0,

    // Which share of a flat's detail, by size, is brought up to one block, in percent: at 90 the
    // largest tenth stands a block or more above or below its surroundings once amplified.
    "DetailAmplificationPercentile": 90.0,

    // The narrowest flat amplified, in blocks across: where the tilt already steps the ground into
    // terraces narrower than this, it is left alone. Wider detail is judged across its own width.
    "DetailAmplificationAreaBlocks": 24,

    // The widest detail amplified, in blocks from one crest to the next. Each doubling reads the
    // terrain twice as far around every tile (192 at 10 m/block: about 2.9 km).
    "DetailAmplificationLargestBlocks": 192,

    // ---- Climate and vegetation --------------------------------------------------------------

    // What the game's 0-255 rainfall byte is built from.
    //   "moisture"      - the model's aridity: precipitation measured against how much the
    //                     climate can evaporate, discounted for a dry season. This is what
    //                     actually decides whether ground is bare, and it stops warm-but-rainy
    //                     and cold-but-dry places from reading as the same.
    //   "precipitation" - annual millimetres alone.
    "RainfallBasis": "moisture",

    // moisture: the tree-moisture value that maps to the middle of the rainfall scale. The
    // default is the measured median over the model's land.
    "MoistureMedian": 0.62,

    // moisture: spread of log tree-moisture across the model's land.
    "MoistureSpread": 1.0,

    // precipitation: annual millimetres that map to the middle of the rainfall scale.
    "RainfallMedianMm": 540.0,

    // precipitation: spread of the model's log precipitation over land.
    "RainfallSpread": 0.8,

    // Added to the final rainfall as a fraction of full scale. Zero leaves the model's own answer
    // alone; raise for a wetter world, lower for a drier one.
    //
    // The climate map cancels Vintage Story's own "higher ground is wetter" bonus, because the
    // model already handles orography properly, and this used to default to 0.05 to put that
    // bonus's average back. It read as a world too lush everywhere, so the compensation is now
    // opt-in.
    //
    // Reach for this before "MoistureMedian": it moves every column by the same amount, where the
    // moisture calibration shifts a log-normal and so bites hardest where it is already dry.
    "RainfallBias": 0.0,

    // Degrees Celsius added to every model temperature, for a warmer or colder world.
    "TemperatureOffsetC": 0.0,

    // How far vanilla's forest noise opens the model's woods into fields and glens, 0 to 1. About a
    // third of vanilla's map is open ground, in patches roughly a kilometre across; trees there are
    // thinned by this fraction (then squared, like the density above). 0 turns it off; 1 leaves the
    // open patches bare.
    "ForestClearings": 0.8,

    // The same for shrubs, from vanilla's own shrub noise.
    "ShrubClearings": 0.8,

    // ---- Seasons -------------------------------------------------------------------------------

    // Swing temperature through the year using the model's temperature seasonality (BIO4) rather
    // than from latitude alone, which is all vanilla has to go on. Continental interiors then get
    // hard winters and hot summers while maritime and tropical climates at the same latitude stay
    // even. Latitude still shows through, because a polar climate is a strongly seasonal one.
    "SeasonalTemperature": true,

    // Multiplies the modelled seasonal temperature swing. Zero gives a world with no seasons.
    "SeasonalTemperatureStrength": 1.0,

    // Swing rainfall through the year using the model's precipitation seasonality, so monsoon
    // climates get a real wet and dry season rather than drizzling evenly all year.
    "SeasonalPrecipitation": true,

    // Multiplies the modelled wet/dry season contrast.
    "SeasonalPrecipitationStrength": 1.0,

    // Least share of a place's yearly rainfall the dry season falls to. A safety rail rather
    // than a tuning knob: at the default strength it only binds where the model's seasonality is
    // extreme (BIO15 above roughly 100%). 0 removes it, and those places then go months with no
    // rain at all, which stalls unirrigated crops until the rains return.
    "SeasonalPrecipitationFloor": 0.4,

    // ---- Translocators -------------------------------------------------------------------------

    // How long a translocator may wait for a chunk peek that never came back before starting its
    // search again, in seconds. 0 turns the watchdog off.
    //
    // A repaired translocator hunts for its partner four times a second by generating nine chunk
    // columns somewhere up to 8000 blocks away and throwing them away again. The server abandons
    // one of those if it cannot pause every worldgen thread within 3.6 seconds - which a thread
    // waiting on the model can easily exceed - and the translocator has already cleared the flag
    // that would make it try again, so it stays on "Warping spacetime..." until its chunk is
    // unloaded and read back from disk.
    "TranslocatorSearchTimeoutSeconds": 120,

    // How long the server may wait for terrain generation to stop before inspecting a candidate
    // location, in seconds. 0 keeps the game's own 3.6.
    //
    // Worldgen threads only come to rest between chunk columns, and a column here waits on the
    // model behind a single inference gate, so several queued threads routinely take longer than
    // 3.6 s. The server then discards the peek - after generating its terrain - and the search
    // starts over. Nothing can cut a column short, so waiting is the only option left.
    "TranslocatorPeekPauseSeconds": 30,

    // Caps how far a translocator looks for its partner, in blocks. 0 keeps the game's own 8000.
    //
    // A smaller ring searches ground that is more likely to be generated and still cached, so it
    // links sooner, but its hops are shorter and it changes which translocator links to which.
    // Links a world has already made are kept.
    "TranslocatorMaxRangeBlocks": 0,

    // Only inspect translocator search candidates whose terrain is already in memory or the tile
    // database - the candidate's whole map region, which a found ruin generates for real - so the
    // search never runs the model. Other candidates are passed over at no cost. For a server with
    // pregenerated terrain: translocators then only link inside the stored area, and one with none
    // of it 400 to 8000 blocks away keeps searching. Takes effect immediately.
    "TranslocatorStoredTerrainOnly": false,

    // Only generate chunks whose terrain is already in the tile database. Past the stored area
    // chunk columns are held, ungenerated, so players see the edge of the world there instead of
    // the server stalling while the model runs. For a server with pregenerated terrain: a later
    // /tdiff pregen widens the area without a restart. Saved chunks load as usual. Blocking loads
    // (the spawn area at startup, a mod's LoadChunkColumnPriority) still generate. Takes effect
    // immediately.
    "ChunksStoredTerrainOnly": false,

    // Swing the year the opposite way south of the equator. On by default, and not really
    // optional: Vintage Story already does this. Its calendar takes the hemisphere from the sign of
    // the same latitude this mod reads, and shifts the year half a turn for the southern one, which
    // is what decides foliage, crop growth and everything else that asks what season it is. Off,
    // the southern hemisphere gets leaves that fall in the spring, because only the temperature
    // curve stayed northern. There is no world it is right to turn off: the game's hemisphere does
    // not depend on LatitudeStrength, and on a "Patchy" world it reports one hemisphere everywhere
    // so the setting does nothing anyway.
    "SeasonHemispheres": true,

    // ---- Surface ---------------------------------------------------------------------------

    // Stretch the altitude bands of vanilla's surface block layers to match the terrain height,
    // so that hills which are only tall because of vertical exaggeration are not surfaced as bare
    // alpine gravel. Has no effect at isotropic scale, where the bands already line up.
    "RescaleBlockLayerAltitudes": true,

    // Leave slopes too steep to hold soil as bare rock. The threshold comes from the model's own
    // moisture, because roots are what keep a hillside from shedding its soil.
    "BareSlopeRock": true,

    // The steepest slope, in degrees, that holds soil where nothing grows (desert, steppe) and
    // where everything grows (closed forest). Climates in between are blended. Slopes are real
    // ones: in a vertically exaggerated world the blocks look steeper than this.
    "BareSlopeDryDegrees": 35.0,
    "BareSlopeHumidDegrees": 50.0,

    // Lay the debris that weathers off bare rock faces at their feet: a sheet of gravel that
    // breaks up towards the toe, loose stones on it, boulders gathering at its edge and a few
    // rolled on beyond. Needs BareSlopeRock. See "Talus" in how-it-works.md.
    "TalusGravel": true,

    // Talus rests only on ground gentler than its angle of repose (field talus: 31 - 37 degrees).
    "TalusReposeDegrees": 35.0,

    // A face's debris reaches as far as a line at this angle from its top carries over level
    // ground, so taller faces feed longer aprons. 27.5 is the lowest rockfall shadow angle Evans
    // and Hungr (1993) found; measured values run from 27 to 37. Lower reaches further.
    "TalusRunoutDegrees": 27.5,

    // The furthest debris runs from any face, however tall; never more than 64 blocks.
    "TalusLengthMeters": 500.0,

    // Loose stones, loose boulders and big boulders on talus, as a multiple of the default.
    // 0 leaves the gravel alone.
    "TalusStoneDensity": 1.0,

    // Cap ground whose warmest month never rises above freezing with glacier ice, so ice fields
    // look permanent rather than like a winter that has not melted yet.
    "GlacierIce": true,

    // ---- Coastlines ----------------------------------------------------------------------------

    // Which way the world's ocean map and the model's terrain are made to agree.
    //
    // "input" conditions the model on the ocean map, so the world's "Land cover" and "Ocean scale"
    // settings decide where the sea is and the model decides what the coast, the shelf and the
    // mountains behind them look like. Because it reads whatever ocean map is installed rather than
    // vanilla's in particular, a mod that supplies its own — Continental World, say — is honoured
    // on the same terms, and the map itself is left alone for everything else that reads it.
    //
    // "output" is the reverse: the model invents its own continents from real-world terrain and the
    // ocean map is rewritten to match, ignoring the world settings and overwriting any other mod's.
    "OceanMap": "input",

    // input: how completely the ocean map overrides the model's own sense of where land belongs,
    // from 0 (ignored) to 1. Below 1 the map biases the coastline rather than setting it.
    "LandmaskStrength": 1.0,

    // input: how much noise the model is told the landmask carries. LOWER BINDS IT MORE TIGHTLY —
    // it is mixed as cos(atan(n)) conditioning against sin(atan(n)) noise, so it runs the opposite
    // way to the name cond_snr it has in the model's own config. The model ships 0.5, which
    // reproduces the ocean map over about 88% of the world; 0.1 gets that to 95%. Below 0.1 the
    // gain is under 2% and the conditioning starts flattening the land it does keep. Zero uses the
    // model's own value.
    "LandmaskNoiseLevel": 0.1,

    // ---- Global climate --------------------------------------------------------------------------

    // How much of the world's "Global temperature" and "Global precipitation" settings is built into
    // the climate the model is conditioned on, from 0 to 1. The rest is applied to the model's output
    // afterwards, so the world reads the same either way; what changes is whether the model knew. At
    // 1 an arid world is drawn as an arid world, with the drainage, vegetation and soils to match; at
    // 0 it is a temperate world with its rainfall scaled down on the way out, which is what this mod
    // used to do and what vanilla does.
    "GlobalClimateStrength": 1.0,

    // How much noise the model is told the shifted climate carries. LOWER BINDS IT MORE TIGHTLY, on
    // the same inverted scale as LandmaskNoiseLevel. Only consulted when one of the two settings is
    // off its default, so an ordinary world keeps the model's own climate character. Zero uses the
    // model's own value for every world, and is the default: unlike the landmask, the climate
    // conditioning already tracks what it is asked for closely at the model's own setting.
    "ClimateNoiseLevel": 0.0,

    // ---- Latitude ------------------------------------------------------------------------------

    // How much of a north-south climate gradient the world gets, from 0 to 1.
    //
    // The model's climate is a real climatology - continents, maritime coasts, rain shadows,
    // altitude - but nothing in it knows which way is north, so left alone it puts the cold places
    // wherever its noise put them and the world's "polarEquatorDistance" means nothing. At 1 the
    // equator, the subtropical deserts, the mid-latitude storm track and the ice caps are
    // conditioned into the model at the latitudes the game says they belong, and everything the
    // model knows about coasts and mountains happens WITHIN those bands. At 0 the world is
    // unrooted, which is what the mod did before 0.5.
    //
    // Which block is at which latitude is read from Vintage Story, not invented here, so day
    // length, midnight sun and the hemispheres all agree with the snow line for free.
    "LatitudeStrength": 1.0,

    // ---- Spawn ---------------------------------------------------------------------------------

    // Honour the world's "Starting climate" setting by placing the spawn on land whose modelled
    // temperature falls in the chosen band (hot 28-32 C, warm 19-23, temperate 6-14, cool -5 to 1,
    // icy -15 to -10). Vanilla implements that setting by shifting its own climate map, which
    // cannot be done to a model that predicts a specific world, so the player moves instead.
    // False spawns you on the nearest land whatever its climate.
    "StartingClimateSearch": true,

    // How far from the middle of the map the search may look, in blocks. It stops as soon as it
    // finds matching land, so this is only the point at which it gives up and takes the closest
    // temperature it saw. Searching the full radius costs a few seconds once per world.
    "StartingClimateSearchRadiusBlocks": 65536,

    // How much more reluctant the search is to move the spawn north or south than east or west.
    // Distance along Z decides latitude in Vintage Story, and past the world's polar distance it
    // buys midnight sun and polar night; distance along X costs nothing at all. At 2 the search
    // will go twice as far east for the same climate before it heads for a pole.
    "StartingClimateNorthSouthCost": 2.0,

    // ---- World creation overrides ------------------------------------------------------------
    // These three override the world's own Terrain Diffusion settings on every world this machine
    // loads. Leave them at their defaults to use the world's.

    // How much of the climate the model drives: "full" for model temperature, rainfall and
    // vegetation with no latitude bands, "off" to leave Vintage Story's climate alone. Empty uses
    // the world's own setting, which also defaults to full.
    "ClimateMode": "",

    // Overrides the world's "Resolution" setting. It is a divisor of the model's native
    // 30 m pixel, so 1 is 30 m per block, 2 is 15 m, 3 (the default) is 10 m, 4 is 7.5 m. Zero uses the
    // world setting; values above 6 are only reachable from here. Finer costs generation time and
    // shrinks the world you can walk across; the climate map no longer limits it.
    "ScaleOverride": 0,

    // Overrides the world's "Vertical exaggeration" setting. Zero uses the world setting. In auto
    // height mode this multiplies the calibrated height rather than setting it outright.
    "VerticalExaggerationOverride": 0.0
  }
}
```

## Changing bare rock and talus while playing

The bare-rock settings (`BareSlopeRock`, `BareSlopeDryDegrees`, `BareSlopeHumidDegrees`) and the talus
settings (`TalusGravel`, `TalusReposeDegrees`, `TalusRunoutDegrees`, `TalusLengthMeters`,
`TalusStoneDensity`) change only how the surface is dressed, never the terrain, so they don't need a
restart:

- In ConfigLib's settings screen they apply at once.
- In `vsterraindiffusion.json` they are read again on the next `/wgen regen`.

Either way they reach chunks generated from then on. To redo the chunks around you, run
`/wgen regenk 2` (5×5 chunks; the number is chunks each way). Where trees may grow is decided per map
region, which `regenk` keeps: `/wgen regen 2` rebuilds the region too, and its structures with it.
`/tdiff here` shows the slope where you stand and the slope bare rock starts at.

## Ranges

**Clamped to** is the hard limit enforced on load. A value that isn't a number is reset to the
default. **Useful** is where a setting does something worth having.

| Field | Clamped to | Useful | Default |
| --- | --- | --- | --- |
| `DebugMapPort` | 0, or 1024 – 65535 | 8088 | 0 (off) |
| `DebugMapHistoryTiles` | 64 – 65536 | 512 – 8192 | 2048 |
| `TileCacheMegabytes`, `TerrainTileCacheMegabytes` | 32 – 4096 | 128 – 1024 | 256 |
| `LatentBatchSize` | 0 – 16 | 0 – 4 | 0 |
| `TerrainTileSizeBlocks` | 0, or 64 – 1024 rounded down to a multiple of 32 | 0, or 128 – 512 | 0 |
| `TargetPeakFillFraction` | 0.2 – 1 | 0.8 – 0.95 | 0.92 |
| `PeakQuantile` | 0.5 – 1 | 0.99 – 0.999 | 0.995 |
| `CalibrationRadiusBlocks` | 512 – 4 000 000 | 2048 – 16384 | 4096 |
| `CalibrationProbes` | 0 – 64 | 4 – 16 | 8 |
| `ReliefFactor` | 1 – 5 | 1.3 – 2 | 1.6 |
| `MinAutoExaggeration`, `MaxAutoExaggeration` | 0.05 – 100 (max is raised to min if lower) | 1 – 4, 4 – 30 | 1, 20 |
| `MetersPerBlockVertical` | 0 or greater | 5 – 30 | 0 |
| `LinearKneeFraction` | 0.1 – 0.99 | 0.7 – 0.95 | 0.85 |
| `OceanDepthFraction` | 0.05 – 1 | 0.6 – 1 | 0.9 |
| `SlopeDetailStrength` | 0 – 8 | 0.5 – 2 | 1 |
| `BareSlopeDryDegrees`, `BareSlopeHumidDegrees` | 5 – 85 | 25 – 45, 35 – 60 | 35, 50 |
| `TalusReposeDegrees` | 15 – 60 | 31 – 38 | 35 |
| `TalusRunoutDegrees` | 5 – the repose angle | 27 – 37 | 27.5 |
| `TalusLengthMeters` | 20 – 5000 (and 64 blocks) | 200 – 1000 | 500 |
| `TalusStoneDensity` | 0 – 5 | 0.5 – 2 | 1 |
| `ShoreDetail` | 0 – 8 | 1 – 4 | 3 |
| `ShoreFade` | 0.5 – 20 | 2 – 6 | 3 |
| `DetailAmplification` | 1 – 32 | 6 – 24 | 12 |
| `DetailAmplificationPercentile` | 50 – 99.5 | 75 – 95 | 90 |
| `DetailAmplificationAreaBlocks` | 4 – 256 | 16 – 64 | 24 |
| `DetailAmplificationLargestBlocks` | 8 – 1024 | 96 – 384 | 192 |
| `MoistureMedian` | 0.01 – 100 | 0.4 – 0.9 | 0.62 |
| `MoistureSpread`, `RainfallSpread` | 0.1 – 4 | 0.7 – 1.4, 0.6 – 1.2 | 1, 0.8 |
| `RainfallMedianMm` | 10 – 10 000 | 300 – 900 | 540 |
| `RainfallBias` | -1 – 1 | -0.1 – 0.1 | 0 |
| `TemperatureOffsetC` | -40 – 40 | -5 – 5 | 0 |
| `ForestClearings` | 0 – 1 | 0.5 – 1 | 0.8 |
| `ShrubClearings` | 0 – 1 | 0.5 – 1 | 0.8 |
| `SeasonalTemperatureStrength`, `SeasonalPrecipitationStrength` | 0 – 4 | 0.5 – 1.5 | 1 |
| `SeasonalPrecipitationFloor` | 0 – 1 | 0.3 – 0.6 | 0.4 |
| `TranslocatorSearchTimeoutSeconds` | 0 – 1800 | 90 – 300 | 120 |
| `TranslocatorPeekPauseSeconds` | 0 – 120 | 20 – 60 | 30 |
| `TranslocatorMaxRangeBlocks` | 0, or up to 8000 | 0, or 1500 – 3000 | 0 |
| `TranslocatorStoredTerrainOnly` | true / false | true with pregenerated terrain | false |
| `ChunksStoredTerrainOnly` | true / false | true with pregenerated terrain | false |
| `LandmaskStrength` | 0 – 1 | 0.8 – 1 | 1 |
| `LandmaskNoiseLevel` | 0, or 0.01 – 8 | 0.05 – 0.5 | 0.1 |
| `GlobalClimateStrength` | 0 – 1 | 0.5 – 1 | 1 |
| `ClimateNoiseLevel` | 0, or 0.01 – 8 | 0, or 0.1 – 0.5 | 0 |
| `LatitudeStrength` | 0 – 1 | 0, or 0.5 – 1 | 1 |
| `StartingClimateSearchRadiusBlocks` | 512 – 4 000 000 | 16384 – 262144 | 65536 |
| `StartingClimateNorthSouthCost` | 1 – 100 | 1 – 4 | 2 |
| `ScaleOverride` | 0, or 1 – 16 | 0, or 1 – 6 | 0 |
| `VerticalExaggerationOverride` | 0, or 0.05 – 20 | 0, or 0.5 – 2 | 0 |

An unrecognised `HeightMode`, `RainfallBasis`, `OceanMap` or `ClimateMode` falls back to its default.

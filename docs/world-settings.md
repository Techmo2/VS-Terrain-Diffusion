# World settings

Set in the Customize screen's **Terrain Diffusion** tab and stored with the world. On a dedicated server,
set them under `WorldConfig.WorldConfiguration` in `serverconfig.json`. On an existing world, use
`/worldconfig <code> <value>`.

Codes below omit the `terraindiffusion` prefix.

## Terrain

| Code                   | Default | Effect |
| ---------------------- | ------- | ------ |
| `Enabled`              | on      | Off: vanilla terrain. |
| `Scale`                | 10 m    | Metres per block, horizontal and vertical. `1`–`6` = 30, 15, 10, 7.5, 6, 5 m. |
| `VerticalExaggeration` | 1×      | Height multiplier. |
| `SeaLevel`             | 128     | Sea at Y 128 at any world height. `vanilla`: 43 % of world height. |
| `CoarsePooling`        | off     | `2`, `4`: pools each 2 × 2 or 4 × 4 block of coarse cells into one, bringing features 2× or 4× closer and steepening relief. |
| `CoarsePoolMode`       | average | `extreme`: each pooled cell keeps the block's highest ground and lowest valley floor. |
| `DetailRedraw`         | 35      | Hundredths of the base model's first pass discarded and redrawn. 35 is the model author's optimum; higher varies coastlines and small valleys more. |
| `HeightNoise`          | 0       | Random height per coarse cell (7.68 km), in hundredths of √m; none at the coast. 200 ≈ ±100 m at 600 m. |

## Climate

| Code                    | Default  | Effect |
| ----------------------- | -------- | ------ |
| `Climate`               | full     | `off`: terrain only; vanilla climate. |
| `ClimateModel`          | seasonal | `annual`: older coarse model, without seasonal shape or Köppen classes. Generates different land from the same seed. |
| `AltitudeCooling`       | 120 %    | Each 100 % above 100 % subtracts a further 6.5 °C/km. |
| `WinterAmplification`   | 100 %    | Latitude-dependent winter deepening, as in vanilla. Can change at any time. |
| `BandedRainfallBias`    | off      | Older latitude rainfall plan. |
| `ForestDensity`         | 100 %    | Forest cover multiplier; tree count scales with its square. |
| `ShrubDensity`          | 100 %    | Shrub cover multiplier. |

## Water

| Code         | Default | Effect |
| ------------ | ------- | ------ |
| `WaterFill`  | on      | Lakes ([Lakes](how-it-works.md#lakes)). |
| `WaterBoxCells` | 1    | Coarse cells along each edge of a lake box: 1 (768 blocks at 10 m/block) or 2 (1,536). A lake stays within its box, or two boxes across a seam. A chunk's first lakes wait for the terrain of its box and the four beside it, four times as much at 2. Existing worlds keep the size they were made with. |
| `MinLakeColumns` | 100 | Smallest lake surface kept, in blocks. Smaller lakes, and hollows below sea level, are left dry. 0 keeps every one. |

Rivers come from other mods ([Other mods](other-mods.md)). Worlds created while this mod generated its
own rivers keep their river settings (`RiverMode`, `RiverWidth`, `BasinLakeDepth`, `BasinCanyonDepth`,
`RiverTrim`, `RiverHorizon`, `RiverReach`, `RiverTributaries`, `Meander…`, `WaterThreads`); nothing reads
them. `WaterReach` (boxes read around a lake box) is kept in worlds made before 2026-12-27 and unread: seam
lakes need only the four neighbours.

Loading a world created with a different water version logs a warning: new chunks no longer match
existing water, leaving a seam at the explored edge.

## Models and inference

Base model, river strength, device, precision and GPU limit: see [Performance](performance.md#inference-settings)
and [River base model](river-control.md).

## Vanilla settings

### Land and sea

The model is conditioned on the world's ocean map (vanilla's or a mod's, such as Continental World), so
50 % landcover yields ~50 % land. The coastline follows the map to within one coarse cell (768 blocks at
10 m/block); smaller islands and lakes may be lost.

`worldGen.oceanMap: "output"` reverses the direction: the model generates the continents and the ocean
map is rewritten to match.

### Global temperature and precipitation

Applied to the model's conditioning, so forests, soil, snow line and seasons follow. The part beyond the
model's range (above **Hot**) is applied to its output, as in vanilla. `worldGen.globalClimateStrength: 0`
applies all of it to the output.

### Latitude

Read from the game's `polarEquatorDistance`. The model is conditioned on a zonal climate: equatorial rain
belt, deserts at 25°, storm track at 50°, cold dry poles. Poleward of ~80° the remaining cooling is added
after inference. Hemispheres have opposite seasons.

`worldGen.latitudeStrength: 0` removes the gradient.

### Starting climate

Bands are annual means: hot 28–32 °C, warm 19–23 °C, temperate 6–14 °C, cool −5 to 1 °C, icy −15 to
−10 °C. The search favours east–west distance and stops at the first match. Without a match within range,
the spawn is the closest temperature found.

`worldGen.startingClimateSearch: false` spawns on the nearest land.

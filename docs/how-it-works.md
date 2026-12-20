# How it works

## Scale and world height

A block is as tall as it is wide, 10 m at the default resolution, so every slope has its real grade.
Model land reaches ~3 000 m at the 95th percentile and ~5 000 m at the extreme.

| World height | Blocks above sea | True scale up to (10 m) |
| ------------ | ---------------- | ----------------------- |
| 256          | 128              | ~1 050 m                |
| **512**      | 384              | ~3 200 m                |
| 1024         | 896              | ~7 550 m                |

512 is recommended. The table assumes the default sea level of Y 128. Above the true-scale limit,
heights bend towards the ceiling (`u / (1 + u)`) instead of clipping.
`worldGen.heightMode: "auto"` instead stretches the terrain once per world so the peaks around spawn
fill the world height.

With sea level at 128, vanilla data set as a fraction of world height (block layers, lake and ocean
beds, tree altitude bands) is moved to keep its height above the sea. Clouds sit 146 blocks above the
sea unless the world sets `cloudypos`.

### Flat ground

A block is a fixed step of height, so the gentle relief of plains and basins (rises and dips of a metre
or two) can round to a single level for kilometres. Two things keep flat ground from coming out dead
level:

- **Shore detail** (`ShoreDetail`, `ShoreFade`) gives ground within a few metres of the sea more block
  rows per metre, fading out as the land rises.
- **Slope Dependent Detail Amplification** (`DetailAmplification`, its percentile, minimum flat and
  largest detail) does the same for flat ground at any height, by making its detail taller instead.

How the amplification works, on the model's native 30 m grid before a tile is upsampled. Like the shore
detail, it works in the model's own units: the model generates the signed square root of elevation in
metres, and its detail is detail in those units.

1. **Split into sizes.** An undecimated Laplacian pyramid splits the elevation into bands of detail an
   octave apart (crest-to-crest wavelengths of about 4, 8, 16, ... native pixels, up to the largest
   detail) over a smooth trend. The bands and the trend add back up to the elevation exactly. Each level
   is the same function of the ground around a pixel wherever a tile starts, so tiles meet without seams.
2. **Measure in blocks.** Heights are converted through the height mapping's own blocks per model unit
   where the ground is, so shore rows, the compression near the ceiling and the vertical scale all count.
3. **Gate by tilt.** The trend under a band is the best-fit plane there (its slope is that of a
   Gaussian-weighted least-squares plane), so detail never counts as tilt. Where the tilt climbs a block
   across the band's wavelength (or the minimum flat, if wider), the game already steps it into terraces
   and the band is left alone. The gate is `2^(-rise^4)`: open below half a block, half at one block,
   shut by two.
4. **Gain (a Wallis filter).** The detail is scaled so its chosen percentile
   reaches one block, by at most the factor: `gain = (q⁴ + 1/factor⁴)^(-1/4)`, never below 1, with `q`
   that percentile in blocks, read off the detail's RMS as if it were normally distributed (1.645 × RMS at
   the 90th). Each band's gain is measured over a neighbourhood its own size, so it varies more slowly
   than the detail it multiplies, and amplified ground fades into its surroundings over about the size
   of that detail.
5. **Rebuild.** Each band is multiplied by its gain where its gate is open, and the bands are added back
   onto the unchanged trend and squared back to metres. Land stays land: a dip that would reach the sea
   is eased towards the waterline (`g·e^(-d/g)` for land `g` units up lowered by `d`) instead of cut off
   there.

Ground within a metre or so of the sea is the shore detail's to break up, not the amplification's: its
dips cannot go below the sea, so amplified detail there only raises knolls out of a plain at the
waterline. On a synthetic coastal plain (0.18 m up, ±0.12 model units of relief), the share of level
ground was 92 % with shore detail 1, 63 % with 2, 46 % with 3 and 36 % with 4, at factor 6 (77, 53, 40
and 33 % at 12), which is why the defaults are shore detail 3 and factor 12.

### From model pixels to blocks

The model's pixels are 30 m, three blocks at the default resolution. Each tile's elevation is interpolated
to blocks in the model's own units, the signed square root of metres, with a Mitchell-Netravali cubic.

- **The model's units** because the shore detail's rows are evenly spaced in them. Interpolating metres
  put the blocks between a pixel just under the sea and one just above it almost exactly at the waterline,
  where the rows are densest. That built a wall several blocks tall where the model drew an even slope.
- **A cubic** because bilinear interpolation is piecewise linear between pixel centres. Wherever the shore
  detail or the amplification makes pixel-scale differences a block or more, every pixel then shows as its
  own 3 × 3-block facet. Mitchell-Netravali keeps the slope continuous. It smooths a little: a one-pixel
  islet only centimetres above the sea can sink under it.

On eight coastal windows (`tools/CoastlineCheck`), shoreline walls of 4 blocks or more fell from 26 % to
4 %, and the excess curvature at pixel centres in the game's heights fell from 13 % to 2 %. The share of
level ground was unchanged.

## Climate

The model predicts four WorldClim variables alongside elevation, and on `seasonal` worlds the shape
of the year as well.

| Variable | Meaning |
| -------- | ------- |
| BIO1     | Annual mean temperature, °C |
| BIO4     | Temperature seasonality |
| BIO12    | Annual precipitation, mm |
| BIO15    | Precipitation seasonality |

The game's climate map is built from them:

- **Temperature** is stored at sea level. The game's altitude correction is replaced by 6.5 °C/km.
- **Rainfall** is quantile-mapped from the model's tree moisture (precipitation against
  evapotranspiration), because vanilla's thresholds expect a uniform 0–255 byte.
  `worldGen.rainfallBasis: "precipitation"` maps raw millimetres instead.
- **Forest and shrub cover** come from moisture and growing season, are zero on slopes too steep for
  soil, and are thinned into clearings by vanilla's forest and shrub noise.
- **Geologic activity** stays vanilla's.

## Seasons

The year's temperature swing comes from BIO4 rather than latitude alone, so a coast and an interior
at the same mean temperature get different years. BIO15 gives monsoon climates a dry season.

On `seasonal` worlds the year also gets the model's summer length, timing of the wet seasons and
day–night range (BIO2). These are stored as map region data and sent to clients. A client
without the mod shows vanilla's seasons.

`/tdiff season <x> <z>` prints the year at a position.

## Bare rock and talus

Vanilla's surface layers ignore slope, so a cliff gets the same soil as the meadow above it. After
they are laid, ground steeper than the bare-slope threshold is stripped to rock. The threshold runs
from 35° where nothing grows to 50° under closed forest, following the model's moisture.

Rock weathering off those faces collects at their feet as **talus** (scree). In the field a talus
apron stands at 31–37°. It is straight near the angle of repose in its upper part and concave at
its toe. Its fragments are sorted by size, because big blocks roll furthest. So it is finest near
the face, has a fringe of large blocks at its toe, and has a few outliers beyond. The mod lays it in
three steps, on the model's terrain so that chunks always agree at their edges:

1. **Feet.** The foot of a face (the talus apex) is a face column whose steepest way down leaves
   the face.
2. **Supply.** The steepest way up is followed from each foot while it stays on the face. That
   rise is the height of rock shedding onto it.
3. **Runout.** Debris reaches columns no higher than the foot, out to the face height ÷ tan(runout
   angle). That is how far a line at the runout angle from the top of the face carries over level
   ground (the rockfall energy line, or cone method). The reach is capped at `TalusLengthMeters`.
   A tall cliff feeds a long apron. A knob that only just tips over the threshold feeds a few
   blocks.

Debris rests only on ground gentler than the repose angle that is not itself bare. Steeper ground
that still holds soil, as in humid climates between 35° and 50°, is where it rolls on.

Each column's position on its apron runs from 0 at the foot to 1 at the reach, and it sets the
dressing:

- **Gravel** of the local rock replaces the loose layers over the inner half, and thins to nothing
  over the outer half.
- **Loose boulders** are commonest 70 % of the way out (the toe). They are a quarter as common at
  the foot and fall to none at the reach.
- **Big boulders** of rock follow the same pattern, more strongly peaked. They come in three sizes
  (a single block, a five-column rock 2 high, a thirteen-column boulder 3 high), weighted towards
  the smallest.
- **Loose stones** lie on the gravel.

Every choice is a hash of world position, so a boulder across a chunk edge still lines up.

Sources: Evans and Hungr (1993) for the 27.5° minimum shadow angle. Jaboyedoff and Labiouse (2011,
*NHESS* 11, 819) for the cone method and the 27–37° range of cone angles. Statham (1976) for 35–37°
upper and 31–34° lower talus slopes. Kirkby and Statham (1975) for fall sorting and exponential
runout.

## Lakes

Lakes are solved from the model's heights by `TerrainDiffusion.Water`, one *box* at a time. A box is one
coarse cell's square of blocks (768 blocks, 7.7 km, at the default scale). A box's lakes depend only on its
own terrain, the terrain of the boxes within `WaterReach` of it and the settings, so chunks generated at any
time meet without seams, and no chunk waits for a whole watershed.

- **Hollows.** Each box is flooded with its sides open. Hollows inside a box fill to the brim: to the level
  at which they spill, if that is above the ground and no lower than the sea.
- **Seams.** Each box's flood stops at its sides, so ground that falls toward a seam from both boxes holds
  water neither box sees alone. Such a hollow is filled over the seam's two boxes together until it spills
  somewhere its water goes on: the sea, another seam, or a lake that drains. Hollows on a seam that would
  each spill into the other fill together as one lake until they find such a way out. A lake larger than
  two boxes is cut short at their outer edge.
- **Rivers.** This mod draws no rivers of its own; other mods do (see [Other mods](other-mods.md)). With
  sneeze's Rivers, lakes are worked out on the ground its valleys leave, with every Rivers channel as sea,
  so they drain into its rivers and never sit on one. With Algernon's Watersheds, its lakes and streams are
  the world's and this mod adds none.
- **Waiting.** A chunk waits for the fine terrain of the boxes it lies in and those within `WaterReach` of
  each (about 45 terrain tiles of 256 blocks for a box at the default scale and reach 1).
- **Memory.** Up to 192 solved boxes are kept (about 0.5 MB each where there are lakes), and the solver holds
  the floods of up to 48 boxes (about 4.5 MB each). Far boxes are dropped and solved again if needed, from
  the [tile database](servers.md#tile-database).

The mod drew rivers of its own until 2026-12-16: valley streams and trunk rivers carried to the sea, with
moving water, beds and banks. That code was moved out on 2026-12-19, to become a separate mod one day.

### Older worlds

| Made with | Keeps |
| --------- | ----- |
| No lakes | Dry |
| The earlier lakes | The current lakes |
| This mod's own rivers (before 2026-12-16) | The current lakes; rivers already built stay, new chunks get none. Their moving river water (`vsterraindiffusion:riverwater-*`) is gone: the game shows those blocks as unknown |
| Another water version | The current water, with a warning: new chunks meet the old ones with a seam |

# How it works

## Scale and world height

A block is as tall as it is wide, 15 m at the default resolution, so every slope has its real grade.
Model land reaches ~3 000 m at the 95th percentile and ~5 000 m at the extreme.

| World height | Blocks above sea | True scale up to (15 m) |
| ------------ | ---------------- | ----------------------- |
| 256          | 128              | ~1 550 m                |
| **512**      | 384              | ~4 800 m                |
| 1024         | 896              | ~11 300 m               |

512 is recommended. The table assumes the default sea level of Y 128. Above the true-scale limit,
heights bend towards the ceiling (`u / (1 + u)`) instead of clipping.
`worldGen.heightMode: "auto"` instead stretches the terrain once per world so the peaks around spawn
fill the world height.

With sea level at 128, vanilla data set as a fraction of world height (block layers, lake and ocean
beds, tree altitude bands) is moved to keep its height above the sea. Clouds sit 146 blocks above the
sea unless the world sets `cloudypos`.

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

## Lakes and rivers

Water is solved from the model's heights by `TerrainDiffusion.Water`, one *box* at a time. A box is one
coarse cell's square of blocks (512 blocks, 7.7 km, at the default scale). A box's water depends only on its
own terrain, the terrain of the boxes within `WaterReach` of it, the coarse model and the settings, so chunks generated
at any time meet without seams, and no chunk waits for a whole watershed.

- **Coarse order.** A flood from the sea over the coarse model's valley floors (each coarse cell's 5th
  percentile of elevation; cheap to compute) gives every coarse cell a place in line. Large rivers may only pass from a box to one nearer the sea in that order, so they
  cannot loop and always reach the sea. The same flood says how much each carries: the runoff of every
  coarse cell that drains through it. A world with no sea drains off its edge.
- **Valley streams.** Inside a box the fine terrain decides. Each box is flooded with its sides open, and a
  stream is drawn where enough of the box drains through a column (`creek` 1.5 km², `river` 3, `trunk` 6).
  Along the seam between two boxes the water is routed on both together, so a stream carries on from one
  box into the next. Where a stream goes on after crossing a box is decided on that box's own terrain,
  which both boxes of a seam know. A stream that would end at a seam that carries nothing on is turned to the
  nearest water of its box no higher than it is, cut through any rise on the way. Valley streams are all one width: how much a long valley has gathered cannot be known
  from one box, and a river that does not vary cannot narrow.
- **Trunk rivers.** From 25 km² of drainage (at typical runoff) a box carries a trunk, sized by the coarse
  order's discharge, so it only ever widens downstream. It leaves the box toward a box nearer the sea, by
  default on the largest stream the box's terrain sends that way, and a trunk entering a box joins the nearest
  stream that runs to that way out. A box weighs its other ways out (its other streams, its lowest crossing
  of each side, and where an arriving trunk would drain out) by the cutting each needs, including for the
  trunks its neighbours may send in, and takes the least. Valley streams that meet a trunk end in it.
- **Cuts.** Where the terrain offers a trunk no way out, or a ridge lies between where it enters and the
  stream it joins, it is taken across by the way of least effort and the ground is cut for it. The terrain
  around the cut is squeezed toward the river's level, further out the deeper the cut, so it reads as a
  valley rather than a trench. Cuts keep up to 500 m off box sides other than the one the trunk enters by:
  the box beyond does not know the cut, so one along its seam would end there in a cliff. A trunk never
  climbs and never sits below the water it runs into. Where it arrives lower than the box's way out, the way
  out is cut down to it, and the box beyond knows.
- **Basins.** Where the coarse flood has to fill a closed basin to get out, the basin holds a lake up to
  `BasinLakeDepth` above its floor, and a trunk leaving it is cut down to the lake's level until the land
  falls below it. The cut is at most `BasinCanyonDepth` below the rim: a basin with a higher rim fills deeper.
  A basin counts only where the cells' mean heights enclose it too.
- **Lakes.** Hollows inside a box fill to the brim, as do hollows on the seam between two boxes. A lake
  larger than two boxes is cut short at their outer edge. A seam lake spills only where its water goes on
  (to the sea, another seam, or a lake that drains): hollows on a seam that would each spill into the other
  fill together as one lake until it finds such a way out, and a stream runs from the lake over its rim to
  it. Every river reaches the sea: a stream ends only in a trunk, the sea, or a lake it runs on out of.
  Should one be laid out to stop short or loop back on itself, it is turned aside to the nearest water that
  goes on, or dropped if there is none. With `WaterReach` 3, trunks cross seam lakes on
  their surface and leave where the lake spills. A trunk held below a lake drains it. Lakes are settled
  after the rivers, before any block is placed: a lake standing above the water of a river channel it
  touches is lowered to it, and its ground above that level is left dry. A river through a lake keeps its
  channel's depth where the lake is shallower, and a river leaving a lake stays at its level while its
  channel touches it, so the lake's rim is never cut.
- **In its banks.** A river's water is set in blocks from the lowest ground its channel and banks cover (3
  blocks past its edge): a trunk 2 blocks below it, a valley stream 1. The buffer is given up over 8 blocks
  per block toward a lake (a pond as much as a large lake) or the sea, so a river meets their water level. Downstream the water only stays
  level or falls, so a dip is cut through. It is level across the channel. Where a river crosses into the
  next box, both boxes take its level from the ground on both sides of the seam.
- **Size.** Width is 5 Q^0.5 m and depth 0.4 Q^0.4 m, times `RiverWidth`, up to 93 blocks wide and 12
  deep, Q the discharge. A valley stream's Q is that of the drainage a stream starts at, at 300 mm of
  runoff a year; its bed is dry where the local climate would not fill it. A trunk's Q is its coarse
  discharge, counted up to where a channel is full width (about 9,000 km² at x2).
- **Channels.** A channel follows a smooth curve through the smoothed flow path. Width, depth, water
  level and current change evenly along it. The water is never below the lake, trunk or sea it runs into,
  and a bank within 2 blocks of the channel is raised to the water where it is lower. The bed is cut 2 blocks deeper than the river's depth, as a
  lopsided bowl: deepest toward the outside of a bend, shelving on the inside, with pools, riffles and
  small bumps along it. Banks rise from the water gently in places and steeply in others (0.7 to 1.8 blocks
  per block, gentler inside a bend), out to 8 blocks from the channel, never below a lake beside them. Where two channels come within 6
  blocks of each other at the same water level, the land between them is flooded, so rivers running bank to
  bank read as one.
- **Tapers.** A river widens by at most 1 block per block and deepens by at most ¼ block per block,
  so it opens out evenly below a confluence and into a lake. A lake on a river counts as a channel as
  wide as the lake, at most 1.5× the river's own width. The channel cuts only land past the lake's shore.
- **River scale.** Water is routed on the terrain in real metres. Afterwards a river's width and depth
  are scaled up by the metres per block, so a river is as many blocks wide as it is metres at any
  resolution.
- **Current.** River water moves by the lubrication approximation: the current goes with the local
  depth squared, carrying the river's discharge. A channel runs 1.46× its mean speed on the centreline
  and still at the banks. A river entering a lake spreads over the lake's section, so it slows as the
  lake widens and deepens, and fades out within 55 blocks of its path. The current pushes swimmers and boats. Moving water never freezes, and a
  hole in it refills with moving water.
- **Beds and banks.** Beds are gravel in fast water and sand in slow water. The inside of a bend gets
  a sand bar. Fast water has boulders. Reeds and other bank plants grow along slow water,
  thin out in clumps as the current picks up, and stop in fast water.
- **Blocks.** Moving water is `vsterraindiffusion:riverwater-{speed}-{direction}`, a source to vanilla
  water. Each river column's current is also saved in map chunk mod data `vsterraindiffusion:riverflow`.
- **Waiting.** A chunk waits for the fine terrain of the boxes it lies in and the four around each (about
  20 terrain tiles for a box at the default scale), and for the coarse cells between it and its sea, read
  once.
- **Memory.** Up to 192 solved boxes are kept (about 0.5 MB each where there are lakes), and the solver holds
  the floods of up to 48 boxes (about 4.5 MB each). Far boxes are dropped and solved again if needed, from
  the [tile database](servers.md#tile-database).

### Older worlds

| Made with | Keeps |
| --------- | ----- |
| No lakes | Dry |
| The earlier lakes | New lakes, no rivers |
| Another water version | The current water, with a warning: new chunks meet the old ones with a seam |

# Servers

Paths are relative to the data folder: `~/.config/VintagestoryData` (Linux), `%AppData%\VintagestoryData`
(Windows), or the server's `--dataPath`.

## Tile database

Finished terrain tiles are written to `TerrainDiffusionTiles/<world id>.db`. A tile missing from memory is
read from the database before the model runs, for chunks, other mods' height queries, translocator
searches and the debug map. Stored tiles are identical to regenerated ones.

| 256-block tile (GPU) | |
| -------------------- | - |
| On disk              | ~510 KB |
| Read                 | 5–10 ms |
| Generate             | 150 ms – 3 s |

The database is emptied on load, with the cause logged, when any of these change:

- this mod's terrain version or the models;
- the seed, this mod's world settings, or vanilla's climate, landcover and ocean scale settings;
- `WorldGen` in the mod config;
- the river input sources or their `Identity`, including Rivers' version and config;
- the ocean map near the world centre.

Device, precision, GPU limit and other performance-only settings keep the tiles. A world keeps the tile
size its database was created with. After changing a mod that reshapes the ocean map away from the
centre, run `/tdiff tiles clear`. Deleting a world does not delete its database.

## Slow machines

World generation has no time limits: each step waits for what it needs, however long that takes. A
world that cannot make progress freezes; it never crashes on a timeout or generates different terrain
because a step was slow.

- The game's blocking area load (spawn area, a joining player's surroundings, priority loads from other
  mods) gives up when no chunk column advances for a while: the spawn area is left half built, and any
  other load stops the server. With extra worldgen threads (`MaxWorldgenThreads` above 1), a few tiles in
  a row are enough. It waits instead.
- The inference worker has no start deadline, and OpenVINO no compile or run deadline. A failed worker is
  restarted once on the same backend; a second failure stops the game ([Backends](performance.md#backends)).
- Watersheds' database statements wait for their locks ([Other mods](other-mods.md#patches-watersheds-706)).
- Shutdown waits for the chunk thread, pregeneration and the tile database writer to finish.

## Pregenerating

A server without a fast GPU can serve terrain generated elsewhere. `/tdiff pregen` stores every tile the
chunks in an area need, reports progress every 10 s, and resumes after a restart.

| Shape     | Command                                       | Area |
| --------- | --------------------------------------------- | ---- |
| Circle    | `pregen <radius>`, `pregen circle <radius>`   | Within `radius` blocks |
| Square    | `pregen square <radius>`                      | Within `radius` blocks on each axis |
| Rectangle | `pregen rect <north/south> <east/west>`       | Within each radius on its axis |

All accept an `x z` centre after the radii. Radii are capped at 100,000 blocks. Stored tiles extend
800–1,300 blocks past the edge (~1,600 with Interesting Ore Gen, up to ~1,700 with lakes at 10 m/block, or
~3,300 with `WaterBoxCells` 2). A stopped job leaves a smaller copy of the shape.

Both machines need the same mod version, worldgen mods and configs (copy the server's `Mods` and
`ModConfig`), and the same `WorldGen` section. Device, precision and tile size may differ.

### New world

1. On the GPU machine, create the world in single player with the server's settings.
2. Run `/tdiff pregen <radius>`, wait for `Pregen finished`, and record the `/tdiff tiles` counts.
3. Quit the world.
4. Get the world id with `/info ident`. Copy `Saves/<world>.vcdbs` and `TerrainDiffusionTiles/<world id>.db`
   to the same folders on the server, and point `WorldConfig.SaveFileLocation` in `serverconfig.json` at
   the save.
5. Continue with [Server configuration](#server-configuration).

### Existing world

Players can stay online during steps 1–4.

1. On the server, run `/info ident`, then `/genbackup` (written to `Backups/`).
2. Copy the backup into `Saves/` on the GPU machine and open it.
3. If needed, run `/worldconfig terraindiffusionTileDatabase true`; if the world names a device, also
   `/worldconfig terraindiffusionInferenceDevice auto`. Reopen the world after either.
4. Run `/tdiff pregen <radius> [x z]`, wait for `Pregen finished`, record the `/tdiff tiles` counts and quit.
5. On the server, enable `terraindiffusionTileDatabase` if it is off, then stop the server.
6. Copy `TerrainDiffusionTiles/<world id>.db` over the server's copy and start the server.

If the game did not close cleanly, open and quit the world once to merge the `.db-wal` file before
copying.

### Server configuration

1. In `ModConfig/vsterraindiffusion.json`, set `TerrainSamplerHeight` to `"stored"` and
   `WorldGen.TranslocatorStoredTerrainOnly` and `WorldGen.ChunksStoredTerrainOnly` to `true`.
2. Confirm that `/tdiff tiles`, or the `Tile database:` line in `Logs/server-main.log`, shows the recorded
   counts. `Emptied the tile database ... generated under different <inputs>` names inputs that differ
   between the machines.

Inside the pregenerated area chunks never run the model; translocator searches never do anywhere.

### Beyond the stored area

With `ChunksStoredTerrainOnly`, chunks beyond the stored area are held ungenerated; players see the edge
of the world.

| Case | Result |
| ---- | ------ |
| New chunk without stored terrain | Held; retried every 5 s while in view |
| Previously saved chunk | Loads normally |
| Blocking load (spawn area at startup, a mod's `LoadChunkColumnPriority`) | Generates; the game stops if it waits |
| Later `/tdiff pregen` | Held chunks generate once their terrain is stored, without a restart |

Chunks complete up to the pregen radius; beyond it, the stored margin covers what chunks and their water
read. `/tdiff status` lists holds under `Stored terrain only` and counts tiles generated anyway; each is
logged at most once a minute with its position.

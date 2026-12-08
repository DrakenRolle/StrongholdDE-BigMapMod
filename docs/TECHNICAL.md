# BigMapMod – technical notes

The working notes of the project: every setting with its mechanism, the object limits and what follows from them,
how the patch table is made, the checks that were run, and the known limits. For an overview and the installation see
the [README](../README.md).

A BepInEx mod that adds a fifth map size to the editor (any multiple of 80 from 480 to 1200). Normal maps keep
running on the game's own, unmodified engine; big maps run on a copy of it that the mod patches for their size.

> **About paths under `work/` and `test/`.** These notes name files in `work/` (analysis caches, lab notes and logs
> of the test runs) and `test/` (patched test engines). Both folders are created on the developer's machine and are
> not part of the repository: `test/` holds copies of the game's own engine DLL, `work/` holds caches and material
> derived from the game's files. `tools/run_all.sh` rebuilds the caches and the test engines.

## What is here

| Folder | Content |
|---|---|
| `tools/` | Analysis pipeline, patch builder and test harness (Python 3 + `capstone`, `numpy`). Scripts whose name starts with `_` are twins of the C# hooks and comparison runs for the harness |
| `work/` | Caches of the analysis (not in the repository; safe to delete, rebuilt by `run_all.sh`) |
| `patch/patch_table.json` | The patch table: every site, with a formula in the map size N |
| `patch/review.txt` | Constants that were decided by heuristics (patched / skipped) |
| `patch/patch_table.bin` | The same table in the form the mod reads (`tools/export_table.py`) |
| `test/` | Patched test DLLs and files written by the harness (not in the repository) |
| `mod/` | The mod: preloader patcher, plugin, engine patcher in C# (`sh mod/build.sh [deploy]`) and its test program |
| `maps/` | The sample map of the README |

The game's own files are not modified. The original `StrongholdDE.dll` is only read; the mod lives in
`BepInEx/patchers`, `BepInEx/plugins/BigMapMod` and keeps its patched engines in `BepInEx/cache/BigMapMod`.

## Settings (`BepInEx/config/de.bigmapmod.cfg`)

| Setting | Meaning |
|---|---|
| `MapSize` | Size of the fifth option in the editor, a multiple of 80 from 480 to 1200 (restart needed) |
| `ZoomOutSteps` | Additional zoom-out steps beyond the game's limit |
| `DrawOnlyVisibleRows` | The engine prepares only the rows around the view for display (`RowHook.cs`) |
| `FastEditorPainting` | Painting terrain in the editor updates only the area around the brush; the whole map is worked out once when the stroke ends (`PaintHook.cs`) |

Section `[Performance]`: mostly about the camera far out on a big map. `LimitTickBacklog`, `LazyTileScan` and
`LazyObjectFilter` also act on normal maps; the picture measures need a big-map engine. All of them are read at
start (restart needed).

| Setting | Meaning |
|---|---|
| `MaxTicksPerPicture` | With the whole map in view an engine tick spends about 1 ms on the game and 27 ms on the picture of it. When the pictures would keep the simulation thread busy for more than 60 % of the time, up to this many ticks share one picture (`PictureSkip.cs`, `PicturePolicy.cs`, machine code in `PictureHook.cs`). Zoomed in every tick has its picture as before. 1 = off. By design, with pictures left out: things move in steps of a few ticks, and what the engine animates per picture (whitecaps, the fade of a unit that enters a building, ambient sounds) runs slower |
| `FastChangeCheck` | The engine's per-tile change check (a table-driven CRC) is replaced by a faster hash with the same use (`PictureHook.cs`) |
| `LimitTickBacklog` | The game never owes more than a quarter of a second of ticks, so it does not fast-forward after a slow phase (single player only) |
| `OneTileChunkPerRow` | Each row of terrain is one draw call instead of up to five (`TileView.cs`) |
| `LazyTileScan` | The per-frame search for terrain tiles to redraw only looks where tiles were marked (`TileScan.cs`) |
| `LazyObjectFilter` | The per-tick pass over all object containers is left out while the view stands still |
| `KeepRowMeshes` | Big maps: terrain rows that leave the view are hidden (`TilemapRenderer.forceRenderingOff`) instead of switched off, so a row that comes back does not have to be built again. Uses more memory. Works only together with `LazyTileScan` (the game's own tile scan would redraw tiles of hidden rows). Set to false if terrain is missing or flickers after scrolling (`RowKeeper` in `TileScan.cs`, hooks in `TileView.cs`) |
| `IncrementalObjectFilter` | Big maps: when the view moves, only the object containers at the edges it moved over are visited, and empty ones are not switched. Set to false if objects are missing or stay visible after scrolling (`ObjectFilter` in `TileScan.cs`) |
| `FreezeAnimationsScale`, `FreezeAnimations` | Big maps, single player and editor: at this camera scale and below (default 0.2 = only the mod's extra zoom-out steps; 0 = never) the engine's terrain animations (sea, rivers, coast) and the swaying plants stand still; they run again right after zooming in. `FreezeAnimations` = `TerrainAndPlants` (default), `TerrainOnly` or `PlantsOnly`. Done in the engine: its two animation clock reads get the last clock value while the switch is set, the simulation is not touched (`FarFreeze.cs`) |
| `TileRedrawRowsPerFrame` | Far out (at `TileRedrawBudgetScale` and below) at most this many terrain rows are redrawn per frame, round robin; the others keep their marks and show the newest state when their turn comes (within ceil(rows / N) frames). Rows that come into view and rows marked near the editor brush (or a building being placed) are redrawn at once; map starts and rotations, zooming back in (spread over 4 frames), the map image export, a failure and 0 give the game's rules. Default 8. Needs `LazyTileScan` (`RowBudget` in `TileScan.cs`, hooks in `TileView.cs`) |
| `TileRedrawBudgetScale` | Camera scale at or below which `TileRedrawRowsPerFrame` applies. Default 0.2: only the mod's extra zoom-out steps (0.175, 0.125 ...); the game's own furthest zoom is 0.25 (0.5 on screens above 2560 x 1440) |
| `RadarOnlyWhenChanged` | `GameMap.ApplyRadarMap` uploads the radar texture only when its bytes differ from the last upload; the UI update and everything else still happen. Set to false if the minimap stops updating (`Radar.cs`, compare in `RadarBytes`, `TileScan.cs`) |
| `GroupRowsScale`, `GroupRows` | Big maps, at this camera scale and below (default 0.125, 0 = never, at most 0.2; ungrouped again above 1.2 times it): the terrain rows are drawn in groups of `GroupRows` (default 4, 1 = off), so rows and the objects between them batch into far fewer draw calls. By design an object is drawn over the terrain of up to `GroupRows` - 1 rows in front of it, which shows only where that terrain rises (buildings, walls and cliffs are terrain tiles; moving parts of a building over its own front), 2 pixels per row at 0.125. Every row gets the game's values back when zooming in, at every map start, during a map image export and on any failure (`RowGroups.cs`) |
| `PerfLog`, `PerfLogSeconds` | Diagnostic log: every few seconds a block of `perf:` lines in `BepInEx/LogOutput.log` (frame split, engine ticks, pictures, draw calls; frames sorted into camera still / scroll vertical / scroll sideways / zoom, with rows and containers switched, sprites taken from the pool and mesh upload per kind). Off by default (`PerfLog.cs`) |

1200 is the limit of this approach: about 120 instructions hold N/10 in a signed byte, and the game's sprite
sorting order (16 bit) has room for about 1300 rows.

## Map image export (`[MapImage]`)

Exports the whole map (map editor or a loaded single player game) as ONE PNG at the game's own pixel scale: Esc menu, button "Export map as picture" ("Karte als Bild exportieren" in the German game, above "Options"), or the hotkey Ctrl+F11. The game is held meanwhile (a veil shows the progress, Escape stops the export and keeps nothing) and continues afterwards as before. The picture is rendered in bands and written by a streaming PNG writer, so it does not have to fit into memory.

| Setting | Meaning |
|---|---|
| `Scale` | 100, 50 or 25 percent of the game's scale (100 = a tile is 64 x 32 pixels; a 1200 map is about 38,976 x 20,200 pixels and up to about 1.5 GB). 50 is recommended for maps of 800 and more |
| `Folder` | Target folder; empty = `MapImages` next to the game's own `Maps` folder (`%USERPROFILE%/AppData/LocalLow/<company>/<game>/MapImages`) |
| `OpenFolder` | Open the Explorer with the file selected after a successful export |
| `Hotkey` | Default `F11 + LeftControl`; empty = no hotkey |
| `TestPiece` | Only the middle 4096 x 4096 pixels (file name ends in `_test`): a quick first test |

File name: `<map name>_<size>_<date>_<time>.png`. Every step is logged with the prefix `map image:` in `BepInEx/LogOutput.log`. Sources: `MapExport.cs`, `MapExportHold.cs`, `MapExportUi.cs`, `MapImageCapture.cs`, `MapImagePlan.cs`, `PngStream.cs`; test `PatcherTest mapimage <folder>` and `test/check_mapimage.py`.

## Object limits

A big-map engine also gets larger object tables (`tools/limits.json`; the entries of a family are
`base * min(max_factor, ceil((N/400)^2))`). The game's own engine (400 maps) is not changed.

| Map size | Plants | Buildings | Arrows, birds, effects | Unit groups | Moat tiles |
|---|---|---|---|---|---|
| 400 (game) | 2000 | 2000 | 3000 | 1500 | 15999 |
| 480 | 4000 | 4000 | 6000 | 3000 | 23031 |
| 640 | 6000 | 6000 | 9000 | 3000 | 40551 |
| 720, 800 | 8000 | 8000 | 9000 | 3000 | 51039, 62679 |
| 960 | 12000 | 12000 | 9000 | 3000 | 89415 |
| 1200 | 18000 | 16000 | 9000 | 3000 | 138159 |

Not raised: units (3000, animals included) and big rocks (2000). Arrows, birds and effects stop at 9000 because
their shadows are drawn with id + 10000.

What follows from it:

- **Unity side.** The record buffers the engine fills every tick are sized from the limits (`Limits.cs`); the
  sprite pools grow on demand on big maps (`PoolGrow.cs`). The preloader computes IL fingerprints of the game
  methods these hooks depend on (`Shapes.cs`, `ShapeScan.cs`) and hands them to the plugin; a hook whose method
  looks different stays off, and the pools are then sized at start instead.
- **Saved files.** Raised tables are saved under new section ids (3013 buildings, 3014 plants, 3025 arrows etc.,
  3016 groups); the AI block map, the moat list and section 1091 are saved in their full map-sized length. Files
  written by this version must NOT be opened with a mod version before 2026-12-06: the older engines read them
  past their tables. The other direction works: maps and saved games of older versions load (`LimitHook.cs`
  moves their big rocks, which are stored as plant limit + rock number, to the new plant limit while loading).
- **Section guard.** Before a file goes to a big-map engine, the plugin compares the lengths of its object tables
  with the room in that engine and refuses a file that does not fit (one `Refused to load` line in the log). A
  session whose `MapSize` is smaller than a file's map size refuses that file the same way.
- **File lists.** The game leaves files above 5,000,000 bytes out of every list of maps and saved games; the
  preloader raises that bound to twice the save buffer of the session's largest engine (74 MB at 1200). A full
  1200 map has 6 to 7 MB.
- **Menus ask the active engine about every file.** The list of saved games calls `GetCampaignLevel` for each
  file, the siege menu `GetScenarioTroopsInfo` for the selected map, both in whatever engine is active (the
  game's own one in the menus); that engine crashes on a file of another map size. The plugin answers
  `GetCampaignLevel` with -1 for such a file (map size from the signature in the first 64 KB) and reads the start
  troops of a siege map from the engine of the map's own size, without making that engine the active one.

## How it works

`StrongholdDE.dll` is compared instruction by instruction with `CrusaderDE.dll` (same engine, compiled
for 800 instead of 400). From that comparison and from the DLL itself the tools derive

- constants that depend on the map size (as formulas, e.g. `N-1`, `N*(N/2+1)`),
- every reference to static data behind the first map array, and
- which static arrays have to grow and by how much.

`build_patch.py` then writes a copy of the DLL in which the static data lives in a new, larger
section. N must be a multiple of 80.

## Commands (run in `tools/`)

```sh
sh run_all.sh                            # full analysis + patch table + test DLLs + checks (needs Crusader DE installed)
sh rebuild.sh                            # layout, sites, patch table, test DLLs, checks
python build_patch.py 800 ../test/x.dll  # write a DLL patched for N=800
python harness.py ../test/SH_800.dll new 800 100 save big.map   # drive an engine DLL without the game
python stale2.py ../test/SH_400.dll 300 <map>                   # find references the patcher missed
python memdiff.py ../test/SH_orig.dll ../test/SH_400.dll 40 <map>  # compare original and relocated engine
```

## Checks

- **N=400 (relocation only)** must behave bit-identically to the original DLL. Verified on a new
  editor map and on four shipped maps for up to 1500 ticks (tile stream and state digests equal).
- **N=800, 960, 1200:** new editor map, ticks, save, reload as editor map and as playable map run
  without errors in the harness.
- **C# patcher:** `mod/test` builds the engines for 400, 480, 640, 720, 800, 960 and 1200 and compares them byte
  by byte with the ones `build_patch.py` writes (560, 880, 1040 and 1120 were compared once, 2026-12-06).
- **Editor painting hook:** `_edsess.py` runs an editing session with 20 strokes of 17 tools with and without
  the hook (`_painthook.py`, the same code as `PaintHook.cs`). Everything the game reads from the tile
  records, the minimap and the saved map after loading are the same; the session's ticks take 22 s without
  and 2.9 s with the hook on a 1200 map (row window on).
- **Picture hooks:** `PatcherTest picture <engine.dll>` installs the stubs and the hash in a loaded engine and
  checks them; `PatcherTest picturecode` must print the same bytes as `tools/_pichook.py`; `PatcherTest policy`
  checks the rule that picks the ticks with a picture. In the harness, `_picskip_picture.py` (picture, radar),
  `_picskip_sim.py` (simulation state and saves over thousands of ticks) and `_picskip_edit.py` (editor painting)
  compare an engine that leaves pictures out with one that does not.
- **Lazy tile scan:** `PatcherTest tilescan <steps> <seed>` runs the game's scan and the lazy one on the same
  random events and compares every redraw call; `PatcherTest tilebench` times both.

- **Object limits:** `PatcherTest limit <engine.dll> <N> <table>` installs the old-files hook in a loaded engine
  and checks it on made-up file objects; `PatcherTest limitcode` must print the same bytes as `tools/_limhook.py`;
  `PatcherTest guard` runs the section guard over a list of files (same output as the Python twin). In the
  harness, full maps at every limit were filled, saved and reloaded per family (`work/limits/`).
- **Preloader:** `work/limits/r2_final/shapetest` runs the real preloader on the game's `Assembly-CSharp.dll`
  (fingerprints equal the pinned values, mutated methods switch exactly their hook off, pool fallback, file size
  bound); the same was run inside the game's own Mono runtime (`work/limits/int_shapes_check/mt`).
- **Address sites:** a diagnostic engine in which every array has its own shift was run in lockstep with the
  game's engine over 173 maps, 36 saves and 70 missions, logging base and effective address of every guessed
  site (`work/limits/r2_sites`). It found 14 sites attributed to the wrong object (AI troop code) and one loop
  whose row offsets had been taken for addresses; they are corrected in `tools/manual_sites.json` ("replaces")
  and `tools/manual_consts.json`.

## Not done yet / known limits

- **Troops only move within about 400 x 400 tiles on a big map** (seen in play on a 1200 map, 2026-12-08): units
  cannot be sent across the whole map. Not analysed yet; the first suspect is the block map of the point
  "Computer-controlled troops" below (40 x 40 cells of 10 x 10 tiles, indexed as `X*40 + Y`).
- **Performance drops on very big maps**, most at 1200 and with the camera far out, in spite of the measures of
  `[Performance]`. `PerfLog = true` shows where the time goes.
- Units stay at 3000 (animals included), big rocks at 2000.
- **Computer-controlled troops on big maps.** The AI's block map (one cell per 10 x 10 tiles) is indexed as
  `X*40 + Y` at 73 places in 14 functions (Crusader: `X*80 + Y`), so cells alias as soon as the map has more
  than 40 blocks per side. Seen in siege scenarios at 800, 960 and 1200: archers and crossbowmen of the attacker
  stand at their arrival point far longer than at 400 (at 960, 47 of 53 archers were still there after 15000
  ticks). Two faults are known: the block search (fn 0xc78f0, part of the x40 family) returns 0, and, when its
  result is forced, the groups get a wrong march target (about 15 tiles, not towards the castle); the instruction
  behind the second one is not found yet. A result below 5 and a late start also happen at 400 (the game's own
  map Bodiam gives 0), so the test of a fix must look at where the archers walk, not at that value. Fixing the
  block map needs changed instructions (`imul` instead of the `lea` pairs) in readers and fillers together, not
  only constants; the 18 constants of the scan function 0xc7062 must not be raised alone (its list holds N/4
  entries and has no bounds check: loading hangs or crashes). Material: `work/limits/rb_blockmap` (`mul40b.txt`,
  `new_consts.json`), scenario in `work/limits/rb_aiscene/NOTES.md`, corrected findings and the position test
  (`ap.py ... force=10`) in `work/limits/rb_aiscene_check/NOTES.md`.
- A map or save written by a mod version before 2026-12-06 keeps, after loading, the tail of the AI block map
  (section 1034) and of section 1091 from the map that was loaded before it in the same session; saving it once
  with this version ends that.
- Multiplayer is untested with big maps. Known: the desync check covers only the first 16000 moat entries and
  the first 1500 groups; sending a big map to other players takes minutes (250 KB every 2 s); a refused map
  leaves a multiplayer session without a map.
- A refused file (section guard, or a map bigger than the session's `MapSize`) ends in an empty scene when it was
  picked in "load game" or in the editor, because the game switches scene before it asks the engine; the
  standalone mission menus stay where they are.
- The game's file lists read and checksum whole files (about 1.7 ms per MB, on every change of the file, and
  once more for the preview picture when an entry is selected): lists with many big saves get slower.
- About 500 pointer-relative accesses were never executed in a test run and have no static verdict; they are a
  known risk (`work/limits/r2_sites/logs/summary.txt`).

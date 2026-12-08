# BigMapMod – bigger maps for Stronghold: Definitive Edition

A [BepInEx](https://github.com/BepInEx/BepInEx) mod for **Stronghold: Definitive Edition** (Steam, Windows) that adds a
fifth map size to the map editor: any multiple of 80 from **480 × 480 up to 1200 × 1200 tiles**, nine times the area of
the game's largest map (400 × 400). It also adds zoom-out steps, raises the object limits on big maps, speeds up the
far zoom and can export a whole map as one picture at the game's own pixel scale.

[![A 1200 × 1200 map, exported by the mod as one picture](docs/images/map-1200-overview.jpg)](https://drakenrolle.github.io/StrongholdDE-BigMapMod/)

*The 1200 × 1200 map [`maps/Prototyp.map`](maps/Prototyp.map), exported with the mod's map image export. What you see
here is a scaled-down overview: the original picture is **38,976 × 19,873 pixels**.*

**[Open the picture at full size in the browser (zoomable)](https://drakenrolle.github.io/StrongholdDE-BigMapMod/)** ·
[Download the original PNG (1.37 GB)](https://github.com/DrakenRolle/StrongholdDE-BigMapMod/releases/tag/sample-map-image)

| The castle in the top right corner at 25 % | A part of it at 100 %, as exported |
|---|---|
| ![The castle of the sample map at 25 %](docs/images/map-1200-castle-25pct.jpg) | ![A gatehouse of the sample map at 100 %](docs/images/map-1200-castle-100pct.jpg) |

## Status

This is an experimental hobby project. Big maps can be built, saved, loaded and looked at in the map editor and in
single player games, but they are **not fully playable yet**: troops only move within an area of about 400 × 400
tiles, and the frame rate drops on very big maps. Multiplayer is untested with big maps. Please read
[Known limits](#known-limits) before you build a big map that you care about, and keep backups of your maps and saved
games.

The game's own files are never modified. The mod only reads the original engine (`StrongholdDE.dll`) and lives in
`BepInEx/patchers`, `BepInEx/plugins/BigMapMod`, `BepInEx/cache/BigMapMod` and `BepInEx/config/de.bigmapmod.cfg`.

## What it does

- **Bigger maps.** The editor gets one more size option, set with `MapSize` (480, 560, 640 ... 1200). Normal maps
  (up to 400) keep running on the game's own, unmodified engine. A big map runs on a copy of that engine which the mod
  builds for the map's size from your own `StrongholdDE.dll` and the patch table in this repository.
- **More zoom.** Additional zoom-out steps beyond the game's limit (`ZoomOutSteps`, two steps halve the size).
- **Higher object limits** on big maps (plants, buildings, arrows / birds / effects, unit groups, moat tiles), see
  the table below.
- **Performance for big maps**, above all with the camera far out: the engine prepares only the rows around the view,
  editor painting updates only the area around the brush, several game ticks can share one picture, terrain rows keep
  their meshes when they leave the view, and at the mod's extra zoom steps the water and plant animations stand still
  and terrain rows are drawn in groups. Every measure has its own switch.
- **Map image export.** A button in the Esc menu (or Ctrl+F11) writes the whole map into one PNG. The picture at the
  top of this page was made that way.
- **Fail-safe hooks.** At start the mod computes fingerprints of the game methods its hooks depend on. A hook whose
  method looks different (for example after a game update) stays off and says so in the log, instead of breaking the
  game.

### Object limits

| Map size | Plants | Buildings | Arrows, birds, effects | Unit groups | Moat tiles |
|---|---|---|---|---|---|
| 400 (game) | 2000 | 2000 | 3000 | 1500 | 15999 |
| 480 | 4000 | 4000 | 6000 | 3000 | 23031 |
| 640 | 6000 | 6000 | 9000 | 3000 | 40551 |
| 720, 800 | 8000 | 8000 | 9000 | 3000 | 51039, 62679 |
| 960 | 12000 | 12000 | 9000 | 3000 | 89415 |
| 1200 | 18000 | 16000 | 9000 | 3000 | 138159 |

Not raised: units (3000, animals included) and big rocks (2000).

## Requirements

- Stronghold: Definitive Edition on Steam (Windows). The patch table in this repository was made for the
  `StrongholdDE.dll` with the SHA-256 `a1b89d1f6d1b70ade322c7d178dd3ce9c654c5513974ab7b91a160c5aabe6238` (PE time stamp
  2026-06-11). With another version of that file the mod refuses to build big-map engines
  (`StrongholdDE.dll does not match the patch table`) until the table is made anew, see [How it works](#how-it-works).
- [BepInEx 5](https://github.com/BepInEx/BepInEx/releases) for Windows x64 (developed with 5.4.23), installed into the
  game folder.
- To build: a [.NET SDK](https://dotnet.microsoft.com/download) (only its C# compiler is used; developed with SDK 10.0)
  and a POSIX shell, for example the Git Bash of Git for Windows.

There are no prebuilt binaries yet; the mod is built from source.

## Installation

1. Install BepInEx 5 (x64) into the game folder, next to `Stronghold 1 Definitive Edition.exe`, and start the game
   once so that BepInEx creates its folders.
2. Clone this repository into the game folder as `BigMapMod` (`--single-branch` leaves out the picture tiles of the
   web viewer, which live in the `gh-pages` branch):

   ```sh
   cd "<Steam library>/steamapps/common/Stronghold Definitive Edition"
   git clone --single-branch https://github.com/DrakenRolle/StrongholdDE-BigMapMod.git BigMapMod
   ```

3. With the game closed, build and install:

   ```sh
   sh BigMapMod/mod/build.sh deploy
   ```

   This compiles three assemblies against the game's own files and copies `BigMapMod.Patcher.dll` to
   `BepInEx/patchers/` and `BigMapMod.dll`, `BigMapMod.Bridge.dll` and `patch/patch_table.bin` to
   `BepInEx/plugins/BigMapMod/`. If the repository is somewhere else, set `BIGMAP_GAME` to the game folder first.
4. Start the game once: it writes `BepInEx/config/de.bigmapmod.cfg`. Set `MapSize` there (default 800), restart, and
   choose the additional size in the map editor.

To remove the mod, delete those four files, `BepInEx/config/de.bigmapmod.cfg` and the folder
`BepInEx/cache/BigMapMod`. Maps and saved games made on a
big map can only be opened with the mod installed and a `MapSize` at least as large as the map.

## Settings

All settings are in `BepInEx/config/de.bigmapmod.cfg` and are read at start (restart the game after a change).

### `[General]`

| Setting | Default | Meaning |
|---|---|---|
| `MapSize` | 800 | Size of the additional map option in the editor: a multiple of 80 from 480 to 1200 |
| `ZoomOutSteps` | 4 | Additional zoom-out steps beyond the game's limit (0 to 8, 0 = off). The game never zooms out further than the whole map |
| `DrawOnlyVisibleRows` | true | The engine prepares only the part of the map around the view for display. Does not change the simulation |
| `FastEditorPainting` | true | While terrain is painted in the editor, only the area around the brush is brought up to date, and the whole map once when the stroke ends |

### `[Performance]`

| Setting | Default | Meaning |
|---|---|---|
| `MaxTicksPerPicture` | 5 | With the whole map in view, up to this many game ticks share one picture, so the simulation keeps its speed. 1 = off |
| `FastChangeCheck` | true | The engine's per-tile change check is replaced by a faster hash with the same use |
| `LimitTickBacklog` | true | The game never owes more than a quarter of a second of ticks, so it does not fast-forward after a slow phase (single player only) |
| `OneTileChunkPerRow` | true | Each row of terrain is one draw call instead of up to five |
| `LazyTileScan` | true | The per-frame search for terrain tiles to redraw only looks where tiles were marked |
| `LazyObjectFilter` | true | The pass over all object containers is left out while the view stands still |
| `KeepRowMeshes` | true | Terrain rows that leave the view are hidden instead of switched off, so a row that comes back does not have to be built again. Needs `LazyTileScan` |
| `IncrementalObjectFilter` | true | When the view moves, only the object containers at the edges it moved over are visited |
| `FreezeAnimationsScale` | 0.2 | At this camera scale and below, the water and the swaying plants stand still; they move again when you zoom in. The default only affects the mod's extra zoom steps. 0 = never |
| `FreezeAnimations` | TerrainAndPlants | What stands still: `TerrainAndPlants`, `TerrainOnly` or `PlantsOnly` |
| `TileRedrawRowsPerFrame` | 8 | Far out, at most this many terrain rows are redrawn per frame; the others follow in the next frames. 0 = no limit. Needs `LazyTileScan` |
| `TileRedrawBudgetScale` | 0.2 | The camera scale at or below which `TileRedrawRowsPerFrame` applies |
| `RadarOnlyWhenChanged` | true | The minimap texture is handed to the graphics card only when it has changed |
| `GroupRowsScale` | 0.125 | At this camera scale and below, terrain rows are drawn in groups, which needs far fewer draw calls. 0 = never |
| `GroupRows` | 4 | Rows per group (1 = off). A tree or unit just behind a wall, building or cliff can then show a few pixels over its top edge |
| `PerfLog`, `PerfLogSeconds` | false, 5 | Diagnostic log: a block of `perf:` lines in `BepInEx/LogOutput.log` every few seconds |

If something on screen looks wrong, switch the measure in question off; each description in the config file says
what to look for. More detail on every setting is in [docs/TECHNICAL.md](docs/TECHNICAL.md).

## Map image export

Open the Esc menu in the map editor or in a single player game and click **Export map as picture**, or press
**Ctrl+F11**. The game is held while the picture is made (a veil shows the progress, Escape stops the export and keeps
nothing) and continues afterwards as before. The picture is rendered in bands and written by a streaming PNG writer,
so it never has to fit into memory.

| Setting in `[MapImage]` | Default | Meaning |
|---|---|---|
| `Scale` | 100 | Size in percent of the game's own scale: 100, 50 or 25. At 100 a tile is 64 × 32 pixels |
| `Folder` | empty | Target folder. Empty = `MapImages` next to the game's `Maps` folder (in the game's save folder) |
| `OpenFolder` | true | Open the Explorer with the new file selected after the export |
| `Hotkey` | Ctrl+F11 | Empty = no hotkey |
| `TestPiece` | false | Export only the middle 4096 × 4096 pixels: a quick first test |

A 400 map at 100 % is about 13,000 × 7,000 pixels. The 1200 map above is 38,976 × 19,873 pixels and 1.37 GB as a PNG;
programs such as IrfanView (64 bit) or GIMP open a file of that size, most picture viewers and browsers do not. With
`Scale = 50` the picture has a quarter of the pixels. The picture shows the map as the game draws it, including the
editor's status signs over buildings.

## The sample map

[`maps/Prototyp.map`](maps/Prototyp.map) is the 1200 × 1200 map of the picture above, as a reference and for testing.
Copy it into the game's `Maps` folder (`%USERPROFILE%\AppData\LocalLow\Firefly Studios\Stronghold 1 Definitive Edition\Maps`)
and open it in the map editor with the mod installed and `MapSize = 1200`.

## How it works

Stronghold: Definitive Edition is a Unity shell around a native engine, `StrongholdDE.dll`, in which the map size 400
is compiled into thousands of constants, table sizes and addresses.

- **Analysis (`tools/`).** `StrongholdDE.dll` is compared instruction by instruction with `CrusaderDE.dll`, the same
  engine compiled for 800 instead of 400. From that comparison and from the DLL itself the tools derive the constants
  that depend on the map size (as formulas in the size N, for example `N-1` or `N*(N/2+1)`), every reference to static
  data behind the first map array, and which static arrays have to grow and by how much. The result is the patch
  table, [`patch/patch_table.json`](patch/patch_table.json), and its binary form `patch_table.bin`.
- **Engine patcher.** In the game, `EnginePatcher.cs` applies that table to a copy of your `StrongholdDE.dll` for the
  size of each big map you open (up to `MapSize`), with the static data in a new, larger section, and keeps each
  result in `BepInEx/cache/BigMapMod`. The plugin loads it next to the original and makes the engine of a map's size
  the active one when that map is opened.
- **Preloader patcher.** `BigMapMod.Patcher.dll` changes the game's managed code (`Assembly-CSharp`) in memory with
  Mono.Cecil: the size option, buffer sizes, sorting orders and similar constants.
- **Plugin.** `BigMapMod.dll` holds the Harmony hooks on the Unity side and small machine code hooks in the patched
  engine (row window, editor painting, picture skipping, animation freeze, object limits).

A relocated engine for N = 400 behaves bit-identically to the original in the test harness; that is the base check of
the whole approach. 1200 is its limit: about 120 instructions hold N/10 in a signed byte, and the game's sprite sorting
order (16 bit) has room for about 1300 rows.

After a game update the patch table has to be made anew with `sh tools/run_all.sh`, which ends by writing
`patch/patch_table.json` and `patch/patch_table.bin`. That needs Python 3 with `capstone` and `numpy`, and Stronghold
Crusader: Definitive Edition installed for the comparison. The tools look for both games under
`D:\Steam\steamapps\common`; if yours are elsewhere, set `BIGMAP_GAME` (the Stronghold: Definitive Edition folder),
`BIGMAP_S1_DLL` and `BIGMAP_SC_DLL` (the full paths of `StrongholdDE.dll` and `CrusaderDE.dll`).

## Repository layout

| Path | Content |
|---|---|
| `mod/src/` | The mod in C#: preloader patcher, bridge, plugin, engine patcher |
| `mod/build.sh` | Builds the three assemblies; `deploy` copies them into the game |
| `mod/test/` | Offline test program (`PatcherTest`) for the hooks, the engine patcher and the picture export |
| `patch/` | The patch table (`.json` readable, `.bin` as the mod reads it) and the list of heuristic decisions |
| `tools/` | Analysis pipeline, patch builder and a harness that drives an engine DLL without the game (Python 3 + `capstone`, `numpy`) |
| `maps/` | The sample map |
| `docs/` | [Technical notes](docs/TECHNICAL.md) and the pictures of this page |
| `LICENSE` | The MIT License, see [License](#license) |

No game code and no game assets are part of this repository. The test engines that the tools write to `test/` are
copies of the game's own DLL and are deliberately not committed.

## Known limits

- **Troops only move within about 400 × 400 tiles.** On a big map, units cannot be sent across the whole map: they
  only move within an area of about 400 × 400 tiles, the size of the game's own largest map, however big the map is.
  Seen in play on a 1200 map. The cause is not pinned down yet; the first suspect is the engine's block map for
  troop movement, which is still indexed for 400 × 400 tiles (see "Computer-controlled troops" below). Not fixed yet.
- **Performance drops on very big maps.** A 1200 × 1200 map has nine times the tiles of the game's largest map, and
  the engine was not made for that. Even with the measures of [`[Performance]`](#performance) the frame rate drops
  noticeably, most at 1200 and with the camera far out; smaller sizes are affected less. `PerfLog = true` writes
  into `BepInEx/LogOutput.log` where the time goes.
- **Multiplayer** is untested with big maps.
- **Computer-controlled troops on big maps.** The AI's block map is indexed for 400 × 400 tiles at many places in the
  engine. In siege scenarios on maps of 800 and more, attacking archers and crossbowmen were seen standing at their
  arrival point far longer than on a 400 map. Not fixed yet.
- **Units** stay at 3000 (animals included), big rocks at 2000.
- **The far-zoom measures and the picture export are new.** They passed their offline tests, but have seen little
  play. Each has a switch.
- **Game updates.** The patch table matches one version of `StrongholdDE.dll` (see [Requirements](#requirements)).
- A file the mod refuses (a map bigger than `MapSize`, or object tables that do not fit) can end in an empty scene
  when it was picked in "load game" or in the editor.

The full list, with what is known about each point, is in [docs/TECHNICAL.md](docs/TECHNICAL.md#not-done-yet--known-limits).

## License

The code, the documentation and the sample map of this repository are released under the [MIT License](LICENSE).

- `Adler32Combine` in `mod/src/PngStream.cs` is ported from zlib and stays under the zlib licence; its notice is in
  the file.
- The licence does not cover the game. The pictures in `docs/images/`, the full-size picture and the tiles of its
  viewer show graphics of Stronghold: Definitive Edition, which belong to their owner; they are here for illustration
  only.

## Disclaimer and credits

This is an unofficial fan project. It is not affiliated with or endorsed by Firefly Studios; Stronghold is a trademark
of its owner. You need to own the game. The pictures on this page show the game's graphics and the author's own map.
Use the mod at your own risk.

Built on [BepInEx](https://github.com/BepInEx/BepInEx), [HarmonyX](https://github.com/BepInEx/HarmonyX) and
[Mono.Cecil](https://github.com/jbevain/cecil); the analysis uses [Capstone](https://www.capstone-engine.org/); the
full-size picture viewer uses [OpenSeadragon](https://openseadragon.github.io/).

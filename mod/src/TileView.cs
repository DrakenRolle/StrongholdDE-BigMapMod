using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Tilemaps;

namespace BigMapMod
{
    /// <summary>
    /// Performance of the game's own (Unity side) handling of the map when zoomed far out on a big map. Three
    /// independent measures, each with its own switch; none of them changes what is shown.
    ///
    /// RowChunks: every map row is its own Tilemap, and the game cuts each into chunks of 400 x 400 cells, one draw
    /// call each. On a bigger map a row crosses up to five chunk borders: 4,394 chunks on a 1200 map instead of 1,200.
    /// After the game has built the rows, the chunk size becomes the map size, which puts every row into one chunk.
    ///
    /// LazyScan: every frame TilemapManager.endTileRefresh walks the visible part of the dirty-tile grid (about
    /// 1200 x 480 cells at full zoom-out) to find the tiles to redraw, although in most frames there are none.
    /// DirtyRows (TileScan.cs) remembers where entries can be, and the scan only looks there.
    ///
    /// LazyFilter: for every engine picture and every frame without one, ObjectPool.filterRows walks all 1200 x 61
    /// object containers of the map to show the ones in view. With the same view as last time it would not change
    /// anything, so it is left out.
    ///
    /// KeepRows (big maps): TilemapManager.filterRows hides terrain rows with forceRenderingOff instead of switching
    /// them off, so that a row that comes back into view keeps its meshes (RowKeeper, TileScan.cs).
    ///
    /// IncrementalFilter (big maps): ObjectPool.filterRows only visits the containers at the edges the view moved over,
    /// and calls SetActive only on containers that hold objects (ObjectFilter, TileScan.cs).
    ///
    /// The hooks are only put in when the game methods are exactly the ones they were written for (IL fingerprints).
    /// If anything looks different, the measure stays off and the game behaves as it always did. A measure that fails
    /// while the game runs gives the game its own state back, is off for the rest of the session and logs one line.
    /// </summary>
    internal static class TileView
    {
        /// <summary>Config switches. Also cleared when the game does not look as expected.</summary>
        public static bool RowChunks, LazyScan, LazyFilter, KeepRows, IncrementalFilter;

        /// <summary>
        /// Config: TileRedrawRowsPerFrame (0 = off) and TileRedrawBudgetScale. The budget (RowBudget, TileScan.cs) works
        /// inside the lazy scan; Budget says whether it is on (cleared for the session by a failure).
        /// </summary>
        public static int BudgetRows;
        public static float BudgetScale = 0.2f;
        public static bool Budget { get { return budget.On; } }

        // Counters of the redraw budget for the diagnostic log (budgeted frames only; see RowBudget).
        public static int BudgetRowsThisFrame { get { return budget.ServedThisFrame; } }
        public static int BudgetRowsWaiting { get { return budget.Waiting; } }
        public static int BudgetLongestWait { get { return budget.LongestWait; } }
        public static int BudgetMaxWait { get { return budget.MaxWait; } }
        public static long BudgetDeferred { get { return budget.Deferred; } }

        // one summary line per minute while the budget or the radar hook does something (for tests in the game; the
        // diagnostic log can read the counters above instead)
        private const int ReportMs = 60000;
        private static int reportTick;
        private static long reportScans, reportServed, reportSkipped, reportUploads;

        private static readonly RowBudget budget = new RowBudget();
        private static bool budgetFailureLogged;

        // The editor's brush (and a building being placed): marks this close to its tile are redrawn at once. A 13 x 13 brush
        // covers about 26 rows and 13 columns of the row grid; the margin is for the engine's smoothing and the chevrons.
        private const int BrushRows = 24, BrushColumns = 16, BrushMs = 1500;
        private static volatile bool brush;
        private static int brushRow, brushColumn, brushTick;

        // The IL fingerprints of the game methods (pinned in GameShapes, Shapes.cs) are computed by the preloader.

        private const int GameChunk = 400;              // the chunk size GenerateTileMaps gives every row
        private const int GameSize = 400;               // maps above this size are big

        private static readonly DirtyRows dirty = new DirtyRows();
        private static readonly Host host = new Host();
        private static bool scanErrorLogged;

        private static readonly RowKeeper keeper = new RowKeeper();
        private static readonly GameRows gameRows = new GameRows();

        private static readonly ObjectFilter objects = new ObjectFilter();
        private static readonly GameContainers containers = new GameContainers();

        public static void Hook(Harmony h)
        {
            BindingFlags bf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            Type tm = typeof(TilemapManager);
            if (RowChunks)
            {
                try
                {
                    MethodInfo generate = tm.GetMethod("GenerateTileMaps", bf);
                    if (generate == null)
                        throw new MissingMemberException("TilemapManager.GenerateTileMaps not found");
                    h.Patch(generate, postfix: new HarmonyMethod(typeof(TileView), "AfterGenerate"));
                }
                catch (Exception e)
                {
                    RowChunks = false;
                    Plugin.L.LogWarning("tiles: one chunk per row not available: " + e.Message);
                }
            }
            if (LazyScan)
            {
                try
                {
                    MethodInfo end = tm.GetMethod("endTileRefresh", bf);
                    MethodInfo trigger = tm.GetMethod("triggerTMTileRefresh", bf);
                    MethodInfo clear = tm.GetMethod("clearAllDirty", bf);
                    if (end == null || trigger == null || clear == null)
                        throw new MissingMemberException("TilemapManager.endTileRefresh / triggerTMTileRefresh / clearAllDirty not found");
                    // the three methods, and that they are all that touch the grid (GameShapes.Checks)
                    Verified(GameShapes.LazyScan);
                    h.Patch(trigger, prefix: new HarmonyMethod(typeof(TileView), "BeforeTrigger"));
                    h.Patch(clear, postfix: new HarmonyMethod(typeof(TileView), "AfterClear"));
                    h.Patch(end, prefix: new HarmonyMethod(typeof(TileView), "EndRefresh"));
                }
                catch (Exception e)
                {
                    LazyScan = false;
                    Plugin.L.LogWarning("tiles: lazy dirty-tile scan not available: " + e.Message);
                }
            }
            if (!KeepRows)
                Plugin.L.LogInfo("tiles: keep row meshes off (KeepRowMeshes = false)");
            else if (!LazyScan)
            {
                // A hidden row is active, so the game's own dirty-tile scan would redraw its tiles while it is hidden, and
                // the picture would then rest on Unity rebuilding a mesh it does not draw. The lazy scan leaves such tiles
                // until the row is shown, as the game does for a switched-off row: the tiles of a hidden row never change.
                KeepRows = false;
                Plugin.L.LogWarning("tiles: keep row meshes off, it needs the lazy dirty-tile scan (LazyTileScan)");
            }
            else
            {
                try
                {
                    MethodInfo filter = tm.GetMethod("filterRows", bf);
                    MethodInfo reset = tm.GetMethod("ResetTilemap", bf);
                    if (filter == null || reset == null || filter.GetParameters().Length != 5)
                        throw new MissingMemberException("TilemapManager.filterRows / ResetTilemap not found");
                    // filterRows and ResetTilemap, and that nothing else switches rows or reads their state (GameShapes.Checks)
                    Verified(GameShapes.RowMeshes);
                    h.Patch(reset, prefix: new HarmonyMethod(typeof(TileView), "BeforeReset"));
                    // after RowWindow.View (normal priority), which follows the same call
                    h.Patch(filter, prefix: new HarmonyMethod(typeof(TileView), "BeforeRows") { priority = Priority.Low });
                    Plugin.L.LogInfo("tiles: keep row meshes on (big maps: terrain rows out of view are hidden instead of switched off)");
                }
                catch (Exception e)
                {
                    KeepRows = false;
                    Plugin.L.LogWarning("tiles: keep row meshes not available, terrain rows are switched off as in the game: " + e.Message);
                }
            }
            HookBudget(h, tm);
            RadarUpload.Hook(h);
            bool incrementalWanted = IncrementalFilter;
            if (LazyFilter || IncrementalFilter)
            {
                try
                {
                    Type pool = typeof(ObjectPool);
                    Type poolRow = pool.GetNestedType("PoolRow", BindingFlags.NonPublic);
                    MethodInfo filter = pool.GetMethod("filterRows", bf);
                    MethodInfo setup = pool.GetMethod("setupPoolRows", bf);
                    if (poolRow == null || setup == null || filter == null || filter.GetParameters().Length != 4)
                        throw new MissingMemberException("ObjectPool.filterRows / setupPoolRows / PoolRow not found");
                    // filterRows and PoolRow.SetActive, and that nothing but filterRows changes isActive (GameShapes.Checks)
                    Verified(GameShapes.LazyFilter);
                    if (IncrementalFilter)
                    {
                        try
                        {
                            // the containers' columns, that only AddObj puts objects into them (GameShapes.Checks)
                            Verified(GameShapes.ObjectFilter);
                            MethodInfo add = poolRow.GetMethod("AddObj", bf);
                            if (add == null)
                                throw new MissingMemberException("ObjectPool.PoolRow.AddObj not found");
                            containers.Build(pool, poolRow);
                            h.Patch(add, postfix: new HarmonyMethod(typeof(TileView), "AfterAddObj"));
                        }
                        catch (Exception e)
                        {
                            IncrementalFilter = false;
                            Plugin.L.LogWarning("objects: incremental container filter not available, the game's filter runs: " + e.Message);
                        }
                    }
                    objects.Lazy = LazyFilter;
                    objects.Incremental = IncrementalFilter;
                    if (LazyFilter || IncrementalFilter)
                    {
                        h.Patch(setup, postfix: new HarmonyMethod(typeof(TileView), "AfterSetup"));
                        h.Patch(filter, prefix: new HarmonyMethod(typeof(TileView), "BeforeFilter"),
                                postfix: new HarmonyMethod(typeof(TileView), "AfterFilter"));
                    }
                }
                catch (Exception e)
                {
                    LazyFilter = false;
                    IncrementalFilter = false;
                    objects.Lazy = objects.Incremental = false;
                    Plugin.L.LogWarning("tiles: lazy object filter not available: " + e.Message);
                }
            }
            if (IncrementalFilter)
                Plugin.L.LogInfo("objects: incremental container filter on (big maps: only containers at the view's edges are visited, " +
                                 "empty ones are not switched)");
            else
                Plugin.L.LogInfo("objects: incremental container filter off" + (incrementalWanted ? " (see above)" : " (IncrementalObjectFilter = false)"));
            Plugin.L.LogInfo("tiles: one chunk per row " + (RowChunks ? "on" : "off") + ", lazy dirty-tile scan " + (LazyScan ? "on" : "off") +
                             ", lazy object filter " + (LazyFilter ? "on" : "off"));
        }

        private static void HookBudget(Harmony h, Type tm)
        {
            budget.RowsPerFrame = BudgetRows;
            budget.On = false;
            if (BudgetRows <= 0)
            {
                Plugin.L.LogInfo("tiles: redraw budget off (TileRedrawRowsPerFrame = 0)");
                return;
            }
            if (!LazyScan)
            {
                Plugin.L.LogWarning("tiles: redraw budget off, it needs the lazy dirty-tile scan (LazyTileScan)");
                return;
            }
            try
            {
                BindingFlags bf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                MethodInfo mapping = typeof(GameMap).GetMethod("setGameCoordMapping", bf);
                if (mapping == null)
                    throw new MissingMemberException("GameMap.setGameCoordMapping not found");
                // a deferred tile shows its newest state (gameTile.GetTileData, chevronChanged), and the whole map is only
                // ever marked by setGameCoordMapping (map start, rotation), after which the game's rules hold (GameShapes.Checks)
                Verified(GameShapes.TileBudget);
                h.Patch(mapping, postfix: new HarmonyMethod(typeof(TileView), "AfterCoordMapping"));
                budget.On = true;
            }
            catch (Exception e)
            {
                budget.On = false;
                Plugin.L.LogWarning("tiles: redraw budget not available, terrain is redrawn as in the game: " + e.Message);
                return;
            }
            try
            {
                MethodInfo place = typeof(EngineInterface).GetMethod("PlaceMapperItem", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                ParameterInfo[] p = place != null ? place.GetParameters() : null;
                if (p == null || p.Length != 8 || p[1].Name != "x" || p[2].Name != "y" || p[1].ParameterType != typeof(int) || p[2].ParameterType != typeof(int))
                    throw new MissingMemberException("EngineInterface.PlaceMapperItem(item, x, y, ...) not found");
                h.Patch(place, postfix: new HarmonyMethod(typeof(TileView), "AfterPlace"));
            }
            catch (Exception e)
            {
                // only the order changes: brush strokes then wait their turn like the sea
                Plugin.L.LogWarning("tiles: redraw budget: rows at the editor's brush are not preferred: " + e.Message);
            }
            Plugin.L.LogInfo("tiles: redraw budget on (at camera scale " + BudgetScale.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) +
                             " and below at most " + BudgetRows + " terrain rows are redrawn per frame, the others wait their turn; rows at the " +
                             "brush and rows that come into view are redrawn at once)");
        }

        private static void Report()
        {
            reportTick = Environment.TickCount;
            try
            {
                ReportLines();
            }
            catch (Exception)
            {
                // a report line is not worth a failure of the scan it sits in
            }
        }

        private static void ReportLines()
        {
            long scans = budget.Scans - reportScans, served = budget.Served - reportServed;
            long skipped = RadarUpload.Skipped - reportSkipped, uploads = RadarUpload.Uploads - reportUploads;
            reportScans = budget.Scans;
            reportServed = budget.Served;
            reportSkipped = RadarUpload.Skipped;
            reportUploads = RadarUpload.Uploads;
            if (scans > 0)
                Plugin.L.LogInfo("tiles: redraw budget, last minute: " + scans + " frames far out, " + served + " rows redrawn (" +
                                 (served / (double)scans).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " per frame), " +
                                 budget.Waiting + " rows waiting now, longest wait " + budget.LongestWait + " frames now, " + budget.MaxWait + " since the map start");
            if (skipped + uploads > 0)
                Plugin.L.LogInfo("radar: last minute " + uploads + " uploads, " + skipped + " left out (unchanged)");
        }

        /// <summary>The camera is at or below the budget's scale (the game's pixelsPerUnitScale, as PerfLog reads it).</summary>
        private static bool Far()
        {
            // the map image export shows the whole map and takes its picture: no terrain row may wait then
            if (ExportHold.Holding)
                return false;
            PerfectPixelWithZoom z = PerfectPixelWithZoom.instance;
            if (ReferenceEquals(z, null))
                return false;
            float s = z.getZoom();
            return s > 0f && s <= BudgetScale;
        }

        /// <summary>Postfix of GameMap.setGameCoordMapping, which marks every tile of the map (map start, size change,
        /// rotation): the next scan redraws everything at once, as the game does.</summary>
        public static void AfterCoordMapping()
        {
            budget.Full();
        }

        /// <summary>Postfix of EngineInterface.PlaceMapperItem(item, x, y, ...): x, y is the game tile under the mouse.</summary>
        public static void AfterPlace(int __1, int __2)
        {
            try
            {
                GameMap map = GameMap.instance;
                if (ReferenceEquals(map, null))
                    return;
                int tx, ty;
                map.mapGameTileToTilemapCoord(__1, __2, out tx, out ty);
                GameMapTile t = map.getMapTile(tx, ty);
                if (t == null)
                    return;
                brushRow = t.row;
                brushColumn = t.column;
                brushTick = Environment.TickCount;
                brush = true;
            }
            catch (Exception)
            {
                // only the order of redraws depends on it
            }
        }

        /// <summary>A mark close to the brush: its row is redrawn in the next scan (RowBudget rule 2).</summary>
        private static void NearBrush(int row, int column)
        {
            if (Math.Abs(row - brushRow) <= BrushRows && Math.Abs(column - brushColumn) <= BrushColumns)
                budget.Urgent(row);
        }

        /// <summary>The game methods the measure depends on are the ones it was written for: the preloader's fingerprints
        /// (Bridge.Shapes) have their pinned values. Missing values count as different.</summary>
        private static void Verified(string measure)
        {
            string problem = GameShapes.Problem(Bridge.Shapes, measure);
            if (problem != null)
                throw new InvalidOperationException(problem);
        }

        /// <summary>A map is created or loaded: what was remembered belongs to the old one.</summary>
        public static void MapStarting()
        {
            objects.MapStarting();
            dirty.Forget();
            budget.Reset();
            brush = false;
            RadarUpload.MapStarting();
        }

        // ---- one chunk per row ----

        /// <summary>
        /// Postfix of TilemapManager.GenerateTileMaps. Row tilemaps hold the cells 1..S-1 in x and y (S = map size,
        /// GameMap.createRowsAndTiles) and 0..1 in z; Unity puts a cell into chunk floor(cell / chunkSize), so a chunk
        /// of S x S x 2 holds the whole row. Maps up to 400 already have one chunk per row. Tilemaps that the game
        /// pools and later reuses keep this size, but GenerateTileMaps gives every row it uses its 400 again.
        /// </summary>
        public static void AfterGenerate(TilemapManager __instance)
        {
            if (!RowChunks)
                return;
            try
            {
                int s = GameMap.tilemapSize;
                Tilemap[] rows = __instance.rowTileMaps;
                if (s <= GameChunk || rows == null)
                    return;
                if (rows.Length <= s)
                    throw new InvalidOperationException("the game made " + rows.Length + " row tilemaps for a map of size " + s);
                Vector3Int game = new Vector3Int(GameChunk, GameChunk, 2), size = new Vector3Int(s, s, 2);
                for (int i = 1; i <= s; i++)
                {
                    TilemapRenderer r = rows[i].GetComponent<TilemapRenderer>();
                    if (r == null || (r.chunkSize != game && r.chunkSize != size))
                        throw new InvalidOperationException("row " + i + " has chunk size " + (r != null ? r.chunkSize.ToString() : "(no renderer)"));
                    r.chunkSize = size;
                }
            }
            catch (Exception e)
            {
                // any chunk size shows the same picture, so rows already changed can stay as they are
                RowChunks = false;
                Plugin.L.LogWarning("tiles: one chunk per row switched off: " + e.Message);
            }
        }

        // ---- lazy dirty-tile scan ----

        /// <summary>Prefix of TilemapManager.triggerTMTileRefresh: notes the grid entries it is about to write.</summary>
        public static void BeforeTrigger(int[,] ___dirtyTiles, Vector2Int __0, int __1, int __2, bool __3)
        {
            if (!LazyScan)
            {
                dirty.Forget();
                return;
            }
            try
            {
                if (!dirty.Tracks(___dirtyTiles))
                {
                    dirty.Track(___dirtyTiles);         // nothing known: every row counts as possibly dirty
                    return;
                }
                dirty.Mark(__1, __2);
                bool near = brush && budget.On && Environment.TickCount - brushTick < BrushMs;
                if (near)
                    NearBrush(__1, __2);
                GameMap map = GameMap.instance;
                if (__3 && map != null)
                {
                    // the same two neighbours the method looks up (in the same unchanged map)
                    GameMapTile t = map.getMapTile(__0.x + 1, __0.y);
                    if (t != null)
                    {
                        dirty.Mark(t.row, t.column);
                        if (near)
                            NearBrush(t.row, t.column);
                    }
                    t = map.getMapTile(__0.x, __0.y + 1);
                    if (t != null)
                    {
                        dirty.Mark(t.row, t.column);
                        if (near)
                            NearBrush(t.row, t.column);
                    }
                }
            }
            catch (Exception)
            {
                dirty.Forget();                         // the next scan looks at everything, as the game does
            }
        }

        /// <summary>Postfix of TilemapManager.clearAllDirty, which zeroes DirtySize x DirtySize entries.</summary>
        public static void AfterClear(int[,] ___dirtyTiles)
        {
            if (___dirtyTiles != null && ___dirtyTiles.GetLength(0) == Bridge.DirtySize && ___dirtyTiles.GetLength(1) == Bridge.DirtySize)
            {
                if (!dirty.Tracks(___dirtyTiles))
                    dirty.Track(___dirtyTiles);
                dirty.Clean();
            }
            else
                dirty.Forget();
            budget.Full();                              // map start, size change: what follows is redrawn as in the game
        }

        /// <summary>
        /// Replaces TilemapManager.endTileRefresh (in the form the preloader patcher leaves it: packing factor
        /// Bridge.DirtyMul). Everything but the two loops over the grid is the game's code; the loops become
        /// DirtyRows.Scan, which makes the same RefreshTile calls in the same order. Cases in which the game's method
        /// would fail or end early are left to the game's method.
        /// </summary>
        public static bool EndRefresh(TilemapManager __instance, bool __0, int[,] ___dirtyTiles, int ___leftBounds, int ___rightBounds)
        {
            if (!LazyScan)
            {
                dirty.Forget();
                return true;
            }
            int[,] grid = ___dirtyTiles;
            GameMap map = GameMap.instance;
            Tilemap[] rows = __instance.rowTileMaps;
            int last = GameMap.tilemapSize;
            if (grid == null || map == null || rows == null || last < 0 || last >= rows.Length || last >= grid.GetLength(0) ||
                (___leftBounds <= ___rightBounds && (___leftBounds < 0 || ___rightBounds >= grid.GetLength(1))))
            {
                // The game's scan redraws the tiles of every active row, hidden ones too. Not expected to happen; so that
                // no tile of a hidden row changes, KeepRows gives the rows the game's form and stays off. Between two
                // filterRows calls a hidden row is never visible, so Restore needs no rowTileMapsVisible to switch it off.
                if (keeper.Rows != null)
                {
                    KeepRows = false;
                    Restore(null, "the game's tile scan");
                    Plugin.L.LogWarning("tiles: keep row meshes is off for the rest of the session, the game's own tile scan had to run");
                }
                return true;
            }
            try
            {
                __instance.changedLocations.Clear();
                map.cyclicRowUpdater += __0 ? 5 : 2;
                if (map.cyclicRowUpdater >= GameMap.tilemapSize)
                    map.cyclicRowUpdater = 0;
                if (!dirty.Tracks(grid))
                    dirty.Track(grid);
                host.Rows = rows;
                host.Map = map;
                // with the budget off (or not far out) this is exactly dirty.Scan; an own failure of the budget is
                // handled inside (off for the session, the scan then follows the game's rules)
                budget.NoDrain = ExportHold.Holding;
                budget.Scan(dirty, last, ___leftBounds, ___rightBounds, Bridge.DirtyMul, host, Time.frameCount, budget.On && Far());
                if (budget.Failure != null && !budgetFailureLogged)
                {
                    budgetFailureLogged = true;
                    Plugin.L.LogError(budget.Failure);
                }
                if (Environment.TickCount - reportTick >= ReportMs)
                    Report();
                foreach (Vector3Int c in __instance.changedLocations)
                {
                    int row = map.getRow(c.x, c.y);
                    rows[row].RefreshTile(c);
                }
            }
            catch (Exception e)
            {
                // Only the game's own calls can fail here (the checks above keep the scan inside its arrays), and the
                // game's method would fail at the same call with the same state, so the exception goes on to the game.
                if (!scanErrorLogged)
                {
                    scanErrorLogged = true;
                    Plugin.L.LogWarning("tiles: the game failed while redrawing tiles (it does so without the mod too): " + e);
                }
                throw;
            }
            finally
            {
                host.Rows = null;
                host.Map = null;
            }
            return false;
        }

        /// <summary>The game's per-entry work of endTileRefresh.</summary>
        private sealed class Host : IDirtyHost
        {
            public Tilemap[] Rows;
            public GameMap Map;

            public bool RowShown(int row)
            {
                // the game's test (is the row switched on), for rows KeepRows hides: they count as switched off
                return Rows[row].gameObject.activeSelf && !(keeper.Rows != null && ReferenceEquals(gameRows.Tilemaps, Rows) && keeper.Hidden(row));
            }

            public bool Refresh(int row, int x, int y)
            {
                GameMapTile t = Map.getMapTile(x, y);
                if (t == null)
                    return false;
                int top = 1;
                if (!t.chevronChanged)
                    top = 0;
                else
                    t.chevronChanged = false;
                for (int z = top; z >= 0; z--)
                    Rows[row].RefreshTile(new Vector3Int(x, y, z));
                return true;
            }
        }

        // ---- keep row meshes ----

        /// <summary>
        /// Prefix of TilemapManager.filterRows(topRow, bottomRow, leftCol, rightCol, extraRows) on big maps (Priority.Low,
        /// after RowWindow.View). Does what the game's method does (the four bounds, the same loops over rows
        /// 1..min(tilemapSize, rowTileMaps.Length - 1), the same rowTileMapsVisible), except that a row is hidden with
        /// forceRenderingOff instead of being switched off (RowKeeper). On normal maps, and in every case the game's
        /// method would fail, the game's method runs.
        /// </summary>
        public static bool BeforeRows(TilemapManager __instance, int __0, int __1, int __2, int __3, List<bool> __4,
                                      ref int ___leftBounds, ref int ___rightBounds, ref int ___topBounds, ref int ___bottomBounds,
                                      bool[] ___rowTileMapsVisible)
        {
            if (!KeepRows)
                return true;
            Tilemap[] rows = __instance.rowTileMaps;
            bool[] visible = ___rowTileMapsVisible;
            int last = rows != null ? Math.Min(GameMap.tilemapSize, rows.Length - 1) : -1;
            if (GameMap.tilemapSize <= GameSize || rows == null || visible == null || last >= visible.Length)
            {
                if (keeper.Rows != null)
                    Restore(visible, "a normal map");          // ResetTilemap has normally done it already
                return true;
            }
            try
            {
                if (keeper.Rows != null && !ReferenceEquals(gameRows.Tilemaps, rows))
                    Restore(visible, "other rows");
                if (keeper.Rows == null)
                    gameRows.Bind(rows, last);
                ___leftBounds = __2;
                ___rightBounds = __3;
                ___topBounds = __0;
                ___bottomBounds = __1;
                keeper.Filter(gameRows, last, __0, __1, __4, visible);
                return false;
            }
            catch (Exception e)
            {
                KeepRows = false;
                int failed = keeper.Restore(visible);
                gameRows.Release();
                Plugin.L.LogError("tiles: keep row meshes failed and is off for the rest of the session, terrain rows are switched as in " +
                                  "the game again" + (failed > 0 ? " (" + failed + " rows could not be given back, terrain may be missing until the next map)" : "") +
                                  ": " + e);
                return true;
            }
        }

        /// <summary>
        /// Prefix of TilemapManager.ResetTilemap (map start, editor size change). The game copies every row's active state
        /// into rowTileMapsVisible and puts rows it no longer needs aside for later maps: before that, every row this
        /// measure hid gets the game's form back (switched off, forceRenderingOff off, the game's maxFrameAge).
        /// </summary>
        public static void BeforeReset(bool[] ___rowTileMapsVisible)
        {
            if (keeper.Rows != null)
                Restore(___rowTileMapsVisible, "map start");
        }

        private static void Restore(bool[] visible, string why)
        {
            int failed;
            try
            {
                failed = keeper.Restore(visible);
            }
            catch (Exception e)
            {
                failed = -1;
                Plugin.L.LogError("tiles: keep row meshes: rows not given back (" + why + "): " + e);
            }
            gameRows.Release();
            if (failed > 0)
                Plugin.L.LogError("tiles: keep row meshes: " + failed + " rows could not be given back (" + why + "), terrain may be missing");
        }

        /// <summary>The game's row tilemaps and their renderers (cached once per map, not per frame).</summary>
        private sealed class GameRows : IRowObjects
        {
            public Tilemap[] Tilemaps;
            private TilemapRenderer[] renderers = new TilemapRenderer[0];

            public void Bind(Tilemap[] rows, int last)
            {
                if (renderers.Length < last + 1)
                    renderers = new TilemapRenderer[last + 1];
                for (int i = 1; i <= last; i++)
                {
                    TilemapRenderer r = rows[i].GetComponent<TilemapRenderer>();
                    if (r == null)
                        throw new InvalidOperationException("row " + i + " has no TilemapRenderer");
                    renderers[i] = r;
                }
                Tilemaps = rows;
            }

            public void Release()
            {
                Tilemaps = null;
                Array.Clear(renderers, 0, renderers.Length);
            }

            public bool Active(int row)
            {
                return Tilemaps[row].gameObject.activeSelf;
            }

            public void SetActive(int row, bool on)
            {
                Tilemaps[row].gameObject.SetActive(on);
            }

            public void ForceOff(int row, bool off)
            {
                renderers[row].forceRenderingOff = off;
            }

            public int FrameAge(int row)
            {
                return renderers[row].maxFrameAge;
            }

            public void SetFrameAge(int row, int frames)
            {
                renderers[row].maxFrameAge = frames;
            }
        }

        // ---- lazy and incremental object filter ----

        /// <summary>
        /// Prefix of ObjectPool.filterRows(top, bottom, left, right). The method sets every container of rows
        /// 1..tilemapSize active or inactive from these four numbers and its column range, and only touches a
        /// container whose isActive differs. After a completed call all of them match; nothing else changes isActive
        /// (checked in Hook) and only setupPoolRows makes new containers. So the same call again changes nothing, and a
        /// call with another view changes exactly the containers in the old XOR the new rectangle (ObjectFilter).
        /// </summary>
        public static bool BeforeFilter(ObjectPool __instance, int __0, int __1, int __2, int __3)
        {
            bool done = objects.Before(__instance, __0, __1, __2, __3, GameMap.tilemapSize, Bridge.PoolChunks,
                                       containers.Ready ? containers.Bind(__instance) : null);
            if (objects.Failure != null)
            {
                IncrementalFilter = objects.Incremental;
                Plugin.L.LogError(objects.Failure);
                objects.Failure = null;
            }
            return !done;
        }

        /// <summary>Postfix: runs after a completed (or left out) call, the containers match this view.</summary>
        public static void AfterFilter(ObjectPool __instance, int __0, int __1, int __2, int __3)
        {
            objects.After(__instance, __0, __1, __2, __3, GameMap.tilemapSize, Bridge.PoolChunks);
        }

        /// <summary>Postfix of ObjectPool.setupPoolRows: new containers, all active.</summary>
        public static void AfterSetup()
        {
            objects.NewContainers();
        }

        /// <summary>
        /// Postfix of PoolRow.AddObj, the only place that puts an object into a container (GameShapes.Checks): a container
        /// the incremental filter left as it was because it was empty gets its real state with its first object.
        /// </summary>
        public static void AfterAddObj(object __instance)
        {
            if (!objects.Desync)
                return;
            try
            {
                containers.Sync(__instance);
            }
            catch (Exception)
            {
                // the game's AddObj swallows its own failures for a broken container in the same way
            }
        }

        /// <summary>ObjectPool's private containers, through accessors made once (no reflection per call).</summary>
        private sealed class GameContainers : IContainers
        {
            private Func<ObjectPool, object[]> rowsOf;
            private Func<object, bool> isActive;
            private Action<object, bool> setIsActive;
            private Func<object, GameObject> parentOf;
            private object[] rows;

            public bool Ready { get { return rowsOf != null; } }

            public void Build(Type pool, Type poolRow)
            {
                BindingFlags bf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                FieldInfo all = pool.GetField("ContainerRows", bf);
                FieldInfo active = poolRow.GetField("isActive", bf);
                FieldInfo parent = poolRow.GetField("parentObj", bf);
                if (all == null || active == null || parent == null || all.FieldType != poolRow.MakeArrayType() ||
                    active.FieldType != typeof(bool) || parent.FieldType != typeof(GameObject))
                    throw new MissingMemberException("ObjectPool.ContainerRows / PoolRow.isActive / parentObj look different than expected");
                rowsOf = (Func<ObjectPool, object[]>)Getter(all, typeof(ObjectPool), typeof(object[]), typeof(Func<ObjectPool, object[]>));
                isActive = (Func<object, bool>)Getter(active, typeof(object), typeof(bool), typeof(Func<object, bool>));
                parentOf = (Func<object, GameObject>)Getter(parent, typeof(object), typeof(GameObject), typeof(Func<object, GameObject>));
                DynamicMethod set = new DynamicMethod("BigMapMod_set_isActive", null, new[] { typeof(object), typeof(bool) }, pool, true);
                ILGenerator il = set.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Castclass, poolRow);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Stfld, active);
                il.Emit(OpCodes.Ret);
                setIsActive = (Action<object, bool>)set.CreateDelegate(typeof(Action<object, bool>));
            }

            /// <summary>A getter of a private field as a delegate (the owner's class is cast to first if needed).</summary>
            private static Delegate Getter(FieldInfo f, Type arg, Type result, Type delegateType)
            {
                DynamicMethod dm = new DynamicMethod("BigMapMod_get_" + f.Name, result, new[] { arg }, typeof(ObjectPool), true);
                ILGenerator il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                if (arg != f.DeclaringType)
                    il.Emit(OpCodes.Castclass, f.DeclaringType);
                il.Emit(OpCodes.Ldfld, f);
                il.Emit(OpCodes.Ret);
                return dm.CreateDelegate(delegateType);
            }

            public IContainers Bind(ObjectPool pool)
            {
                rows = rowsOf(pool);
                return this;
            }

            public int Count { get { return rows != null ? rows.Length : 0; } }

            public bool IsActive(int id)
            {
                return isActive(rows[id]);
            }

            public void SetIsActive(int id, bool on)
            {
                setIsActive(rows[id], on);
            }

            public bool SetIfFilled(int id, bool on)
            {
                GameObject p = parentOf(rows[id]);
                if (p.transform.childCount == 0)
                    return false;
                p.SetActive(on);
                return true;
            }

            public void Sync(int id)
            {
                Sync(rows[id]);
            }

            public void Sync(object row)
            {
                if (row == null)
                    return;                             // no container there (the game's loop does not reach it either)
                GameObject p = parentOf(row);
                bool on = isActive(row);
                if (!ReferenceEquals(p, null) && p.activeSelf != on)
                    p.SetActive(on);
            }
        }
    }
}

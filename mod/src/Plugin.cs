using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;

namespace BigMapMod
{
    [BepInPlugin("de.bigmapmod", "BigMapMod", "0.1.0")]
    public class Plugin : BaseUnityPlugin
    {
        internal static ManualLogSource L;
        internal static int MapSize;
        internal static string PluginDir;
        private const string Restart = " Changing it needs a restart of the game.";

        private void Awake()
        {
            L = Logger;
            PluginDir = Path.GetDirectoryName(Info.Location);
            ConfigEntry<int> size = Config.Bind("General", "MapSize", 800,
                "Size of the additional big map option in the editor. Multiple of 80 between 480 and 1200. " +
                "Changing it needs a restart of the game.");
            MapSize = size.Value;
            ConfigEntry<int> zoomSteps = Config.Bind("General", "ZoomOutSteps", 4,
                new ConfigDescription("Additional zoom-out steps beyond the game's limit (0 = off). Two steps halve the size. " +
                    "The game never zooms out further than the whole map, so on small maps fewer steps have an effect.",
                    new AcceptableValueRange<int>(0, 8)));
            try
            {
                ZoomHooks.Install(new Harmony("de.bigmapmod.zoom"), zoomSteps.Value);
            }
            catch (Exception e)
            {
                Logger.LogError("Could not install the zoom hook, the game's zoom limits stay: " + e);
            }

            ConfigEntry<bool> rows = Config.Bind("General", "DrawOnlyVisibleRows", true,
                "Performance on big maps: the engine prepares only the part of the map around the view for display " +
                "instead of the whole map on every game tick. Does not change the simulation. " +
                "Set to false if something on screen is missing or wrong.");
            RowWindow.Enabled = rows.Value;
            ConfigEntry<bool> paint = Config.Bind("General", "FastEditorPainting", true,
                "Performance of the map editor on big maps: while terrain is painted the engine brings only the area " +
                "around the brush up to date, and the whole map once when the mouse button is released or the brush " +
                "rests. (The game works out the whole map for every single brush stroke.) " +
                "Set to false if terrain looks wrong while it is painted.");
            EditorPaint.Enabled = paint.Value;

            ConfigEntry<int> perPicture = Config.Bind("Performance", "MaxTicksPerPicture", 5,
                new ConfigDescription("Performance with the camera far out on a big map. Every game tick the engine also makes a new picture of " +
                    "everything in view, and with a whole big map in view that takes much longer than the game itself, so the game slows down. " +
                    "The mod then lets some ticks pass without a new picture: at most this many ticks share one picture. It adjusts itself: " +
                    "zoomed in, or on small maps, every tick gets its picture as before. 1 = always a picture on every tick (off). " +
                    "Higher values keep the game speed up further out, but things on screen move in small steps." + Restart,
                    new AcceptableValueRange<int>(1, 8)));
            PictureSkip.MaxTicksPerPicture = perPicture.Value;
            ConfigEntry<bool> fastCheck = Config.Bind("Performance", "FastChangeCheck", true,
                "Performance on big maps: the engine checks every tile in view for changes before it shows it. A faster check gives the " +
                "same picture in less time. Set to false if parts of the map stop updating on screen." + Restart);
            PictureSkip.FastHash = fastCheck.Value;
            ConfigEntry<bool> backlog = Config.Bind("Performance", "LimitTickBacklog", true,
                "When the computer cannot keep up with the game speed, the game normally remembers every tick it still owes and later runs " +
                "them all at once, so the game fast-forwards after you zoom back in. With this setting it owes at most a quarter of a second " +
                "and simply runs a bit slower instead. Also on normal maps. Single player only; multiplayer is never changed." + Restart);
            PictureSkip.LimitBacklog = backlog.Value;
            ConfigEntry<bool> chunks = Config.Bind("Performance", "OneTileChunkPerRow", true,
                "Big maps: each row of terrain tiles is drawn as one piece instead of up to five, so far fewer draw calls are needed " +
                "when zoomed far out. Does not change what is shown. Set to false if building or painting gets slower, or if zooming " +
                "in close gets slower." + Restart);
            TileView.RowChunks = chunks.Value;
            ConfigEntry<bool> scan = Config.Bind("Performance", "LazyTileScan", true,
                "Every frame the game looks through the whole visible map for terrain tiles to redraw, although usually there are none. " +
                "With this on it only looks where tiles were marked. Same result, less work, also on normal maps. Set to false if " +
                "terrain is not redrawn after a change." + Restart);
            TileView.LazyScan = scan.Value;
            ConfigEntry<bool> filter = Config.Bind("Performance", "LazyObjectFilter", true,
                "For every game tick the game checks which of the map's object containers are in view. With this on it only does so " +
                "when the view has changed. Same result, less work, also on normal maps. Set to false if objects are missing " +
                "after scrolling." + Restart);
            TileView.LazyFilter = filter.Value;
            ConfigEntry<bool> keepRows = Config.Bind("Performance", "KeepRowMeshes", true,
                "Big maps: when a row of terrain leaves the view the game switches it off, and when it comes back the row has to be " +
                "built again. While scrolling up or down or zooming that happens to hundreds of rows per second. With this on such rows " +
                "are only hidden and keep what was built. Does not change what is shown; uses more memory (up to a few hundred MB on a " +
                "1200 map). Works only together with LazyTileScan. Set to false if terrain is missing or flickers after scrolling." + Restart);
            TileView.KeepRows = keepRows.Value;
            ConfigEntry<bool> incremental = Config.Bind("Performance", "IncrementalObjectFilter", true,
                "Big maps: when the view moves, the game checks every one of the map's object containers (73,200 on a 1200 map) and " +
                "switches those at the view's edge on or off, although most of them are empty. With this on only the containers at the " +
                "edges the view moved over are checked, and empty ones are not switched. Same result. Set to false if objects are " +
                "missing or stay visible after scrolling." + Restart);
            TileView.IncrementalFilter = incremental.Value;
            ConfigEntry<float> freezeScale = Config.Bind("Performance", "FreezeAnimationsScale", 0.2f,
                "Performance with the camera far out on a big map: at or below this zoom the moving water and the swaying trees stand " +
                "still, because redrawing them costs much more than they show from that far. They move again as soon as you zoom back in. " +
                "The default only affects the mod's additional zoom-out steps (the game's own smallest zoom is 0.25). 0 = never." + Restart);
            FarFreeze.Scale = freezeScale.Value;
            ConfigEntry<FarFreeze.What> freezeWhat = Config.Bind("Performance", "FreezeAnimations", FarFreeze.What.TerrainAndPlants,
                "What stands still at or below FreezeAnimationsScale: TerrainAndPlants, TerrainOnly (water and other terrain " +
                "animations) or PlantsOnly (trees and other plants)." + Restart);
            FarFreeze.Parts = freezeWhat.Value;
            ConfigEntry<int> redrawRows = Config.Bind("Performance", "TileRedrawRowsPerFrame", 8,
                new ConfigDescription("Performance with the camera far out: terrain that changes (above all the animated sea) is redrawn row by row, " +
                    "and far out every row costs Unity about a millisecond, so a map with much sea in view drops to a few frames per second. " +
                    "With this at most this many rows are redrawn per frame and the others follow in the next frames: far out the sea moves " +
                    "slower and other terrain changes can show up to about a second later. Rows near the editor brush and rows that come into " +
                    "view are redrawn at once. Only at the camera scale TileRedrawBudgetScale and below. 0 = no limit (as in the game). " +
                    "Works only together with LazyTileScan." + Restart,
                    new AcceptableValueRange<int>(0, 1000)));
            TileView.BudgetRows = redrawRows.Value;
            ConfigEntry<float> redrawScale = Config.Bind("Performance", "TileRedrawBudgetScale", 0.2f,
                new ConfigDescription("The camera scale at or below which TileRedrawRowsPerFrame applies (1 = normal size). The game's own " +
                    "furthest zoom is 0.25 (0.5 on screens larger than 2560 x 1440); the mod's extra zoom-out steps are 0.175, 0.125 and " +
                    "smaller. With 0.25 or more the limit also applies at the game's own zoom levels." + Restart,
                    new AcceptableValueRange<float>(0.01f, 4f)));
            TileView.BudgetScale = redrawScale.Value;
            ConfigEntry<bool> radarChanged = Config.Bind("Performance", "RadarOnlyWhenChanged", true,
                "For every game tick the game hands the radar picture (the minimap) to the graphics card again, although it rarely " +
                "changes, and far out on a big map that waits for the busy graphics thread. With this on it is only handed over when it " +
                "has changed. Same picture, also on normal maps. Set to false if the minimap stops updating." + Restart);
            RadarUpload.Enabled = radarChanged.Value;
            ConfigEntry<float> groupScale = Config.Bind("Performance", "GroupRowsScale", 0.125f,
                new ConfigDescription("Big maps, camera far out: at this zoom scale and below (0.125 = the farthest step on a 1200 map; " +
                    "0 = never; at most 0.2) the terrain rows are drawn in groups of GroupRows, so the graphics card gets far fewer separate " +
                    "drawing jobs. At the scales the game itself offers (0.25 and closer) nothing changes." + Restart,
                    new AcceptableValueRange<float>(0f, 0.2f)));
            RowGroups.Scale = groupScale.Value;
            ConfigEntry<int> groupRows = Config.Bind("Performance", "GroupRows", 4,
                new ConfigDescription("Rows of terrain per group for GroupRowsScale (1 = off). What you may see: a tree, unit or animation " +
                    "is drawn over the terrain of up to this many rows minus one in front of it, at the far zoom 2 pixels per row. That shows " +
                    "only where that terrain rises: the top of something just behind a building, wall or cliff, and moving parts of a " +
                    "building over its own front. Larger groups save a little more. Set to 1 if " +
                    "terrain or buildings look wrong when zoomed far out." + Restart,
                    new AcceptableValueRange<int>(1, 32)));
            RowGroups.Rows = groupRows.Value;
            // the map image export (button in the game's menu, hotkey); also on normal maps, its hooks act only during an export
            MapExport.Init(Config, Logger);

            if (Environment.GetEnvironmentVariable("BIGMAP_PATCHED") != "1")
            {
                Logger.LogError("The preloader patcher did not run (BepInEx/patchers/BigMapMod.Patcher.dll). Big maps are disabled.");
                return;
            }
            if (Bridge.MaxStride != MapSize)
            {
                Logger.LogWarning("MapSize " + MapSize + " becomes active after the next restart; this session uses " + Bridge.MaxStride + ".");
                MapSize = Bridge.MaxStride;
            }
            if (!EngineManager.Init())
                return;
            try
            {
                Harmony h = new Harmony("de.bigmapmod");
                Type ei = typeof(EngineInterface);
                BindingFlags bf = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                // The hooks sit on the game's managed wrappers. (The generated engine stubs themselves contain
                // "calli", which Harmony cannot re-emit.)
                h.Patch(ei.GetMethod("sendPath", bf), prefix: new HarmonyMethod(typeof(Hooks), "SendPath"));
                h.Patch(ei.GetMethod("newMapEditor", bf), prefix: new HarmonyMethod(typeof(Hooks), "NewEditorMap"));
                h.Patch(ei.GetMethod("LoadSaveFile", bf), prefix: new HarmonyMethod(typeof(Hooks), "LoadFile"), postfix: new HarmonyMethod(typeof(Hooks), "Loaded"));
                h.Patch(ei.GetMethod("LoadMapFile", bf), prefix: new HarmonyMethod(typeof(Hooks), "LoadFile"), postfix: new HarmonyMethod(typeof(Hooks), "Loaded"));
                h.Patch(ei.GetMethod("loadMap", bf), prefix: new HarmonyMethod(typeof(Hooks), "LoadMap"), postfix: new HarmonyMethod(typeof(Hooks), "Loaded"));
                try
                {
                    // These set the game type up in the engine (difficulty, free build options ...) and only then
                    // call loadMap: the engine has to be the right one before that.
                    foreach (string name in new[] { "loadSiegeMap", "loadInvasionMap", "loadCustomEcoMap", "loadJustBuildMap" })
                        h.Patch(ei.GetMethod(name, bf), prefix: new HarmonyMethod(typeof(Hooks), "LoadNamedMap"));
                    foreach (string name in new[] { "loadCampaignMap", "loadEcoCampaignMap", "loadExtraCampaignMap", "loadTutorial" })
                        h.Patch(ei.GetMethod(name, bf), prefix: new HarmonyMethod(typeof(Hooks), "LoadBuiltinMap"));
                }
                catch (Exception e)
                {
                    Logger.LogWarning("map set-up hooks not installed, a game type chosen in the menu may reach the wrong engine: " + e.Message);
                }
                // Engine calls that read a whole file without loading it as a map: the save list (every .sav) and the
                // siege menu. An engine of another map size reads a big file past its save buffer (access violation in
                // the original engine with any big save above 2.5 MB).
                h.Patch(ei.GetMethod("GetCampaignLevel", bf), prefix: new HarmonyMethod(typeof(Hooks), "CampaignLevel"));
                h.Patch(ei.GetMethod("GetScenarioTroopsInfo", bf), prefix: new HarmonyMethod(typeof(Hooks), "ScenarioTroops"));
                try
                {
                    // the editor's "change map size" builds the game's map anew without loading anything
                    h.Patch(typeof(GameMap).GetMethod("changeMapSize", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic),
                        postfix: new HarmonyMethod(typeof(Hooks), "MapSizeChanged"));
                }
                catch (Exception e)
                {
                    Logger.LogWarning("editor map size hook not installed: " + e.Message);
                }
                EditorUi.Install(h);
                RowWindow.Hook(new Harmony("de.bigmapmod.rows"));
                EditorPaint.Hook(new Harmony("de.bigmapmod.paint"));
                Logger.LogInfo("BigMapMod ready: big map size " + MapSize + " (engine is built on first use)");
            }
            catch (Exception e)
            {
                Logger.LogError("Could not install hooks, big maps are disabled: " + e);
                return;
            }
            // Raised object limits: sprite pools that grow on big maps, the editor's limit counters.
            Optional("pools", delegate { PoolGrow.Hook(new Harmony("de.bigmapmod.pools")); });
            Optional("limit counters", delegate { LimitsDisplay.Hook(new Harmony("de.bigmapmod.limits")); });
            // The performance measures look after themselves: each one that does not fit the game stays off.
            Optional("pictures", delegate { PictureSkip.Hook(new Harmony("de.bigmapmod.pictures")); });
            Optional("tiles", delegate { TileView.Hook(new Harmony("de.bigmapmod.tiles")); });
            Optional("animations", delegate { FarFreeze.Hook(new Harmony("de.bigmapmod.freeze")); });
            Optional("row groups", delegate { RowGroups.Hook(new Harmony("de.bigmapmod.groups")); });
            // last, so that its measuring hooks wrap the ones above
            Optional("perf", delegate { PerfLog.Init(Config, Logger); });
        }

        private void Optional(string name, Action install)
        {
            try
            {
                install();
            }
            catch (Exception e)
            {
                Logger.LogWarning(name + ": not available: " + e);
            }
        }
    }

    /// <summary>
    /// Lets the camera zoom out further than the game allows. The game moves a zoom position in half steps
    /// (3 = normal size, 1 = its limit, a quarter of the normal size) and looks the scale up in a table that ends
    /// at 0.125. This hook lowers the limit by the configured number of half steps and continues the table.
    /// The game's own rule that the map always fills the screen (PerfectPixelWithZoom.capZoom) stays in force.
    /// </summary>
    internal static class ZoomHooks
    {
        private static readonly float[] Table = { 0.125f, 0.175f, 0.25f, 0.35f, 0.5f, 0.7f, 1f, 1.5f, 2f, 3f, 4f };
        private static int extraSteps;
        private static FieldInfo zoomPos, zoomNext;
        private static MethodInfo zoom;
        private static bool failed;

        public static void Install(Harmony h, int steps)
        {
            extraSteps = steps;
            if (steps <= 0)
                return;
            BindingFlags bf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            Type t = typeof(PerfectPixelWithZoom);
            zoomPos = t.GetField("zoomPos", bf);
            zoomNext = t.GetField("zoomNextValue", bf);
            zoom = t.GetMethod("Zoom", bf);
            MethodInfo adjust = t.GetMethod("adjustZoom", bf);
            if (zoomPos == null || zoomNext == null || zoom == null || adjust == null)
                throw new MissingMemberException("PerfectPixelWithZoom looks different than expected");
            h.Patch(adjust, prefix: new HarmonyMethod(typeof(ZoomHooks), "AdjustZoom"));
            Plugin.L.LogInfo("zoom: " + steps + " additional zoom-out steps (smallest scale " + Scale(1f - 0.5f * steps) + ")");
        }

        /// <summary>Scale of a zoom position. Below the game's table its sequence 0.5, 0.35, 0.25, 0.175 ... goes on.</summary>
        internal static float Scale(float pos)
        {
            int k = (int)Math.Round(pos * 2f);
            if (k >= Table.Length)
                k = Table.Length - 1;
            if (k >= 0)
                return Table[k];
            int halvings = (1 - k) / 2;                     // k = -1, -2 -> 1;  -3, -4 -> 2 ...
            float v = 0.125f / (1 << halvings);
            return (k & 1) != 0 ? v * 1.4f : v;
        }

        /// <summary>Replaces PerfectPixelWithZoom.adjustZoom for the normal (map locked) camera.</summary>
        public static bool AdjustZoom(PerfectPixelWithZoom __instance, float adjustment, bool loop)
        {
            if (failed || CameraControls2D.instance == null || !CameraControls2D.instance.isMapLocked())
                return true;
            try
            {
                if (GameData.Instance.game_type == 4)
                    EngineInterface.TutorialAction(3);
                float max = 3f;
                float min = (__instance.CanUserExtraZoom() ? 1f : 2f) - 0.5f * extraSteps;
                // The game never shows more than the map. Positions beyond that point would change nothing (and
                // zooming back in would first have to cross them), so the lowest position is the one that reaches it.
                float cap = Math.Min(1f, Math.Max(__instance.getMaxWidthZoom(), __instance.getMaxHeightZoom()));
                while (min < max && Scale(min + 0.5f) <= cap)
                    min += 0.5f;
                float pos = (float)zoomPos.GetValue(__instance) + adjustment;
                if (pos > max)
                    pos = loop ? min : max;
                else if (pos < min)
                    pos = loop ? max : min;
                zoomPos.SetValue(__instance, pos);
                zoom.Invoke(__instance, new object[] { pos });
                if (pos < 0f)
                    zoomNext.SetValue(__instance, Scale(pos));
                return false;
            }
            catch (Exception e)
            {
                failed = true;
                Plugin.L.LogError("zoom hook failed, back to the game's zoom limits: " + e);
                return true;
            }
        }
    }

    /// <summary>Loads the patched engine DLLs and switches the game between them and the original engine.</summary>
    internal static class EngineManager
    {
        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryW(string path);

        [DllImport("kernel32", CharSet = CharSet.Ansi, SetLastError = true, BestFitMapping = false)]
        private static extern IntPtr GetProcAddress(IntPtr module, string name);

        private static string[] names;
        private static object engineLock;
        private static readonly Dictionary<int, IntPtr[]> engines = new Dictionary<int, IntPtr[]>();
        private static readonly Dictionary<int, LimitSet> limits = new Dictionary<int, LimitSet>();    // object limits per loaded engine
        private static string lastPath, lastAuto, lastSave;

        /// <summary>Stride of the engine that currently receives the game's calls (400 = original).</summary>
        public static int Active = 400;

        public static bool Init()
        {
            BindingFlags bf = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            names = typeof(EngineInterface).GetMethods(bf)
                .Where(m => m.Name.EndsWith(PatchSuffix, StringComparison.Ordinal))
                .Select(m => m.Name.Substring(0, m.Name.Length - PatchSuffix.Length))
                .OrderBy(n => n, StringComparer.Ordinal).ToArray();
            FieldInfo lockField = typeof(EngineInterface).GetField("threadLock", bf);
            engineLock = lockField != null ? lockField.GetValue(null) : null;
            if (names.Length == 0 || engineLock == null)
            {
                Plugin.L.LogError("EngineInterface does not look as expected (" + names.Length + " imports). Big maps are disabled.");
                return false;
            }
            return true;
        }

        private const string PatchSuffix = "__vanilla";

        public static void RememberPaths(string path, string auto, string save)
        {
            lastPath = path;
            lastAuto = auto;
            lastSave = save;
        }

        private static string OriginalDll()
        {
            return Path.Combine(Path.Combine(Path.Combine(UnityEngine.Application.dataPath, "Plugins"), "x86_64"), "StrongholdDE.dll");
        }

        private static IntPtr[] Load(int size)
        {
            IntPtr[] slots;
            if (engines.TryGetValue(size, out slots))
                return slots;
            byte[] original = File.ReadAllBytes(OriginalDll());
            byte[] table = File.ReadAllBytes(Path.Combine(Plugin.PluginDir, "patch_table.bin"));
            // The engine writes a whole tick into the game's record buffers without a bound check: they were sized at
            // start for the limits the preloader read (Bridge.MaxLimits) and must hold this engine's tick too.
            LimitSet lim = LimitSet.From(EnginePatcher.ObjectLimits(table, size));
            int need = LimitSet.BufferShorts(size, lim);
            if (need > Bridge.TileBufferShorts)
                throw new InvalidOperationException("the record buffers (" + Bridge.TileBufferShorts + " shorts) are too small for the engine of map size " +
                    size + " with object limits " + lim.Format() + " (" + need + " shorts); the patch table changed after the game started? Restart the game.");
            string hash, tableHash;
            using (SHA256 sha = SHA256.Create())
            {
                hash = BitConverter.ToString(sha.ComputeHash(original), 0, 6).Replace("-", "").ToLowerInvariant();
                tableHash = BitConverter.ToString(sha.ComputeHash(table), 0, 6).Replace("-", "").ToLowerInvariant();
            }
            string dir = Path.Combine(Paths.CachePath, "BigMapMod");
            Directory.CreateDirectory(dir);
            string dll = Path.Combine(dir, "StrongholdDE_" + size + "_" + hash + "_" + tableHash + ".dll");
            if (!File.Exists(dll))
            {
                // engines built from an older patch table or game version are of no use any more
                foreach (string old in Directory.GetFiles(dir, "StrongholdDE_" + size + "_*.dll"))
                {
                    try { File.Delete(old); }
                    catch (Exception) { }
                }
                byte[] patched = EnginePatcher.Apply(original, table, size);
                File.WriteAllBytes(dll, patched);
                Plugin.L.LogInfo("built " + dll);
            }
            IntPtr module = LoadLibraryW(dll);
            if (module == IntPtr.Zero)
                throw new InvalidOperationException("LoadLibrary failed for " + dll + " (error " + Marshal.GetLastWin32Error() + ")");
            slots = new IntPtr[names.Length];
            for (int i = 0; i < names.Length; i++)
            {
                slots[i] = GetProcAddress(module, names[i]);
                if (slots[i] == IntPtr.Zero)
                    throw new InvalidOperationException("engine export " + names[i] + " not found");
            }
            // first of all, and before the engine counts as loaded: an engine with more plants must not be used
            // without the hook that keeps the big rocks of older files (it throws if it cannot be installed)
            OldFiles.Install(module, size, table);
            engines[size] = slots;
            limits[size] = lim;
            Plugin.L.LogInfo("engine for map size " + size + " loaded, object limits " + lim.Format() +
                             " (record buffers " + Bridge.TileBufferShorts + " shorts, this engine needs " + need + ")");
            RowWindow.Install(module, size);
            EditorPaint.Install(module, size);
            PictureSkip.Install(module, size);
            FarFreeze.Install(module, size);
            return slots;
        }

        /// <summary>Makes the engine for the given stride the active one. Returns false if that is not possible.</summary>
        public static bool Use(int size)
        {
            if (size == Active)
                return true;
            lock (engineLock)
            {
                try
                {
                    if (size == 400)
                    {
                        Array.Clear(Bridge.Slots, 0, Bridge.Slots.Length);
                    }
                    else
                    {
                        if (size > Bridge.MaxStride || !Bridge.IsUsableSize(size))
                            throw new InvalidOperationException("map size " + size + " is larger than the configured MapSize " + Bridge.MaxStride);
                        IntPtr[] slots = Load(size);
                        Array.Copy(slots, Bridge.Slots, slots.Length);
                    }
                }
                catch (Exception e)
                {
                    Plugin.L.LogError("Cannot switch to the engine for map size " + size + ": " + e);
                    return false;
                }
                Bridge.Stride = size;
                Bridge.SortBase = Bridge.SortBaseFor(size);
                Active = size;
                LimitSet lim;
                if (size == 400 || !limits.TryGetValue(size, out lim))
                    lim = null;
                PoolGrow.Activate(size, lim);
                LimitsDisplay.Activate(size, lim);
                RowWindow.Activate(size);
                EditorPaint.Activate(size);
                PictureSkip.Activate(size);
                FarFreeze.Activate(size);
                Plugin.L.LogInfo("active engine: " + (size == 400 ? "original" : "big map " + size));
                // the newly active engine has not seen the last sendPath call
                if (lastPath != null)
                    EngineInterface.sendPath(lastPath, lastAuto, lastSave);
                return true;
            }
        }

        /// <summary>
        /// The section guard (LimitHook.Check) for a file that is about to go to the engine of the given big map size:
        /// false if the file must not be loaded (one error line in the log). The engine is loaded for that (not made
        /// active); if it cannot be loaded, Use reports it.
        /// </summary>
        public static bool Admits(string path, int size, byte[] data)
        {
            LimitHook.Guard guard;
            lock (engineLock)
            {
                if (size > Bridge.MaxStride || !Bridge.IsUsableSize(size))
                    return true;
                try
                {
                    Load(size);
                }
                catch (Exception)
                {
                    return true;
                }
                guard = OldFiles.GuardFor(size);
            }
            List<string> problems = guard == null || data == null ? null : LimitHook.Check(data, size, guard);
            if (problems == null || problems.Count == 0)
                return true;
            Plugin.L.LogError("Refused to load \"" + path + "\": it does not fit the engine for map size " + size + " (" +
                string.Join("; ", problems.ToArray()) + "). It was written with other object limits; loading it would overwrite the engine's memory.");
            return false;
        }

        /// <summary>Map size a save or map file was written for: 400 for normal files.</summary>
        public static int DetectSize(string path)
        {
            byte[] data;
            return DetectSize(path, out data);
        }

        /// <summary>The same, with the whole file (null if it could not be read). The guard needs all of it: the
        /// stream lengths of compressed sections stand at their data, which can lie anywhere in the file (an engine
        /// writes up to its save buffer, 37 MB at 1200; the game lists files up to twice that).</summary>
        public static int DetectSize(string path, out byte[] data)
        {
            data = null;
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                    return 400;
                using (FileStream fs = File.OpenRead(path))
                {
                    int len = (int)Math.Min(fs.Length, 256L << 20);
                    data = new byte[len];
                    int got = 0;
                    while (got < len)
                    {
                        int r = fs.Read(data, got, len - got);
                        if (r <= 0) break;
                        got += r;
                    }
                }
                // The section directory starts with the sizes of the first tile layers: 2T, 2T, 2T, 4T, T, T
                for (int n = 480; n <= 1600; n += 80)
                {
                    uint t = (uint)(n * (n / 2 + 1));
                    uint[] sig = { 2 * t, 2 * t, 2 * t, 4 * t, t, t };
                    byte[] pat = new byte[24];
                    for (int i = 0; i < 6; i++)
                        Array.Copy(BitConverter.GetBytes(sig[i]), 0, pat, 4 * i, 4);
                    if (IndexOf(data, pat) >= 0)
                        return n;
                }
            }
            catch (Exception e)
            {
                Plugin.L.LogWarning("could not inspect " + path + ": " + e.Message);
            }
            return 400;
        }

        /// <summary>
        /// Map size of a file by the size signature in its first 64 KB (the section list is in the file's header):
        /// 400 for a normal or missing file, 0 if the file cannot be read. Never throws.
        /// </summary>
        public static int QuickSize(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                    return 400;
                byte[] data;
                using (FileStream fs = File.OpenRead(path))
                {
                    int len = (int)Math.Min(fs.Length, 1L << 16);
                    data = new byte[len];
                    int got = 0;
                    while (got < len)
                    {
                        int r = fs.Read(data, got, len - got);
                        if (r <= 0) break;
                        got += r;
                    }
                }
                for (int n = 480; n <= 1600; n += 80)
                {
                    uint t = (uint)(n * (n / 2 + 1));
                    uint[] sig = { 2 * t, 2 * t, 2 * t, 4 * t, t, t };
                    byte[] pat = new byte[24];
                    for (int i = 0; i < 6; i++)
                        Array.Copy(BitConverter.GetBytes(sig[i]), 0, pat, 4 * i, 4);
                    if (IndexOf(data, pat) >= 0)
                        return n;
                }
                return 400;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        /// <summary>True if the active engine may read the file: a 400 file (every engine reads those: its buffers
        /// are at least as large), or one of the active engine's own size.</summary>
        public static bool FitsActive(string path)
        {
            int n = QuickSize(path);
            return n == 400 || (n != 0 && n == Active);
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int TroopsCall(IntPtr path, int length, IntPtr result);

        /// <summary>
        /// Start troops of a siege map of another big size than the active engine's, read by the engine of the file's
        /// own size without making it the active one (DLL_GetScenarioTroopsInfo only reads the file; it works in an
        /// engine that got no other call before). Null if that engine cannot be used.
        /// </summary>
        public static int[] TroopsOf(string path, int size)
        {
            if (size <= 400 || engineLock == null)
                return null;
            lock (engineLock)
            {
                try
                {
                    if (size > Bridge.MaxStride || !Bridge.IsUsableSize(size))
                        return null;
                    IntPtr[] slots = Load(size);
                    int k = Array.IndexOf(names, "DLL_GetScenarioTroopsInfo");
                    if (k < 0)
                        return null;
                    TroopsCall call = (TroopsCall)Marshal.GetDelegateForFunctionPointer(slots[k], typeof(TroopsCall));
                    byte[] bytes = Encoding.Unicode.GetBytes(path);
                    int[] result = new int[11];
                    GCHandle a = GCHandle.Alloc(bytes, GCHandleType.Pinned), b = GCHandle.Alloc(result, GCHandleType.Pinned);
                    try
                    {
                        call(a.AddrOfPinnedObject(), bytes.Length, b.AddrOfPinnedObject());
                    }
                    finally
                    {
                        a.Free();
                        b.Free();
                    }
                    return result;
                }
                catch (Exception e)
                {
                    Plugin.L.LogWarning("start troops of \"" + path + "\" not read: " + e.Message);
                    return null;
                }
            }
        }

        private static int IndexOf(byte[] data, byte[] pat)
        {
            int end = data.Length - pat.Length;
            byte first = pat[0];
            for (int i = 0; i <= end; i++)
            {
                if (data[i] != first) continue;
                int k = 1;
                while (k < pat.Length && data[i + k] == pat[k]) k++;
                if (k == pat.Length) return i;
            }
            return -1;
        }
    }

    /// <summary>Harmony prefixes on the game's wrappers around the engine entry points that start a map.</summary>
    internal static class Hooks
    {
        public static void SendPath(string gameDataPath, string multiplayerAutoSaveName, string saveFolder)
        {
            EngineManager.RememberPaths(gameDataPath, multiplayerAutoSaveName, saveFolder);
        }

        public static void NewEditorMap(ref int size)
        {
            if (size > 400 && !EngineManager.Use(size))
            {
                // the active engine would build a big map in its 400 tables
                Plugin.L.LogError("The engine for map size " + size + " cannot be used; the editor gets a 400 map instead.");
                size = 400;
            }
            if (size <= 400)
                EngineManager.Use(400);
            MapStarting();
        }

        /// <summary>Prefix of EngineInterface.GetCampaignLevel (save list): files of another map size than the active
        /// engine's are not handed to it (-1: no campaign mission, which a big save never is).</summary>
        public static bool CampaignLevel(string mapName, ref int __result)
        {
            if (EngineManager.FitsActive(mapName))
                return true;
            __result = -1;
            return false;
        }

        /// <summary>Prefix of EngineInterface.GetScenarioTroopsInfo (siege menu, the selected map): a file of another
        /// map size than the active engine's is read by the engine of its own size (not made active); no start troops
        /// if that engine cannot be used (a map above the session's MapSize: it cannot be started either).</summary>
        public static bool ScenarioTroops(string mapName, ref int[] __result)
        {
            int size = EngineManager.QuickSize(mapName);
            if (size == 400 || (size != 0 && size == EngineManager.Active))
                return true;
            __result = EngineManager.TroopsOf(mapName, size) ?? new int[11];
            return false;
        }

        private static void MapStarting()
        {
            RowWindow.MapStarting();
            EditorPaint.MapStarting();
            PictureSkip.MapStarting();
            TileView.MapStarting();
        }

        // A file that must not be loaded (Switch returns false) skips the game's wrapper and gives the game
        // errorCode 0. LoadSaveFile / LoadMapFile return that themselves when the engine fails to load a file; loadMap
        // would return 1 with an empty map, but its single-player callers go on only with errorCode 1, so 0 stops them
        // too. Multiplayer ignores errorCode (Platform_Multiplayer): after a refusal the host goes on with
        // StartMultiplayerGame and default return data (map size 0) while the engine still holds the previous map;
        // all players of a multiplayer game need the same MapSize, and big maps in multiplayer are untested.
        // What the player sees: the standalone mission menus stay where they are; "load game" from the main menu or
        // during a game and "load map" in the editor have switched scene / stopped the simulation BEFORE the wrapper
        // is called, so they end in an empty scene, as with any file the engine cannot read (the engine is not
        // touched; back to the main menu from there).
        public static bool LoadFile(string path, ref EngineInterface.LoadMapReturnData __result)
        {
            return Admit(Switch(path), ref __result);
        }

        public static bool LoadMap(string fileName, ref EngineInterface.LoadMapReturnData __result)
        {
            return Admit(Switch(fileName), ref __result);
        }

        /// <summary>Prefix of the wrappers that start a map file as siege, invasion, economic mission or free build.</summary>
        public static bool LoadNamedMap(string mapName, ref EngineInterface.LoadMapReturnData __result)
        {
            return Admit(Switch(mapName), ref __result);
        }

        /// <summary>Postfix of the load wrappers: what the old-files hook did with the file.</summary>
        public static void Loaded()
        {
            OldFiles.Report(EngineManager.Active);
        }

        private static bool Admit(bool ok, ref EngineInterface.LoadMapReturnData result)
        {
            if (!ok)
                result = default(EngineInterface.LoadMapReturnData);
            return ok;
        }

        /// <summary>Prefix of the wrappers that start a campaign mission or the tutorial: always normal maps.</summary>
        public static void LoadBuiltinMap()
        {
            EngineManager.Use(400);
        }

        /// <summary>Postfix of GameMap.changeMapSize (the simulation is stopped).</summary>
        public static void MapSizeChanged()
        {
            MapStarting();
        }

        /// <summary>Picks the engine for the file. False: the file must not be loaded (nothing was switched).</summary>
        private static bool Switch(string path)
        {
            byte[] data;
            int size = EngineManager.DetectSize(path, out data);
            if (size != 400 && !EngineManager.Admits(path, size, data))
                return false;
            if (!EngineManager.Use(size) && size != 400)
            {
                // the active engine would read a file of another map size past its tables
                Plugin.L.LogError("\"" + path + "\" is a big map (" + size + ") that this session cannot load.");
                return false;
            }
            MapStarting();
            return true;
        }
    }

    /// <summary>
    /// Performance on big maps. The engine prepares the whole map for display on every tick (it writes a record for
    /// everything that changed and tracks every object); the game then shows only the rows around the view. On a
    /// 1200 map that is most of the tick time. A small hook in the loaded engine (RowHook) lets its draw loop skip
    /// the map rows outside a window, and this class keeps the window around what the game shows.
    ///
    /// The engine's own protocol covers the rest: objects in rows that leave the window are reported as deleted,
    /// rows that enter it are sent with everything that changed in the meantime. The simulation is not affected.
    /// Whenever the picture is rebuilt (map start, rotation) the window is opened completely for a moment.
    ///
    /// One thing the draw loop does besides drawing: a unit that walks into a tower or building is shown for a few
    /// more frames, and the loop counts these frames down while it draws the unit. For the units in the skipped
    /// rows AfterTick does the counting, otherwise such a unit would show up for a moment when the view gets there.
    /// </summary>
    internal static class RowWindow
    {
        [DllImport("kernel32", SetLastError = true)]
        private static extern IntPtr VirtualAlloc(IntPtr address, UIntPtr size, uint type, uint protect);

        [DllImport("kernel32", SetLastError = true)]
        private static extern bool VirtualProtect(IntPtr address, UIntPtr size, uint protect, out uint oldProtect);

        [DllImport("kernel32")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32")]
        private static extern bool FlushInstructionCache(IntPtr process, IntPtr address, UIntPtr size);

        private const int Everything = 1 << 30;
        private const int StartFrames = 8;              // engine frames with the whole map after a map start ...
        private const int RotateFrames = 6;             // ... and after a rotation
        private const int RowsBelow = 53;               // the game shows tall things from up to 52 rows below the screen
        private const int MarginRows = 32;              // head start for scrolling, plus a quarter of the view height

        /// <summary>Config switch. Also cleared when the game does not look as expected.</summary>
        public static bool Enabled;

        private static readonly Dictionary<int, IntPtr> windows = new Dictionary<int, IntPtr>();    // map size -> R0, R1, S0, S1
        private static volatile IntPtr active = IntPtr.Zero;    // the window of the engine in use
        private static volatile int wholeFrames;                // engine frames the game still has to get with the whole map
        private static bool failed;
        private static readonly Dictionary<int, RowHook.Fade> fades = new Dictionary<int, RowHook.Fade>();
        private static volatile RowHook.Fade activeFade;
        private static object engineLock = new object();        // the game's lock around its engine calls

        public static void Hook(Harmony h)
        {
            if (!Enabled)
            {
                Plugin.L.LogInfo("rows: the engine draws the whole map (DrawOnlyVisibleRows = false)");
                return;
            }
            try
            {
                BindingFlags bf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                MethodInfo filter = typeof(TilemapManager).GetMethod("filterRows", bf);
                MethodInfo rotate = typeof(GameMap).GetMethod("setMapRotation", bf);
                MethodInfo frame = typeof(GameData).GetMethod("SetCameraFromGameState", bf);
                if (filter == null || rotate == null || frame == null)
                    throw new MissingMemberException("TilemapManager.filterRows / GameMap.setMapRotation / GameData.SetCameraFromGameState not found");
                h.Patch(filter, prefix: new HarmonyMethod(typeof(RowWindow), "View"));
                h.Patch(rotate, prefix: new HarmonyMethod(typeof(RowWindow), "Rotating"));
                h.Patch(frame, prefix: new HarmonyMethod(typeof(RowWindow), "Frame"));
            }
            catch (Exception e)
            {
                Enabled = false;
                Plugin.L.LogWarning("rows: not available, the engine draws the whole map: " + e.Message);
                return;
            }
            try
            {
                BindingFlags bf = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                MethodInfo run = typeof(EngineInterface).GetMethod("run", bf);
                if (run == null)
                    throw new MissingMemberException("EngineInterface.run not found");
                FieldInfo gameLock = typeof(EngineInterface).GetField("threadLock", bf);
                object o = gameLock != null ? gameLock.GetValue(null) : null;
                if (o != null)
                    engineLock = o;
                h.Patch(run, postfix: new HarmonyMethod(typeof(RowWindow), "AfterTick"));
            }
            catch (Exception e)
            {
                Plugin.L.LogWarning("rows: " + FadeNote + ": " + e.Message);
            }
        }

        private const string FadeNote = "units that walked into a building may show up for a moment after scrolling";

        /// <summary>Puts the hook into a freshly loaded engine (it has not run yet). Without it the engine draws everything.</summary>
        public static void Install(IntPtr module, int size)
        {
            if (!Enabled || windows.ContainsKey(size))
                return;
            try
            {
                long image = module.ToInt64();
                for (int i = 0; i < RowHook.SiteBytes.Length; i++)
                {
                    if (Marshal.ReadByte(module, RowHook.Site + i) != RowHook.SiteBytes[i])
                        throw new InvalidOperationException("the engine's draw loop looks different than expected");
                }
                int pe = Marshal.ReadInt32(module, 0x3C);
                long imageSize = (uint)Marshal.ReadInt32(module, pe + 24 + 56);
                IntPtr cave = Allocate(image, imageSize);
                if (cave == IntPtr.Zero)
                    throw new InvalidOperationException("no free memory near the engine");
                long data = cave.ToInt64(), code = data + 16;
                Marshal.WriteInt32(cave, 0, 0);
                Marshal.WriteInt32(cave, 4, Everything);
                Marshal.WriteInt32(cave, 8, 0);
                Marshal.WriteInt32(cave, 12, 0);
                byte[] body = RowHook.Code(data, code, image);
                Marshal.Copy(body, 0, new IntPtr(code), body.Length);
                IntPtr site = new IntPtr(image + RowHook.Site);
                byte[] jump = RowHook.Jump(image + RowHook.Site, code);
                uint old;
                if (!VirtualProtect(site, (UIntPtr)(uint)jump.Length, 0x40, out old))
                    throw new InvalidOperationException("VirtualProtect failed (error " + Marshal.GetLastWin32Error() + ")");
                Marshal.Copy(jump, 0, site, jump.Length);
                VirtualProtect(site, (UIntPtr)(uint)jump.Length, old, out old);
                FlushInstructionCache(GetCurrentProcess(), site, (UIntPtr)(uint)jump.Length);
                windows[size] = cave;
                Plugin.L.LogInfo("rows: draw window installed in the engine for map size " + size);
            }
            catch (Exception e)
            {
                Plugin.L.LogWarning("rows: not available for map size " + size + ", the engine draws the whole map: " + e.Message);
                return;
            }
            try
            {
                fades[size] = RowHook.FindFade(module);
            }
            catch (Exception e)
            {
                Plugin.L.LogWarning("rows: " + FadeNote + " (map size " + size + "): " + e.Message);
            }
        }

        /// <summary>One page of memory that the engine's code can reach with 32 bit jumps.</summary>
        internal static IntPtr Allocate(long image, long imageSize)
        {
            const long step = 0x10000, reach = 0x60000000;
            for (long a = (image + imageSize + step - 1) & ~(step - 1); a < image + reach; a += step)
            {
                IntPtr p = VirtualAlloc(new IntPtr(a), (UIntPtr)0x1000u, 0x3000, 0x40);
                if (p != IntPtr.Zero)
                    return p;
            }
            for (long a = (image & ~(step - 1)) - step; a > image + imageSize - reach && a > step; a -= step)
            {
                IntPtr p = VirtualAlloc(new IntPtr(a), (UIntPtr)0x1000u, 0x3000, 0x40);
                if (p != IntPtr.Zero)
                    return p;
            }
            return IntPtr.Zero;
        }

        /// <summary>The engine for this map size receives the game's calls from now on (400: the original, no window).</summary>
        public static void Activate(int size)
        {
            IntPtr w;
            RowHook.Fade f;
            active = windows.TryGetValue(size, out w) ? w : IntPtr.Zero;
            activeFade = fades.TryGetValue(size, out f) ? f : null;
            MapStarting();
        }

        /// <summary>A map is created or loaded: the game needs the whole map once.</summary>
        public static void MapStarting()
        {
            wholeFrames = StartFrames;
            Write(0, Everything);
        }

        /// <summary>Prefix of GameMap.setMapRotation: the game throws its picture away and the engine sends it again.</summary>
        public static void Rotating()
        {
            Write(0, Everything);
        }

        /// <summary>
        /// Prefix of GameData.SetCameraFromGameState, which the game calls for every engine frame it shows.
        /// Counts the frames that were made with the whole map.
        /// </summary>
        public static void Frame(EngineInterface.PlayState __0)
        {
            int n = wholeFrames;
            if (n > 0)
                n--;
            if (__0 != null && __0.rotateHappened > 0 && n < RotateFrames)
                n = RotateFrames;
            wholeFrames = n;
        }

        /// <summary>
        /// Prefix of TilemapManager.filterRows, which the game calls every frame with the tile rows on screen
        /// (its row numbers are the engine's). The window follows these rows.
        /// </summary>
        public static void View(int __0, int __1)
        {
            if (active == IntPtr.Zero || failed)
                return;
            try
            {
                GameMap map = GameMap.instance;
                if (wholeFrames > 0 || (map != null && map.pendingRotationtriggered))
                {
                    Write(0, Everything);
                    return;
                }
                int margin = MarginRows + Math.Max(0, __1 - __0) / 4;
                Write(__0 - margin, __1 + RowsBelow + margin);
            }
            catch (Exception e)
            {
                failed = true;
                Write(0, Everything);
                Plugin.L.LogError("rows: failed, the engine draws the whole map from now on: " + e);
            }
        }

        /// <summary>
        /// Postfix of EngineInterface.run, on the game's simulation thread after an engine tick. Counts down the
        /// "still shown for n frames" of the units the engine did not draw in this frame, as its draw loop does
        /// for the ones it draws. With the whole map drawn there is no such unit.
        /// </summary>
        public static void AfterTick()
        {
            RowHook.Fade f = activeFade;
            IntPtr w = active;
            // (Also on the ticks the game runs with "frame skip": they leave the simulation out, not the picture.)
            if (f == null || w == IntPtr.Zero || failed)
                return;
            try
            {
                lock (engineLock)
                {
                    int frame = Marshal.ReadInt32(f.Frame);
                    if (frame == f.LastFrame)
                        return;                                     // the engine made no new picture
                    f.LastFrame = frame;
                    if (Marshal.ReadInt32(w, 0) <= 0 && Marshal.ReadInt32(w, 4) >= Everything)
                        return;                                     // it drew every row itself
                    RowHook.CountDown(f, frame);
                }
            }
            catch (Exception e)
            {
                activeFade = null;
                Plugin.L.LogWarning("rows: " + FadeNote + ": " + e);
            }
        }

        /// <summary>
        /// Sets the window of the active engine. The engine may be in its draw loop on another thread: it compares
        /// each row with both limits, so the limit that widens the window is written first and the engine never
        /// sees a window smaller than the old and the new one have in common.
        /// </summary>
        private static void Write(int first, int end)
        {
            IntPtr w = active;
            if (w == IntPtr.Zero)
                return;
            int oldFirst = Marshal.ReadInt32(w, 0), oldEnd = Marshal.ReadInt32(w, 4);
            if (first == oldFirst && end == oldEnd)
                return;
            if (end > oldEnd)
            {
                Marshal.WriteInt32(w, 4, end);
                Marshal.WriteInt32(w, 0, first);
            }
            else
            {
                Marshal.WriteInt32(w, 0, first);
                Marshal.WriteInt32(w, 4, end);
            }
        }
    }

    /// <summary>
    /// Performance of the map editor on big maps. When terrain is painted the engine applies the brush and marks
    /// the tiles around it as changed; in a running game that is all. In the editor it also declares the whole map
    /// changed, for every single brush stroke, and works it all out again in the next tick. That takes as long as
    /// the map is big (about 0.16 s per stroke on a 1200 map) and is what makes painting slow.
    ///
    /// A small hook in the loaded engine (PaintHook) leaves that request out and counts it instead. This class asks
    /// for the whole map once the stroke is over: right after the action that reports the released mouse button, or
    /// when a moment has passed without painting (the button was released outside the map, the brush rests).
    /// Until then the engine shows the stroke from its own marking of the tiles around the brush.
    /// </summary>
    internal static class EditorPaint
    {
        private const int IdleMs = 250;                 // time without painting after which the whole map is asked for

        /// <summary>Config switch. Also cleared when the game does not look as expected.</summary>
        public static bool Enabled;

        private static readonly Dictionary<int, PaintHook.Engine> engines = new Dictionary<int, PaintHook.Engine>();
        private static volatile PaintHook.Engine active;        // the hook of the engine in use
        private static object engineLock;                       // the game's lock around its engine calls

        public static void Hook(Harmony h)
        {
            if (!Enabled)
            {
                Plugin.L.LogInfo("editor painting: the engine works out the whole map for every brush stroke (FastEditorPainting = false)");
                return;
            }
            try
            {
                BindingFlags bf = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                Type ei = typeof(EngineInterface);
                MethodInfo place = ei.GetMethod("PlaceMapperItem", bf);
                MethodInfo run = ei.GetMethod("run", bf);
                FieldInfo gameLock = ei.GetField("threadLock", bf);
                engineLock = gameLock != null ? gameLock.GetValue(null) : null;
                if (place == null || run == null || engineLock == null || place.GetParameters().Length != 8)
                    throw new MissingMemberException("EngineInterface.PlaceMapperItem / run / threadLock not found");
                h.Patch(place, postfix: new HarmonyMethod(typeof(EditorPaint), "AfterAction"));
                h.Patch(run, postfix: new HarmonyMethod(typeof(EditorPaint), "AfterTick"));
            }
            catch (Exception e)
            {
                Enabled = false;
                Plugin.L.LogWarning("editor painting: not available, the engine works out the whole map for every brush stroke: " + e.Message);
            }
        }

        /// <summary>Puts the hook into a freshly loaded engine (it has not run yet).</summary>
        public static void Install(IntPtr module, int size)
        {
            if (!Enabled || engines.ContainsKey(size))
                return;
            try
            {
                PaintHook.Engine e = PaintHook.Find(module);
                int pe = Marshal.ReadInt32(module, 0x3C);
                long imageSize = (uint)Marshal.ReadInt32(module, pe + 24 + 56);
                IntPtr cave = RowWindow.Allocate(module.ToInt64(), imageSize);
                if (cave == IntPtr.Zero)
                    throw new InvalidOperationException("no free memory near the engine");
                PaintHook.Install(module, e, cave);
                e.Enable(true);
                engines[size] = e;
                Plugin.L.LogInfo("editor painting: hook installed in the engine for map size " + size);
            }
            catch (Exception e)
            {
                Plugin.L.LogWarning("editor painting: not available for map size " + size + ": " + e.Message);
            }
        }

        /// <summary>The engine for this map size receives the game's calls from now on (400: the original, no hook).</summary>
        public static void Activate(int size)
        {
            PaintHook.Engine e;
            active = engines.TryGetValue(size, out e) ? e : null;
            MapStarting();
        }

        /// <summary>A map is created or loaded: the engine works it out as a whole anyway, nothing is owed.</summary>
        public static void MapStarting()
        {
            PaintHook.Engine e = active;
            if (e != null)
                e.Flushed = e.LastCount = e.Skipped;
        }

        /// <summary>
        /// Postfix of EngineInterface.PlaceMapperItem (the game calls it with its engine lock held, right before
        /// a tick). __7 is the mouse state, 3 = the button was released: the stroke is over.
        /// </summary>
        public static void AfterAction(int __7)
        {
            PaintHook.Engine e = active;
            if (e == null || __7 != 3)
                return;
            try
            {
                lock (engineLock)
                {
                    if (e.Skipped != e.Flushed)
                        PaintHook.Flush(e);
                }
            }
            catch (Exception ex)
            {
                Fail(e, ex);
            }
        }

        /// <summary>
        /// Postfix of EngineInterface.run, after an engine tick. Covers the strokes that end without a "released"
        /// action: when no tick has painted for a moment, the whole map is asked for.
        /// </summary>
        public static void AfterTick()
        {
            PaintHook.Engine e = active;
            if (e == null)
                return;
            try
            {
                int n = e.Skipped;
                if (n == e.Flushed)
                    return;
                int now = Environment.TickCount;
                if (n != e.LastCount)
                {
                    e.LastCount = n;
                    e.LastPaint = now;
                    return;
                }
                if (now - e.LastPaint < IdleMs)
                    return;
                lock (engineLock)
                {
                    if (e.Skipped != e.Flushed)
                        PaintHook.Flush(e);
                }
            }
            catch (Exception ex)
            {
                Fail(e, ex);
            }
        }

        /// <summary>Something is not as expected: the hook is switched off, the engine behaves as it always did.</summary>
        private static void Fail(PaintHook.Engine e, Exception ex)
        {
            active = null;
            try
            {
                e.Enable(false);
            }
            catch (Exception)
            {
            }
            Plugin.L.LogError("editor painting: failed, the engine works out the whole map for every brush stroke again: " + ex);
        }
    }

    /// <summary>
    /// Maps and saved games written without a raised plant limit ("old files": the game's own big maps, files of
    /// earlier mod versions) keep their big rocks as tile words 2000 + j. An engine with more plants reads those as
    /// plants, and the rocks would be gone. A small hook at the end of the engine's loader (LimitHook) moves them to
    /// L + j for such files; files written with fewer plants (3014 with fewer entries) the same way from their own
    /// limit; files the engine wrote itself stay as they are. Files with MORE plants than the engine has, or other
    /// object tables larger than the engine's, never reach the engine: the section guard (LimitHook.Guard, read here
    /// for every big engine, checked in EngineManager.Admits) refuses them.
    /// </summary>
    internal static class OldFiles
    {
        [DllImport("kernel32", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandleW(string name);

        private static readonly Dictionary<int, LimitHook.Engine> engines = new Dictionary<int, LimitHook.Engine>();
        private static readonly Dictionary<int, LimitHook.Guard> guards = new Dictionary<int, LimitHook.Guard>();

        private static readonly Dictionary<int, int> reported = new Dictionary<int, int>();

        /// <summary>After a load: one log line with what the hook did, if the engine's loader ran since the last one.</summary>
        public static void Report(int size)
        {
            LimitHook.Engine e;
            int seen;
            if (!engines.TryGetValue(size, out e) || (reported.TryGetValue(size, out seen) && seen == e.Loads))
                return;
            reported[size] = e.Loads;
            int last = e.LastFileLimit;
            Plugin.L.LogInfo("old files: load " + e.Loads + " in the engine for map size " + size + ": " +
                (last == 0 ? "no layer or plant table in the file" : last < 0 ? "plant section size unusable, layer left alone" :
                 last == e.Limit ? "written with this plant limit (" + last + "), nothing to move" :
                 last > e.Limit ? "written with MORE plants (" + last + ") than this engine has, layer left alone" :
                 "written with " + last + " plants, " + e.LastMoved + " rock tiles moved to " + e.Limit + " + j") +
                " (loads shifted " + e.Shifted + ", larger " + e.Larger + ", unusable " + e.Unusable + ")");
        }

        /// <summary>The section guard of the loaded engine for this map size (null if none).</summary>
        public static LimitHook.Guard GuardFor(int size)
        {
            LimitHook.Guard g;
            return guards.TryGetValue(size, out g) ? g : null;
        }

        /// <summary>Puts the hook into a freshly loaded engine (it has not loaded a file yet) and reads its section
        /// guard. Throws if either is not possible: the engine must not be used then.</summary>
        public static void Install(IntPtr module, int size, byte[] table)
        {
            if (guards.ContainsKey(size))
                return;
            LimitHook.Guard guard;
            try
            {
                // the game's own engine (loaded by the game) knows the legacy ids that raised engines dropped
                IntPtr original = GetModuleHandleW("StrongholdDE.dll");
                if (original == IntPtr.Zero)
                    Plugin.L.LogWarning("section guard: the game's own engine is not loaded, files with legacy section ids are not checked");
                guard = LimitHook.ReadGuard(module, original);
            }
            catch (Exception e)
            {
                throw new InvalidOperationException("the section guard cannot be set up (" + e.Message + ")", e);
            }
            List<string> rooms = new List<string>();
            foreach (KeyValuePair<int, int> r in guard.Rooms.OrderBy(x => x.Key))
                rooms.Add(r.Key + ":" + r.Value);
            Plugin.L.LogInfo("section guard for map size " + size + ": object tables (id:bytes) " + string.Join(" ", rooms.ToArray()) +
                "; legacy ids " + string.Join(" ", guard.Legacy.Keys.OrderBy(x => x).Select(x => x.ToString()).ToArray()));
            Dictionary<string, int> limits = EnginePatcher.ObjectLimits(table, size), game = EnginePatcher.ObjectLimits(table, 400);
            int limit, split, rocks;
            if (!limits.TryGetValue("org", out limit) || !game.TryGetValue("org", out split) || limit == split)
            {
                guards[size] = guard;
                return;                                 // the game's own plant limit: old files are read as they are
            }
            if (!game.TryGetValue("rock", out rocks))
                rocks = split;
            try
            {
                LimitHook.Engine e = LimitHook.Find(module, size, limit, split, rocks);
                int pe = Marshal.ReadInt32(module, 0x3C);
                long imageSize = (uint)Marshal.ReadInt32(module, pe + 24 + 56);
                IntPtr cave = RowWindow.Allocate(module.ToInt64(), imageSize);
                if (cave == IntPtr.Zero)
                    throw new InvalidOperationException("no free memory near the engine");
                LimitHook.Install(module, e, cave);
                engines[size] = e;
                guards[size] = guard;
                Plugin.L.LogInfo("old files: hook installed in the engine for map size " + size + " (plant limit " + limit +
                    ", plant record " + e.Record + " bytes; big rocks of files written with L_file < " + limit + " plants move from L_file + j to " +
                    limit + " + j; L_file = 3014 size / record, " + split + " without 3014)");
            }
            catch (Exception e)
            {
                // Without the hook this engine would read the rocks of such files as plants, and saving would make
                // the loss permanent: the engine is not used at all then (EngineManager.Use reports the error).
                throw new InvalidOperationException("the hook for maps written without the raised plant limit cannot be installed (" +
                    e.Message + ")", e);
            }
        }
    }

    /// <summary>Adds the big size as a fifth option to the "new map" screen of the editor.</summary>
    internal static class EditorUi
    {
        private static Noesis.Button bigButton;
        private static FieldInfo mapSizeField, modeField;
        private static MethodInfo updateButtons;

        public static void Install(Harmony h)
        {
            Type t = typeof(Stronghold1DE.FRONT_EditorSetup);
            BindingFlags bf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            mapSizeField = t.GetField("mapSize", bf);
            modeField = t.GetField("mode", bf);
            updateButtons = t.GetMethod("UpdateButtons", bf);
            h.Patch(t.GetConstructor(Type.EmptyTypes), postfix: new HarmonyMethod(typeof(EditorUi), "AfterConstruct"));
            h.Patch(t.GetMethod("ButtonClicked", bf), prefix: new HarmonyMethod(typeof(EditorUi), "BeforeClick"));
            h.Patch(updateButtons, postfix: new HarmonyMethod(typeof(EditorUi), "AfterUpdate"));
        }

        private static string Describe(Noesis.FrameworkElement e)
        {
            if (e == null) return "null";
            return e.GetType().Name + " '" + e.Name + "' w=" + e.Width + " h=" + e.Height + " margin=" + e.Margin.Left + "," + e.Margin.Top + "," +
                   e.Margin.Right + "," + e.Margin.Bottom + " row=" + Noesis.Grid.GetRow(e) + " col=" + Noesis.Grid.GetColumn(e) +
                   " ha=" + e.HorizontalAlignment + " va=" + e.VerticalAlignment;
        }

        public static void AfterConstruct(Stronghold1DE.FRONT_EditorSetup __instance)
        {
            try
            {
                BindingFlags bf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                Noesis.Button b300 = (Noesis.Button)__instance.GetType().GetField("refSize300", bf).GetValue(__instance);
                Noesis.Button b400 = (Noesis.Button)__instance.GetType().GetField("refSize400", bf).GetValue(__instance);
                Noesis.Panel parent = b400 != null ? b400.Parent as Noesis.Panel : null;
                if (b400 == null || parent == null)
                {
                    Plugin.L.LogWarning("editor size buttons not found (parent: " + (b400 != null && b400.Parent != null ? b400.Parent.GetType().Name : "none") + ")");
                    return;
                }
                // layout information for fine tuning
                Plugin.L.LogInfo("editor size panel: " + Describe(parent) + ", " + parent.Children.Count + " children");
                for (int i = 0; i < parent.Children.Count; i++)
                    Plugin.L.LogInfo("   child " + i + ": " + Describe(parent.Children[i] as Noesis.FrameworkElement));

                Noesis.Button b = new Noesis.Button();
                b.Name = "SizeBig";
                b.Style = b400.Style;
                b.Width = b400.Width;
                b.Height = b400.Height;
                b.HorizontalAlignment = b400.HorizontalAlignment;
                b.VerticalAlignment = b400.VerticalAlignment;
                Noesis.Grid.SetRow(b, Noesis.Grid.GetRow(b400));
                Noesis.Grid.SetColumn(b, Noesis.Grid.GetColumn(b400));
                // the game's button style shows its label from attached properties, not from Content
                string label = Plugin.MapSize + "x" + Plugin.MapSize;
                b.SetValue(Stronghold1DE.PropEx.TextCentreProperty, label);
                b.SetValue(Stronghold1DE.PropEx.TextLeftProperty, "");
                b.SetValue(Stronghold1DE.PropEx.TextRightProperty, "");
                b.SetValue(Stronghold1DE.PropEx.BorderVisibilityProperty, Noesis.Visibility.Hidden);
                // Five buttons have to fit where four were (a separator follows closely below the column):
                // the existing size buttons move closer together and the new one continues the column.
                List<Noesis.Button> column = new List<Noesis.Button>();
                foreach (string nm in new[] { "Size160", "Size200", "Size300", "Size400" })
                {
                    for (int i = 0; i < parent.Children.Count; i++)
                    {
                        Noesis.Button cb = parent.Children[i] as Noesis.Button;
                        if (cb != null && cb.Name == nm) { column.Add(cb); break; }
                    }
                }
                Noesis.Thickness m4 = b400.Margin;
                if (column.Count == 4)
                {
                    float top = column[0].Margin.Top - 4f;
                    float step = (m4.Top + 26f - top) / 4f;         // the new button starts 26 below the old place of the last one
                    for (int i = 0; i < 4; i++)
                    {
                        Noesis.Thickness m = column[i].Margin;
                        column[i].Margin = new Noesis.Thickness(m.Left, top + step * i, m.Right, m.Bottom);
                    }
                    b.Margin = new Noesis.Thickness(m4.Left, top + step * 4, m4.Right, m4.Bottom);
                }
                else
                {
                    Noesis.Thickness m3 = b300 != null ? b300.Margin : b400.Margin;
                    float dy = m4.Top - m3.Top;
                    b.Margin = new Noesis.Thickness(m4.Left, m4.Top + (dy != 0 ? dy : 40f), m4.Right, m4.Bottom);
                }
                if (b400.Command != null)
                {
                    b.Command = b400.Command;
                    b.CommandParameter = Plugin.MapSize.ToString();
                }
                else
                {
                    Stronghold1DE.FRONT_EditorSetup screen = __instance;
                    b.Click += delegate (object s, Noesis.RoutedEventArgs e) { screen.ButtonClicked(Plugin.MapSize.ToString()); };
                }
                parent.Children.Add(b);
                bigButton = b;
                Plugin.L.LogInfo("added editor size button " + Plugin.MapSize + ": " + Describe(b) + " (command: " + (b400.Command != null) + ")");
            }
            catch (Exception e)
            {
                Plugin.L.LogError("could not add the big map button: " + e);
            }
        }

        public static bool BeforeClick(Stronghold1DE.FRONT_EditorSetup __instance, string param)
        {
            if (param != Plugin.MapSize.ToString())
                return true;
            if ((int)modeField.GetValue(__instance) != 5)       // "Siege That" always uses a 160 map
            {
                mapSizeField.SetValue(__instance, Plugin.MapSize);
                updateButtons.Invoke(__instance, null);
            }
            return false;
        }

        public static void AfterUpdate(Stronghold1DE.FRONT_EditorSetup __instance)
        {
            try
            {
                bool big = (int)mapSizeField.GetValue(__instance) == Plugin.MapSize;
                if (big)
                {
                    Stronghold1DE.MainViewModel vm = Stronghold1DE.MainViewModel.Instance;
                    vm.MapEditorSetup160 = Noesis.Visibility.Hidden;
                    vm.MapEditorSetup200 = Noesis.Visibility.Hidden;
                    vm.MapEditorSetup300 = Noesis.Visibility.Hidden;
                    vm.MapEditorSetup400 = Noesis.Visibility.Hidden;
                }
                if (bigButton != null)
                    bigButton.SetValue(Stronghold1DE.PropEx.BorderVisibilityProperty, big ? Noesis.Visibility.Visible : Noesis.Visibility.Hidden);
            }
            catch (Exception e)
            {
                Plugin.L.LogError("editor button update failed: " + e);
            }
        }
    }
}

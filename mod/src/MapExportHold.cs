using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;
using UnityEngine;

namespace BigMapMod
{
    /// <summary>
    /// The part of the map image export that gets the game ready for it, holds it still and puts it back.
    ///
    /// Ready: the game shows only the rows and object containers around the view (GameMap.experimentalRowManager
    /// calls TilemapManager.filterRows and ObjectPool.filterRows on every engine picture and every frame without
    /// one). While the export holds the game, a prefix of experimentalRowManager makes the same two calls with the
    /// numbers the game itself computes when the whole map is in view: rows 1..S, columns 1..S, no extra rows. The
    /// game's own methods do the work, so every hook on them (RowWindow.View opens the engine's row window on big
    /// maps, TileView's row keeping and object filter, anything added later) sees a normal call. The engine of a
    /// normal map draws the whole map on every tick anyway; on a big map the first engine picture after the window
    /// opened brings every object (measured: 3,145 creations in one tick on a 1200 map, none in the following ticks).
    ///
    /// Still: the game's own freeze for saving (Director.SafeToSave / FinishedSaving) stops the ticks and the
    /// handling of new pictures without the side effects of the pause button (that one ends the selection and drops
    /// the editor's tool). The export then asks for more ticks itself (Director.forceEarlyEngine, which the game
    /// uses after a rotation). The engine runs them as "paused" ticks: it draws a picture but does not move the game
    /// on. The export hands these pictures to the game exactly as Director.Update would. Nothing from the player
    /// reaches the engine meanwhile (a prefix of EditorDirector.preDLLCallActions), which also removes the
    /// building preview and the brush at the mouse. Units finish their last step by wall clock; the export waits.
    ///
    /// Restore: the prefixes stop, the next experimentalRowManager call filters for the view again (and closes the
    /// row window), the freeze ends with FinishedSaving. Restore can run at any point and more than once; what
    /// belongs to the map only happens if the same map is still loaded.
    ///
    /// Nothing here acts while no export runs: every prefix returns at once while Holding is false.
    /// </summary>
    internal static class ExportHold
    {
        /// <summary>The export holds the game: whole map shown, no player input to the game or the engine.</summary>
        public static volatile bool Holding;
        /// <summary>Counts map starts (engine load wrappers, editor size change): another value = another map.</summary>
        public static int MapStarts;
        private static int shown;                       // prefix calls while holding (main thread)
        private static bool hooked;
        private static readonly List<bool> NoExtraRows = new List<bool>();
        private const int Pictures = 2;                 // one is enough (measured), the second is the margin
        private const int MaxForcedTicks = 16;          // ticks the picture skip may leave without a picture (its hold is 12)
        private const double TickTimeout = 5.0, ShowTimeout = 3.0, UnitTimeout = 3.0;

        private static AccessTools.FieldRef<GameMap, GameObject> cursorA, cursorB;
        private static FieldInfo chimpsField;            // readonly in the game: plain reflection, no FieldRef
        private static AccessTools.FieldRef<Director, Action> postUpdate;
        private static AccessTools.FieldRef<Director, bool> inEngine;
        private static AccessTools.FieldRef<ObjectPool, ObjPoolEntry[,]> poolEntries;

        public static void Hook(Harmony h)
        {
            BindingFlags bf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            BindingFlags sf = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            MethodInfo rows = typeof(GameMap).GetMethod("experimentalRowManager", bf);
            MethodInfo before = typeof(EditorDirector).GetMethod("preDLLCallActions", bf);
            MethodInfo camera = typeof(CameraControls2D).GetMethod("Update", bf);
            MethodInfo keys = typeof(KeyManager).GetMethod("Update", bf);
            MethodInfo size = typeof(GameMap).GetMethod("changeMapSize", bf);
            if (rows == null || before == null || camera == null || keys == null || size == null)
                throw new MissingMemberException("GameMap.experimentalRowManager / EditorDirector.preDLLCallActions / CameraControls2D.Update / " +
                                                 "KeyManager.Update / GameMap.changeMapSize not found");
            List<MethodInfo> loads = new List<MethodInfo>();
            foreach (string name in new[] { "newMapEditor", "LoadSaveFile", "LoadMapFile", "loadMap" })
            {
                MethodInfo m = typeof(EngineInterface).GetMethod(name, sf);
                if (m == null)
                    throw new MissingMemberException("EngineInterface." + name + " not found");
                loads.Add(m);
            }
            cursorA = AccessTools.FieldRefAccess<GameMap, GameObject>("mouseCursorGO");
            cursorB = AccessTools.FieldRefAccess<GameMap, GameObject>("mouseCursorGO2");
            chimpsField = AccessTools.Field(typeof(GameMap), "chimps");
            if (chimpsField == null || chimpsField.FieldType != typeof(Dictionary<int, Chimp>))
                throw new MissingMemberException("GameMap.chimps not found");
            postUpdate = AccessTools.FieldRefAccess<Director, Action>("postUpdateCallback");
            inEngine = AccessTools.FieldRefAccess<Director, bool>("InEngine");
            poolEntries = AccessTools.FieldRefAccess<ObjectPool, ObjPoolEntry[,]>("Entries");
            // every way a map starts: the engine loads or creates it, or the editor rebuilds it in another size
            foreach (MethodInfo m in loads)
                h.Patch(m, prefix: new HarmonyMethod(typeof(ExportHold), "MapStarting"));
            h.Patch(size, postfix: new HarmonyMethod(typeof(ExportHold), "MapStarting"));
            h.Patch(rows, prefix: new HarmonyMethod(typeof(ExportHold), "ShowWholeMap"));
            h.Patch(before, prefix: new HarmonyMethod(typeof(ExportHold), "NothingToEngine"));
            h.Patch(camera, prefix: new HarmonyMethod(typeof(ExportHold), "NoInput"));
            h.Patch(keys, prefix: new HarmonyMethod(typeof(ExportHold), "NoInput"));
            hooked = true;
            Plugin.L.LogInfo("map image: game hooks ready (they act only during an export)");
        }

        /// <summary>Prefix of the engine's map loaders, postfix of GameMap.changeMapSize.</summary>
        public static void MapStarting()
        {
            Interlocked.Increment(ref MapStarts);
        }

        /// <summary>Prefix of GameMap.experimentalRowManager (main thread): the whole map instead of the view.</summary>
        public static bool ShowWholeMap()
        {
            if (!Holding)
                return true;
            int s = GameMap.tilemapSize;
            TilemapManager.instance.filterRows(1, s, 1, s, NoExtraRows);
            ObjectPool.instance.filterRows(1, s, 1, s);
            shown++;
            return false;
        }

        /// <summary>Prefix of EditorDirector.preDLLCallActions (simulation thread, engine lock held): the tick gets
        /// no mouse, no click, no building preview and no selection change. The postfixes (PictureSkip) still run.</summary>
        public static bool NothingToEngine()
        {
            return !Holding;
        }

        /// <summary>Prefix of CameraControls2D.Update and KeyManager.Update: no scrolling, zooming or hotkeys.</summary>
        public static bool NoInput()
        {
            return !Holding;
        }

        /// <summary>What the export changed, for Restore.</summary>
        internal sealed class Session
        {
            public int Starts, Size, Engine;
            public Enums.Dircs Rotation;
            public bool Editor, WasPaused, Flushed, Froze, Restored;
            public string Label;
            public int Step, Pictures, Ticks, Buffers, PicturesBefore;
            public bool Waiting;
            public Stopwatch Clock = Stopwatch.StartNew();
            public double StepStart;
            public float TimeScale = 1f;
            public bool TimeScaled;
            public global::NoesisView View;
            public bool ViewMouse, ViewKeyboard, ViewChanged;
            public bool CursorA, CursorB, CursorsHidden;
            public readonly List<GameObject> Hidden = new List<GameObject>();
        }

        /// <summary>Why the export cannot start now (null: it can).</summary>
        public static string Refusal()
        {
            if (!hooked)
                return "the export's game hooks are not installed (see the log at the game's start)";
            if (Holding)
                return "an export is already running";
            Director d = Director.instance;
            if (d == null || GameMap.instance == null || TilemapManager.instance == null || ObjectPool.instance == null || MemoryBuffers.instance == null)
                return "no map is loaded";
            if (FatControler.currentScene != Enums.SceneIDS.ActualMainGame || !d.SimRunning)
                return "no map is loaded";
            if (d.MultiplayerGame)
                return "not in multiplayer";
            if (GameMap.instance.pendingRotationtriggered)
                return "the map is being rotated";
            if (postUpdate(d) != null)
                return "the map is still starting";
            if (Camera.main == null)
                return "the game's camera is missing";
            return null;
        }

        /// <summary>Starts holding the game (main thread). Null with a reason if not possible.</summary>
        public static Session Begin(string label, out string refusal)
        {
            refusal = Refusal();
            if (refusal != null)
                return null;
            Session s = new Session();
            s.Starts = MapStarts;
            s.Size = GameMap.tilemapSize;
            s.Engine = EngineManager.Active;
            s.Rotation = GameMap.instance.CurrentRotation();
            s.Editor = Stronghold1DE.MainViewModel.Instance != null && Stronghold1DE.MainViewModel.Instance.IsMapEditorMode;
            s.WasPaused = Director.instance.Paused;
            s.Label = label;
            Plugin.L.LogInfo("map image: start, map \"" + s.Label + "\" size " + s.Size + " (" + (s.Editor ? "editor" : "game") + ", engine " +
                             (s.Engine == 400 ? "original" : "big map " + s.Engine) + ", rotation " + s.Rotation + ", " + (s.WasPaused ? "paused" : "running") + ")");
            shown = 0;
            Holding = true;
            try
            {
                NoesisInput(s, false);
                HoldPictures();                         // every coming tick makes a picture
                s.Flushed = FlushPaint();
                if (s.Flushed)
                    Plugin.L.LogInfo("map image: the last brush stroke is worked out first" +
                                     (s.WasPaused ? "; the game is paused, so it may show only around the brush" : ""));
            }
            catch (Exception)
            {
                Restore(s);
                throw;
            }
            return s;
        }

        /// <summary>
        /// One step per frame (main thread). True once the whole map is shown, the engine has delivered it and the
        /// game stands still: the pieces can be rendered. Throws when something does not work; the caller restores.
        /// </summary>
        public static bool Step(Session s)
        {
            Check(s);
            double now = s.Clock.Elapsed.TotalSeconds;
            switch (s.Step)
            {
                case 0:
                    // Director.Update has to call the prefix once: rows, containers and the engine window
                    if (shown == 0)
                    {
                        if (now > ShowTimeout)
                            throw new TimeoutException("the game did not filter its rows within " + ShowTimeout + " s");
                        return false;
                    }
                    Plugin.L.LogInfo("map image: whole map shown (rows and object containers 1.." + s.Size + RowWindowText() + ")");
                    // A brush stroke still owed: one more normal tick works it out before the freeze (paused ticks
                    // leave that for later; measured).
                    if (s.Flushed && !s.WasPaused)
                        Director.instance.forceEarlyEngine();
                    if (!Director.instance.SafeToSave(true))
                        throw new TimeoutException("the engine did not come to rest within 1 s");
                    s.Froze = true;
                    Plugin.L.LogInfo("map image: game held (it was " + (s.WasPaused ? "paused" : "running") + "); " + Pump() + " waiting pictures handed to the game");
                    s.Step = 1;
                    return false;
                case 1:
                    if (s.Pictures >= Pictures)
                    {
                        s.Step = 2;
                        s.StepStart = now;
                        return false;
                    }
                    if (!s.Waiting)
                    {
                        if (s.Ticks >= MaxForcedTicks)
                            throw new InvalidOperationException("the engine made only " + s.Pictures + " pictures in " + s.Ticks + " ticks");
                        s.PicturesBefore = PictureSkip.Pictures;
                        s.Buffers = 0;
                        Director.instance.forceEarlyEngine();
                        s.Ticks++;
                        s.Waiting = true;
                        s.StepStart = now;
                        return false;
                    }
                    s.Buffers += Pump();
                    if (s.Buffers > 0 && !inEngine(Director.instance))
                    {
                        // the tick is over, its postfixes included: did it make a picture? (the picture skip can leave
                        // it out, PictureSkip counts what the engine really did)
                        bool picture = !PictureSkip.Active || PictureSkip.Pictures != s.PicturesBefore;
                        s.Waiting = false;
                        if (picture)
                        {
                            s.Pictures++;
                            Plugin.L.LogInfo("map image: engine picture " + s.Pictures + " of " + Pictures + " handed to the game after " +
                                             ((now - s.StepStart) * 1000).ToString("0") + " ms");
                        }
                        else
                            Plugin.L.LogInfo("map image: engine tick " + s.Ticks + " came without a picture (picture skip), asking again");
                    }
                    else if (now - s.StepStart > TickTimeout)
                        throw new TimeoutException("the engine made no picture within " + TickTimeout + " s");
                    return false;
                case 2:
                    int moving = MovingUnits();
                    if (moving > 0 && now - s.StepStart < UnitTimeout)
                        return false;
                    if (moving > 0)
                        Plugin.L.LogWarning("map image: " + moving + " units still move after " + UnitTimeout + " s; they may show twice or cut where pieces meet");
                    LogPools();
                    HideMarkers(s);
                    // Wall clock moves units and turns; Unity time is for anything else that animates (shaders):
                    // every piece must show the same moment.
                    s.TimeScale = Time.timeScale;
                    Time.timeScale = 0f;
                    s.TimeScaled = true;
                    s.Step = 3;
                    return false;
                case 3:
                case 4:
                    s.Step++;                           // two frames: Director.Update redraws marked tiles, Unity builds the row meshes
                    return false;
                default:
                    if (s.Step == 5)
                    {
                        s.Step = 6;
                        Plugin.L.LogInfo("map image: the game is ready and held after " + (now * 1000).ToString("0") + " ms");
                    }
                    return true;
            }
        }

        /// <summary>Throws if the hold no longer fits the game (map closed or changed, unpaused ...).</summary>
        public static void Check(Session s)
        {
            string invalid = Invalid(s);
            if (invalid != null)
                throw new InvalidOperationException(invalid);
        }

        /// <summary>Why the hold no longer fits the game; null if it still does.</summary>
        public static string Invalid(Session s)
        {
            Director d = Director.instance;
            if (MapStarts != s.Starts || d == null || GameMap.instance == null)
                return "another map was loaded";
            if (!d.SimRunning || FatControler.currentScene != Enums.SceneIDS.ActualMainGame)
                return "the map was closed";
            if (GameMap.tilemapSize != s.Size || EngineManager.Active != s.Engine)
                return "the map size changed";
            if (GameMap.instance.CurrentRotation() != s.Rotation || GameMap.instance.pendingRotationtriggered)
                return "the map was rotated";
            if (s.Froze && !d.Paused)
                return "the game was let go during the export";
            return null;
        }

        /// <summary>
        /// Hands every finished engine picture to the game, as Director.Update does while not paused (the export
        /// refuses multiplayer, so the chores are left out). Returns how many.
        /// </summary>
        private static int Pump()
        {
            int n = 0;
            TilemapManager.instance.startTileRefresh();
            MemoryBuffers.MemBuffer b;
            while ((b = MemoryBuffers.instance.getNextBufferToRender()) != null)
            {
                GameMap.instance.processTestMap(b.memory, b.numTiles, b.gameState, b.radarMap);
                MemoryBuffers.instance.returnBuffer(b);
                n++;
            }
            TilemapManager.instance.endTileRefresh(false);
            return n;
        }

        private static Dictionary<int, Chimp> Chimps(GameMap m)
        {
            return chimpsField.GetValue(m) as Dictionary<int, Chimp>;
        }

        private static int MovingUnits()
        {
            Dictionary<int, Chimp> chimps = Chimps(GameMap.instance);
            int n = 0;
            if (chimps != null)
                foreach (KeyValuePair<int, Chimp> c in chimps)
                    if (c.Value.interp || c.Value.rotating)
                        n++;
            return n;
        }

        /// <summary>The engine's sprite at the mouse and the selection marks (health bar, target) of units.</summary>
        private static void HideMarkers(Session s)
        {
            GameMap m = GameMap.instance;
            GameObject a = cursorA(m), b = cursorB(m);
            s.CursorA = a != null && a.activeSelf;
            s.CursorB = b != null && b.activeSelf;
            s.CursorsHidden = true;
            if (s.CursorA)
                a.SetActive(false);
            if (s.CursorB)
                b.SetActive(false);
            Dictionary<int, Chimp> chimps = Chimps(m);
            if (chimps != null)
            {
                foreach (KeyValuePair<int, Chimp> c in chimps)
                {
                    foreach (GameObject g in new[] { c.Value.gameObject5, c.Value.gameObject7 })
                    {
                        if (g != null && g.activeSelf)
                        {
                            g.SetActive(false);
                            s.Hidden.Add(g);
                        }
                    }
                }
            }
            Plugin.L.LogInfo("map image: hidden: " + ((s.CursorA ? 1 : 0) + (s.CursorB ? 1 : 0)) + " mouse sprites, " + s.Hidden.Count +
                             " selection marks; " + (chimps != null ? chimps.Count : 0) + " units on the map");
        }

        /// <summary>One log line with the state of the two sprite pools: an empty pool means objects without a picture.</summary>
        private static void LogPools()
        {
            ObjPoolEntry[,] e = poolEntries(ObjectPool.instance);
            if (e == null || e.GetLength(0) < 2 || e.GetLength(1) < 1)
                return;
            string line = "map image: sprite pools: general " + (e[0, 0].Count - e[0, 0].objectsInPool) + " of " + e[0, 0].Count +
                          " in use, org " + (e[1, 0].Count - e[1, 0].objectsInPool) + " of " + e[1, 0].Count;
            if (e[0, 0].objectsInPool == 0 || e[1, 0].objectsInPool == 0)
                Plugin.L.LogWarning(line + "; a pool is empty, some objects may be missing in the picture");
            else
                Plugin.L.LogInfo(line);
        }

        private static void NoesisInput(Session s, bool on)
        {
            if (!on)
            {
                Camera c = Camera.main;
                s.View = c != null ? c.GetComponent<global::NoesisView>() : null;
                if (s.View == null)
                    return;
                s.ViewMouse = s.View.EnableMouse;
                s.ViewKeyboard = s.View.EnableKeyboard;
                s.View.EnableMouse = false;
                s.View.EnableKeyboard = false;
                s.ViewChanged = true;
            }
            else if (s.ViewChanged)
            {
                s.ViewChanged = false;
                if (s.View != null)
                {
                    s.View.EnableMouse = s.ViewMouse;
                    s.View.EnableKeyboard = s.ViewKeyboard;
                }
            }
        }

        /// <summary>
        /// Puts the game back (main thread). Each part on its own, so that one failure does not keep the others
        /// from running; may be called more than once.
        /// </summary>
        public static void Restore(Session s)
        {
            if (s == null || s.Restored)
                return;
            s.Restored = true;
            bool sameMap = MapStarts == s.Starts && GameMap.instance != null;
            Try("time", delegate
            {
                if (s.TimeScaled)
                    Time.timeScale = s.TimeScale;
            });
            Try("marks", delegate
            {
                // a closed map has given these objects back to the sprite pool: switching them on would leave stray
                // health bars on the screen and in the next map
                if (!sameMap || Director.instance == null || !Director.instance.SimRunning)
                    return;
                foreach (GameObject g in s.Hidden)
                    if (g != null)
                        g.SetActive(true);
                if (s.CursorsHidden)
                {
                    GameObject a = cursorA(GameMap.instance), b = cursorB(GameMap.instance);
                    if (s.CursorA && a != null)
                        a.SetActive(true);
                    if (s.CursorB && b != null)
                        b.SetActive(true);
                }
            });
            Try("input", delegate { NoesisInput(s, true); });
            // From here the game filters for its view again; on big maps the engine window closes with it.
            Holding = false;
            Try("mouse", delegate
            {
                if (sameMap && EditorDirector.instance != null)
                    EditorDirector.instance.clearMouseStateForEngine();
                // the key that stopped the export (Escape) must not open the game's menu once its keys work again
                if (KeyManager.instance != null)
                    KeyManager.instance.ignoreEscape();
            });
            Try("freeze", delegate
            {
                // FinishedSaving puts back the paused state SafeToSave found; on another map it would pause that one
                Director d = Director.instance;
                if (!s.Froze || !sameMap || d == null)
                    return;
                d.FinishedSaving();
                // The game keeps one "was paused" for its own saves: a save between our SafeToSave and now (an
                // autosave) would have left the game paused.
                if (d.Paused != s.WasPaused)
                {
                    Plugin.L.LogWarning("map image: the game's pause state was " + d.Paused + " after the export, set back to " + s.WasPaused);
                    d.SetPausedState(s.WasPaused);
                }
            });
            Plugin.L.LogInfo("map image: game restored" + (sameMap ? "" : " (the map was closed or changed; only the global settings were put back)"));
        }

        private static void Try(string what, Action a)
        {
            try
            {
                a();
            }
            catch (Exception e)
            {
                Plugin.L.LogError("map image: restoring " + what + " failed: " + e);
            }
        }

        // ---- the mod's own state, reached by name so that the rest of the mod needs no change for the export.
        // Each one fails softly: the export goes on and the log says what is missing.

        /// <summary>For the log: the rows the engine of the active map draws (RowWindow's window).</summary>
        private static string RowWindowText()
        {
            try
            {
                FieldInfo f = typeof(RowWindow).GetField("active", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                if (f == null)
                    return "; engine rows unknown";
                IntPtr w = (IntPtr)f.GetValue(null);
                if (w == IntPtr.Zero)
                    return "; the engine draws every row";
                int first = Marshal.ReadInt32(w, 0), end = Marshal.ReadInt32(w, 4);
                return "; engine rows " + (end >= 1 << 30 ? "all" : "[" + first + ", " + end + ")");
            }
            catch (Exception e)
            {
                return "; engine rows unknown (" + e.Message + ")";
            }
        }

        /// <summary>The next ticks all make a picture (PictureSkip's hold, as on a map start).</summary>
        private static void HoldPictures()
        {
            try
            {
                FieldInfo f = typeof(PictureSkip).GetField("schedule", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                PicturePolicy.Schedule sc = f != null ? f.GetValue(null) as PicturePolicy.Schedule : null;
                if (sc == null)
                    throw new MissingMemberException("PictureSkip.schedule not found");
                sc.Hold();
            }
            catch (Exception e)
            {
                // the export counts the pictures itself and asks for more ticks if one came without
                Plugin.L.LogInfo("map image: could not ask the picture skip for full pictures (" + e.Message + ")");
            }
        }

        /// <summary>
        /// Editor painting on big maps (EditorPaint): if a stroke is still owed, the whole map is asked for now; the
        /// next normal tick works it out. True if one was owed.
        /// </summary>
        private static bool FlushPaint()
        {
            try
            {
                BindingFlags sf = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
                FieldInfo fa = typeof(EditorPaint).GetField("active", sf);
                FieldInfo fl = typeof(EditorPaint).GetField("engineLock", sf);
                if (fa == null || fl == null)
                    throw new MissingMemberException("EditorPaint.active / engineLock not found");
                PaintHook.Engine e = fa.GetValue(null) as PaintHook.Engine;
                object gate = fl.GetValue(null);
                if (e == null || gate == null)
                    return false;
                lock (gate)
                {
                    if (e.Skipped == e.Flushed)
                        return false;
                    PaintHook.Flush(e);
                    return true;
                }
            }
            catch (Exception e)
            {
                Plugin.L.LogWarning("map image: could not check for an unfinished brush stroke (" + e.Message + "); terrain painted in the last " +
                                    "quarter second may show only around the brush");
                return false;
            }
        }
    }
}

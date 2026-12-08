using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;

namespace BigMapMod
{
    /// <summary>
    /// Performance with the camera far out on a big map. Every engine tick does two things: it moves the game on
    /// (about 1 ms on a 1200 map) and it makes a picture of everything in view for the game to show (about 27 ms
    /// with the whole map in view). The game asks for up to 90 ticks a second; the simulation thread cannot keep
    /// up, the game slows down and the requests pile up.
    ///
    /// A small hook in the loaded engine (PictureHook) leaves the picture out of a tick when asked to. The engine
    /// then neither starts a new picture nor reports anything as gone, so the next picture is compared with the
    /// last one actually sent and nothing is lost. This class asks for a picture only every n-th tick, with n from
    /// the measured cost of ticks with and without a picture (PicturePolicy): zoomed in n = 1 and nothing changes.
    ///
    /// The rule is applied on the simulation thread, inside the engine lock right before the engine tick (a
    /// postfix of EditorDirector.preDLLCallActions, which EngineInterface.run calls only when it really runs a
    /// tick: without a free picture buffer it returns without one), and the tick is measured in a postfix of run.
    ///
    /// One thing on the game's side depends on a picture in every buffer: the sprite the engine draws at the mouse
    /// is sent with every picture, and the game hides it whenever a buffer comes without it. For buffers of ticks
    /// without a picture the hooks on GameMap.processTestMap keep it as the last picture left it.
    ///
    /// Independent of that, the backlog of ticks the game owes (Director.FramesToProcess) is limited to a quarter
    /// of a second in single player. Without a limit it grows as long as the engine is too slow, and when the
    /// view comes back in the game fast-forwards through it.
    /// </summary>
    internal static class PictureSkip
    {
        /// <summary>Config: at most this many ticks per picture. 1 = every tick makes one (feature off).</summary>
        public static int MaxTicksPerPicture;
        /// <summary>Config: replace the engine's change check by a faster one (same result).</summary>
        public static bool FastHash;
        /// <summary>Config: the game never owes more than a quarter of a second of ticks (single player).</summary>
        public static bool LimitBacklog;

        // Numbers for the diagnostic log, written on the simulation thread.
        public static int Pictures, PictureLess;
        public static volatile float DrawMs, PlainMs;
        public static volatile int Every = 1;

        private static bool skipping;                                   // the hooks for leaving pictures out are in place
        private static readonly Dictionary<int, PictureHook.Engine> engines = new Dictionary<int, PictureHook.Engine>();
        private static volatile PictureHook.Engine active;              // the hook of the engine in use, null: no skipping
        private static volatile PicturePolicy.Schedule schedule = new PicturePolicy.Schedule();
        private static volatile float tickMs;                           // the game asks for a tick every tickMs (0: unknown)
        private static AccessTools.FieldRef<Director, int> framesToProcess;
        private static object engineLock = new object();                // the game's lock around its engine calls
        private static int failed;

        // The tick in progress (simulation thread only).
        private static PictureHook.Engine tickEngine;
        private static PicturePolicy.Schedule tickSchedule;
        private static int tickPicture;
        private static long tickStart;

        public static void Hook(Harmony h)
        {
            skipping = MaxTicksPerPicture > 1;
            if (!skipping)
                Plugin.L.LogInfo("pictures: the engine makes a picture on every tick (MaxTicksPerPicture = 1)");
            BindingFlags inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            BindingFlags stat = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            if (skipping)
            {
                try
                {
                    MethodInfo before = typeof(EditorDirector).GetMethod("preDLLCallActions", inst);
                    MethodInfo run = typeof(EngineInterface).GetMethod("run", stat);
                    MethodInfo rotate = typeof(GameMap).GetMethod("setMapRotation", inst);
                    FieldInfo gameLock = typeof(EngineInterface).GetField("threadLock", stat);
                    object o = gameLock != null ? gameLock.GetValue(null) : null;
                    if (before == null || run == null || rotate == null || o == null)
                        throw new MissingMemberException("EditorDirector.preDLLCallActions / EngineInterface.run / GameMap.setMapRotation / threadLock not found");
                    engineLock = o;
                    h.Patch(before, postfix: new HarmonyMethod(typeof(PictureSkip), "BeforeTick"));
                    h.Patch(run, postfix: new HarmonyMethod(typeof(PictureSkip), "AfterTick"));
                    h.Patch(rotate, prefix: new HarmonyMethod(typeof(PictureSkip), "Rotating"));
                    HookCursor(h, inst, stat);
                }
                catch (Exception e)
                {
                    skipping = false;
                    Plugin.L.LogWarning("pictures: not available, the engine makes a picture on every tick: " + e.Message);
                }
            }
            if (!skipping && !LimitBacklog)
                return;
            try
            {
                // The game speed is known on the main thread only (Time.fixedDeltaTime): Director.FixedUpdate,
                // which asks for the ticks, publishes it for the rule and limits the backlog.
                MethodInfo fixedUpdate = typeof(Director).GetMethod("FixedUpdate", inst);
                FieldInfo frames = typeof(Director).GetField("FramesToProcess", inst);
                if (fixedUpdate == null || frames == null || frames.FieldType != typeof(int))
                    throw new MissingMemberException("Director.FixedUpdate / FramesToProcess not found");
                framesToProcess = AccessTools.FieldRefAccess<Director, int>(frames);
                h.Patch(fixedUpdate, postfix: new HarmonyMethod(typeof(PictureSkip), "AfterFixedUpdate"));
            }
            catch (Exception e)
            {
                skipping = false;
                LimitBacklog = false;
                Plugin.L.LogWarning("pictures: the game speed is not known, every tick makes a picture and the tick backlog is not limited: " + e.Message);
            }
            Plugin.L.LogInfo("pictures: picture skip " + (skipping ? "on, up to " + MaxTicksPerPicture + " ticks per picture" : "off") +
                             ", tick backlog limit " + (BacklogActive ? "on" : "off"));
        }

        /// <summary>Ticks without a picture can happen on the engine in use.</summary>
        public static bool Active { get { return skipping && active != null; } }

        /// <summary>The backlog of owed ticks is being limited.</summary>
        public static bool BacklogActive { get { return LimitBacklog && framesToProcess != null; } }

        /// <summary>Puts the hook into a freshly loaded engine (it has not run yet). It starts with a picture on every tick.</summary>
        public static void Install(IntPtr module, int size)
        {
            if ((!skipping && !FastHash) || engines.ContainsKey(size))
                return;
            try
            {
                PictureHook.Engine e = PictureHook.Find(module);
                int pe = Marshal.ReadInt32(module, 0x3C);
                long imageSize = (uint)Marshal.ReadInt32(module, pe + 24 + 56);
                IntPtr cave = RowWindow.Allocate(module.ToInt64(), imageSize);
                if (cave == IntPtr.Zero)
                    throw new InvalidOperationException("no free memory near the engine");
                PictureHook.Install(module, e, cave, FastHash);
                engines[size] = e;
                string what = skipping ? (e.FastHash ? "picture skip and fast change check" : "picture skip") : "fast change check";
                Plugin.L.LogInfo("pictures: " + what + " installed in the engine for map size " + size);
            }
            catch (Exception e)
            {
                Plugin.L.LogWarning("pictures: not available for map size " + size + ", the engine makes a picture on every tick: " + e.Message);
            }
        }

        /// <summary>
        /// The engine for this map size receives the game's calls from now on (400: the original, no hook). Called
        /// with the engine lock held, so no tick is running.
        /// </summary>
        public static void Activate(int size)
        {
            try
            {
                PictureHook.Engine e = null;
                if (skipping && Volatile.Read(ref failed) == 0)
                    engines.TryGetValue(size, out e);
                // Only the active engine ever has its flag set: an engine that becomes active again later must
                // not start with a "no picture" left over from before.
                PictureHook.Engine old = active;
                if (old != null && old != e)
                    old.Skip(false);
                // a different map: the costs measured for the old one do not apply
                PicturePolicy.Schedule s = new PicturePolicy.Schedule();
                s.Hold();
                schedule = s;
                active = e;
                Every = 1;
            }
            catch (Exception ex)
            {
                Fail(ex);
            }
        }

        /// <summary>A map is created or loaded: the game needs the first pictures in full (see RowWindow).</summary>
        public static void MapStarting()
        {
            schedule.Hold();
        }

        /// <summary>Prefix of GameMap.setMapRotation: the game throws its picture away and needs the next ones in full.</summary>
        public static void Rotating()
        {
            schedule.Hold();
        }

        /// <summary>
        /// Postfix of Director.FixedUpdate (main thread), which asks for one tick per call. Publishes the interval
        /// for the rule and, in single player, limits the backlog. The field is changed by both threads without
        /// synchronisation in the game already (++ here, -- on the simulation thread); the limit only ever
        /// lowers it to a value of at least 4, so a lost update costs one tick more or less, as in the game.
        /// </summary>
        public static void AfterFixedUpdate(Director __instance)
        {
            if (framesToProcess == null)
                return;
            try
            {
                float step = UnityEngine.Time.fixedDeltaTime;
                tickMs = step * 1000f;
                if (LimitBacklog && !__instance.MultiplayerGame)
                {
                    int cap = PicturePolicy.BacklogCap(step);
                    if (framesToProcess(__instance) > cap)
                        framesToProcess(__instance) = cap;
                }
            }
            catch (Exception e)
            {
                framesToProcess = null;
                tickMs = 0f;
                Plugin.L.LogError("pictures: failed, every tick makes a picture and the tick backlog is not limited from now on: " + e);
            }
        }

        /// <summary>
        /// Postfix of EditorDirector.preDLLCallActions: on the simulation thread with the engine lock held, the
        /// engine tick follows at once. Decides whether it makes a picture.
        /// </summary>
        public static void BeforeTick()
        {
            PictureHook.Engine e = active;
            if (e == null)
                return;
            try
            {
                PicturePolicy.Schedule s = schedule;
                bool picture = s.Decide(tickMs, MaxTicksPerPicture, MustDraw(s));
                e.Skip(!picture);
                tickEngine = e;
                tickSchedule = s;
                tickPicture = e.Picture;
                tickStart = Stopwatch.GetTimestamp();
            }
            catch (Exception ex)
            {
                Fail(ex);
            }
        }

        /// <summary>
        /// The game needs every picture: in multiplayer, and while a rotation is under way (the game rebuilds its
        /// picture from the engine's whole-map pictures after it; the hold counts from the moment it is done).
        /// Only plain field reads of the game's objects: this runs on the simulation thread.
        /// </summary>
        private static bool MustDraw(PicturePolicy.Schedule s)
        {
            Director d = Director.instance;
            if (ReferenceEquals(d, null) || d.MultiplayerGame)
                return true;
            GameMap m = GameMap.instance;
            if (!ReferenceEquals(m, null) && m.pendingRotationtriggered)
            {
                s.Hold();
                return true;
            }
            return false;
        }

        /// <summary>
        /// Postfix of EngineInterface.run, on the simulation thread after the tick. Whether the tick made a picture
        /// comes from the engine's picture counter, not from what was asked for.
        /// </summary>
        public static void AfterTick()
        {
            PictureHook.Engine e = tickEngine;
            if (e == null)
                return;
            tickEngine = null;
            try
            {
                float ms = (float)((Stopwatch.GetTimestamp() - tickStart) * 1000.0 / Stopwatch.Frequency);
                bool picture = e.Picture != tickPicture;
                PicturePolicy.Schedule s = tickSchedule;
                s.Done(picture, ms);
                if (picture)
                    Interlocked.Increment(ref Pictures);
                else
                    Interlocked.Increment(ref PictureLess);
                DrawMs = s.DrawMs;
                PlainMs = s.PlainMs;
                Every = s.Every;
            }
            catch (Exception ex)
            {
                Fail(ex);
            }
        }

        // ---- the engine's sprite at the mouse ----

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<EngineInterface.PlayState, object> pictureLess =
            new System.Runtime.CompilerServices.ConditionalWeakTable<EngineInterface.PlayState, object>();
        private static AccessTools.FieldRef<GameMap, UnityEngine.GameObject> cursorA, cursorB;

        /// <summary>
        /// The engine draws a sprite at the mouse in some situations (record type 5, written by the draw only), and
        /// GameMap.processTestMap hides the game's two cursor sprites on every buffer that has no such record. The
        /// buffer of a tick without a picture never has one, so for these buffers the sprites keep the state the
        /// last picture gave them. Not installing this leaves the game's behaviour (the sprite flickers far out).
        /// </summary>
        private static void HookCursor(Harmony h, BindingFlags inst, BindingFlags stat)
        {
            try
            {
                MethodInfo copy = typeof(EngineInterface).GetMethod("CopyPlayStateStruct", stat);
                MethodInfo process = typeof(GameMap).GetMethod("processTestMap", inst);
                if (copy == null || process == null || copy.ReturnType != typeof(EngineInterface.PlayState))
                    throw new MissingMemberException("EngineInterface.CopyPlayStateStruct / GameMap.processTestMap not found");
                AccessTools.FieldRef<GameMap, UnityEngine.GameObject> a = AccessTools.FieldRefAccess<GameMap, UnityEngine.GameObject>("mouseCursorGO");
                AccessTools.FieldRef<GameMap, UnityEngine.GameObject> b = AccessTools.FieldRefAccess<GameMap, UnityEngine.GameObject>("mouseCursorGO2");
                h.Patch(copy, postfix: new HarmonyMethod(typeof(PictureSkip), "TagState"));
                h.Patch(process, prefix: new HarmonyMethod(typeof(PictureSkip), "BeforeBuffer"), postfix: new HarmonyMethod(typeof(PictureSkip), "AfterBuffer"));
                cursorA = a;
                cursorB = b;
            }
            catch (Exception e)
            {
                Plugin.L.LogWarning("pictures: the engine's sprite at the mouse may flicker while pictures are left out: " + e.Message);
            }
        }

        /// <summary>
        /// Postfix of EngineInterface.CopyPlayStateStruct, which run calls after the engine tick (simulation thread,
        /// engine lock held): marks the state that travels with the buffer of a tick without a picture.
        /// </summary>
        public static void TagState(EngineInterface.PlayState __result)
        {
            PictureHook.Engine e = tickEngine;
            if (e == null || __result == null)
                return;
            try
            {
                if (e.Picture == tickPicture)
                    pictureLess.Add(__result, pictureLess);
            }
            catch (Exception)
            {
                // the same state twice: nothing to do
            }
        }

        /// <summary>Prefix of GameMap.processTestMap (main thread): notes the cursor sprites of a buffer without a picture.</summary>
        public static void BeforeBuffer(GameMap __instance, EngineInterface.PlayState __2, out int __state)
        {
            __state = 0;
            object mark;
            if (__2 == null || cursorA == null || !pictureLess.TryGetValue(__2, out mark))
                return;
            UnityEngine.GameObject a = cursorA(__instance), b = cursorB(__instance);
            __state = 4 | (a != null && a.activeSelf ? 1 : 0) | (b != null && b.activeSelf ? 2 : 0);
        }

        /// <summary>Postfix of GameMap.processTestMap: shows them again if the method hid them.</summary>
        public static void AfterBuffer(GameMap __instance, int __state)
        {
            if ((__state & 4) == 0)
                return;
            UnityEngine.GameObject a = cursorA(__instance), b = cursorB(__instance);
            if ((__state & 1) != 0 && a != null && !a.activeSelf)
                a.SetActive(true);
            if ((__state & 2) != 0 && b != null && !b.activeSelf)
                b.SetActive(true);
        }

        /// <summary>Something is not as expected: from now on every tick makes a picture, as in the game.</summary>
        private static void Fail(Exception ex)
        {
            if (Interlocked.Exchange(ref failed, 1) != 0)
                return;
            try
            {
                lock (engineLock)
                {
                    PictureHook.Engine e = active;
                    active = null;
                    Every = 1;
                    if (e != null)
                        e.Skip(false);
                }
            }
            catch (Exception)
            {
            }
            Plugin.L.LogError("pictures: failed, every tick makes a picture again: " + ex);
        }
    }
}

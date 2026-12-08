using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
#if !PERFLOG_TEST
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using Unity.Profiling;
using Unity.Profiling.LowLevel.Unsafe;
using UnityEngine;
using UnityEngine.LowLevel;
using UnityEngine.Tilemaps;
#endif

namespace BigMapMod
{
#if !PERFLOG_TEST
    /// <summary>
    /// The diagnostic log ([Performance] PerfLog). It answers where a frame goes on a big map: in the engine tick, in
    /// the main thread's work on each engine picture, in the tile refresh, in rendering, and how much of it comes
    /// from the camera moving. While a map runs it writes a block of lines starting with "perf:" every
    /// PerfLogSeconds: the six lines over all frames, one line of further counters, and two lines for each kind of
    /// frame (camera still, scrolling vertically, scrolling sideways, zooming). Once per map, after its first
    /// report, a few "perf: facts" lines describe the row tilemaps and the settings. With PerfLog = false nothing is
    /// patched and nothing runs.
    ///
    /// Where things run:
    ///  - main thread: marker systems in Unity's player loop (they split each frame into phases, do the per-frame
    ///    bookkeeping and write the report), the timing prefixes/postfixes of ten game methods, and the postfixes
    ///    that count what a camera move switches (Move).
    ///  - simulation thread: the timing of EngineInterface.run and a postfix of MemoryBuffers.getFreeBuffer. They only
    ///    add to counters; the main thread reads them for the report.
    ///  - Unity's render thread: nothing.
    /// Nothing is allocated per frame; the report makes its strings once per interval. The time the report itself
    /// takes is left out of the frame times: the next frame starts after it.
    ///
    /// The wait for the engine lock is not measured. The simulation thread holds that lock for the whole tick, so the
    /// engine's busy share says how often it is taken, and a main-thread wait shows up as time in the frame phase
    /// (and the game method) where it happens. Timing every lock entry would need a transpiler over about 70 of the
    /// game's methods, which is more risk than that answer is worth.
    ///
    /// Every patch is a postfix or a first/last-priority prefix that never skips the original. A failure in the
    /// per-frame work switches the log off with one warning; the game goes on as without it.
    /// </summary>
    internal static partial class PerfLog
    {
        private static ManualLogSource log;
        private static ConfigFile settings;             // for the settings line of the facts
        private static long interval;                   // report interval in Stopwatch ticks
        private static int mainThread;
        private static bool failed;

        // ---- frame phases (main thread). Each phase is the time between a Begin marker and an End marker; "other"
        // is the rest of the frame (Initialization, EarlyUpdate, PreUpdate and the start of TimeUpdate).
        private static readonly long[] phase = new long[Phases];
        private static long phaseStart, frameStart;
        private static PlayerLoopSystem.UpdateFunction[] markers;   // the player loop holds them only natively

        // ---- game methods (main thread), the times inside each of SectionNames
        private static readonly Dictionary<int, int> sectionOf = new Dictionary<int, int>();    // metadata token -> section
        private static readonly long[] section = new long[Sections];                            // current frame

        // ---- interval sums (main thread)
        private static long intervalStart;              // 0: no map running, nothing is counted
        private static int frames, buffers, gc0, backlog0;
        private static long frameSum, frameWorst, ownTicks;
        private static readonly long[] phaseSum = new long[Phases], worstPhase = new long[Phases];
        private static readonly long[] sectionSum = new long[Sections], sectionWorst = new long[Sections], worstSection = new long[Sections];
        private static bool factsDue;                   // a map started: the facts follow its first report

        // ---- engine ticks: written on the simulation thread, read by the main thread
        private static long ticks, tickTime, tickWorst, noBuffer;
        private static bool bufferMissing;              // simulation thread only: run found no free buffer
        private static long ticks0, tickTime0, noBuffer0;
        private static int pictures0, pictureLess0;

        // ---- Unity's counters, if this player build has them (RecorderNames: the names are compiled into this
        // game's release UnityPlayer.dll). Unity hands out a recorder even for a name it does not know, which then
        // only ever reads 0, so a counter is "n/a" unless the player knows its name or it has given a value.
        private static readonly ProfilerRecorder[] recorders = new ProfilerRecorder[Recorders];
        private static readonly long[] recorderSum = new long[Recorders];
        private static readonly int[] recorderFrames = new int[Recorders];
        private static readonly long[] recorderLast = new long[Recorders];  // this frame's values (0 when not available)
        private static readonly bool[] recorderSeen = new bool[Recorders];  // has given a value other than 0
        private static readonly bool[] recorderKnown = new bool[Recorders]; // in the player's list of counters
        private static int countersKnown = -1;                              // length of that list, -1 = not read
        private static readonly ProfilerRecorder[] memory = new ProfilerRecorder[MemoryCounters];

        private static FieldInfo framesToProcess, rowWindow;
        internal static AccessTools.FieldRef<TilemapManager, bool[]> VisibleRef;   // the game's "this row draws"
        private static readonly Numbers numbers = new Numbers();

        public static void Init(ConfigFile config, ManualLogSource log)
        {
            bool on = config.Bind("Performance", "PerfLog", false,
                "Writes timing numbers to the BepInEx log (lines starting with \"perf:\") while a map runs, to find out " +
                "where the time goes, also separately for frames in which the camera stands, scrolls or zooms. Costs a " +
                "few microseconds per frame. Changing it needs a restart of the game.").Value;
            int seconds = config.Bind("Performance", "PerfLogSeconds", 5,
                new ConfigDescription("Seconds between two reports of PerfLog.", new AcceptableValueRange<int>(1, 60))).Value;
            if (!on)
                return;
            PerfLog.log = log;
            settings = config;
            interval = seconds * Stopwatch.Frequency;
            mainThread = Thread.CurrentThread.ManagedThreadId;      // Plugin.Awake runs on Unity's main thread
            Harmony h = new Harmony("de.bigmapmod.perflog");
            try
            {
                MethodBase[] targets = Targets();
                BindingFlags bf = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                MethodInfo run = typeof(EngineInterface).GetMethod("run", bf, null, new[] { typeof(bool) }, null);
                MethodInfo free = typeof(MemoryBuffers).GetMethod("getFreeBuffer", bf, null, new[] { typeof(bool) }, null);
                framesToProcess = typeof(Director).GetField("FramesToProcess", bf);
                FieldInfo rowsVisible = typeof(TilemapManager).GetField("rowTileMapsVisible", bf);
                rowWindow = typeof(RowWindow).GetField("active", bf);
                if (run == null || free == null || free.ReturnType != typeof(MemoryBuffers.MemBuffer) ||
                    framesToProcess == null || framesToProcess.FieldType != typeof(int) ||
                    rowsVisible == null || rowsVisible.FieldType != typeof(bool[]) ||
                    rowWindow == null || rowWindow.FieldType != typeof(IntPtr))
                    throw new MissingMemberException("EngineInterface.run / MemoryBuffers.getFreeBuffer / Director.FramesToProcess / " +
                        "TilemapManager.rowTileMapsVisible / RowWindow.active look different than expected");
                VisibleRef = AccessTools.FieldRefAccess<TilemapManager, bool[]>(rowsVisible);
                PlayerLoopSystem marked = WithMarkers(PlayerLoop.GetCurrentPlayerLoop());

                // The timing goes around everything else on these methods (the mod's own patches included), and the
                // prefix runs before any prefix that might skip the original, so the postfix always has its start.
                HarmonyMethod pre = new HarmonyMethod(typeof(PerfLog), "SectionStart") { priority = Priority.First };
                HarmonyMethod post = new HarmonyMethod(typeof(PerfLog), "SectionEnd") { priority = Priority.Last };
                for (int i = 0; i < Sections; i++)
                {
                    sectionOf[targets[i].MetadataToken] = i;
                    h.Patch(targets[i], prefix: pre, postfix: post);
                }
                h.Patch(run, prefix: new HarmonyMethod(typeof(PerfLog), "TickStart") { priority = Priority.First },
                    postfix: new HarmonyMethod(typeof(PerfLog), "TickEnd") { priority = Priority.Last });
                h.Patch(free, postfix: new HarmonyMethod(typeof(PerfLog), "FreeBuffer"));
                PlayerLoop.SetPlayerLoop(marked);       // last: when it fails, the loop is the game's own
            }
            catch (Exception e)
            {
                try
                {
                    h.UnpatchSelf();                    // without the frame markers nothing would read what they count
                }
                catch (Exception)
                {
                }
                log.LogWarning("perf: the diagnostic log is not available: " + e.Message);
                return;
            }
            for (int i = 0; i < recorders.Length; i++)
                recorders[i] = StartRecorder(ProfilerCategory.Render, RecorderNames[i]);
            for (int i = 0; i < memory.Length; i++)
                memory[i] = StartRecorder(ProfilerCategory.Memory, MemoryNames[i]);
            log.LogInfo("perf: diagnostic log on, a report every " + seconds + " s while a map runs");
            try
            {
                Move.Init();
            }
            catch (Exception e)
            {
                Move.Off();                             // the report goes on without the camera split
                log.LogWarning("perf: camera split not available: " + e.Message);
            }
        }

        private static ProfilerRecorder StartRecorder(ProfilerCategory category, string name)
        {
            try
            {
                return ProfilerRecorder.StartNew(category, name);
            }
            catch (Exception)
            {
                return default(ProfilerRecorder);       // reported as "n/a"
            }
        }

        /// <summary>
        /// Which of RecorderNames this player has registered now (Unity's list of every counter and marker). Once per
        /// map, at its first report: the list makes a string per entry. Returns the length of the list, -1 when Unity
        /// cannot give it (then only counters that gave a value count as available).
        /// </summary>
        private static int RefreshKnown()
        {
            try
            {
                List<ProfilerRecorderHandle> all = new List<ProfilerRecorderHandle>();
                ProfilerRecorderHandle.GetAvailable(all);
                HashSet<string> names = new HashSet<string>(StringComparer.Ordinal);
                foreach (ProfilerRecorderHandle handle in all)
                {
                    string name = ProfilerRecorderHandle.GetDescription(handle).Name;
                    if (name != null)
                        names.Add(name);
                }
                for (int i = 0; i < Recorders; i++)
                    recorderKnown[i] = names.Contains(RecorderNames[i]);
                return all.Count;
            }
            catch (Exception)
            {
                return -1;
            }
        }

        /// <summary>The ten game methods, in the order of SectionNames, with their exact parameter lists.</summary>
        private static MethodBase[] Targets()
        {
            BindingFlags bf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            Type state = typeof(EngineInterface.PlayState);
            Type[] none = Type.EmptyTypes, rows = { typeof(int), typeof(int), typeof(int), typeof(int) };
            object[,] spec =
            {
                { typeof(Director), "Update", none },
                { typeof(GameMap), "processTestMap", new[] { typeof(short[]), typeof(int), state, typeof(byte[]) } },
                { typeof(GameData), "setGameState", new[] { state } },
                { typeof(GameData), "SetCameraFromGameState", new[] { state } },
                { typeof(GameMap), "experimentalRowManager", none },
                { typeof(TilemapManager), "filterRows", new[] { typeof(int), typeof(int), typeof(int), typeof(int), typeof(List<bool>) } },
                { typeof(ObjectPool), "filterRows", rows },
                { typeof(GameMap), "ApplyRadarMap", none },
                { typeof(TilemapManager), "endTileRefresh", new[] { typeof(bool) } },
                { typeof(GameMap), "Update", none },
            };
            MethodBase[] m = new MethodBase[Sections];
            for (int i = 0; i < Sections; i++)
            {
                m[i] = ((Type)spec[i, 0]).GetMethod((string)spec[i, 1], bf, null, (Type[])spec[i, 2], null);
                if (m[i] == null)
                    throw new MissingMethodException(((Type)spec[i, 0]).Name, (string)spec[i, 1]);
            }
            return m;
        }

        // ------------------------------------------------------------------ Harmony patches

        public static void SectionStart(out long __state)
        {
            __state = Stopwatch.GetTimestamp();
        }

        public static void SectionEnd(long __state, MethodBase __originalMethod)
        {
            int i;
            if (__state == 0 || Thread.CurrentThread.ManagedThreadId != mainThread ||
                __originalMethod == null || !sectionOf.TryGetValue(__originalMethod.MetadataToken, out i))
                return;
            section[i] += Stopwatch.GetTimestamp() - __state;
            if (i == ProcessTestMap)
                buffers++;
        }

        public static void TickStart(out long __state)
        {
            __state = Stopwatch.GetTimestamp();
        }

        /// <summary>
        /// Simulation thread. A run that found no free buffer did no tick: it is only counted. The worst tick can lose
        /// a value when the main thread takes it at the same moment; that is one tick in one report.
        /// </summary>
        public static void TickEnd(long __state)
        {
            if (__state == 0)
                return;
            if (bufferMissing)
            {
                bufferMissing = false;
                Interlocked.Increment(ref noBuffer);
                return;
            }
            long dt = Stopwatch.GetTimestamp() - __state;
            Interlocked.Add(ref tickTime, dt);
            Interlocked.Increment(ref ticks);
            if (dt > Interlocked.Read(ref tickWorst))
                Interlocked.Exchange(ref tickWorst, dt);
        }

        /// <summary>Postfix of MemoryBuffers.getFreeBuffer: run asks for a buffer to write and none of the three is free.</summary>
        public static void FreeBuffer(bool __0, MemoryBuffers.MemBuffer __result)
        {
            if (__0 && __result == null)
                bufferMissing = true;
        }

        // ------------------------------------------------------------------ player loop markers (main thread)

        private struct Marker
        {
        }

        private static void Begin()
        {
            phaseStart = Stopwatch.GetTimestamp();
        }

        private static void End(int p)
        {
            phase[p] += Stopwatch.GetTimestamp() - phaseStart;
        }

        /// <summary>A copy of the player loop with the markers. Throws if a phase it relies on is missing.</summary>
        private static PlayerLoopSystem WithMarkers(PlayerLoopSystem root)
        {
            if (root.subSystemList == null)
                throw new InvalidOperationException("Unity's player loop is empty");
            PlayerLoopSystem.UpdateFunction begin = Begin, newFrame = NewFrame;
            PlayerLoopSystem.UpdateFunction[] end = new PlayerLoopSystem.UpdateFunction[Phases];
            for (int p = 0; p < Phases; p++)
            {
                int q = p;
                end[p] = () => End(q);
            }
            PlayerLoopSystem[] top = (PlayerLoopSystem[])root.subSystemList.Clone();
            int found = 0;
            for (int i = 0; i < top.Length; i++)
            {
                Type t = top[i].type;
                List<PlayerLoopSystem> l = new List<PlayerLoopSystem>(top[i].subSystemList ?? new PlayerLoopSystem[0]);
                if (t == typeof(UnityEngine.PlayerLoop.TimeUpdate))
                {
                    // The frame starts here; the wait for the previous frame's presentation (GPU, render thread,
                    // frame rate limit) is the first thing Unity does in it.
                    int w = IndexOf(l, typeof(UnityEngine.PlayerLoop.TimeUpdate.WaitForLastPresentationAndUpdateTime));
                    if (w < 0)
                        continue;
                    l.Insert(w + 1, Mark(end[Wait]));
                    l.Insert(0, Mark(newFrame));
                }
                else if (t == typeof(UnityEngine.PlayerLoop.FixedUpdate))
                    Wrap(l, begin, end[Fixed]);
                else if (t == typeof(UnityEngine.PlayerLoop.Update))
                    Wrap(l, begin, end[Update]);
                else if (t == typeof(UnityEngine.PlayerLoop.PreLateUpdate))
                    Wrap(l, begin, end[Late]);
                else if (t == typeof(UnityEngine.PlayerLoop.PostLateUpdate))
                {
                    // Everything here counts as rendering (camera rendering is in FinishFrameRendering), except Present.
                    int pr = IndexOf(l, typeof(UnityEngine.PlayerLoop.PostLateUpdate.PresentAfterDraw));
                    if (pr < 0)
                        continue;
                    l.InsertRange(pr + 1, new[] { Mark(end[Present]), Mark(begin) });
                    l.InsertRange(pr, new[] { Mark(end[Render]), Mark(begin) });
                    Wrap(l, begin, end[Render]);
                }
                else
                    continue;
                top[i].subSystemList = l.ToArray();
                found++;
            }
            if (found != 5)
                throw new InvalidOperationException("Unity's player loop looks different than expected (" + found + " of 5 phases)");
            List<PlayerLoopSystem.UpdateFunction> keep = new List<PlayerLoopSystem.UpdateFunction>(end);
            keep.Add(begin);
            keep.Add(newFrame);
            markers = keep.ToArray();
            root.subSystemList = top;
            return root;
        }

        private static PlayerLoopSystem Mark(PlayerLoopSystem.UpdateFunction f)
        {
            PlayerLoopSystem s = new PlayerLoopSystem();
            s.type = typeof(Marker);
            s.updateDelegate = f;
            return s;
        }

        private static void Wrap(List<PlayerLoopSystem> l, PlayerLoopSystem.UpdateFunction begin, PlayerLoopSystem.UpdateFunction end)
        {
            l.Insert(0, Mark(begin));
            l.Add(Mark(end));
        }

        private static int IndexOf(List<PlayerLoopSystem> l, Type t)
        {
            for (int i = 0; i < l.Count; i++)
                if (l[i].type == t)
                    return i;
            return -1;
        }

        // ------------------------------------------------------------------ per frame (main thread)

        /// <summary>First marker of every frame: closes the previous frame and starts the wait phase of this one.</summary>
        private static void NewFrame()
        {
            long now = Stopwatch.GetTimestamp();
            if (!failed && frameStart != 0)
            {
                try
                {
                    if (EndFrame(now))
                        now = Stopwatch.GetTimestamp();     // a report was written: its time belongs to no frame
                }
                catch (Exception e)
                {
                    failed = true;
                    Move.Off();
                    log.LogWarning("perf: the diagnostic log stopped: " + e);
                }
            }
            Array.Clear(phase, 0, Phases);
            Array.Clear(section, 0, Sections);
            frameStart = now;
            phaseStart = now;
        }

        /// <summary>Counts the frame that ends now. True when it wrote a report.</summary>
        private static bool EndFrame(long now)
        {
            Director d = Director.instance;
            if (d == null || !d.SimRunning)
            {
                intervalStart = 0;                      // menu, loading: nothing is counted or written
                return false;
            }
            if (intervalStart == 0)
            {
                // A map (re)starts. This frame was partly before it: not counted. What loading switched is not
                // counted either, and the facts follow the first report.
                BeginInterval(now, d, true);
                factsDue = true;
                return false;
            }
            long frame = now - frameStart, known = 0;
            for (int p = 0; p < Other; p++)
                known += phase[p];
            phase[Other] = frame > known ? frame - known : 0;
            frames++;
            frameSum += frame;
            for (int p = 0; p < Phases; p++)
                phaseSum[p] += phase[p];
            for (int i = 0; i < Sections; i++)
            {
                sectionSum[i] += section[i];
                if (section[i] > sectionWorst[i])
                    sectionWorst[i] = section[i];
            }
            if (frame > frameWorst)
            {
                frameWorst = frame;
                Array.Copy(phase, worstPhase, Phases);
                Array.Copy(section, worstSection, Sections);
            }
            for (int i = 0; i < recorders.Length; i++)
            {
                recorderLast[i] = 0;
                if (recorders[i].Valid)
                {
                    recorderLast[i] = recorders[i].LastValue;
                    if (recorderLast[i] != 0)
                        recorderSeen[i] = true;
                    recorderSum[i] += recorderLast[i];
                    recorderFrames[i]++;
                }
            }
            Move.Frame(frame, phase, recorderLast, section);
            if (now - intervalStart < interval)
            {
                ownTicks += Stopwatch.GetTimestamp() - now;
                return false;
            }
            Collect(now, d);
            string[] lines = Format(numbers);
            for (int i = 0; i < lines.Length; i++)
                log.LogInfo(lines[i]);
            Move.Report(log, numbers.CounterAvailable);
            long reported = Stopwatch.GetTimestamp();
            if (factsDue)
            {
                factsDue = false;
                try
                {
                    Facts(reported);
                }
                catch (Exception e)
                {
                    log.LogWarning("perf: facts not available: " + e.Message);
                }
            }
            long resume = Stopwatch.GetTimestamp();
            BeginInterval(resume, d, false);
            ownTicks += reported - now;                 // the report counts as PerfLog's own time, the facts do not
            return true;
        }

        private static void BeginInterval(long now, Director d, bool fresh)
        {
            intervalStart = now;
            frames = buffers = 0;
            frameSum = frameWorst = ownTicks = 0;
            Array.Clear(phaseSum, 0, Phases);
            Array.Clear(sectionSum, 0, Sections);
            Array.Clear(sectionWorst, 0, Sections);
            Array.Clear(recorderSum, 0, recorderSum.Length);
            Array.Clear(recorderFrames, 0, recorderFrames.Length);
            Move.BeginInterval(fresh);
            ticks0 = Interlocked.Read(ref ticks);
            tickTime0 = Interlocked.Read(ref tickTime);
            noBuffer0 = Interlocked.Read(ref noBuffer);
            Interlocked.Exchange(ref tickWorst, 0);
            pictures0 = PictureSkip.Pictures;
            pictureLess0 = PictureSkip.PictureLess;
            gc0 = GC.CollectionCount(0);
            backlog0 = (int)framesToProcess.GetValue(d);
        }

        /// <summary>Fills the numbers of the interval that ends now.</summary>
        private static void Collect(long now, Director d)
        {
            Numbers n = numbers;
            double f = frames;
            n.Seconds = (now - intervalStart) * MsPerTick / 1000.0;
            n.Frames = frames;
            n.FrameMs = frameSum * MsPerTick / f;
            n.WorstMs = frameWorst * MsPerTick;
            n.Gc = GC.CollectionCount(0) - gc0;
            for (int p = 0; p < Phases; p++)
            {
                n.PhaseMs[p] = phaseSum[p] * MsPerTick / f;
                n.WorstPhaseMs[p] = worstPhase[p] * MsPerTick;
            }
            for (int i = 0; i < Sections; i++)
            {
                n.SectionMs[i] = sectionSum[i] * MsPerTick / f;
                n.SectionWorstMs[i] = sectionWorst[i] * MsPerTick;
                n.WorstFrameSectionMs[i] = worstSection[i] * MsPerTick;
            }
            n.BuffersPerFrame = buffers / f;

            long t = Interlocked.Read(ref ticks) - ticks0;
            n.TicksPerSec = t / n.Seconds;
            n.AskedPerSec = Time.fixedDeltaTime > 0f ? (int)Math.Round(1.0 / Time.fixedDeltaTime) : d.EngineFrameRate;
            n.TickMs = t > 0 ? (Interlocked.Read(ref tickTime) - tickTime0) * MsPerTick / t : 0;
            n.TickWorstMs = Interlocked.Read(ref tickWorst) * MsPerTick;
            n.Busy = n.TickMs * t / (n.Seconds * 10.0);
            n.NoBuffer = Interlocked.Read(ref noBuffer) - noBuffer0;
            n.Backlog = (int)framesToProcess.GetValue(d);
            n.BacklogChange = n.Backlog - backlog0;

            n.Pictures = PictureSkip.Pictures - pictures0;
            n.PictureLess = PictureSkip.PictureLess - pictureLess0;
            n.Every = PictureSkip.Every;
            n.DrawMs = PictureSkip.DrawMs;
            n.PlainMs = PictureSkip.PlainMs;
            n.MaxTicksPerPicture = PictureSkip.MaxTicksPerPicture;
            n.FastHash = PictureSkip.FastHash;
            n.LimitBacklog = PictureSkip.BacklogActive;
            n.SkipActive = PictureSkip.Active;

            if (factsDue)
                countersKnown = RefreshKnown();
            for (int i = 0; i < Recorders; i++)
            {
                n.CounterAvailable[i] = recorders[i].Valid && (recorderSeen[i] || recorderKnown[i]);
                n.Counters[i] = n.CounterAvailable[i] && recorderFrames[i] > 0 ? (double)recorderSum[i] / recorderFrames[i] : -1;
            }
            for (int i = 0; i < MemoryCounters; i++)
            {
                long v = memory[i].Valid ? memory[i].LastValue : 0;
                n.MemoryMb[i] = v > 0 ? v / 1048576.0 : -1;         // no process uses 0 bytes: 0 means not available
            }

            n.ScreenW = Screen.width;
            n.ScreenH = Screen.height;
            PerfectPixelWithZoom zoom = PerfectPixelWithZoom.instance;
            n.Zoom = zoom != null ? zoom.getZoom() : 0f;
            GameMap map = GameMap.instance;
            n.TilesWide = map != null ? map.ScreenTilesWide : 0;
            n.TilesHigh = map != null ? map.ScreenTilesHigh : 0;
            RowState s = Rows();
            n.Rows = s.Rows;
            n.RowsShown = s.Shown;
            n.RowsActive = s.Active;
            n.RowsForcedOff = s.ForcedOff;
            n.RowsDrawn = s.Drawn;
            n.Window = WindowText();
            n.MapSize = GameMap.tilemapSize;
            n.Engine = EngineManager.Active;
            n.RowsOn = RowWindow.Enabled;
            n.PaintOn = EditorPaint.Enabled;
            n.RowChunks = TileView.RowChunks;
            n.LazyScan = TileView.LazyScan;
            n.LazyFilter = TileView.LazyFilter;
            n.OwnMs = ownTicks * MsPerTick / f;
        }

        /// <summary>The rows the engine draws (RowWindow's window: first row, end row; end 1 &lt;&lt; 30 = everything).</summary>
        private static string WindowText()
        {
            if (!RowWindow.Enabled)
                return "all (DrawOnlyVisibleRows off)";
            IntPtr w = (IntPtr)rowWindow.GetValue(null);
            if (w == IntPtr.Zero)
                return "all (no window in this engine)";
            int first = Marshal.ReadInt32(w, 0), end = Marshal.ReadInt32(w, 4);
            return end >= 1 << 30 ? "all (whole map asked for)" : first + ".." + end;
        }

        // ------------------------------------------------------------------ row tilemaps (report time only)

        private struct RowState
        {
            public int Rows, Shown, Active, ForcedOff, Drawn, AgeMin, AgeMax, CountMin, CountMax;
        }

        /// <summary>
        /// The state of the map's row tilemaps 1..S. "Shown" is the game's own rowTileMapsVisible: the row draws,
        /// whether the mod hides the others with SetActive (the game's way) or with forceRenderingOff (GameObjects
        /// stay active). "Drawn" is Unity's isVisible: the renderer was in a camera's view in the last frame, so
        /// shown rows that are not drawn were culled by Unity itself.
        /// </summary>
        private static RowState Rows()
        {
            RowState s = new RowState();
            s.AgeMin = s.CountMin = int.MaxValue;
            s.AgeMax = s.CountMax = int.MinValue;
            TilemapManager tm = TilemapManager.instance;
            if (tm == null)
                return s;
            Tilemap[] rows = tm.rowTileMaps;
            bool[] visible = VisibleRef(tm);
            if (rows == null || visible == null)
                return s;
            int last = Math.Min(GameMap.tilemapSize, Math.Min(rows.Length, visible.Length) - 1);
            for (int i = 1; i <= last; i++)
            {
                s.Rows++;
                if (visible[i])
                    s.Shown++;
                Tilemap t = rows[i];
                if (t == null)
                    continue;
                if (t.gameObject.activeSelf)
                    s.Active++;
                TilemapRenderer r = t.GetComponent<TilemapRenderer>();
                if (r == null)
                    continue;
                if (r.forceRenderingOff)
                    s.ForcedOff++;
                if (r.isVisible)
                    s.Drawn++;
                s.AgeMin = Math.Min(s.AgeMin, r.maxFrameAge);
                s.AgeMax = Math.Max(s.AgeMax, r.maxFrameAge);
                s.CountMin = Math.Min(s.CountMin, r.maxChunkCount);
                s.CountMax = Math.Max(s.CountMax, r.maxChunkCount);
            }
            return s;
        }

        // ------------------------------------------------------------------ facts (once per map)

        /// <summary>
        /// What the analysis could only guess from files: whether the rows are hidden by SetActive or by
        /// forceRenderingOff, how long Unity keeps a row's mesh, the bounds Unity culls a whole-row chunk by, the
        /// camera's view, the size of the object hierarchy, the render pipeline and the mod's settings. Its time is
        /// left out of every report.
        /// </summary>
        private static void Facts(long start)
        {
            StringBuilder b = new StringBuilder(512);
            RowState s = Rows();
            TilemapManager tm = TilemapManager.instance;
            Tilemap[] rows = tm != null ? tm.rowTileMaps : null;
            bool[] visible = tm != null ? VisibleRef(tm) : null;
            int size = GameMap.tilemapSize;

            b.Append("perf: facts: row tilemaps 1..").Append(s.Rows).Append(": the game shows ").Append(s.Shown)
             .Append(", GameObjects active ").Append(s.Active).Append(", hidden by forceRenderingOff ").Append(s.ForcedOff)
             .Append(", drawn by Unity last frame ").Append(s.Drawn)
             .Append(" | maxFrameAge ").Append(Range(s.AgeMin, s.AgeMax)).Append(" frames, maxChunkCount ").Append(Range(s.CountMin, s.CountMax));
            Camera c = Camera.main;
            if (c != null)
            {
                float h = c.orthographicSize, w = h * c.aspect;
                Vector3 p = c.transform.position;
                b.Append(" | camera view x ").Append(N(p.x - w, 1)).Append("..").Append(N(p.x + w, 1)).Append(", y ")
                 .Append(N(p.y - h, 1)).Append("..").Append(N(p.y + h, 1)).Append(", cameras ").Append(Camera.allCamerasCount);
            }
            log.LogInfo(b.ToString());              // each line at once: a later failure keeps it

            if (rows != null && visible != null)
            {
                // A row switched off with SetActive has empty bounds, so one row the game shows is always among them.
                int shown = 0;
                for (int i = 1; i <= size && i < rows.Length && i < visible.Length && shown == 0; i++)
                    if (visible[i])
                        shown = i;
                int[] pick = { 1, shown, size / 2, size };
                for (int j = 0; j < pick.Length; j++)
                {
                    int i = pick[j];
                    if (i <= 0 || i >= rows.Length || i >= visible.Length || rows[i] == null || Array.IndexOf(pick, i) < j)
                        continue;
                    TilemapRenderer r = rows[i].GetComponent<TilemapRenderer>();
                    b.Length = 0;
                    b.Append("perf: facts: row ").Append(i).Append(": shown ").Append(visible[i]).Append(", active ").Append(rows[i].gameObject.activeSelf);
                    if (r != null)
                    {
                        b.Append(", forceRenderingOff ").Append(r.forceRenderingOff).Append(", drawn ").Append(r.isVisible)
                         .Append(", chunkSize ").Append(V(r.chunkSize)).Append(", renderer bounds ").Append(B(r.bounds))
                         .Append(", chunk culling ").Append(r.detectChunkCullingBounds == TilemapRenderer.DetectChunkCullingBounds.Auto ? "auto" : "manual " + V(r.chunkCullingBounds))
                         .Append(", mode ").Append(r.mode);
                    }
                    b.Append(", tiles ").Append(rows[i].GetUsedTilesCount()).Append(", cellBounds min ").Append(V(rows[i].cellBounds.min))
                     .Append(" size ").Append(V(rows[i].cellBounds.size));
                    log.LogInfo(b.ToString());
                }
            }

            b.Length = 0;
            b.Append("perf: facts: transforms count/capacity/children:");
            AppendRoot(b, GameObject.Find("ObjectPoolActives"), "ObjectPoolActives");
            AppendRoot(b, GameObject.Find("ObjectPool"), "ObjectPool (free)");
            if (rows != null && rows.Length > 1 && rows[1] != null)
                AppendRoot(b, rows[1].transform.root.gameObject, "rows' root");
            object rp = UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline;
            b.Append(" | pipeline ").Append(rp == null ? "built-in" : rp.GetType().Name);
            if (rp != null)
            {
                string[] props = { "supportsDynamicBatching", "useSRPBatcher", "renderScale", "msaaSampleCount" };
                foreach (string name in props)
                {
                    PropertyInfo pi = rp.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
                    b.Append(", ").Append(name).Append(' ').Append(pi != null ? Convert.ToString(pi.GetValue(rp, null), CultureInfo.InvariantCulture) : "?");
                }
            }
            b.Append(" | graphicsMultiThreaded ").Append(SystemInfo.graphicsMultiThreaded).Append(", vSyncCount ").Append(QualitySettings.vSyncCount)
             .Append(", targetFrameRate ").Append(Application.targetFrameRate)
             .Append(" | profiler counters in this player ").Append(countersKnown >= 0 ? countersKnown.ToString(CultureInfo.InvariantCulture) : "n/a");
            log.LogInfo(b.ToString());

            b.Length = 0;
            b.Append("perf: facts: settings");
            int before = b.Length;
            foreach (KeyValuePair<ConfigDefinition, ConfigEntryBase> e in settings)
            {
                string sec = e.Key.Section;
                if ((sec != "General" && sec != "Performance") || e.Key.Key.StartsWith("PerfLog", StringComparison.Ordinal))
                    continue;
                string item = e.Key.Key + "=" + Convert.ToString(e.Value.BoxedValue, CultureInfo.InvariantCulture);
                if (b.Length + item.Length > MaxLine - 70)    // room for the time below
                {
                    b.Append(" ...");
                    break;
                }
                b.Append(b.Length > before ? ", " : " ").Append(item);
            }
            b.Append(" | facts took ").Append(N((Stopwatch.GetTimestamp() - start) * MsPerTick, 1)).Append(" ms, left out of every report");
            log.LogInfo(b.ToString());
        }

        private static string Range(int min, int max)
        {
            return min > max ? "?" : min == max ? min.ToString(CultureInfo.InvariantCulture) : min + ".." + max;
        }

        private static string V(Vector3Int v)
        {
            return v.x + "x" + v.y + "x" + v.z;
        }

        private static string V(Vector3 v)
        {
            return N(v.x, 1) + "x" + N(v.y, 1) + "x" + N(v.z, 1);
        }

        private static string B(Bounds bounds)
        {
            Vector3 lo = bounds.min, hi = bounds.max;
            return "x " + N(lo.x, 1) + ".." + N(hi.x, 1) + " y " + N(lo.y, 1) + ".." + N(hi.y, 1);
        }

        private static void AppendRoot(StringBuilder b, GameObject go, string label)
        {
            if (go == null)
            {
                b.Append(' ').Append(label).Append(" (not found);");
                return;
            }
            Transform t = go.transform;
            b.Append(' ').Append(label).Append(' ').Append(t.hierarchyCount).Append('/').Append(t.hierarchyCapacity).Append('/').Append(t.childCount).Append(';');
        }

        // ================================================================== camera-move split

        /// <summary>
        /// What a camera move costs. Every frame is put into one of four kinds by what happened in it (KindOf): zoom
        /// (the game's zoom changed), scroll vertical (the camera's y changed, or the rows the game shows moved without
        /// a zoom), scroll sideways (only its x changed), still. Frame time, the frame phases, the game
        /// methods, the render counters, garbage collections and the "churn" are summed per kind. Churn is the work
        /// the game does because the view changed:
        ///  - rows made visible / hidden: changes of TilemapManager.rowTileMapsVisible, seen after each filterRows.
        ///    That array is the game's own "this row draws", so the count is the same whether a row is switched with
        ///    SetActive or with forceRenderingOff;
        ///  - object containers switched on / off by ObjectPool.filterRows, counted exactly from its four arguments
        ///    (the containers it leaves active are a rectangle of rows x 20-column chunks), so it is the same whether
        ///    the game's loop or a replacement does the work: a postfix runs even when a prefix skips the original;
        ///  - sprites taken from the pool (GetObjectForType, with its time) and returned (PoolObject): with the
        ///    engine's row window these follow the view;
        ///  - rows and columns the view moved (first and third argument of TilemapManager.filterRows).
        /// No allocation per frame; the hooks count on the main thread only.
        /// </summary>
        internal static class Move
        {
            private static bool on;
            private static Harmony harmony;
            private static Transform cam;                                           // the camera CameraControls2D moves
            private static bool primed;                                             // lastX, lastY, lastZoom are taken
            private static float lastX, lastY, lastZoom;
            private static bool rowsMoved;                                          // top or bottom row changed in this frame
            private static int lastKind, lastGc;

            private static readonly long[] churn = new long[Churns];               // the current frame
            private static readonly int[] kindFrames = new int[Kinds], kindGc = new int[Kinds];
            private static readonly long[] kindFrame = new long[Kinds], kindWorst = new long[Kinds];
            private static readonly float[] kindZoomMin = new float[Kinds], kindZoomMax = new float[Kinds];
            private static readonly long[,] kindPhase = new long[Kinds, Phases];
            private static readonly long[,] kindSection = new long[Kinds, Sections];
            private static readonly long[,] kindCounter = new long[Kinds, Recorders];
            private static readonly long[,] kindChurn = new long[Kinds, Churns];
            private static readonly KindNumbers kinds = new KindNumbers();

            private static bool[] seen;                                             // row visibility after the last filterRows
            private static bool resync;                                             // take the next one as it is, uncounted
            private static int lastTop = int.MinValue, lastBottom, lastLeft;
            private static readonly Boxes boxes = new Boxes();                      // containers left active by the last call

            // still frames of this map per zoom step, for the comparison of the moving kinds
            private static readonly float[] baseZoom = new float[BaseZooms];
            private static readonly int[] baseFrames = new int[BaseZooms];
            private static readonly long[] baseTicks = new long[BaseZooms], baseRowOn = new long[BaseZooms];
            private static int baseCount;
            private static bool baseOpen;                                           // false in a map's first report: loading hitches

            public static void Init()
            {
                BindingFlags bf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                Type[] four = { typeof(int), typeof(int), typeof(int), typeof(int) };
                MethodInfo tmFilter = typeof(TilemapManager).GetMethod("filterRows", bf, null,
                    new[] { typeof(int), typeof(int), typeof(int), typeof(int), typeof(List<bool>) }, null);
                MethodInfo opFilter = typeof(ObjectPool).GetMethod("filterRows", bf, null, four, null);
                MethodInfo get = typeof(ObjectPool).GetMethod("GetObjectForType", bf, null,
                    new[] { typeof(int), typeof(string), typeof(int), typeof(int) }, null);
                MethodInfo put = typeof(ObjectPool).GetMethod("PoolObject", bf, null,
                    new[] { typeof(int), typeof(GameObject), typeof(int), typeof(int) }, null);
                if (tmFilter == null || opFilter == null || get == null || put == null || get.ReturnType != typeof(GameObject))
                    throw new MissingMemberException("TilemapManager.filterRows / ObjectPool.filterRows / GetObjectForType / PoolObject look different than expected");
                harmony = new Harmony("de.bigmapmod.perflog.move");
                try
                {
                    harmony.Patch(tmFilter, postfix: new HarmonyMethod(typeof(Move), "RowsFiltered") { priority = Priority.Last });
                    harmony.Patch(opFilter, postfix: new HarmonyMethod(typeof(Move), "BoxesFiltered") { priority = Priority.Last });
                    harmony.Patch(get, prefix: new HarmonyMethod(typeof(Move), "GetStart") { priority = Priority.First },
                        postfix: new HarmonyMethod(typeof(Move), "GetEnd") { priority = Priority.Last });
                    harmony.Patch(put, prefix: new HarmonyMethod(typeof(Move), "PoolStart") { priority = Priority.First });
                }
                catch (Exception)
                {
                    harmony.UnpatchSelf();
                    throw;
                }
                on = true;
                log.LogInfo("perf: camera split on (still, scroll vertical, scroll sideways, zoom)");
            }

            public static void Off()
            {
                on = false;
                try
                {
                    if (harmony != null)
                        harmony.UnpatchSelf();
                }
                catch (Exception)
                {
                }
            }

            /// <summary>A hook failed: the counting stops (the patches stay, doing nothing), the game goes on.</summary>
            private static void Fail(Exception e)
            {
                if (!on)
                    return;
                on = false;
                log.LogWarning("perf: camera split stopped: " + e.Message);
            }

            private static bool Main()
            {
                return on && Thread.CurrentThread.ManagedThreadId == mainThread;
            }

            // ---- hooks (main thread). Postfixes and a first-priority prefix that returns nothing: they never skip
            // the original, and they catch everything themselves.

            public static void RowsFiltered(TilemapManager __instance, int __0, int __1, int __2)
            {
                if (!Main())
                    return;
                try
                {
                    bool[] v = VisibleRef(__instance);
                    if (v == null)
                        return;
                    if (seen == null || seen.Length != v.Length)
                        seen = (bool[])v.Clone();           // once per map size
                    else if (resync)
                        Array.Copy(v, seen, v.Length);
                    else
                    {
                        for (int i = 0; i < v.Length; i++)
                        {
                            if (v[i] != seen[i])
                            {
                                churn[v[i] ? RowOn : RowOff]++;
                                seen[i] = v[i];
                            }
                        }
                    }
                    resync = false;
                    if (lastTop != int.MinValue)
                    {
                        // The bottom row too: at the top edge of the map a zoom moves only the bottom row.
                        if (__0 != lastTop || __1 != lastBottom)
                            rowsMoved = true;
                        churn[RowsMoved] += Math.Abs(__0 - lastTop);
                        churn[ColsMoved] += Math.Abs(__2 - lastLeft);
                    }
                    lastTop = __0;
                    lastBottom = __1;
                    lastLeft = __2;
                }
                catch (Exception e)
                {
                    Fail(e);
                }
            }

            /// <summary>
            /// After ObjectPool.filterRows(top, bottom, left, right): the containers it switched, from its arguments
            /// (Boxes; PatcherTest perflog checks it against a literal model of the game's loop). The first call after a
            /// map start only gives the rectangle.
            /// </summary>
            public static void BoxesFiltered(int __0, int __1, int __2, int __3)
            {
                if (!Main())
                    return;
                try
                {
                    long switchedOn, switchedOff;
                    boxes.Filter(__0, __1, __2, __3, GameMap.tilemapSize, Bridge.PoolChunks, out switchedOn, out switchedOff);
                    churn[BoxOn] += switchedOn;
                    churn[BoxOff] += switchedOff;
                }
                catch (Exception e)
                {
                    Fail(e);
                }
            }

            public static void GetStart(out long __state)
            {
                __state = Stopwatch.GetTimestamp();
            }

            public static void GetEnd(long __state, GameObject __result)
            {
                if (__state == 0 || !Main())
                    return;
                churn[GotTicks] += Stopwatch.GetTimestamp() - __state;
                if (!ReferenceEquals(__result, null))
                    churn[Got]++;
            }

            public static void PoolStart()
            {
                if (Main())
                    churn[Pooled]++;
            }

            // ---- per frame (main thread, from EndFrame)

            /// <summary>
            /// The kind of the frame that ends now (KindOf). The position is the one of the camera CameraControls2D
            /// moves (Camera.main only if there is none); the zoom is the game's own, which also sets the rows.
            /// </summary>
            private static int Classify(float zoom)
            {
                bool rows = rowsMoved;
                rowsMoved = false;
                Transform c = cam;
                if (ReferenceEquals(c, null) || c == null)
                {
                    CameraControls2D controls = CameraControls2D.instance;
                    Camera main = Camera.main;
                    cam = c = controls != null ? controls.transform : main != null ? main.transform : null;
                    primed = false;
                }
                Vector3 p = ReferenceEquals(c, null) ? new Vector3(lastX, lastY, 0f) : c.position;
                bool x = primed && p.x != lastX, y = primed && p.y != lastY, z = primed && zoom != lastZoom;
                lastX = p.x;
                lastY = p.y;
                lastZoom = zoom;
                primed = true;
                int k = KindOf(z, y, x, rows, lastKind);
                lastKind = k;
                return k;
            }

            /// <summary>The still baseline of this zoom step (index), or -1 when all BaseZooms are taken by others.</summary>
            private static int BaseIndex(float zoom, bool add)
            {
                for (int i = 0; i < baseCount; i++)
                    if (SameZoom(baseZoom[i], zoom))
                        return i;
                if (!add || baseCount == BaseZooms)
                    return -1;
                baseZoom[baseCount] = zoom;
                baseFrames[baseCount] = 0;
                baseTicks[baseCount] = baseRowOn[baseCount] = 0;
                return baseCount++;
            }

            public static void Frame(long frame, long[] phase, long[] counters, long[] sections)
            {
                if (!on)
                    return;
                PerfectPixelWithZoom pz = PerfectPixelWithZoom.instance;
                float z = ReferenceEquals(pz, null) ? 0f : pz.getZoom();
                int k = Classify(z);
                if (k == Still && baseOpen)
                {
                    int s = BaseIndex(z, true);
                    if (s >= 0)
                    {
                        baseFrames[s]++;
                        baseTicks[s] += frame;
                        baseRowOn[s] += churn[RowOn];
                    }
                }
                if (kindFrames[k] == 0 || z < kindZoomMin[k])
                    kindZoomMin[k] = z;
                if (kindFrames[k] == 0 || z > kindZoomMax[k])
                    kindZoomMax[k] = z;
                kindFrames[k]++;
                kindFrame[k] += frame;
                if (frame > kindWorst[k])
                    kindWorst[k] = frame;
                int gc = GC.CollectionCount(0);
                kindGc[k] += gc - lastGc;
                lastGc = gc;
                for (int p = 0; p < Phases; p++)
                    kindPhase[k, p] += phase[p];
                for (int i = 0; i < Sections; i++)
                    kindSection[k, i] += sections[i];
                for (int i = 0; i < Recorders; i++)
                    kindCounter[k, i] += counters[i];
                for (int i = 0; i < Churns; i++)
                {
                    kindChurn[k, i] += churn[i];
                    churn[i] = 0;
                }
            }

            /// <summary>A new interval. Fresh: a map (re)started, and what loading switched is not counted.</summary>
            public static void BeginInterval(bool fresh)
            {
                Array.Clear(kindFrames, 0, Kinds);
                Array.Clear(kindGc, 0, Kinds);
                Array.Clear(kindFrame, 0, Kinds);
                Array.Clear(kindWorst, 0, Kinds);
                Array.Clear(kindPhase, 0, kindPhase.Length);
                Array.Clear(kindSection, 0, kindSection.Length);
                Array.Clear(kindCounter, 0, kindCounter.Length);
                Array.Clear(kindChurn, 0, kindChurn.Length);
                Array.Clear(churn, 0, Churns);
                lastGc = GC.CollectionCount(0);
                if (fresh)
                {
                    resync = true;
                    boxes.Reset();
                    lastTop = int.MinValue;
                    rowsMoved = false;
                    cam = null;                         // the camera's position is taken anew, as a still frame
                    lastKind = Still;
                    baseCount = 0;                      // the still baseline is per map
                }
                baseOpen = !fresh;
            }

            // ---- report (once per interval)

            public static void Report(ManualLogSource log, bool[] available)
            {
                if (!on)
                    return;
                KindNumbers n = kinds;
                for (int k = 0; k < Kinds; k++)
                {
                    n.Frames[k] = kindFrames[k];
                    n.Gc[k] = kindGc[k];
                    n.FrameMs[k] = kindFrame[k] * MsPerTick;
                    n.WorstMs[k] = kindWorst[k] * MsPerTick;
                    n.ZoomMin[k] = kindZoomMin[k];
                    n.ZoomMax[k] = kindZoomMax[k];
                    for (int p = 0; p < Phases; p++)
                        n.PhaseMs[k, p] = kindPhase[k, p] * MsPerTick;
                    for (int i = 0; i < Sections; i++)
                        n.SectionMs[k, i] = kindSection[k, i] * MsPerTick;
                    for (int i = 0; i < Recorders; i++)
                        n.Counter[k, i] = kindCounter[k, i];
                    for (int i = 0; i < Churns; i++)
                        n.Churn[k, i] = i == GotTicks ? kindChurn[k, i] * MsPerTick : kindChurn[k, i];
                    int s = kindFrames[k] > 0 && SameZoom(kindZoomMin[k], kindZoomMax[k]) ? BaseIndex(kindZoomMin[k], false) : -1;
                    n.BaseFrames[k] = s >= 0 ? baseFrames[s] : 0;
                    n.BaseFrameMs[k] = s >= 0 ? baseTicks[s] * MsPerTick : 0;
                    n.BaseRowOn[k] = s >= 0 ? baseRowOn[s] : 0;
                }
                Array.Copy(available, n.CounterAvailable, Recorders);
                string[] lines = FormatKinds(n);
                for (int i = 0; i < lines.Length; i++)
                    log.LogInfo(lines[i]);
            }
        }
    }
#endif

    /// <summary>
    /// The report text of PerfLog. No game or Unity references: PatcherTest compiles this file alone (with
    /// PERFLOG_TEST) and checks the lines against fixed numbers.
    /// </summary>
    internal static partial class PerfLog
    {
        internal static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;
        internal const int MaxLine = 400;               // every line must stay readable in one go

        // ---- frame phases
        internal const int Wait = 0, Fixed = 1, Update = 2, Late = 3, Render = 4, Present = 5, Other = 6, Phases = 7;
        internal static readonly string[] PhaseNames = { "wait", "fixed", "update", "late", "render", "present", "other" };

        // ---- game methods. Director.Update contains processTestMap, ApplyRadarMap and endTileRefresh; processTestMap
        // contains setGameState, SetCameraFromGameState and experimentalRowManager, which contains both filterRows.
        // The numbers are times inside each method, so they overlap.
        internal const int Sections = 10, ProcessTestMap = 1;
        internal static readonly string[] SectionNames =
        {
            "Director.Update", "processTestMap", "setGameState", "SetCameraFromGameState", "experimentalRowManager",
            "TilemapManager.filterRows", "ObjectPool.filterRows", "ApplyRadarMap", "endTileRefresh", "GameMap.Update"
        };
        private static readonly int[] KindSections = { 0, 1, 5, 6, 8 };   // the game methods in the camera lines

        // ---- Unity's counters
        internal const int DrawCalls = 0, Batches = 1, SetPass = 2, Vertices = 3, Triangles = 4, TargetChanges = 5, Buffers = 6,
                           VbUploads = 7, VbBytes = 8, IbUploads = 9, IbBytes = 10, Recorders = 11;
        internal static readonly string[] RecorderNames =
        {
            "Draw Calls Count", "Batches Count", "SetPass Calls Count", "Vertices Count", "Triangles Count",
            "Render Textures Changes Count", "Used Buffers Count", "Vertex Buffer Upload In Frame Count",
            "Vertex Buffer Upload In Frame Bytes", "Index Buffer Upload In Frame Count", "Index Buffer Upload In Frame Bytes"
        };
        internal const int MemoryCounters = 4;
        internal static readonly string[] MemoryNames = { "GC Used Memory", "GC Reserved Memory", "System Used Memory", "Total Used Memory" };
        private static readonly string[] MemoryLabels = { "managed heap used", "managed heap reserved", "process", "Unity total" };

        // ---- frame kinds and churn
        internal const int Still = 0, ScrollVertical = 1, ScrollSideways = 2, Zoom = 3, Kinds = 4;
        internal static readonly string[] KindNames = { "still", "scroll vertical", "scroll sideways", "zoom" };
        internal const int RowOn = 0, RowOff = 1, BoxOn = 2, BoxOff = 3, Got = 4, Pooled = 5, GotTicks = 6,
                           RowsMoved = 7, ColsMoved = 8, Churns = 9;
        internal const int MinCompareFrames = 10;       // fewer frames of a kind make a comparison noise
        internal const int BaseZooms = 8;               // zoom steps that keep a still baseline per map

        /// <summary>
        /// The kind of a frame from what changed in it: the zoom (the game's pixelsPerUnitScale), the camera's y and x,
        /// and the rows of TilemapManager.filterRows (its top or bottom row). The game may switch rows one frame after
        /// the camera moved or zoomed (when Director.Update runs before the camera's Update), so a frame in which only
        /// the rows changed belongs to the move before it: to the zoom after a zoom, otherwise to vertical scrolling
        /// (also a jump or a rotation). Still frames are then free of row switching, which the comparison needs.
        /// </summary>
        internal static int KindOf(bool zoomChanged, bool yChanged, bool xChanged, bool rowsChanged, int previous)
        {
            if (zoomChanged)
                return Zoom;
            if (yChanged)
                return ScrollVertical;
            if (rowsChanged)
                return previous == Zoom ? Zoom : ScrollVertical;
            return xChanged ? ScrollSideways : Still;
        }

        /// <summary>Two zooms are the same step (a smooth zoom can end a rounding step away from the value).</summary>
        internal static bool SameZoom(float a, float b)
        {
            return Math.Abs(a - b) <= 1e-4f * Math.Max(Math.Abs(a), Math.Abs(b));
        }

        /// <summary>
        /// The object containers ObjectPool.filterRows(top, bottom, left, right) leaves active: rows max(top,1)..min(bottom,S)
        /// x chunks left/20..right/20 (chunk j covers columns 20j..20j+19, ObjectPool.cs:133-134 and 319), all others
        /// inactive. The containers it switched are the difference of the old and the new rectangle. The first call
        /// after Reset or a change of the map size only gives the rectangle. Game-free: PatcherTest checks it against a
        /// literal model of the game's loop.
        /// </summary>
        internal sealed class Boxes
        {
            private int t, b, l, r, size;
            private bool valid;

            public void Reset()
            {
                valid = false;
            }

            public void Filter(int top, int bottom, int left, int right, int mapSize, int chunks, out long on, out long off)
            {
                int nt = Math.Max(top, 1), nb = Math.Min(bottom, mapSize);
                int nl = Math.Max(left, 0) / 20, nr = right < 0 ? -1 : Math.Min(right / 20, chunks - 1);
                on = off = 0;
                if (valid && size == mapSize)
                {
                    long both = Area(Math.Max(nt, t), Math.Min(nb, b), Math.Max(nl, l), Math.Min(nr, r));
                    on = Area(nt, nb, nl, nr) - both;
                    off = Area(t, b, l, r) - both;
                }
                t = nt;
                b = nb;
                l = nl;
                r = nr;
                size = mapSize;
                valid = true;
            }

            private static long Area(int t, int b, int l, int r)
            {
                return b < t || r < l ? 0 : (long)(b - t + 1) * (r - l + 1);
            }
        }

        /// <summary>The numbers of one report.</summary>
        internal sealed class Numbers
        {
            public double Seconds, FrameMs, WorstMs, BuffersPerFrame, TicksPerSec, TickMs, TickWorstMs, Busy, OwnMs;
            public int Frames, Gc, AskedPerSec, Backlog, BacklogChange, Every, MaxTicksPerPicture;
            public int ScreenW, ScreenH, TilesWide, TilesHigh, Rows, RowsShown, RowsActive, RowsForcedOff, RowsDrawn, MapSize, Engine;
            public long NoBuffer, Pictures, PictureLess;
            public float DrawMs, PlainMs, Zoom;
            public bool FastHash, LimitBacklog, SkipActive, RowsOn, PaintOn, RowChunks, LazyScan, LazyFilter;
            public string Window;
            public readonly double[] PhaseMs = new double[Phases], WorstPhaseMs = new double[Phases];
            public readonly double[] SectionMs = new double[Sections], SectionWorstMs = new double[Sections], WorstFrameSectionMs = new double[Sections];
            public readonly double[] Counters = new double[Recorders];      // per frame; -1 = not available
            public readonly bool[] CounterAvailable = new bool[Recorders];
            public readonly double[] MemoryMb = new double[MemoryCounters]; // at the report; -1 = not available
        }

        /// <summary>The sums of one report per kind of frame (times in ms, summed over the frames of the kind).</summary>
        internal sealed class KindNumbers
        {
            public readonly int[] Frames = new int[Kinds], Gc = new int[Kinds];
            public readonly double[] FrameMs = new double[Kinds], WorstMs = new double[Kinds];
            public readonly float[] ZoomMin = new float[Kinds], ZoomMax = new float[Kinds];
            public readonly double[,] PhaseMs = new double[Kinds, Phases], SectionMs = new double[Kinds, Sections];
            public readonly double[,] Counter = new double[Kinds, Recorders];
            public readonly bool[] CounterAvailable = new bool[Recorders];
            public readonly double[,] Churn = new double[Kinds, Churns];    // GotTicks already in ms
            // The still frames of this map so far at the zoom of each kind (when all its frames are at one zoom),
            // this report's included, the map's first report not (loading hitches): a report spent scrolling mostly
            // has no still frames of its own.
            public readonly int[] BaseFrames = new int[Kinds];
            public readonly double[] BaseFrameMs = new double[Kinds], BaseRowOn = new double[Kinds];
        }

        private static string N(double v, int digits)
        {
            return v.ToString("F" + digits, CultureInfo.InvariantCulture);    // a decimal point in every locale
        }

        private static string Z(float zoom)
        {
            return zoom.ToString("0.####", CultureInfo.InvariantCulture);
        }

        internal static string[] Format(Numbers n)
        {
            StringBuilder b = new StringBuilder(MaxLine);
            string[] lines = new string[7];

            b.Append("perf: ").Append(N(n.Seconds, 1)).Append(" s: ").Append(N(n.Frames / n.Seconds, 1))
             .Append(" frames/s, frame avg ").Append(N(n.FrameMs, 1)).Append(" ms, worst ").Append(N(n.WorstMs, 1))
             .Append(" ms, garbage collections ").Append(n.Gc).Append(" | frame split, avg ms:");
            for (int p = 0; p < Phases; p++)
                b.Append(' ').Append(PhaseNames[p]).Append(' ').Append(N(n.PhaseMs[p], 1));
            lines[0] = b.ToString();

            b.Length = 0;
            b.Append("perf: worst frame ").Append(N(n.WorstMs, 1)).Append(" ms, split:");
            for (int p = 0; p < Phases; p++)
                b.Append(' ').Append(PhaseNames[p]).Append(' ').Append(N(n.WorstPhaseMs[p], 1));
            b.Append(" | game methods in it, ms:");
            int shown = 0;
            for (int i = 0; i < Sections; i++)
            {
                if (n.WorstFrameSectionMs[i] < 0.05)
                    continue;
                b.Append(shown++ > 0 ? ", " : " ").Append(SectionNames[i]).Append(' ').Append(N(n.WorstFrameSectionMs[i], 1));
            }
            if (shown == 0)
                b.Append(" none");
            lines[1] = b.ToString();

            b.Length = 0;
            b.Append("perf: game methods, ms per frame avg/worst:");
            for (int i = 0; i < Sections; i++)
                b.Append(i > 0 ? ", " : " ").Append(SectionNames[i]).Append(' ').Append(N(n.SectionMs[i], 2)).Append('/').Append(N(n.SectionWorstMs[i], 1));
            b.Append(" | engine buffers processed ").Append(N(n.BuffersPerFrame, 2)).Append(" per frame (one per tick)");
            lines[2] = b.ToString();

            b.Length = 0;
            b.Append("perf: engine ").Append(N(n.TicksPerSec, 1)).Append(" ticks/s (game asks ").Append(n.AskedPerSec)
             .Append("/s), tick avg ").Append(N(n.TickMs, 1)).Append(" ms, worst ").Append(N(n.TickWorstMs, 1))
             .Append(" ms, simulation thread busy ").Append(N(n.Busy, 0)).Append("% | ");
            if (n.Pictures + n.PictureLess > 0)
                b.Append("pictures ").Append(N(n.Pictures / n.Seconds, 1)).Append("/s, ticks without picture ")
                 .Append(N(n.PictureLess / n.Seconds, 1)).Append("/s, now one picture every ").Append(n.Every)
                 .Append(" ticks, tick with picture ").Append(N(n.DrawMs, 1)).Append(" ms, without ").Append(N(n.PlainMs, 1)).Append(" ms");
            else
                b.Append("every tick makes a picture (picture skip not active)");
            b.Append(" | backlog ").Append(n.Backlog).Append(" ticks (").Append(n.BacklogChange >= 0 ? "+" : "").Append(n.BacklogChange)
             .Append("), ticks lost for want of a free buffer ").Append(n.NoBuffer);
            lines[3] = b.ToString();

            b.Length = 0;
            b.Append("perf: rendering per frame:");
            string[] counter = { " draw calls ", ", batches ", ", SetPass calls " };
            for (int i = 0; i < 3; i++)
                b.Append(counter[i]).Append(n.Counters[i] >= 0 ? N(n.Counters[i], 0) : "n/a");
            b.Append(" | screen ").Append(n.ScreenW).Append('x').Append(n.ScreenH).Append(", zoom ").Append(Z(n.Zoom))
             .Append(", tiles on screen ").Append(n.TilesWide).Append('x').Append(n.TilesHigh)
             .Append(" | row tilemaps: the game shows ").Append(n.RowsShown).Append(" of ").Append(n.Rows)
             .Append(", GameObjects active ").Append(n.RowsActive).Append(", hidden by forceRenderingOff ").Append(n.RowsForcedOff)
             .Append(", drawn by Unity ").Append(n.RowsDrawn)
             .Append(" | engine draws rows ").Append(n.Window);
            lines[4] = b.ToString();

            b.Length = 0;
            b.Append("perf: map ").Append(n.MapSize).Append('x').Append(n.MapSize).Append(" on the engine for ").Append(n.Engine)
             .Append(" | DrawOnlyVisibleRows ").Append(n.RowsOn ? "on" : "off")
             .Append(", FastEditorPainting ").Append(n.PaintOn ? "on" : "off")
             .Append(", picture skip ").Append(n.SkipActive ? "active, up to " + n.MaxTicksPerPicture + " ticks per picture" :
                                               n.MaxTicksPerPicture > 1 ? "not active on this engine" : "off")
             .Append(", FastHash ").Append(n.FastHash ? "on" : "off")
             .Append(", LimitBacklog ").Append(n.LimitBacklog ? "on" : "off")
             .Append(", tile chunks per row ").Append(n.RowChunks ? "1" : "game")
             .Append(", lazy tile scan ").Append(n.LazyScan ? "on" : "off")
             .Append(", lazy object filter ").Append(n.LazyFilter ? "on" : "off")
             .Append(" | PerfLog itself ").Append(N(n.OwnMs, 3)).Append(" ms/frame");
            lines[5] = b.ToString();

            b.Length = 0;
            b.Append("perf: more render counters per frame: vertices ").Append(C(n, Vertices, 1.0)).Append(", triangles ").Append(C(n, Triangles, 1.0))
             .Append(", render target changes ").Append(C(n, TargetChanges, 1.0)).Append(", used buffers ").Append(C(n, Buffers, 1.0))
             .Append(", vertex buffer uploads ").Append(C(n, VbUploads, 1.0)).Append(" (").Append(C(n, VbBytes, 1024.0)).Append(" KB)")
             .Append(", index buffer uploads ").Append(C(n, IbUploads, 1.0)).Append(" (").Append(C(n, IbBytes, 1024.0)).Append(" KB)")
             .Append(" | memory MB now:");
            for (int i = 0; i < MemoryCounters; i++)
                b.Append(i > 0 ? ", " : " ").Append(MemoryLabels[i]).Append(' ').Append(n.MemoryMb[i] >= 0 ? N(n.MemoryMb[i], 0) : "n/a");
            lines[6] = b.ToString();
            return lines;
        }

        private static string C(Numbers n, int i, double unit)
        {
            return n.Counters[i] >= 0 ? N(n.Counters[i] / unit, 0) : "n/a";
        }

        /// <summary>
        /// Two lines per kind of frame that occurred (one line saying "0 frames" otherwise): time, and the work per
        /// frame. For moving kinds the second line ends with the comparison against the still frames of this map at
        /// the same zoom, when both have enough frames: the extra milliseconds per frame, and for vertical scrolling
        /// the extra milliseconds per row made visible.
        /// </summary>
        internal static string[] FormatKinds(KindNumbers n)
        {
            List<string> lines = new List<string>(2 * Kinds);
            StringBuilder b = new StringBuilder(MaxLine);
            for (int k = 0; k < Kinds; k++)
            {
                int f = n.Frames[k];
                b.Length = 0;
                b.Append("perf: camera ").Append(KindNames[k]).Append(": ").Append(f).Append(" frames");
                if (f == 0)
                {
                    lines.Add(b.ToString());
                    continue;
                }
                double d = f;
                b.Append(", zoom ").Append(Z(n.ZoomMin[k]));
                if (!SameZoom(n.ZoomMax[k], n.ZoomMin[k]))
                    b.Append("..").Append(Z(n.ZoomMax[k]));
                b.Append(", frame avg ").Append(N(n.FrameMs[k] / d, 1)).Append(" ms, worst ").Append(N(n.WorstMs[k], 1))
                 .Append(" ms, garbage collections ").Append(n.Gc[k]).Append(" | avg ms:");
                for (int p = 0; p < Phases; p++)
                    b.Append(' ').Append(PhaseNames[p]).Append(' ').Append(N(n.PhaseMs[k, p] / d, 1));
                b.Append(" | game methods ms/frame:");
                for (int j = 0; j < KindSections.Length; j++)
                    b.Append(j > 0 ? ", " : " ").Append(SectionNames[KindSections[j]]).Append(' ').Append(N(n.SectionMs[k, KindSections[j]] / d, 2));
                lines.Add(b.ToString());

                b.Length = 0;
                b.Append("perf: camera ").Append(KindNames[k]).Append(", per frame: rows made visible/hidden ")
                 .Append(N(n.Churn[k, RowOn] / d, 1)).Append('/').Append(N(n.Churn[k, RowOff] / d, 1))
                 .Append(", object containers on/off ").Append(N(n.Churn[k, BoxOn] / d, 0)).Append('/').Append(N(n.Churn[k, BoxOff] / d, 0))
                 .Append(", sprites from/to pool ").Append(N(n.Churn[k, Got] / d, 1)).Append('/').Append(N(n.Churn[k, Pooled] / d, 1))
                 .Append(" (GetObjectForType ").Append(N(n.Churn[k, GotTicks] / d, 2)).Append(" ms)")
                 .Append(", view moved ").Append(N(n.Churn[k, RowsMoved] / d, 1)).Append(" rows ").Append(N(n.Churn[k, ColsMoved] / d, 1)).Append(" columns")
                 .Append(" | draw calls ").Append(KindCounter(n, k, DrawCalls, 1.0)).Append(", batches ").Append(KindCounter(n, k, Batches, 1.0))
                 .Append(", vertex upload ").Append(KindCounter(n, k, VbBytes, 1024.0)).Append(" KB, index upload ").Append(KindCounter(n, k, IbBytes, 1024.0)).Append(" KB");
                if (k != Still)
                    AppendAgainstStill(b, n, k);
                lines.Add(b.ToString());
            }
            return lines.ToArray();
        }

        private static string KindCounter(KindNumbers n, int k, int i, double unit)
        {
            return n.CounterAvailable[i] ? N(n.Counter[k, i] / n.Frames[k] / unit, 0) : "n/a";
        }

        /// <summary>
        /// The comparison against the still frames at the same zoom: all of this map so far (BaseFrames), because the
        /// player's test spends whole reports standing or scrolling.
        /// </summary>
        private static void AppendAgainstStill(StringBuilder b, KindNumbers n, int k)
        {
            if (!SameZoom(n.ZoomMin[k], n.ZoomMax[k]))
            {
                b.Append(" | against still frames: n/a (not all at one zoom)");
                return;
            }
            int s = n.BaseFrames[k];
            if (n.Frames[k] < MinCompareFrames || s < MinCompareFrames)
            {
                b.Append(" | against still frames: n/a (needs ").Append(MinCompareFrames).Append("+ frames of each at zoom ")
                 .Append(Z(n.ZoomMin[k])).Append(", still so far ").Append(s).Append(')');
                return;
            }
            double extra = n.FrameMs[k] / n.Frames[k] - n.BaseFrameMs[k] / s;
            b.Append(" | against ").Append(s).Append(" still frames at zoom ").Append(Z(n.ZoomMin[k])).Append(" on this map: ")
             .Append(extra >= 0 ? "+" : "").Append(N(extra, 1)).Append(" ms per frame");
            if (k != ScrollVertical)
                return;
            double rows = n.Churn[k, RowOn] / n.Frames[k] - n.BaseRowOn[k] / s;
            if (rows < 0.5)
                b.Append(", too few rows made visible to divide");
            else
                b.Append(" / ").Append(N(rows, 1)).Append(" more rows made visible = ").Append(N(extra / rows, 2)).Append(" ms per row");
        }
    }
}

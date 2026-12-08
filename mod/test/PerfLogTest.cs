using System;
using BigMapMod;

/// <summary>
/// The report text of PerfLog from fixed sums (PerfLog.cs is compiled with PERFLOG_TEST: only its game-free report
/// part). Checks every line against the expected text, the line length limit, the "n/a" of counters this player
/// does not have, and the comparison against still frames (milliseconds per row made visible).
/// "PatcherTest perflog" prints the lines and the result; "PatcherTest perflog print" only prints them.
/// </summary>
public static class PerfLogTest
{
    public static int Run(bool printOnly)
    {
        int bad = 0;
        string[] a = Lines(RowsCase());
        string[] b = Lines(StandingCase());
        Console.WriteLine("---- case 1: rows switched on are the cost");
        foreach (string l in a)
            Console.WriteLine(l);
        Console.WriteLine("---- case 2: the standing picture is the cost");
        foreach (string l in b)
            Console.WriteLine(l);
        if (printOnly)
            return 0;
        bad += Expect(a, ExpectedRows, "case 1");
        bad += Expect(b, ExpectedStanding, "case 2");
        foreach (string[] set in new[] { a, b })
        {
            foreach (string l in set)
            {
                if (l.Length > PerfLog.MaxLine)
                {
                    Console.WriteLine("too long (" + l.Length + "): " + l.Substring(0, 60) + "...");
                    bad++;
                }
            }
        }
        // no frames at all in a kind, and a kind with frames at two zooms: no division, no comparison
        PerfLog.KindNumbers k = new PerfLog.KindNumbers();
        k.Frames[PerfLog.Still] = 50;
        k.FrameMs[PerfLog.Still] = 1000;
        k.ZoomMin[PerfLog.Still] = k.ZoomMax[PerfLog.Still] = 0.5f;
        k.Frames[PerfLog.Zoom] = 20;
        k.FrameMs[PerfLog.Zoom] = 800;
        k.ZoomMin[PerfLog.Zoom] = 0.25f;
        k.ZoomMax[PerfLog.Zoom] = 0.5f;
        string[] z = PerfLog.FormatKinds(k);
        bad += Check(z.Length == 6, "kinds without frames give one line each (" + z.Length + " lines)");
        bad += Check(z[2] == "perf: camera scroll vertical: 0 frames", "empty kind line: " + z[2]);
        bad += Check(z[5].EndsWith(" | against still frames: n/a (not all at one zoom)", StringComparison.Ordinal), "two zooms: " + z[5]);
        bad += Check(z[1].IndexOf("draw calls n/a", StringComparison.Ordinal) >= 0, "counter not in this player: n/a");
        Console.WriteLine("perflog: " + (bad == 0 ? "ok" : bad + " WRONG"));
        return bad;
    }

    private static string[] Lines(Tuple<PerfLog.Numbers, PerfLog.KindNumbers> c)
    {
        string[] one = PerfLog.Format(c.Item1), two = PerfLog.FormatKinds(c.Item2);
        string[] all = new string[one.Length + two.Length];
        one.CopyTo(all, 0);
        two.CopyTo(all, one.Length);
        return all;
    }

    private static int Check(bool ok, string what)
    {
        if (!ok)
            Console.WriteLine("WRONG: " + what);
        return ok ? 0 : 1;
    }

    private static int Expect(string[] got, string[] want, string name)
    {
        int bad = 0;
        if (got.Length != want.Length)
        {
            Console.WriteLine(name + ": " + got.Length + " lines, expected " + want.Length);
            return 1;
        }
        for (int i = 0; i < got.Length; i++)
        {
            if (got[i] != want[i])
            {
                Console.WriteLine(name + " line " + i + " differs:\n  got  " + got[i] + "\n  want " + want[i]);
                bad++;
            }
        }
        return bad;
    }

    /// <summary>The settings and engine numbers both cases share (a 1200 map at 4K, zoom 0.25).</summary>
    private static PerfLog.Numbers Common(double seconds, int frames, double frameSum)
    {
        PerfLog.Numbers n = new PerfLog.Numbers();
        n.Seconds = seconds;
        n.Frames = frames;
        n.FrameMs = frameSum / frames;
        n.TicksPerSec = 30.0;
        n.AskedPerSec = 90;
        n.TickMs = 25.4;
        n.TickWorstMs = 41.0;
        n.Busy = 76.2;
        n.Pictures = 30;
        n.PictureLess = 120;
        n.Every = 5;
        n.DrawMs = 31.5f;
        n.PlainMs = 24.0f;
        n.MaxTicksPerPicture = 5;
        n.SkipActive = n.FastHash = n.LimitBacklog = n.RowsOn = n.PaintOn = n.RowChunks = n.LazyScan = n.LazyFilter = true;
        n.Backlog = 2;
        n.BacklogChange = 0;
        n.ScreenW = 3840;
        n.ScreenH = 2160;
        n.Zoom = 0.25f;
        n.TilesWide = 1200;
        n.TilesHigh = 540;
        n.MapSize = 1200;
        n.Rows = 1200;
        n.Engine = 1200;
        n.Window = "0..927";
        n.OwnMs = 0.004;
        for (int i = 0; i < PerfLog.Recorders; i++)
        {
            n.CounterAvailable[i] = i != PerfLog.TargetChanges;     // one counter this player does not have
            n.Counters[i] = -1;
        }
        n.MemoryMb[0] = 812;
        n.MemoryMb[1] = 1024;
        n.MemoryMb[2] = 6150;
        n.MemoryMb[3] = -1;
        return n;
    }

    private static void Kind(PerfLog.KindNumbers k, int kind, int frames, double frameMs, double worst, int gc, float zoom,
                             double[] phasesPerFrame, double[] methodsPerFrame, double[] churnPerFrame, double drawCalls, double vbKb)
    {
        k.Frames[kind] = frames;
        k.FrameMs[kind] = frameMs * frames;
        k.WorstMs[kind] = worst;
        k.Gc[kind] = gc;
        k.ZoomMin[kind] = k.ZoomMax[kind] = zoom;
        for (int p = 0; p < PerfLog.Phases; p++)
            k.PhaseMs[kind, p] = phasesPerFrame[p] * frames;
        int[] sections = { 0, 1, 5, 6, 8 };
        for (int j = 0; j < sections.Length; j++)
            k.SectionMs[kind, sections[j]] = methodsPerFrame[j] * frames;
        for (int c = 0; c < PerfLog.Churns; c++)
            k.Churn[kind, c] = churnPerFrame[c] * frames;
        k.Counter[kind, PerfLog.DrawCalls] = drawCalls * frames;
        k.Counter[kind, PerfLog.Batches] = drawCalls * frames;
        k.Counter[kind, PerfLog.VbBytes] = vbKb * 1024 * frames;
        k.Counter[kind, PerfLog.IbBytes] = vbKb * 256 * frames;
    }

    /// <summary>
    /// Case 1: standing 50 ms, vertical scrolling 100 ms with 25 rows made visible per frame, the extra time in the
    /// render phase and the vertex upload: 2 ms per row. Sideways scrolling is as fast as standing.
    /// </summary>
    private static Tuple<PerfLog.Numbers, PerfLog.KindNumbers> RowsCase()
    {
        // 5 s: 50 still frames (2.5 s), 20 vertical (2.0 s), 10 sideways (0.5 s)
        PerfLog.Numbers n = Common(5.0, 80, 50 * 50 + 20 * 100 + 10 * 51);
        n.WorstMs = 160.2;
        n.Gc = 1;
        double[] split = { 6.0, 0.0, 9.5, 0.3, 46.9, 0.9, 1.0 };
        for (int p = 0; p < PerfLog.Phases; p++)
        {
            n.PhaseMs[p] = split[p];
            n.WorstPhaseMs[p] = split[p] * 2;
        }
        for (int i = 0; i < PerfLog.Sections; i++)
        {
            n.SectionMs[i] = 0.1 * (i + 1);
            n.SectionWorstMs[i] = 0.5 * (i + 1);
            n.WorstFrameSectionMs[i] = i == 1 ? 6.0 : 0.0;
        }
        n.BuffersPerFrame = 0.4;
        n.Counters[PerfLog.DrawCalls] = n.Counters[PerfLog.Batches] = 1150;
        n.Counters[PerfLog.SetPass] = 12;
        n.Counters[PerfLog.Vertices] = 2400000;
        n.Counters[PerfLog.Triangles] = 1200000;
        n.Counters[PerfLog.Buffers] = 3100;
        n.Counters[PerfLog.VbUploads] = 9;
        n.Counters[PerfLog.VbBytes] = 1500 * 1024;
        n.Counters[PerfLog.IbUploads] = 9;
        n.Counters[PerfLog.IbBytes] = 375 * 1024;
        n.RowsShown = 640;
        n.RowsActive = 640;
        n.RowsForcedOff = 0;
        n.RowsDrawn = 640;

        PerfLog.KindNumbers k = new PerfLog.KindNumbers();
        Kind(k, PerfLog.Still, 50, 50.0, 55.1, 0, 0.25f, new[] { 5.0, 0.0, 8.0, 0.3, 35.0, 0.8, 0.9 },
             new[] { 6.0, 4.0, 0.02, 0.0, 0.05 }, new double[PerfLog.Churns], 1150, 0);
        Kind(k, PerfLog.ScrollVertical, 20, 100.0, 160.2, 1, 0.25f, new[] { 8.0, 0.0, 12.0, 0.3, 77.5, 1.0, 1.2 },
             new[] { 9.0, 6.5, 0.4, 1.1, 0.06 }, new[] { 25.1, 25.0, 701, 699, 60.2, 59.8, 1.2, 25.1, 0.0 }, 1150, 3800);
        Kind(k, PerfLog.ScrollSideways, 10, 51.0, 56.0, 0, 0.25f, new[] { 5.0, 0.0, 9.0, 0.3, 35.5, 0.8, 0.4 },
             new[] { 6.9, 4.2, 0.03, 0.6, 0.05 }, new[] { 0.6, 0.6, 344, 344, 1.0, 1.0, 0.03, 0.0, 6.2 }, 1150, 40);
        Baseline(k);
        for (int i = 0; i < PerfLog.Recorders; i++)
            k.CounterAvailable[i] = n.CounterAvailable[i];
        return Tuple.Create(n, k);
    }

    /// <summary>The map's still frames so far are this report's (the moving kinds at the still zoom compare with them).</summary>
    private static void Baseline(PerfLog.KindNumbers k)
    {
        for (int kind = 0; kind < PerfLog.Kinds; kind++)
        {
            if (k.Frames[kind] == 0 || k.ZoomMin[kind] != k.ZoomMin[PerfLog.Still])
                continue;
            k.BaseFrames[kind] = k.Frames[PerfLog.Still];
            k.BaseFrameMs[kind] = k.FrameMs[PerfLog.Still];
            k.BaseRowOn[kind] = k.Churn[PerfLog.Still, PerfLog.RowOn];
        }
    }

    /// <summary>
    /// Case 2: the far-zoom picture is slow standing still (90 ms) and moving adds little; the row fix is in
    /// (rows hidden by forceRenderingOff). A wheel zoom gives a long worst frame and a garbage collection.
    /// </summary>
    private static Tuple<PerfLog.Numbers, PerfLog.KindNumbers> StandingCase()
    {
        // 5 s: 30 still frames (2.7 s), 20 vertical (2.0 s), 3 zoom (0.35 s)
        PerfLog.Numbers n = Common(5.0, 53, 30 * 90 + 20 * 96 + 3 * 116.7);
        n.WorstMs = 210.0;
        n.Gc = 2;
        double[] split = { 30.5, 0.0, 18.0, 0.4, 41.0, 1.0, 3.5 };
        for (int p = 0; p < PerfLog.Phases; p++)
        {
            n.PhaseMs[p] = split[p];
            n.WorstPhaseMs[p] = split[p] * 2;
        }
        for (int i = 0; i < PerfLog.Sections; i++)
        {
            n.SectionMs[i] = 0.2 * (i + 1);
            n.SectionWorstMs[i] = 1.0 * (i + 1);
            n.WorstFrameSectionMs[i] = i == 6 ? 12.0 : 0.0;
        }
        n.BuffersPerFrame = 0.6;
        n.NoBuffer = 3;
        n.Counters[PerfLog.DrawCalls] = n.Counters[PerfLog.Batches] = 2300;
        n.Counters[PerfLog.SetPass] = 14;
        n.RowsShown = 640;
        n.RowsActive = 1200;
        n.RowsForcedOff = 560;
        n.RowsDrawn = 640;
        n.Zoom = 0.125f;

        PerfLog.KindNumbers k = new PerfLog.KindNumbers();
        Kind(k, PerfLog.Still, 30, 90.0, 99.0, 0, 0.125f, new[] { 30.0, 0.0, 18.0, 0.4, 37.6, 1.0, 3.0 },
             new[] { 16.0, 12.0, 0.02, 0.0, 0.05 }, new double[PerfLog.Churns], 2300, 0);
        Kind(k, PerfLog.ScrollVertical, 20, 96.0, 120.0, 0, 0.125f, new[] { 31.0, 0.0, 21.0, 0.4, 39.6, 1.0, 3.0 },
             new[] { 19.0, 13.5, 0.05, 0.3, 0.06 }, new[] { 30.2, 30.0, 1931, 1931, 0.0, 0.0, 0.0, 30.1, 0.0 }, 2300, 0);
        Kind(k, PerfLog.Zoom, 3, 116.7, 210.0, 2, 0.125f, new[] { 32.0, 0.0, 30.0, 0.4, 50.3, 1.0, 3.0 },
             new[] { 28.0, 24.0, 1.2, 9.0, 0.1 }, new[] { 180.0, 0.0, 6908, 0, 520.0, 0.0, 9.5, 180.0, 59.0 }, 2300, 120);
        k.ZoomMin[PerfLog.Zoom] = 0.125f;               // the smooth zoom passes through the values between
        k.ZoomMax[PerfLog.Zoom] = 0.25f;
        Baseline(k);
        for (int i = 0; i < PerfLog.Recorders; i++)
            k.CounterAvailable[i] = n.CounterAvailable[i];
        return Tuple.Create(n, k);
    }

    // The expected lines, checked by hand against the numbers above (see work/zoom/fx_perflog/NOTES.md).
    private static readonly string[] ExpectedRows =
    {
        "perf: 5.0 s: 16.0 frames/s, frame avg 62.6 ms, worst 160.2 ms, garbage collections 1 | frame split, avg ms: wait 6.0 fixed 0.0 update 9.5 late 0.3 render 46.9 present 0.9 other 1.0",
        "perf: worst frame 160.2 ms, split: wait 12.0 fixed 0.0 update 19.0 late 0.6 render 93.8 present 1.8 other 2.0 | game methods in it, ms: processTestMap 6.0",
        "perf: game methods, ms per frame avg/worst: Director.Update 0.10/0.5, processTestMap 0.20/1.0, setGameState 0.30/1.5, SetCameraFromGameState 0.40/2.0, experimentalRowManager 0.50/2.5, TilemapManager.filterRows 0.60/3.0, ObjectPool.filterRows 0.70/3.5, ApplyRadarMap 0.80/4.0, endTileRefresh 0.90/4.5, GameMap.Update 1.00/5.0 | engine buffers processed 0.40 per frame (one per tick)",
        "perf: engine 30.0 ticks/s (game asks 90/s), tick avg 25.4 ms, worst 41.0 ms, simulation thread busy 76% | pictures 6.0/s, ticks without picture 24.0/s, now one picture every 5 ticks, tick with picture 31.5 ms, without 24.0 ms | backlog 2 ticks (+0), ticks lost for want of a free buffer 0",
        "perf: rendering per frame: draw calls 1150, batches 1150, SetPass calls 12 | screen 3840x2160, zoom 0.25, tiles on screen 1200x540 | row tilemaps: the game shows 640 of 1200, GameObjects active 640, hidden by forceRenderingOff 0, drawn by Unity 640 | engine draws rows 0..927",
        "perf: map 1200x1200 on the engine for 1200 | DrawOnlyVisibleRows on, FastEditorPainting on, picture skip active, up to 5 ticks per picture, FastHash on, LimitBacklog on, tile chunks per row 1, lazy tile scan on, lazy object filter on | PerfLog itself 0.004 ms/frame",
        "perf: more render counters per frame: vertices 2400000, triangles 1200000, render target changes n/a, used buffers 3100, vertex buffer uploads 9 (1500 KB), index buffer uploads 9 (375 KB) | memory MB now: managed heap used 812, managed heap reserved 1024, process 6150, Unity total n/a",
        "perf: camera still: 50 frames, zoom 0.25, frame avg 50.0 ms, worst 55.1 ms, garbage collections 0 | avg ms: wait 5.0 fixed 0.0 update 8.0 late 0.3 render 35.0 present 0.8 other 0.9 | game methods ms/frame: Director.Update 6.00, processTestMap 4.00, TilemapManager.filterRows 0.02, ObjectPool.filterRows 0.00, endTileRefresh 0.05",
        "perf: camera still, per frame: rows made visible/hidden 0.0/0.0, object containers on/off 0/0, sprites from/to pool 0.0/0.0 (GetObjectForType 0.00 ms), view moved 0.0 rows 0.0 columns | draw calls 1150, batches 1150, vertex upload 0 KB, index upload 0 KB",
        "perf: camera scroll vertical: 20 frames, zoom 0.25, frame avg 100.0 ms, worst 160.2 ms, garbage collections 1 | avg ms: wait 8.0 fixed 0.0 update 12.0 late 0.3 render 77.5 present 1.0 other 1.2 | game methods ms/frame: Director.Update 9.00, processTestMap 6.50, TilemapManager.filterRows 0.40, ObjectPool.filterRows 1.10, endTileRefresh 0.06",
        "perf: camera scroll vertical, per frame: rows made visible/hidden 25.1/25.0, object containers on/off 701/699, sprites from/to pool 60.2/59.8 (GetObjectForType 1.20 ms), view moved 25.1 rows 0.0 columns | draw calls 1150, batches 1150, vertex upload 3800 KB, index upload 950 KB | against 50 still frames at zoom 0.25 on this map: +50.0 ms per frame / 25.1 more rows made visible = 1.99 ms per row",
        "perf: camera scroll sideways: 10 frames, zoom 0.25, frame avg 51.0 ms, worst 56.0 ms, garbage collections 0 | avg ms: wait 5.0 fixed 0.0 update 9.0 late 0.3 render 35.5 present 0.8 other 0.4 | game methods ms/frame: Director.Update 6.90, processTestMap 4.20, TilemapManager.filterRows 0.03, ObjectPool.filterRows 0.60, endTileRefresh 0.05",
        "perf: camera scroll sideways, per frame: rows made visible/hidden 0.6/0.6, object containers on/off 344/344, sprites from/to pool 1.0/1.0 (GetObjectForType 0.03 ms), view moved 0.0 rows 6.2 columns | draw calls 1150, batches 1150, vertex upload 40 KB, index upload 10 KB | against 50 still frames at zoom 0.25 on this map: +1.0 ms per frame",
        "perf: camera zoom: 0 frames",
    };

    private static readonly string[] ExpectedStanding =
    {
        "perf: 5.0 s: 10.6 frames/s, frame avg 93.8 ms, worst 210.0 ms, garbage collections 2 | frame split, avg ms: wait 30.5 fixed 0.0 update 18.0 late 0.4 render 41.0 present 1.0 other 3.5",
        "perf: worst frame 210.0 ms, split: wait 61.0 fixed 0.0 update 36.0 late 0.8 render 82.0 present 2.0 other 7.0 | game methods in it, ms: ObjectPool.filterRows 12.0",
        "perf: game methods, ms per frame avg/worst: Director.Update 0.20/1.0, processTestMap 0.40/2.0, setGameState 0.60/3.0, SetCameraFromGameState 0.80/4.0, experimentalRowManager 1.00/5.0, TilemapManager.filterRows 1.20/6.0, ObjectPool.filterRows 1.40/7.0, ApplyRadarMap 1.60/8.0, endTileRefresh 1.80/9.0, GameMap.Update 2.00/10.0 | engine buffers processed 0.60 per frame (one per tick)",
        "perf: engine 30.0 ticks/s (game asks 90/s), tick avg 25.4 ms, worst 41.0 ms, simulation thread busy 76% | pictures 6.0/s, ticks without picture 24.0/s, now one picture every 5 ticks, tick with picture 31.5 ms, without 24.0 ms | backlog 2 ticks (+0), ticks lost for want of a free buffer 3",
        "perf: rendering per frame: draw calls 2300, batches 2300, SetPass calls 14 | screen 3840x2160, zoom 0.125, tiles on screen 1200x540 | row tilemaps: the game shows 640 of 1200, GameObjects active 1200, hidden by forceRenderingOff 560, drawn by Unity 640 | engine draws rows 0..927",
        "perf: map 1200x1200 on the engine for 1200 | DrawOnlyVisibleRows on, FastEditorPainting on, picture skip active, up to 5 ticks per picture, FastHash on, LimitBacklog on, tile chunks per row 1, lazy tile scan on, lazy object filter on | PerfLog itself 0.004 ms/frame",
        "perf: more render counters per frame: vertices n/a, triangles n/a, render target changes n/a, used buffers n/a, vertex buffer uploads n/a (n/a KB), index buffer uploads n/a (n/a KB) | memory MB now: managed heap used 812, managed heap reserved 1024, process 6150, Unity total n/a",
        "perf: camera still: 30 frames, zoom 0.125, frame avg 90.0 ms, worst 99.0 ms, garbage collections 0 | avg ms: wait 30.0 fixed 0.0 update 18.0 late 0.4 render 37.6 present 1.0 other 3.0 | game methods ms/frame: Director.Update 16.00, processTestMap 12.00, TilemapManager.filterRows 0.02, ObjectPool.filterRows 0.00, endTileRefresh 0.05",
        "perf: camera still, per frame: rows made visible/hidden 0.0/0.0, object containers on/off 0/0, sprites from/to pool 0.0/0.0 (GetObjectForType 0.00 ms), view moved 0.0 rows 0.0 columns | draw calls 2300, batches 2300, vertex upload 0 KB, index upload 0 KB",
        "perf: camera scroll vertical: 20 frames, zoom 0.125, frame avg 96.0 ms, worst 120.0 ms, garbage collections 0 | avg ms: wait 31.0 fixed 0.0 update 21.0 late 0.4 render 39.6 present 1.0 other 3.0 | game methods ms/frame: Director.Update 19.00, processTestMap 13.50, TilemapManager.filterRows 0.05, ObjectPool.filterRows 0.30, endTileRefresh 0.06",
        "perf: camera scroll vertical, per frame: rows made visible/hidden 30.2/30.0, object containers on/off 1931/1931, sprites from/to pool 0.0/0.0 (GetObjectForType 0.00 ms), view moved 30.1 rows 0.0 columns | draw calls 2300, batches 2300, vertex upload 0 KB, index upload 0 KB | against 30 still frames at zoom 0.125 on this map: +6.0 ms per frame / 30.2 more rows made visible = 0.20 ms per row",
        "perf: camera scroll sideways: 0 frames",
        "perf: camera zoom: 3 frames, zoom 0.125..0.25, frame avg 116.7 ms, worst 210.0 ms, garbage collections 2 | avg ms: wait 32.0 fixed 0.0 update 30.0 late 0.4 render 50.3 present 1.0 other 3.0 | game methods ms/frame: Director.Update 28.00, processTestMap 24.00, TilemapManager.filterRows 1.20, ObjectPool.filterRows 9.00, endTileRefresh 0.10",
        "perf: camera zoom, per frame: rows made visible/hidden 180.0/0.0, object containers on/off 6908/0, sprites from/to pool 520.0/0.0 (GetObjectForType 9.50 ms), view moved 180.0 rows 59.0 columns | draw calls 2300, batches 2300, vertex upload 120 KB, index upload 30 KB | against still frames: n/a (not all at one zoom)",
    };
}

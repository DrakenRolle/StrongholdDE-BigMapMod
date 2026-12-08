using System;
using System.Globalization;
using BigMapMod;

/// <summary>
/// Review checks of PerfLog's game-free parts with their own oracles (not frozen output):
///  - Boxes (the container churn computed from ObjectPool.filterRows' arguments) against a literal model of the game's
///    loop (ObjectPool.cs:301-332 with the mod's PoolChunks), over random view walks, wild arguments and map size changes;
///  - KindOf over simulated camera timelines in both script orders (the game switches rows in the same frame as the
///    camera move, or one frame later): a frame in which rows were switched must never count as "still";
///  - FormatKinds over random sums: the milliseconds per row recomputed from the inputs, the line length.
/// "PatcherTest perflogattack [seed]".
/// </summary>
public static class PerfLogAttack
{
    public static int Run(int seed)
    {
        Random rnd = new Random(seed);
        int bad = 0;
        bad += BoxesAgainstLoop(rnd);
        bad += KindsOverTimelines(rnd);
        bad += FormatOverRandomSums(rnd);
        Console.WriteLine("perflogattack (seed " + seed + "): " + (bad == 0 ? "ok" : bad + " WRONG"));
        return bad;
    }

    // ------------------------------------------------------------------ containers

    /// <summary>The game's loop, literally: rows 1..S, chunk j covers columns 20j..20j+19; counts the switches.</summary>
    private static void Loop(bool[] active, int size, int chunks, int top, int bottom, int left, int right, out long on, out long off)
    {
        on = off = 0;
        for (int i = 1; i < size + 1; i++)
        {
            for (int j = 0; j < chunks; j++)
            {
                int start = j * 20, end = (j + 1) * 20 - 1;
                bool want = !(i < top || i > bottom) && !(left > end || right < start);
                int n = i * chunks + j;
                if (active[n] != want)
                {
                    if (want) on++; else off++;
                    active[n] = want;
                }
            }
        }
    }

    private static int BoxesAgainstLoop(Random rnd)
    {
        int bad = 0, calls = 0, compared = 0;
        int[] sizes = { 160, 200, 400, 800, 1200 };
        PerfLog.Boxes model = new PerfLog.Boxes();
        int prevSize = 0;
        for (int run = 0; run < 12; run++)
        {
            int size = sizes[rnd.Next(sizes.Length)];
            while (run % 2 == 1 && size == prevSize)
                size = sizes[rnd.Next(sizes.Length)];       // without a Reset only the new size makes it start anew
            prevSize = size;
            int chunks = Math.Max(21, size / 20 + 1);           // Bridge.PoolChunks for the largest map
            if (rnd.Next(3) == 0)
                chunks = Math.Max(21, 1200 / 20 + 1);           // a 1200-sized pool on a smaller map
            bool[] active = new bool[(size + 1) * chunks];
            for (int i = 0; i < active.Length; i++)
                active[i] = true;                               // setupPoolRows: new containers are active
            if (run % 2 == 0)
                model.Reset();                                  // a map start; otherwise only the size tells
            int cy = rnd.Next(1, size), cx = rnd.Next(0, size), h = rnd.Next(5, size), w = rnd.Next(5, size);
            bool first = true;
            int n = 300 + rnd.Next(300);
            for (int c = 0; c < n; c++)
            {
                // mostly a view that walks, zooms and stands; sometimes arguments the game never sends
                int a = rnd.Next(20);
                if (a < 6) cy += rnd.Next(-40, 41);
                else if (a < 12) cx += rnd.Next(-60, 61);
                else if (a < 14) { h = Math.Max(1, h * (rnd.Next(2) == 0 ? 2 : 1) / (rnd.Next(2) == 0 ? 2 : 1)); w = h * 2; }
                int top = cy - h / 2, bottom = cy + h / 2 + 4 + rnd.Next(52), left = cx - w / 2, right = cx + w / 2;
                if (a == 19)
                {
                    top = rnd.Next(-50, size + 50);
                    bottom = rnd.Next(-50, size + 50);
                    left = rnd.Next(-2000, 3000);
                    right = rnd.Next(-2000, 3000);
                }
                long on, off, mOn, mOff;
                Loop(active, size, chunks, top, bottom, left, right, out on, out off);
                // a size change also starts anew, so a map start of the same size must Reset (run % 2 == 0)
                bool sizeChanged = first && run % 2 == 1;
                model.Filter(top, bottom, left, right, size, chunks, out mOn, out mOff);
                calls++;
                if (first)
                {
                    first = false;
                    if (run % 2 == 0 || sizeChanged)
                    {
                        if (mOn != 0 || mOff != 0)
                        {
                            Console.WriteLine("WRONG: boxes counted the first call after a map start (" + mOn + "/" + mOff + ")");
                            bad++;
                        }
                        continue;
                    }
                }
                compared++;
                if (on != mOn || off != mOff)
                {
                    if (bad < 5)
                        Console.WriteLine("WRONG: boxes " + mOn + "/" + mOff + ", game's loop " + on + "/" + off + " for (" + top + ", " +
                                          bottom + ", " + left + ", " + right + ") size " + size + " chunks " + chunks);
                    bad++;
                }
            }
        }
        Console.WriteLine("boxes: " + compared + " of " + calls + " calls compared with the game's loop, " + bad + " differ");
        return bad;
    }

    // ------------------------------------------------------------------ kinds

    /// <summary>The fx_perflog rule, kept here to show what the review changed.</summary>
    private static int OldKindOf(bool zoomChanged, bool yChanged, bool xChanged, bool topChanged)
    {
        return zoomChanged ? PerfLog.Zoom :
               yChanged || (topChanged && xChanged) ? PerfLog.ScrollVertical :
               xChanged ? PerfLog.ScrollSideways : PerfLog.Still;
    }

    private static int KindsOverTimelines(Random rnd)
    {
        int bad = 0, rowFrames = 0, oldStill = 0, frames = 0;
        for (int run = 0; run < 200; run++)
        {
            bool directorFirst = run % 2 == 0;      // the rows follow the camera one frame late
            double x = 0, y = 0, zoom = 0.25;
            int act = PerfLog.Still, left = 0, zoomLeft = 0;
            double zoomFrom = zoom, zoomTo = zoom;
            int prevKind = PerfLog.Still, lastTop = Top(y, zoom), lastBottom = Bottom(y, zoom);
            for (int f = 0; f < 400; f++)
            {
                if (left == 0)
                {
                    act = rnd.Next(4);
                    left = 1 + rnd.Next(12);
                    if (act == PerfLog.Zoom)
                    {
                        zoomFrom = zoom;
                        zoomTo = rnd.Next(2) == 0 ? Math.Max(0.125, zoom / 2) : Math.Min(1.0, zoom * 2);
                        zoomLeft = left = 2 + rnd.Next(3);
                    }
                }
                left--;
                double ox = x, oy = y, oz = zoom;
                double rowY = directorFirst ? y : 0, rowZoom = directorFirst ? zoom : 0;   // state the row manager sees
                if (act == PerfLog.ScrollVertical) y += (rnd.Next(2) == 0 ? -1 : 1) * (0.3 + rnd.NextDouble() * 3);
                if (act == PerfLog.ScrollSideways) x += 1 + rnd.NextDouble() * 3;
                if (act == PerfLog.Zoom && zoomLeft > 0)
                {
                    zoomLeft--;
                    zoom = zoomLeft == 0 ? zoomTo : zoomFrom + (zoomTo - zoomFrom) * (1 - zoomLeft / 4.0);
                }
                if (!directorFirst)
                {
                    rowY = y;
                    rowZoom = zoom;
                }
                int top = Top(rowY, rowZoom), bottom = Bottom(rowY, rowZoom);
                bool topMoved = top != lastTop, rows = topMoved || bottom != lastBottom;
                lastTop = top;
                lastBottom = bottom;
                bool zc = zoom != oz, yc = y != oy, xc = x != ox;
                int k = PerfLog.KindOf(zc, yc, xc, rows, prevKind);
                frames++;
                if (rows)
                {
                    rowFrames++;
                    if (k == PerfLog.Still || k == PerfLog.ScrollSideways)
                    {
                        if (bad < 5)
                            Console.WriteLine("WRONG: frame " + f + " switched rows but counts as " + PerfLog.KindNames[k]);
                        bad++;
                    }
                    if (OldKindOf(zc, yc, xc, topMoved) == PerfLog.Still)
                        oldStill++;
                }
                else if (!zc && !yc && !xc && k != PerfLog.Still)
                {
                    Console.WriteLine("WRONG: frame " + f + " changed nothing but counts as " + PerfLog.KindNames[k]);
                    bad++;
                }
                if (zc && k != PerfLog.Zoom) { Console.WriteLine("WRONG: zoom frame counts as " + PerfLog.KindNames[k]); bad++; }
                if (!zc && yc && k != PerfLog.ScrollVertical) { Console.WriteLine("WRONG: vertical frame counts as " + PerfLog.KindNames[k]); bad++; }
                if (!zc && !yc && xc && !rows && k != PerfLog.ScrollSideways) { Console.WriteLine("WRONG: sideways frame counts as " + PerfLog.KindNames[k]); bad++; }
                prevKind = k;
            }
        }
        Console.WriteLine("kinds: " + frames + " frames, " + rowFrames + " switched rows; the old rule counted " + oldStill +
                          " of these as still, the new one " + bad + " wrong");
        return bad;
    }

    // rows like experimentalRowManager: centre row minus/plus half the screen height in rows (2160/16 / zoom)
    private static int Top(double y, double zoom)
    {
        return Math.Max(1, (int)Math.Floor(600 - y) - (int)(135 / zoom) / 2 - 2);
    }

    private static int Bottom(double y, double zoom)
    {
        return Math.Min(1200, (int)Math.Floor(600 - y) + (int)(135 / zoom) / 2 + 4);
    }

    // ------------------------------------------------------------------ report text

    private static int FormatOverRandomSums(Random rnd)
    {
        int bad = 0, longest = 0, perRow = 0;
        float[] zooms = { 0.0625f, 0.125f, 0.25f, 0.5f, 1f, 1.5f, 2f };
        for (int run = 0; run < 3000; run++)
        {
            PerfLog.KindNumbers k = new PerfLog.KindNumbers();
            float zoom = zooms[rnd.Next(zooms.Length)];
            for (int kind = 0; kind < PerfLog.Kinds; kind++)
            {
                if (rnd.Next(5) == 0)
                    continue;
                int f = 1 + rnd.Next(run % 10 == 0 ? 9000 : 300);     // PerfLogSeconds 60 at 144 frames/s
                k.Frames[kind] = f;
                double ms = 2 + rnd.NextDouble() * (run % 7 == 0 ? 2000 : 150);
                k.FrameMs[kind] = ms * f;
                k.WorstMs[kind] = ms * (1 + rnd.NextDouble() * 20);
                k.Gc[kind] = rnd.Next(100);
                k.ZoomMin[kind] = k.ZoomMax[kind] = zoom;
                if (kind == PerfLog.Zoom || rnd.Next(10) == 0)
                    k.ZoomMax[kind] = zooms[rnd.Next(zooms.Length)];
                if (k.ZoomMax[kind] < k.ZoomMin[kind])
                {
                    float t = k.ZoomMin[kind];
                    k.ZoomMin[kind] = k.ZoomMax[kind];
                    k.ZoomMax[kind] = t;
                }
                for (int p = 0; p < PerfLog.Phases; p++)
                    k.PhaseMs[kind, p] = rnd.NextDouble() * ms * f;
                for (int i = 0; i < PerfLog.Sections; i++)
                    k.SectionMs[kind, i] = rnd.NextDouble() * ms * f;
                for (int i = 0; i < PerfLog.Recorders; i++)
                    k.Counter[kind, i] = rnd.NextDouble() * 5e7 * f;
                for (int i = 0; i < PerfLog.Churns; i++)
                    k.Churn[kind, i] = rnd.NextDouble() * (i == PerfLog.BoxOn || i == PerfLog.BoxOff ? 73200 : 1200) * f;
                k.BaseFrames[kind] = rnd.Next(4) == 0 ? rnd.Next(10) : rnd.Next(10, 20000);
                k.BaseFrameMs[kind] = k.BaseFrames[kind] * (2 + rnd.NextDouble() * 150);
                k.BaseRowOn[kind] = k.BaseFrames[kind] * rnd.NextDouble() * 3;
            }
            for (int i = 0; i < PerfLog.Recorders; i++)
                k.CounterAvailable[i] = rnd.Next(3) > 0;
            string[] lines = PerfLog.FormatKinds(k);
            if (lines.Length < PerfLog.Kinds)
            {
                Console.WriteLine("WRONG: " + lines.Length + " camera lines");
                bad++;
            }
            foreach (string l in lines)
            {
                longest = Math.Max(longest, l.Length);
                if (l.IndexOf("NaN", StringComparison.Ordinal) >= 0 || l.IndexOf("Infinity", StringComparison.Ordinal) >= 0 || l.IndexOf('∞') >= 0)
                {
                    Console.WriteLine("WRONG: not a number in " + l);
                    bad++;
                }
                int at = l.IndexOf(" more rows made visible = ", StringComparison.Ordinal);
                if (at < 0)
                    continue;
                // recompute from the inputs: (vertical avg - still avg) / (rows on per vertical frame - per still frame)
                int v = PerfLog.ScrollVertical;
                double extra = k.FrameMs[v] / k.Frames[v] - k.BaseFrameMs[v] / k.BaseFrames[v];
                double rows = k.Churn[v, PerfLog.RowOn] / k.Frames[v] - k.BaseRowOn[v] / k.BaseFrames[v];
                string tail = l.Substring(at + " more rows made visible = ".Length);
                double got = double.Parse(tail.Substring(0, tail.IndexOf(' ')), CultureInfo.InvariantCulture);
                perRow++;
                if (Math.Abs(got - extra / rows) > 0.0051 || k.Frames[v] < PerfLog.MinCompareFrames || k.BaseFrames[v] < PerfLog.MinCompareFrames)
                {
                    Console.WriteLine("WRONG: ms per row " + got + ", expected " + (extra / rows).ToString("F3", CultureInfo.InvariantCulture));
                    bad++;
                }
            }
        }
        // "about 400": a 60 s report at 144 frames/s and a 2 s frame average is the far end; it may pass 400 by a little
        if (longest > PerfLog.MaxLine + 40)
        {
            Console.WriteLine("WRONG: longest camera line " + longest + " characters");
            bad++;
        }
        Console.WriteLine("report text: 3000 random reports, " + perRow + " per-row numbers recomputed, longest camera line " + longest);
        return bad;
    }
}

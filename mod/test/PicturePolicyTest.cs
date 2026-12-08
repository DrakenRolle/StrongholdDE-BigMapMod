using System;
using BigMapMod;

/// <summary>Checks the rule of PictureSkip (PicturePolicy) without the game. Run() returns the number of failures.</summary>
public static class PicturePolicyTest
{
    private static int failures;

    private static void Check(bool ok, string what)
    {
        if (!ok)
        {
            failures++;
            Console.WriteLine("WRONG: " + what);
        }
    }

    public static int Run()
    {
        failures = 0;
        Table();
        Averages();
        for (int n = 1; n <= 8; n++)
            Steady(n);
        Hold();
        Adjusting();
        Backlog();
        Console.WriteLine("picture policy: " + (failures == 0 ? "ok" : failures + " failures"));
        return failures;
    }

    /// <summary>drawMs, drawSamples, plainMs, tickMs, maxTicks -> n</summary>
    private static void Table()
    {
        object[][] rows =
        {
            new object[] { 27.7f, 12, 1.0f, 1000f / 90, 8, 5 },     // user's map, whole map in view, speed 90
            new object[] { 23.0f, 12, 1.0f, 1000f / 90, 8, 5 },     // the same with the fast change check
            new object[] { 27.7f, 12, 1.0f, 25f, 8, 2 },            // speed 40
            new object[] { 27.7f, 12, 1.0f, 1000f / 90, 3, 3 },     // limited by MaxTicksPerPicture
            new object[] { 27.7f, 12, 1.0f, 1000f / 90, 1, 1 },     // feature off
            new object[] { 3.0f, 12, 0.9f, 1000f / 90, 8, 1 },      // zoomed in: nothing changes
            new object[] { 6.0f, 12, 0.9f, 1000f / 90, 8, 2 },      // just over the budget of 5.77 ms
            new object[] { 27.7f, 2, 1.0f, 1000f / 90, 8, 1 },      // too few measurements
            new object[] { 27.7f, 12, 1.0f, 0f, 8, 1 },             // game speed not known
            new object[] { 50f, 12, 10f, 1000f / 90, 8, 8 },        // even a tick without a picture is too slow
            new object[] { 27.7f, 12, 0f, 25f, 8, 2 },              // no tick without a picture measured yet
        };
        foreach (object[] r in rows)
        {
            int n = PicturePolicy.Every((float)r[0], (int)r[1], (float)r[2], (float)r[3], (int)r[4]);
            Check(n == (int)r[5], string.Format("Every({0}, {1}, {2}, {3:0.00}, {4}) = {5}, expected {6}", r[0], r[1], r[2], r[3], r[4], n, r[5]));
        }
        // What the rule promises: below the limit, the simulation thread is busy at most Load of the time.
        Random rnd = new Random(1);
        for (int i = 0; i < 10000; i++)
        {
            float draw = (float)(rnd.NextDouble() * 60), plain = (float)(rnd.NextDouble() * 3), tick = (float)(5 + rnd.NextDouble() * 95);
            int n = PicturePolicy.Every(draw, 12, plain, tick, 8);
            double busy = (draw + (n - 1) * plain) / n;
            bool budgetOk = PicturePolicy.Load * tick - plain >= 1.0;
            Check(n >= 1 && n <= 8, "n out of range: " + n);
            if (n < 8 && budgetOk)
                Check(busy <= PicturePolicy.Load * tick + 1e-3, string.Format("busy {0:0.00} ms of {1:0.00} (draw {2:0.00}, plain {3:0.00}, n {4})", busy, tick, draw, plain, n));
            // and it skips no more than that: one picture fewer than every n-1 ticks would already fit
            if (n > 1 && n < 8 && budgetOk)
                Check((n - 1) * (PicturePolicy.Load * tick - plain) < draw, string.Format("n = {0} is more than needed (draw {1:0.00}, plain {2:0.00}, tick {3:0.00})", n, draw, plain, tick));
        }
    }

    private static void Averages()
    {
        Check(PicturePolicy.Average(0f, 0, 27f) == 27f, "the first sample is the average");
        Check(PicturePolicy.Average(10f, 3, 12f) == 11f, "a new sample weighs half");
        Check(PicturePolicy.Average(10f, 3, 100f) == 25f, "a sample counts at most 4 times the average");
        Check(PicturePolicy.Average(0.5f, 3, 10f) == 2.25f, "... but at least 4 ms");
        Check(PicturePolicy.Average(20f, 3, 2f) == 11f, "a drop is not cut");
    }

    /// <summary>
    /// A tick costs draw or plain ms; the schedule finds n on its own. Over 1000 ticks after the hold the
    /// pictures come exactly every n ticks.
    /// </summary>
    private static void Steady(int expected)
    {
        const float tick = 1000f / 90, plain = 1f;
        // the draw cost that gives this n: the middle of its interval
        double budget = PicturePolicy.Load * tick - plain;
        float draw = (float)(budget * (expected - 0.5));
        PicturePolicy.Schedule s = new PicturePolicy.Schedule();
        s.Hold();
        for (int t = 0; t < PicturePolicy.HoldPictures; t++)
        {
            bool p = s.Decide(tick, 8, false);
            Check(p, "the hold makes a picture on every tick");
            s.Done(p, p ? draw : plain);
        }
        for (int t = 0; t < 50; t++)       // the averages settle
        {
            bool p = s.Decide(tick, 8, false);
            s.Done(p, p ? draw : plain);
        }
        int pictures = 0, gap = 0, maxGap = 0;
        double busy = 0;
        for (int t = 0; t < 1000; t++)
        {
            bool p = s.Decide(tick, 8, false);
            Check(s.Every == expected, "n = " + s.Every + ", expected " + expected);
            busy += p ? draw : plain;
            s.Done(p, p ? draw : plain);
            gap++;
            if (p)
            {
                pictures++;
                maxGap = Math.Max(maxGap, gap);
                gap = 0;
            }
        }
        int want = 1000 / expected;
        Check(pictures == want || pictures == want + 1, "n = " + expected + ": " + pictures + " pictures in 1000 ticks, expected " + want);
        Check(maxGap == expected, "n = " + expected + ": longest time without a picture " + maxGap + " ticks");
        Check(busy / 1000 <= PicturePolicy.Load * tick, string.Format("n = {0}: busy {1:0.00} ms per tick", expected, busy / 1000));
        Console.WriteLine(string.Format("  n = {0}: {1} pictures in 1000 ticks, busy {2:0.00} of {3:0.00} ms per tick", expected, pictures, busy / 1000, tick));
    }

    private static PicturePolicy.Schedule Skipping(float draw, float plain, float tick)
    {
        PicturePolicy.Schedule s = new PicturePolicy.Schedule();
        for (int t = 0; t < 100; t++)
        {
            bool p = s.Decide(tick, 8, false);
            s.Done(p, p ? draw : plain);
        }
        return s;
    }

    private static void Hold()
    {
        const float tick = 1000f / 90, draw = 27.7f, plain = 1f;
        PicturePolicy.Schedule s = Skipping(draw, plain, tick);
        Check(s.Every == 5, "steady state n = " + s.Every);

        // a map start or a rotation: the next 12 pictures are made, then the skipping goes on
        s.Hold();
        for (int t = 0; t < PicturePolicy.HoldPictures; t++)
        {
            bool p = s.Decide(tick, 8, false);
            Check(p && s.Every == 1, "hold: tick " + t + " makes no picture");
            s.Done(p, draw);
        }
        bool after = s.Decide(tick, 8, false);
        Check(!after && s.Every == 5, "after the hold the skipping goes on");
        s.Done(after, plain);

        // the hold counts pictures the engine made, not ticks that were asked for one
        s.Hold();
        for (int t = 0; t < 20; t++)
        {
            Check(s.Decide(tick, 8, false), "hold: no picture asked for");
            s.Done(false, plain);
        }
        Check(s.Holding == PicturePolicy.HoldPictures, "hold counted ticks without a picture: " + s.Holding);

        // a hold asked for again in the middle starts over
        for (int t = 0; t < 5; t++)
            s.Done(s.Decide(tick, 8, false), draw);
        s.Hold();
        Check(s.Holding == PicturePolicy.HoldPictures, "hold does not start over");

        // the game needs every picture (multiplayer, rotation): n = 1 regardless of the costs
        s = Skipping(draw, plain, tick);
        for (int t = 0; t < 20; t++)
        {
            bool p = s.Decide(tick, 8, true);
            Check(p && s.Every == 1, "must draw: tick without a picture");
            s.Done(p, draw);
        }
    }

    /// <summary>Zooming in and out: n follows the cost of a picture within a few pictures.</summary>
    private static void Adjusting()
    {
        const float tick = 1000f / 90, plain = 1f;
        PicturePolicy.Schedule s = Skipping(27.7f, plain, tick);
        int ticks = 0;
        while (s.Every > 1 && ticks < 100)
        {
            bool p = s.Decide(tick, 8, false);
            s.Done(p, p ? 2f : plain);
            ticks++;
        }
        Console.WriteLine("  zoomed in: n = 1 after " + ticks + " ticks");
        Check(s.Every == 1 && ticks <= 15, "zoomed in, n = " + s.Every + " after " + ticks + " ticks");

        int pictures = 0;
        ticks = 0;
        while (s.Every < 5 && ticks < 200)
        {
            bool p = s.Decide(tick, 8, false);
            s.Done(p, p ? 27.7f : plain);
            if (p)
                pictures++;
            ticks++;
        }
        Console.WriteLine("  zoomed out: n = 5 after " + pictures + " pictures, " + ticks + " ticks");
        Check(s.Every == 5 && pictures <= 8, "zoomed out, n = " + s.Every + " after " + pictures + " pictures");

        // one very long tick (the editor works out the whole map) hardly changes n
        s = Skipping(27.7f, plain, tick);
        while (!s.Decide(tick, 8, false))
            s.Done(false, plain);
        s.Done(true, 400f);
        Check(s.Decide(tick, 8, false) == false && s.Every <= 8, "after a long tick");
        Check(s.DrawMs < 4 * 27.7f, "a long tick distorts the average: " + s.DrawMs);
    }

    private static void Backlog()
    {
        Check(PicturePolicy.BacklogCap(1f / 90) == 23, "cap at speed 90: " + PicturePolicy.BacklogCap(1f / 90));
        Check(PicturePolicy.BacklogCap(1f / 40) == 10, "cap at speed 40: " + PicturePolicy.BacklogCap(1f / 40));
        Check(PicturePolicy.BacklogCap(0.1f / 4) == 10, "cap at speed 10 (4 ticks per step): " + PicturePolicy.BacklogCap(0.1f / 4));
        Check(PicturePolicy.BacklogCap(0.1f) == 4, "the cap is at least 4: " + PicturePolicy.BacklogCap(0.1f));
        Check(PicturePolicy.BacklogCap(0f) == int.MaxValue, "no cap without a step");
    }
}

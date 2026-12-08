using System;
using System.Collections.Generic;
using BigMapMod;

// Review cases for the two view filters (TileScan.cs), written apart from ViewFilterTest with their own generators and a
// different oracle: not "the mod does what a model of the game does", but "after every call the result is what the
// call's arguments say it must be", worked out from the arguments alone.
//
// rowattack: RowKeeper. Besides scrolling and map starts: frames in which tilemapSize already has a new value but the
// rows are not built again yet, the game's own tile scan taking over for a frame (TileView.EndRefresh gives the rows
// back with Restore(null) and KeepRows stays off), failures in every native call including maxFrameAge, and a dirty-tile
// scan (DirtyRows) after every view that must never redraw a tile of a row the measure hides and must redraw exactly
// what the game's scan redraws.
//
// boxattack: ObjectFilter. Views near the chunk and map edges (negative, reversed, beyond the map), map sizes that
// change without a map start, objects in every chunk including the last one and in rows beyond the map, containers
// emptied completely, and a pool rebuilt.
internal static class ReviewAttackTest
{
    private const int MaxRows1 = 1201, GameAge = 16;

    // Negative controls (environment BIGMAP_TEST_MUTATE): noshow (forceRenderingOff is never cleared), noaddsync (no AddObj
    // postfix). Each must make its case fail.
    private static readonly string Mutate = Environment.GetEnvironmentVariable("BIGMAP_TEST_MUTATE") ?? "";

    // ---------------------------------------------------------------- rows

    private sealed class Row
    {
        public bool Active = true, Off;
        public int Age = GameAge;
        public bool Drawn { get { return Active && !Off; } }
    }

    private sealed class Tm : IRowObjects
    {
        public readonly bool Mod;
        public bool Keep;
        public Row[] Rows;
        public readonly Row Template = new Row();
        public readonly Stack<Row> Spares = new Stack<Row>();
        public readonly bool[] Visible = new bool[MaxRows1];
        public int S;
        public readonly RowKeeper Keeper = new RowKeeper();
        public Row[] Bound;
        public long Calls, Poison = -1;
        public int Failures, Refreshes, HiddenRefreshes;
        public readonly List<long> Log = new List<long>();

        public Tm(bool mod, bool keep) { Mod = mod; Keep = keep; }

        private void Hit()
        {
            if (Mod && ++Calls == Poison)
                throw new InvalidOperationException("injected");
        }

        public bool Active(int row) { Hit(); return Rows[row].Active; }
        public void SetActive(int row, bool on) { Hit(); Rows[row].Active = on; }
        public void ForceOff(int row, bool off)
        {
            Hit();
            if (!off && Mutate == "noshow")
                return;                                     // negative control: a hidden row is never shown again
            Rows[row].Off = off;
        }
        public int FrameAge(int row) { Hit(); return Rows[row].Age; }
        public void SetFrameAge(int row, int frames) { Hit(); Rows[row].Age = frames; }

        private void GiveBack()
        {
            long p = Poison;
            Poison = -1;                                    // Restore's own calls: failures there are counted separately
            Keeper.Restore(Visible);
            Poison = p;
            Bound = null;
        }

        public void Generate()
        {
            if (Mod && Keeper.Rows != null)
                GiveBack();                                 // BeforeReset
            int num = Rows != null ? Rows.Length : 0;
            if (num < S + 1)
            {
                Row[] a = new Row[S + 1];
                if (num > 0)
                    Array.Copy(Rows, a, num);
                else
                {
                    num = 1;
                    a[0] = Template;
                }
                for (int k = num; k < S + 1; k++)
                {
                    if (Spares.Count == 0)
                        a[k] = new Row { Active = Template.Active, Off = Template.Off, Age = Template.Age };
                    else
                    {
                        a[k] = Spares.Pop();
                        a[k].Active = true;
                    }
                }
                Rows = a;
            }
            else if (num > S + 1)
            {
                Row[] a = new Row[S + 1];
                Array.Copy(Rows, a, S + 1);
                for (int m = S + 1; m < num; m++)
                {
                    Rows[m].Active = false;
                    Spares.Push(Rows[m]);
                }
                Rows = a;
            }
            for (int n = 0; n < MaxRows1 && n < Rows.Length; n++)
                Visible[n] = Rows[n].Active;
            Template.Active = true;
        }

        /// <summary>TileView.BeforeRows (+ the game's method when it says so).</summary>
        public void Filter(int top, int bottom, List<bool> extra)
        {
            int last = Math.Min(S, Rows.Length - 1);
            if (Mod && Keep && S > 400 && last < Visible.Length)
            {
                try
                {
                    if (Keeper.Rows != null && Bound != Rows)
                        GiveBack();
                    if (Keeper.Rows == null)
                        Bound = Rows;
                    Keeper.Filter(this, last, top, bottom, extra, Visible);
                    return;
                }
                catch (InvalidOperationException)
                {
                    Keep = false;
                    Failures++;
                    Poison = -1;
                    Keeper.Restore(Visible);
                    Bound = null;
                }
            }
            else if (Mod && Keeper.Rows != null)
                GiveBack();
            Poison = -1;
            GameRowFilter.Run(this, last, top, bottom, extra, Visible);
        }

        /// <summary>TileView.EndRefresh when it leaves the scan to the game: rows back, KeepRows off.</summary>
        public void GameScanTakesOver()
        {
            if (Mod && Keeper.Rows != null)
            {
                Keep = false;
                Poison = -1;                                // a failing Restore leaves rows behind by design (logged)
                Keeper.Restore(null);
                Bound = null;
            }
        }

        public bool Shown(int row)
        {
            return Rows[row].Active && !(Mod && Keeper.Rows != null && Bound == Rows && Keeper.Hidden(row));
        }
    }

    /// <summary>A DirtyRows host on one of the worlds; logs every refresh as row * 2^20 + x * 2^10 + y.</summary>
    private sealed class ScanHost : IDirtyHost
    {
        public Tm W;
        public bool RowShown(int row) { return W.Shown(row); }
        public bool Refresh(int row, int x, int y)
        {
            W.Refreshes++;
            if (!W.Rows[row].Drawn)
                W.HiddenRefreshes++;                        // a tile of a row that does not draw changes
            W.Log.Add(((long)row << 20) | ((long)x << 10) | (uint)y);
            return true;
        }
    }

    /// <summary>The rows a call with these arguments must leave drawing, from the arguments alone.</summary>
    private static bool[] Wanted(int last, int top, int bottom, List<bool> extra)
    {
        bool[] w = new bool[last + 1];
        int n = last + 1;
        int below = Math.Max(1, Math.Min(top, n));          // rows 1..below-1 are above the view
        int end = Math.Max(below, Math.Min(bottom + 1, n)); // rows below..end-1 are the view
        for (int i = below; i < end; i++)
            w[i] = true;
        if (extra != null)
            for (int j = 0; j < extra.Count && end + j < n; j++)
                w[end + j] = extra[j];
        return w;
    }

    private static int Pick(Random rnd, params int[] v) { return v[rnd.Next(v.Length)]; }

    public static int RunRows(int steps, int seed)
    {
        Random rnd = new Random(seed);
        int[] sizes = { 200, 400, 401, 480, 800, 1199, 1200 };
        int bad = 0, sessions = 0, done = 0;
        long views = 0, held = 0, failures = 0, takeovers = 0, early = 0, refreshes = 0;
        while (done < steps)
        {
            sessions++;
            Tm g = new Tm(false, false), m = new Tm(true, true);
            ScanHost hg = new ScanHost { W = g }, hm = new ScanHost { W = m };
            DirtyRows dg = new DirtyRows(), dm = new DirtyRows();
            int s = sizes[rnd.Next(sizes.Length)];
            g.S = m.S = s;
            g.Generate();
            m.Generate();
            int[,] gridG = new int[MaxRows1 + 4, MaxRows1 + 4], gridM = new int[MaxRows1 + 4, MaxRows1 + 4];
            dg.Track(gridG);
            dm.Track(gridM);
            int center = rnd.Next(1, s + 1), span = rnd.Next(8, 1100);
            int len = rnd.Next(100, 2500);
            for (int k = 0; k < len && done < steps; k++, done++)
            {
                int e = rnd.Next(1000);
                string what;
                if (e < 6)
                {
                    s = sizes[rnd.Next(sizes.Length)];
                    g.S = m.S = s;
                    g.Generate();
                    m.Generate();
                    what = "map start " + s;
                }
                else if (e < 10)
                {
                    // tilemapSize is new, the rows are still the old ones (a frame between the two, if there ever is one)
                    s = sizes[rnd.Next(sizes.Length)];
                    g.S = m.S = s;
                    early++;
                    what = "size " + s + " before the rows are built";
                }
                else if (e < 11)
                {
                    m.GameScanTakesOver();
                    takeovers++;
                    what = "the game's tile scan";
                }
                else
                {
                    if (e < 14 && m.Keep)
                        m.Poison = m.Calls + rnd.Next(1, 3000);
                    int k2 = rnd.Next(10);
                    if (k2 < 6) center += rnd.Next(-30, 31);
                    else if (k2 < 8) span = Math.Max(1, span + rnd.Next(-200, 201));
                    else center = rnd.Next(-20, s + 40);
                    int top = k2 == 9 ? Pick(rnd, -5, 0, 1, 2, s - 1, s, s + 1, s + 60) : center - span / 2;
                    int bottom = k2 == 9 ? top + Pick(rnd, -3, -1, 0, 1, 52, s) : center + span / 2;
                    List<bool> extra = null;
                    if (rnd.Next(5) != 0)
                    {
                        extra = new List<bool>();
                        int n = Pick(rnd, 0, 1, 51, 52, rnd.Next(0, 60));
                        for (int j = 0; j < n; j++)
                            extra.Add(rnd.Next(3) == 0);
                    }
                    int fBefore = m.Failures;
                    g.Filter(top, bottom, extra);
                    m.Filter(top, bottom, extra);
                    failures += m.Failures - fBefore;
                    views++;
                    if (m.Keeper.Rows != null)
                        held++;
                    int last = Math.Min(s, g.Rows.Length - 1);
                    bool[] want = Wanted(last, top, bottom, extra);
                    for (int i = 1; i <= last && bad == 0; i++)
                    {
                        if (m.Rows[i].Drawn != want[i] || g.Rows[i].Drawn != want[i] || m.Visible[i] != want[i])
                        {
                            Console.WriteLine("MISMATCH session " + sessions + " step " + done + ": row " + i + " must draw " + want[i] +
                                              ", game " + g.Rows[i].Drawn + ", mod " + m.Rows[i].Drawn + " (visible " + m.Visible[i] + ")");
                            bad++;
                        }
                    }
                    // tiles change between views (the game marks them), then endTileRefresh's scan
                    int marks = rnd.Next(0, 40);
                    for (int j = 0; j < marks; j++)
                    {
                        int r = rnd.Next(0, s + 1), c = rnd.Next(0, s + 1), v = 1 + rnd.Next(1, 1000) + 1024 * rnd.Next(0, 1000);
                        gridG[r, c] = v;
                        gridM[r, c] = v;
                        dg.Mark(r, c);
                        dm.Mark(r, c);
                    }
                    if (g.Rows.Length > s)
                    {
                        int l = Math.Max(0, center - span), rr = Math.Min(s, center + span);
                        dg.Scan(s, l, rr, 1024, hg);
                        dm.Scan(s, l, rr, 1024, hm);
                    }
                    what = "view " + top + ".." + bottom + " extra " + (extra != null ? extra.Count : -1);
                }
                string p = Compare(g, m);
                if (p != null)
                {
                    Console.WriteLine("MISMATCH session " + sessions + " step " + done + " (" + what + ", size " + s + "): " + p);
                    bad++;
                }
                if (bad > 5)
                    return bad;
            }
            refreshes += m.Refreshes;
        }
        Console.WriteLine("rowattack: " + steps + " steps in " + sessions + " sessions, " + views + " views (" + held + " with rows hidden by the " +
                          "measure), " + early + " sizes changed before the rows, " + takeovers + " game scans taking over, " + failures +
                          " injected failures, " + refreshes + " tile refreshes; " + (bad == 0 ? "every view as its arguments say, the game's and " +
                          "the mod's refreshes identical, no tile of a hidden row redrawn" : bad + " MISMATCHES"));
        return bad;
    }

    private static string Compare(Tm g, Tm m)
    {
        if (g.Rows.Length != m.Rows.Length)
            return "rows " + g.Rows.Length + " / " + m.Rows.Length;
        for (int i = 0; i < g.Rows.Length; i++)
        {
            if (g.Rows[i].Drawn != m.Rows[i].Drawn)
                return "row " + i + " draws " + g.Rows[i].Drawn + " / " + m.Rows[i].Drawn;
            if (m.Rows[i].Off && m.Keeper.Rows == null)
                return "row " + i + " hidden although the measure holds no rows";
        }
        for (int i = 0; i < MaxRows1; i++)
            if (g.Visible[i] != m.Visible[i])
                return "visible[" + i + "] " + g.Visible[i] + " / " + m.Visible[i];
        if (m.HiddenRefreshes != 0 || g.HiddenRefreshes != 0)
            return "a tile of a row that does not draw was redrawn (game " + g.HiddenRefreshes + ", mod " + m.HiddenRefreshes + ")";
        if (g.Log.Count != m.Log.Count)
            return "refreshes " + g.Log.Count + " / " + m.Log.Count;
        for (int i = 0; i < g.Log.Count; i++)
            if (g.Log[i] != m.Log[i])
                return "refresh " + i + " differs";
        foreach (Row t in m.Spares)
            if (t.Off || t.Age != GameAge || t.Active)
                return "a spare row not in the game's form";
        if (m.Keeper.Rows == null)
            for (int i = 0; i < m.Rows.Length; i++)
                if (m.Rows[i].Age != GameAge)
                    return "row " + i + " keeps a raised maxFrameAge";
        return null;
    }

    // ---------------------------------------------------------------- containers

    private sealed class Box { public bool IsActive = true, Active = true; public int Children; }

    private sealed class Pool : IContainers
    {
        public readonly bool Mod;
        public Box[] B;
        public object Id = new object();
        public readonly int Chunks;
        public readonly ObjectFilter F = new ObjectFilter();
        public long Calls, Poison = -1;

        public Pool(bool mod, int chunks, int rows) { Mod = mod; Chunks = chunks; New(rows); }

        public void New(int rows)
        {
            B = new Box[rows * Chunks];
            for (int i = 0; i < B.Length; i++) B[i] = new Box();
            Id = new object();
        }

        private void Hit() { if (++Calls == Poison) throw new InvalidOperationException("injected"); }
        public int Count { get { return B.Length; } }
        public bool IsActive(int id) { return B[id].IsActive; }
        public void SetIsActive(int id, bool on) { Hit(); B[id].IsActive = on; }
        public bool SetIfFilled(int id, bool on) { Hit(); if (B[id].Children == 0) return false; B[id].Active = on; return true; }
        public void Sync(int id) { if (B[id].Active != B[id].IsActive) B[id].Active = B[id].IsActive; }

        public void Game(int size, int t, int b, int l, int r)
        {
            for (int i = 1; i < size + 1; i++)
                for (int k = 0; k < Chunks; k++)
                {
                    int id = i * Chunks + k;
                    bool on = i >= t && i <= b && !(l > k * 20 + 19 || r < k * 20);
                    if (B[id].IsActive != on) { B[id].IsActive = on; B[id].Active = on; }
                }
        }

        public void View(int size, int t, int b, int l, int r)
        {
            if (!Mod || !F.Before(Id, t, b, l, r, size, Chunks, this))
                Game(size, t, b, l, r);
            if (Mod) F.After(Id, t, b, l, r, size, Chunks);
        }

        public void Add(int id) { B[id].Children++; if (Mod && F.Desync && Mutate != "noaddsync") Sync(id); }
    }

    public static int RunBoxes(int steps, int seed)
    {
        Random rnd = new Random(seed);
        int[] sizes = { 200, 400, 401, 419, 420, 800, 1199, 1200 };
        const int maxSize = 1200, chunks = maxSize / 20 + 1, rows = maxSize + 5;
        int bad = 0, sessions = 0, done = 0;
        long views = 0, incViews = 0, failures = 0;
        while (done < steps)
        {
            sessions++;
            Pool g = new Pool(false, chunks, rows), m = new Pool(true, chunks, rows);
            m.F.Lazy = rnd.Next(2) == 0;
            m.F.Incremental = rnd.Next(6) != 0;
            List<int> objs = new List<int>();
            int s = sizes[rnd.Next(sizes.Length)];
            int len = rnd.Next(200, 3000);
            int ct = rnd.Next(1, s), cl = rnd.Next(1, s), h = rnd.Next(1, 600), w = rnd.Next(1, 300);
            for (int k = 0; k < len && done < steps; k++, done++)
            {
                int e = rnd.Next(1000);
                if (e < 8)
                    s = sizes[rnd.Next(sizes.Length)];      // no map start call on purpose
                else if (e < 10)
                {
                    g.New(rows);
                    m.New(rows);
                    m.Id = g.Id;
                    m.F.NewContainers();
                    objs.Clear();
                }
                else if (e < 12 && objs.Count > 0)
                {
                    foreach (int c in objs) { g.B[c].Children--; m.B[c].Children--; }
                    objs.Clear();                           // every container empty
                }
                int n = rnd.Next(0, 30);
                for (int j = 0; j < n; j++)
                {
                    if (rnd.Next(3) != 0 || objs.Count == 0)
                    {
                        int row = rnd.Next(10) == 0 ? rnd.Next(s + 1, rows) : rnd.Next(0, s + 1);
                        int c = row * chunks + (rnd.Next(4) == 0 ? chunks - 1 : rnd.Next(chunks));
                        g.Add(c); m.Add(c); objs.Add(c);
                    }
                    else
                    {
                        int i = rnd.Next(objs.Count);
                        g.B[objs[i]].Children--; m.B[objs[i]].Children--;
                        objs.RemoveAt(i);
                    }
                }
                if (e > 998 && m.F.Incremental)
                    m.Poison = m.Calls + rnd.Next(1, 200);
                int q = rnd.Next(10);
                if (q < 4) ct += rnd.Next(-15, 16);
                else if (q < 7) cl += rnd.Next(-15, 16);
                else if (q < 8) { h = Math.Max(0, h + rnd.Next(-100, 101)); w = Math.Max(0, w + rnd.Next(-50, 51)); }
                int t = ct - h / 2, b = ct + h / 2, l = cl - w / 2, r = cl + w / 2;
                if (q == 9)
                {
                    t = Pick(rnd, -30, 0, 1, 2, s - 1, s, s + 1, s + 50);
                    b = t + Pick(rnd, -2, -1, 0, 1, 53, s + 10);
                    l = Pick(rnd, -40, -21, -20, -19, -1, 0, 1, 19, 20, 21, 39, 40, s, chunks * 20 - 1, chunks * 20, 5000);
                    r = l + Pick(rnd, -25, -1, 0, 1, 19, 20, s);
                }
                bool inc = m.F.Incremental && s > 400;
                g.View(s, t, b, l, r);
                m.View(s, t, b, l, r);
                if (m.F.Failure != null) { failures++; m.F.Failure = null; m.Poison = -1; }
                views++;
                if (inc && m.F.Incremental) incViews++;
                for (int i = 0; i < rows && bad <= 5; i++)
                    for (int c = 0; c < chunks; c++)
                    {
                        int id = i * chunks + c;
                        Box a = g.B[id], x = m.B[id];
                        bool inMap = i >= 1 && i <= s;
                        bool want = i >= t && i <= b && !(l > c * 20 + 19 || r < c * 20);
                        string p = null;
                        if (inMap && x.IsActive != want) p = "isActive " + x.IsActive + ", the view says " + want;
                        else if (x.IsActive != a.IsActive) p = "isActive " + x.IsActive + " / game " + a.IsActive;
                        else if (x.Children > 0 && x.Active != x.IsActive) p = "GameObject " + x.Active + " with " + x.Children + " objects, isActive " + x.IsActive;
                        else if (!m.F.Desync && x.Active != x.IsActive) p = "GameObject " + x.Active + " without Desync";
                        if (p != null)
                        {
                            Console.WriteLine("MISMATCH session " + sessions + " step " + done + " size " + s + " view " + t + ".." + b + " x " + l + ".." + r +
                                              " (lazy " + m.F.Lazy + ", incremental " + m.F.Incremental + "): container row " + i + " chunk " + c + ": " + p);
                            bad++;
                        }
                    }
                if (bad > 5)
                    return bad;
            }
        }
        Console.WriteLine("boxattack: " + steps + " steps in " + sessions + " sessions, " + views + " views (" + incViews + " incremental), " + failures +
                          " injected failures; " + (bad == 0 ? "every container as the view says, objects' containers switched" : bad + " MISMATCHES"));
        return bad;
    }
}

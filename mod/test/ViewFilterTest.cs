using System;
using System.Collections.Generic;
using BigMapMod;

// Models of the two replacements of the view filters (TileScan.cs) against the game's loops.
//
// rowkeep: TilemapManager.filterRows. Two copies of the game run the same random sequence of views (scrolling, zoom
// steps, jumps, the lower map edge with tall walls as "extra rows", out-of-range arguments), map starts of the same and of
// other sizes (ResetTilemap with its spare tilemaps, big and normal maps), and failures. "Game" switches rows with
// SetActive; "Mod" does what TileView.BeforeRows / BeforeReset do (RowKeeper on big maps, the game's loop otherwise, a
// failure switches the measure off after Restore). After every step: the set of rows that draw (active, and
// forceRenderingOff off) is the same, rowTileMapsVisible is the same, the dirty-tile scan's RowShown is the same, the
// spare tilemaps are in the game's form, and on normal maps every row has the game's maxFrameAge again.
//
// boxes: ObjectPool.filterRows. "Game" runs the game's loop over all containers; "Mod" runs ObjectFilter (lazy and
// incremental as configured, the AddObj postfix, failures) with the game's loop where it says so. Between views objects
// arrive, leave and move (processTestMap), maps start (new size, sprites cleared), the pool is rebuilt. After every step:
// isActive is identical for every container, every container with children has the same GameObject state as in the game,
// and without Desync every container has.
internal static class ViewFilterTest
{
    private const int MaxStride = 1200, MaxRows1 = MaxStride + 1, GameAge = 16;

    // Negative controls (environment BIGMAP_TEST_MUTATE): noreset (no Restore before ResetTilemap), noactivate (a shown row
    // is not switched on), noaddsync (no AddObj postfix). Each must make its test fail.
    private static readonly string Mutate = Environment.GetEnvironmentVariable("BIGMAP_TEST_MUTATE") ?? "";
    private static readonly int[] Sizes = { 160, 200, 300, 400, 480, 800, 1200 };
    private static readonly float[] Zooms = { 0.125f, 0.175f, 0.25f, 0.35f, 0.5f, 0.7f, 1f, 1.5f, 2f };

    // ---------------------------------------------------------------- views as GameMap.experimentalRowManager makes them

    private sealed class View
    {
        public int Top, Bottom, BottomObj, Left, Right;
        public List<bool> Extra;
    }

    /// <summary>experimentalRowManager with a height model: tall things in random rows (more at the lower edge).</summary>
    private static View Make(Random rnd, int s, float zoom, int w, int h, int row, int column, int[] rowHeight)
    {
        View v = new View();
        int num = (int)((float)(w / 64) / zoom);
        int num2 = (int)((float)(h / 16) / zoom);
        int num3 = row - num2 / 2 - 2, num4 = row + num2 / 2 + 4, num5 = num4 + 51;
        if (num3 < 1) num3 = 1;
        if (num4 >= s) num4 = s;
        int num6 = column - num / 2 - 1, num7 = column + num / 2 + 1;
        if (num6 < 1) num6 = 1;
        if (num7 > s) num7 = s;
        List<bool> list = new List<bool>();
        int num8 = num4, num9 = 0, num10 = num4 + 1;
        while (num9 < 52 && num10 < s)
        {
            int num11 = rowHeight[num10];
            if (num11 > num9 * 8) { list.Add(true); num8 = num10; }
            else list.Add(false);
            num9++;
            num10++;
        }
        if (num8 + 10 < num5) num5 = num8 + 10;
        if (num5 >= s) num5 = s;
        v.Top = num3; v.Bottom = num4; v.BottomObj = num5; v.Left = num6; v.Right = num7; v.Extra = list;
        return v;
    }

    private static View Garbage(Random rnd, int s)
    {
        View v = new View();
        v.Top = rnd.Next(-50, s + 60);
        v.Bottom = v.Top + rnd.Next(-10, s + 60);
        v.BottomObj = v.Bottom + rnd.Next(-5, 70);
        v.Left = rnd.Next(-50, s + 40);
        v.Right = v.Left + rnd.Next(-10, s + 40);
        if (rnd.Next(4) == 0)
            v.Extra = null;
        else
        {
            v.Extra = new List<bool>();
            int n = rnd.Next(0, 70);
            for (int i = 0; i < n; i++)
                v.Extra.Add(rnd.Next(2) == 0);
        }
        return v;
    }

    /// <summary>A camera that scrolls, zooms in steps and jumps (radar clicks), as a sequence of views.</summary>
    private sealed class Camera
    {
        public int S, Row, Column, Zoom = 6, W = 3840, H = 2160;
        public int[] Heights;

        public void NewMap(Random rnd, int s)
        {
            S = s;
            Row = rnd.Next(1, s + 1);
            Column = rnd.Next(0, s / 2 + 1);
            Heights = new int[s + 2];
            for (int i = 0; i < Heights.Length; i++)
            {
                int r = rnd.Next(100);
                // walls and towers: some rows tall, more of them near the lower edge
                Heights[i] = r < 5 || (i > s - 80 && r < 30) ? rnd.Next(100, 420) : rnd.Next(0, 24);
            }
            if (rnd.Next(2) == 0) { W = 1920; H = 1080; } else { W = 3840; H = 2160; }
        }

        public View Next(Random rnd)
        {
            int k = rnd.Next(100);
            if (k < 50)
                Row += rnd.Next(-40, 41);                           // vertical scroll (frames at 10-60 fps)
            else if (k < 75)
                Column += rnd.Next(-12, 13);                        // sideways
            else if (k < 88)
                Zoom = Math.Max(0, Math.Min(Zooms.Length - 1, Zoom + (rnd.Next(2) == 0 ? -1 : 1)));
            else if (k < 95)
            {
                Row = rnd.Next(1, S + 1);                           // jump
                Column = rnd.Next(0, S / 2 + 1);
            }
            else
                Row = rnd.Next(2) == 0 ? S - rnd.Next(0, 30) : rnd.Next(1, 30);     // the map edges
            Row = Math.Max(1, Math.Min(S, Row));
            Column = Math.Max(0, Math.Min(S / 2 + 1, Column));
            return Make(rnd, S, Zooms[Zoom], W, H, Row, Column, Heights);
        }
    }

    // ---------------------------------------------------------------- rowkeep

    private sealed class Tm
    {
        public bool Active = true, ForceOff;
        public int FrameAge = GameAge;
        public bool Drawn { get { return Active && !ForceOff; } }
    }

    /// <summary>TilemapManager with its row tilemaps; Mod: with TileView's prefixes in front of filterRows / ResetTilemap.</summary>
    private sealed class RowWorld : IRowObjects
    {
        public readonly bool Mod;
        public bool Keep;
        public Tm[] Rows;
        public readonly Tm Template = new Tm();             // gameTileMap (row 0)
        public readonly Stack<Tm> Spares = new Stack<Tm>();
        public readonly bool[] Visible = new bool[MaxRows1];
        public int S;
        public readonly RowKeeper Keeper = new RowKeeper();
        public Tm[] Bound;                                  // TileView.gameRows.Tilemaps
        public long Poison = -1, Calls;                     // the native call that throws (Mod, inside RowKeeper.Filter only)
        private bool inFilter;
        public int Failures, NativeSwitches;

        public RowWorld(bool mod, bool keep) { Mod = mod; Keep = keep; }

        private void Native()
        {
            if (Mod && inFilter && ++Calls == Poison)
                throw new InvalidOperationException("injected failure");
        }

        public bool Active(int row) { return Rows[row].Active; }
        public void SetActive(int row, bool on)
        {
            Native();
            if (Mod && inFilter && on && Mutate == "noactivate")
                return;                                     // negative control: a shown row that the game had switched off stays off
            Rows[row].Active = on;
            NativeSwitches++;
            if (Mod) ModSetActive++;
        }
        public long ModSetActive;
        public void ForceOff(int row, bool off) { Native(); Rows[row].ForceOff = off; NativeSwitches++; }
        public int FrameAge(int row) { return Rows[row].FrameAge; }
        public void SetFrameAge(int row, int frames) { Rows[row].FrameAge = frames; }

        // GenerateTileMaps: ResetTilemap (with the prefix), tiles, row 0 switched on
        public void Generate(int s)
        {
            S = s;
            if (Mod && Keeper.Rows != null && Mutate != "noreset")
            {
                Keeper.Restore(Visible);                    // TileView.BeforeReset
                Bound = null;
            }
            ResetTilemap();
            Template.Active = true;
        }

        // TilemapManager.ResetTilemap as the game has it (401 -> MaxRows1)
        private void ResetTilemap()
        {
            int num = 0;
            if (Rows != null)
                num = Rows.Length;
            if (num < S + 1)
            {
                Tm[] array = new Tm[S + 1];
                if (num > 0)
                    for (int j = 0; j < num; j++) array[j] = Rows[j];
                else
                {
                    num = 1;
                    array[0] = Template;
                }
                for (int k = num; k < S + 1; k++)
                {
                    if (Spares.Count == 0)
                        array[k] = new Tm { Active = Template.Active, ForceOff = Template.ForceOff, FrameAge = Template.FrameAge };  // Instantiate(gameTileMap)
                    else
                    {
                        array[k] = Spares.Pop();
                        array[k].Active = true;
                    }
                }
                Rows = array;
            }
            else if (num > S + 1)
            {
                Tm[] array2 = new Tm[S + 1];
                for (int l = 0; l < S + 1; l++) array2[l] = Rows[l];
                for (int m = S + 1; m < num; m++)
                {
                    Rows[m].Active = false;
                    Spares.Push(Rows[m]);
                }
                Rows = array2;
            }
            for (int n = 0; n < MaxRows1 && n < Rows.Length; n++)
                Visible[n] = Rows[n].Active;
        }

        public void Filter(View v)
        {
            int last = Math.Min(S, Rows.Length - 1);
            if (!Mod || !Keep || S <= 400 || last >= Visible.Length)
            {
                if (Mod && Keeper.Rows != null)
                {
                    Keeper.Restore(Visible);
                    Bound = null;
                }
                GameRowFilter.Run(this, last, v.Top, v.Bottom, v.Extra, Visible);
                return;
            }
            try
            {
                if (Keeper.Rows != null && Bound != Rows)
                {
                    Keeper.Restore(Visible);
                    Bound = null;
                }
                if (Keeper.Rows == null)
                    Bound = Rows;
                inFilter = true;
                Keeper.Filter(this, last, v.Top, v.Bottom, v.Extra, Visible);
                inFilter = false;
            }
            catch (InvalidOperationException)
            {
                inFilter = false;
                Keep = false;
                Failures++;
                Poison = -1;
                Keeper.Restore(Visible);
                Bound = null;
                GameRowFilter.Run(this, last, v.Top, v.Bottom, v.Extra, Visible);
            }
        }

        /// <summary>TileView.Host.RowShown (Mod) / the game's activeSelf test in endTileRefresh.</summary>
        public bool RowShown(int row)
        {
            return Rows[row].Active && !(Mod && Keeper.Rows != null && Bound == Rows && Keeper.Hidden(row));
        }
    }

    private static string CompareRows(RowWorld g, RowWorld m)
    {
        if (g.Rows.Length != m.Rows.Length)
            return "row count " + g.Rows.Length + " / " + m.Rows.Length;
        for (int i = 0; i < g.Rows.Length; i++)
        {
            if (g.Rows[i].Drawn != m.Rows[i].Drawn)
                return "row " + i + " draws " + g.Rows[i].Drawn + " in the game, " + m.Rows[i].Drawn + " with the mod";
            if (g.Rows[i].ForceOff)
                return "the game's row " + i + " has forceRenderingOff";
        }
        for (int i = 0; i < MaxRows1; i++)
        {
            if (g.Visible[i] != m.Visible[i])
                return "rowTileMapsVisible[" + i + "] " + g.Visible[i] + " / " + m.Visible[i];
        }
        for (int i = 0; i <= g.S && i < g.Rows.Length; i++)
        {
            if (g.RowShown(i) != m.RowShown(i))
                return "RowShown(" + i + ") " + g.RowShown(i) + " / " + m.RowShown(i);
        }
        if (g.Spares.Count != m.Spares.Count)
            return "spares " + g.Spares.Count + " / " + m.Spares.Count;
        foreach (Tm t in m.Spares)
        {
            if (t.Active || t.ForceOff || t.FrameAge != GameAge)
                return "a spare tilemap is not in the game's form";
        }
        bool owned = m.Keeper.Rows != null;
        for (int i = 0; i < m.Rows.Length; i++)
        {
            Tm t = m.Rows[i];
            if (!owned && (t.ForceOff || t.FrameAge != GameAge))
                return "row " + i + " not in the game's form while the measure holds no rows";
            if (owned && i >= 1 && i <= Math.Min(m.S, m.Rows.Length - 1) && t.FrameAge != RowKeeper.KeptFrames)
                return "row " + i + " without the raised maxFrameAge";
        }
        if (m.S <= 400 && owned)
            return "the measure holds rows on a normal map";
        return null;
    }

    public static int RunRows(int steps, int seed)
    {
        Random rnd = new Random(seed);
        int sessions = 0, bad = 0;
        long views = 0, starts = 0, failures = 0, gameSwitches = 0, modSwitches = 0, modActivations = 0, bigViews = 0;
        int done = 0;
        while (done < steps)
        {
            sessions++;
            bool keep = rnd.Next(10) != 0;
            RowWorld g = new RowWorld(false, false), m = new RowWorld(true, keep);
            Camera cam = new Camera();
            int s = Sizes[rnd.Next(Sizes.Length)];
            g.Generate(s);
            m.Generate(s);
            cam.NewMap(rnd, s);
            starts++;
            int len = rnd.Next(200, 3000);
            for (int k = 0; k < len && done < steps; k++, done++)
            {
                int e = rnd.Next(1000);
                string what;
                if (e < 8)
                {
                    s = e < 3 ? g.S : Sizes[rnd.Next(Sizes.Length)];
                    g.Generate(s);
                    m.Generate(s);
                    cam.NewMap(rnd, s);
                    starts++;
                    what = "map start " + s;
                }
                else
                {
                    if (e == 9 && m.Keep && rnd.Next(4) == 0)
                        m.Poison = m.Calls + rnd.Next(1, 40);
                    View v = e < 60 ? Garbage(rnd, g.S) : cam.Next(rnd);
                    long gs = g.NativeSwitches, ms = m.NativeSwitches, ma = m.ModSetActive;
                    bool kept = m.Keep && g.S > 400;
                    g.Filter(v);
                    m.Filter(v);
                    views++;
                    if (kept && m.Keep)
                    {
                        bigViews++;
                        gameSwitches += g.NativeSwitches - gs;
                        modSwitches += m.NativeSwitches - ms;
                        modActivations += m.ModSetActive - ma;
                    }
                    what = "view " + v.Top + ".." + v.Bottom + " extra " + (v.Extra != null ? v.Extra.Count : -1);
                }
                string problem = CompareRows(g, m);
                if (problem != null)
                {
                    Console.WriteLine("MISMATCH session " + sessions + " step " + done + " (" + what + ", size " + g.S + ", keep " + m.Keep + "): " + problem);
                    if (++bad > 5)
                        return bad;
                }
            }
            failures += m.Failures;
        }
        Console.WriteLine("rowkeep: " + steps + " steps in " + sessions + " sessions: " + views + " views (" + bigViews + " on big maps with the measure on), " +
                          starts + " map starts, " + failures + " injected failures; in the views with the measure: game " + gameSwitches +
                          " SetActive, mod " + (modSwitches - modActivations) + " forceRenderingOff + " + modActivations + " SetActive(true) " +
                          "(rows the game had switched off); " +
                          (bad == 0 ? "drawn rows, rowTileMapsVisible, RowShown, spares: identical at every step" : bad + " MISMATCHES"));
        return bad;
    }

    // ---------------------------------------------------------------- boxes

    private sealed class Box
    {
        public bool IsActive = true, Active = true;
        public int Children;
    }

    private sealed class BoxWorld : IContainers
    {
        public readonly bool Mod;
        public Box[] Rows;
        public object Pool = new object();
        public int S, Chunks;
        public readonly ObjectFilter Filter = new ObjectFilter();
        public long Poison = -1, Calls, Native, Visits;

        public BoxWorld(bool mod, int chunks) { Mod = mod; Chunks = chunks; NewPool(); }

        public void NewPool()
        {
            Rows = new Box[(MaxStride + 5) * Chunks];
            for (int i = 0; i < Rows.Length; i++) Rows[i] = new Box();
        }

        private void Hit()
        {
            if (++Calls == Poison)
                throw new InvalidOperationException("injected failure");
        }

        public int Count { get { return Rows.Length; } }
        public bool IsActive(int id) { Visits++; return Rows[id].IsActive; }
        public void SetIsActive(int id, bool on) { Hit(); Rows[id].IsActive = on; }
        public bool SetIfFilled(int id, bool on)
        {
            Hit();
            if (Rows[id].Children == 0) return false;
            Rows[id].Active = on;
            Native++;
            return true;
        }
        public void Sync(int id)
        {
            Box b = Rows[id];
            if (b.Active != b.IsActive) { b.Active = b.IsActive; Native++; }
        }

        // ObjectPool.filterRows as the game has it (21 -> PoolChunks)
        public void GameLoop(int topRow, int bottowRow, int leftColumn, int rightColumn)
        {
            for (int i = 1; i < S + 1; i++)
            {
                if (i < topRow || i > bottowRow)
                {
                    for (int j = 0; j < Chunks; j++)
                        if (Rows[i * Chunks + j].IsActive) Set(i * Chunks + j, false);
                    continue;
                }
                for (int k = 0; k < Chunks; k++)
                {
                    int num = i * Chunks + k;
                    if (leftColumn > k * 20 + 20 - 1 || rightColumn < k * 20)
                    {
                        if (Rows[num].IsActive) Set(num, false);
                    }
                    else if (!Rows[num].IsActive)
                        Set(num, true);
                }
            }
        }

        private void Set(int id, bool on) { Rows[id].IsActive = on; Rows[id].Active = on; Native++; }   // PoolRow.SetActive

        public void View(int t, int b, int l, int r)
        {
            if (!Mod)
            {
                GameLoop(t, b, l, r);
                return;
            }
            if (!Filter.Before(Pool, t, b, l, r, S, Chunks, this))
                GameLoop(t, b, l, r);
            Filter.After(Pool, t, b, l, r, S, Chunks);
        }

        // PoolRow.AddObj with TileView's postfix
        public void Add(int id)
        {
            Rows[id].Children++;
            if (Mod && Filter.Desync && Mutate != "noaddsync")
                Sync(id);
        }
    }

    private static string CompareBoxes(BoxWorld g, BoxWorld m)
    {
        for (int id = 0; id < g.Rows.Length; id++)
        {
            Box a = g.Rows[id], b = m.Rows[id];
            if (a.IsActive != b.IsActive)
                return "container " + id + " isActive " + a.IsActive + " / " + b.IsActive;
            if (a.Active != a.IsActive)
                return "game container " + id + " out of step (model error)";
            if (b.Children > 0 && b.Active != a.Active)
                return "container " + id + " with " + b.Children + " objects: GameObject " + a.Active + " / " + b.Active;
            if (!m.Filter.Desync && b.Active != a.Active)
                return "container " + id + " (empty): GameObject " + a.Active + " / " + b.Active + " without Desync";
        }
        return null;
    }

    public static int RunBoxes(int steps, int seed)
    {
        Random rnd = new Random(seed);
        int chunks = MaxStride / 20 + 1;
        int sessions = 0, bad = 0, done = 0;
        long views = 0, bigViews = 0, failures = 0, gameNative = 0, modNative = 0, gameVisits = 0, modVisits = 0, objects = 0;
        while (done < steps)
        {
            sessions++;
            BoxWorld g = new BoxWorld(false, chunks), m = new BoxWorld(true, chunks);
            m.Filter.Lazy = rnd.Next(3) != 0;
            m.Filter.Incremental = rnd.Next(8) != 0;
            Camera cam = new Camera();
            List<int> objs = new List<int>();               // container of every object (the same in both worlds)
            int s = Sizes[rnd.Next(Sizes.Length)];
            g.S = m.S = s;
            cam.NewMap(rnd, s);
            m.Filter.MapStarting();
            int len = rnd.Next(300, 4000);
            for (int k = 0; k < len && done < steps; k++, done++)
            {
                int e = rnd.Next(1000);
                string what;
                if (e < 6)
                {
                    s = Sizes[rnd.Next(Sizes.Length)];
                    g.S = m.S = s;
                    cam.NewMap(rnd, s);
                    m.Filter.MapStarting();                 // Hooks.MapStarting -> TileView.MapStarting
                    if (rnd.Next(2) == 0)
                    {
                        foreach (int c in objs) { g.Rows[c].Children--; m.Rows[c].Children--; }   // clearSprites
                        objs.Clear();
                    }
                    what = "map start " + s;
                }
                else if (e < 7)
                {
                    g.NewPool();
                    m.NewPool();
                    m.Pool = g.Pool = new object();
                    m.Filter.NewContainers();               // setupPoolRows postfix
                    objs.Clear();
                    what = "new pool";
                }
                else
                {
                    // objects between two views: created, deleted, walking (processTestMap)
                    int n = rnd.Next(0, 25);
                    for (int j = 0; j < n; j++)
                    {
                        int op = rnd.Next(3);
                        if (objs.Count > 3200)
                            op = 1;                         // about as many objects as on the user's map
                        if (op == 0 || objs.Count == 0)
                        {
                            int c = rnd.Next(1, s + 5) * chunks + rnd.Next(0, Math.Min(chunks, s / 40 + 2));
                            g.Add(c);
                            m.Add(c);
                            objs.Add(c);
                            objects++;
                        }
                        else if (op == 1)
                        {
                            int i = rnd.Next(objs.Count);
                            g.Rows[objs[i]].Children--;
                            m.Rows[objs[i]].Children--;
                            objs.RemoveAt(i);
                        }
                        else
                        {
                            int i = rnd.Next(objs.Count), c0 = objs[i];
                            int c = Math.Max(chunks, Math.Min(g.Rows.Length - 1, c0 + (rnd.Next(2) == 0 ? rnd.Next(-1, 2) : chunks * rnd.Next(-1, 2))));
                            if (c == c0) continue;
                            g.Rows[c0].Children--;
                            m.Rows[c0].Children--;
                            g.Add(c);
                            m.Add(c);
                            objs[i] = c;
                        }
                    }
                    if (e == 7 && m.Filter.Incremental && rnd.Next(4) == 0)
                        m.Poison = m.Calls + rnd.Next(1, 300);
                    View v = e < 40 ? Garbage(rnd, s) : cam.Next(rnd);
                    if (e >= 40 && rnd.Next(10) == 0)
                        v = new View { Top = v.Top, Bottom = v.Bottom, BottomObj = v.BottomObj, Left = v.Left, Right = v.Right };   // the same view again
                    long gn = g.Native, mn = m.Native, mv = m.Visits;
                    bool inc = m.Filter.Incremental && s > 400;
                    g.View(v.Top, v.BottomObj, v.Left, v.Right);
                    m.View(v.Top, v.BottomObj, v.Left, v.Right);
                    if (m.Filter.Failure != null)
                    {
                        failures++;
                        m.Filter.Failure = null;
                        m.Poison = -1;
                    }
                    views++;
                    if (inc && m.Filter.Incremental)
                    {
                        bigViews++;
                        gameNative += g.Native - gn;
                        modNative += m.Native - mn;
                        modVisits += m.Visits - mv;
                        gameVisits += (long)s * chunks;
                    }
                    what = "view " + v.Top + ".." + v.BottomObj + " x " + v.Left + ".." + v.Right;
                }
                string problem = CompareBoxes(g, m);
                if (problem != null)
                {
                    Console.WriteLine("MISMATCH session " + sessions + " step " + done + " (" + what + ", size " + s + ", lazy " + m.Filter.Lazy +
                                      ", incremental " + m.Filter.Incremental + "): " + problem);
                    if (++bad > 5)
                        return bad;
                }
            }
        }
        Console.WriteLine("boxes: " + steps + " steps in " + sessions + " sessions: " + views + " views (" + bigViews + " on big maps with the " +
                          "incremental filter on), " + objects + " objects created, " + failures + " injected failures; in the views with the " +
                          "incremental filter: GameObject.SetActive game " + gameNative + ", mod " + modNative + " (incl. the first full loop " +
                          "after each start); containers read by the incremental steps " + modVisits + " (the game's loop walks " + gameVisits + "); " +
                          (bad == 0 ? "isActive of every container and the GameObject of every container with objects: identical at every step" : bad + " MISMATCHES"));
        return bad;
    }
}

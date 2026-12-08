using System;
using System.Collections.Generic;
using System.Diagnostics;
using BigMapMod;

// TileRedrawRowsPerFrame (RowBudget) against the game's rules, and RadarOnlyWhenChanged's byte compare (RadarBytes).
//
// budget: several copies of a model of TilemapManager / GameMap run the same random sequence of tile records (with and
// without heightDiff), editor-brush marks, scans (frames, sometimes two scans in one frame), column bounds, shown rows
// (views, KeepRowMeshes' hidden rows), zoom changes in and out of the far zoom, map starts, rotations (the whole map
// marked), cleared grids, missing tiles, game exceptions in RefreshTile and failures of the budget itself:
//   G  the game's rules (DirtyRows.Scan, which the tilescan case proves equal to the game's loops)
//   B  the budget (RowBudget.Scan, N rows per frame)
//   O  RowBudget switched off, Z  RowBudget with N = 0: their RefreshTile calls must be identical to G's, call by call
// Each tile carries a version per layer (z = 0 changes with every record, z = 1 when its chevron changes); a refresh
// shows the version the tile has at that moment. Checked:
//   - at the end (all rows shown, all columns, the budget's scans until nothing waits): grids, chevron flags and the
//     shown version of every tile are identical in G and B (no tile lost, none stale)
//   - while running: a shown row with work waits at most ceil(rows / N) frames; a row shown again after being hidden and
//     a row marked at the brush are refreshed in the scan that sees them; a scan by the game's rules (budget off, not far,
//     after the drain, after a map start or rotation, after a failure) leaves no work in shown rows; rule 3 refreshes at
//     most N rows per frame
//   - a failure of the budget switches it off (Failure set) and from then B follows the game's rules
// Negative controls (each must be caught): an entry dropped without a refresh, a budget without round robin and without
// rule 1 (always the first N rows), and the call comparison applied to B itself.
internal static class BudgetTest
{
    private sealed class Tile
    {
        public int Row, Column;
        public bool Chevron = true;
        public int V0, V1, S0 = -1, S1 = -1;    // versions of the two layers and the versions shown
    }

    private sealed class World : IDirtyHost
    {
        public int S, D, Mul;
        public int[,] Grid;
        public Tile[,] Map;
        public Tile[,] Removed;                     // tiles taken out (getMapTile == null), to put back later
        public bool[] Shown;
        public int Left, Right;
        public readonly DirtyRows Rows = new DirtyRows();
        public readonly RowBudget Budget = new RowBudget();
        public readonly List<long> Log = new List<long>();
        public readonly HashSet<int> RowsThisScan = new HashSet<int>();
        public int PoisonX = -1, PoisonY = -1;
        public string Name;

        public World(string name, int s, int mul, int n, bool on)
        {
            Name = name;
            Budget.RowsPerFrame = n;
            Budget.On = on;
            Reset(s, mul, true);
        }

        public void Reset(int s, int mul, bool newGrid)
        {
            S = s; Mul = mul; D = s + 100;
            Map = new Tile[s, s];
            Removed = new Tile[s, s];
            int num4 = 0, num5 = 0;
            for (int i = 0; i < s / 2; i++)
            {
                int n6 = 0, n7 = s / 2 - 1;
                for (int j = 0; j < s / 2; j++) { Map[n6 + num4, n7 + num5] = new Tile { Row = s - i * 2, Column = j }; n6++; n7--; }
                num5++; n6 = 0; n7 = s / 2 - 1;
                for (int k = 0; k <= s / 2; k++) { Map[n6 + num4, n7 + num5] = new Tile { Row = s - (i * 2 + 1), Column = k }; n6++; n7--; }
                num4++;
            }
            if (Grid == null || newGrid || Grid.GetLength(0) != D)
                Grid = new int[D, D];
            Shown = new bool[s + 1];
            for (int i = 0; i <= s; i++) Shown[i] = true;
            Left = 1; Right = s;
            Budget.Reset();                         // TileView.MapStarting
            ClearAllDirty();
        }

        public Tile Get(int x, int y) { return x > 0 && y > 0 && x < S && y < S ? Map[x, y] : null; }

        public void ClearAllDirty()
        {
            // the game clears the grid in ResetTilemap (a new map) and in triggerTMFullRefresh, which redraws every tile
            // first: either way nothing pending is owed afterwards (chevronChanged stays as it is)
            for (int x = 0; x < S; x++)
                for (int y = 0; y < S; y++)
                {
                    Tile t = Map[x, y] ?? Removed[x, y];
                    if (t != null) { t.S0 = t.V0; t.S1 = t.V1; }
                }
            for (int i = 0; i < D; i++) for (int j = 0; j < D; j++) Grid[i, j] = 0;
            if (!Rows.Tracks(Grid)) Rows.Track(Grid);
            Rows.Clean();
            Budget.Full();                          // TileView.AfterClear
        }

        // processTestMap's record for tile (x, y) (its content changes; with heightDiff its own chevron too), then
        // triggerTMTileRefresh with the TileView prefix in front of it
        public void Record(int x, int y, bool hd, bool brush)
        {
            Tile t = Get(x, y);
            if (t == null) return;
            t.V0++;
            if (hd) { t.Chevron = true; t.V1++; }
            Trigger(x, y, t.Row, t.Column, hd, brush);
        }

        public void Trigger(int lx, int ly, int row, int column, bool hd, bool brush)
        {
            if (!Rows.Tracks(Grid)) Rows.Track(Grid);
            else
            {
                Rows.Mark(row, column);
                if (brush) Budget.Urgent(row);
                if (hd)
                {
                    Tile n = Get(lx + 1, ly); if (n != null) { Rows.Mark(n.Row, n.Column); if (brush) Budget.Urgent(n.Row); }
                    n = Get(lx, ly + 1); if (n != null) { Rows.Mark(n.Row, n.Column); if (brush) Budget.Urgent(n.Row); }
                }
            }
            Grid[row, column] = lx + ly * Mul;
            if (hd)
            {
                Tile n = Get(lx + 1, ly);
                if (n != null) { n.Chevron = true; n.V1++; Grid[n.Row, n.Column] = lx + 1 + ly * Mul; }
                n = Get(lx, ly + 1);
                if (n != null) { n.Chevron = true; n.V1++; Grid[n.Row, n.Column] = lx + (ly + 1) * Mul; }
            }
        }

        // setGameCoordMapping: every tile marked with heightDiff, then the postfix
        public void MarkAll()
        {
            for (int y = 0; y < S; y++)
                for (int x = 0; x < S; x++)
                {
                    Tile t = Get(x, y);
                    if (t != null) Trigger(x, y, t.Row, t.Column, true, false);
                }
            Budget.Full();
        }

        public void Scan(int frame, bool far)
        {
            RowsThisScan.Clear();
            if (!Rows.Tracks(Grid)) Rows.Track(Grid);
            Budget.Scan(Rows, S, Left, Right, Mul, this, frame, far);
        }

        public bool RowShown(int row) { return Shown[row]; }

        public bool Refresh(int row, int x, int y)
        {
            Tile t = Get(x, y);
            if (t == null) return false;
            int top = 1;
            if (!t.Chevron) top = 0; else t.Chevron = false;
            for (int z = top; z >= 0; z--)
            {
                Log.Add(((long)row << 40) | ((long)x << 20) | ((long)y << 2) | (long)z);
                RowsThisScan.Add(row);
                if (z == 0) t.S0 = t.V0; else t.S1 = t.V1;
                // the game's exception after the last call of a tile: its entry stays, as in the game
                if (z == 0 && x == PoisonX && y == PoisonY) throw new InvalidOperationException("poison");
            }
            return true;
        }

        /// <summary>A shown row with an entry of an existing tile in columns Left..Right (what the game's loop refreshes).</summary>
        public bool Servable(int row)
        {
            if (row >= Shown.Length || !Shown[row]) return false;
            for (int j = Math.Max(0, Left); j <= Right && j < D; j++)
            {
                int v = Grid[row, j];
                if (v != 0 && Get(v % Mul, v / Mul) != null) return true;
            }
            return false;
        }
    }

    // What the run checks while it goes (independent of RowBudget's own counters).
    private sealed class Checker
    {
        public int Bound, Errors;
        public long MaxWait, Budgeted, Plain, Rule1, Rule2;
        public int[] Wait = new int[0], LastInc = new int[0];
        public bool[] ShownBefore = new bool[0];
        public bool PrevFar;
        public readonly List<string> Messages = new List<string>();

        public void Fail(string m) { Errors++; if (Messages.Count < 8) Messages.Add(m); }

        public void Size(int n)
        {
            if (Wait.Length < n) { Wait = new int[n]; LastInc = new int[n]; ShownBefore = new bool[n]; }
        }
    }

    private static int Ceil(int a, int b) { return (a + b - 1) / b; }

    /// <summary>One random run. mutant: 0 = none, 1 = drop an entry of a waiting row, 2 = naive budget (no round robin, no rule 1).</summary>
    private static int Run(int s, int mul, int n, int steps, int seed, int mutant, Checker c, out string summary, bool failure = false)
    {
        Random r = new Random(seed);
        World g = new World("G", s, mul, n, false), b = new World("B", s, mul, n, true), o = new World("O", s, mul, n, false), z = new World("Z", s, mul, 0, true);
        World[] all = { g, b, o, z };
        int frame = 1, mismatches = 0;
        bool far = true;
        c.Bound = Ceil(s + 1, n);
        c.Size(s + 1);
        bool failed = false;
        HashSet<int> brushRows = new HashSet<int>();
        for (int step = 0; step < steps; step++)
        {
            int ev = r.Next(100);
            // negative control 1 drops entries only near the end, where no clear, rotation or map start heals them
            bool late = mutant == 1 && step > steps * 9 / 10;
            if (late && ev >= 93) ev = 50;
            int m = mutant == 1 && !late ? 0 : mutant;
            if (ev < 12)
            {
                // a picture with the sea animation: every sea tile (the right part of every third row) gets a record
                for (int y = 1; y < s; y++)
                    for (int x = s * 2 / 3; x < s; x++)
                    {
                        Tile t = g.Get(x, y);
                        if (t != null && t.Row % 3 == 0)
                            foreach (World w in all) w.Record(x, y, false, false);
                    }
            }
            else if (ev < 40)
            {
                int x = r.Next(s), y = r.Next(s);
                bool hd = r.Next(4) == 0, brush = r.Next(10) == 0;
                // records come in bursts along a row, like the sea
                int len = r.Next(1, 6);
                for (int k = 0; k < len; k++, x++)
                {
                    foreach (World w in all) w.Record(x, y, hd, brush);
                    Tile t = g.Get(x, y);
                    if (brush && t != null)
                    {
                        brushRows.Add(t.Row);
                        if (hd)
                        {
                            Tile q = g.Get(x + 1, y); if (q != null) brushRows.Add(q.Row);
                            q = g.Get(x, y + 1); if (q != null) brushRows.Add(q.Row);
                        }
                    }
                }
            }
            else if (ev < 72)
            {
                // a frame (sometimes the scan runs twice in it)
                if (r.Next(8) == 0 && g.PoisonX < 0)
                {
                    var pending = new List<int>();
                    for (int i = 0; i <= s; i++) for (int j = 0; j < g.D; j++) if (g.Grid[i, j] != 0) pending.Add(g.Grid[i, j]);
                    if (pending.Count > 0 && r.Next(6) == 0)
                    {
                        int v = pending[r.Next(pending.Count)];
                        foreach (World w in all) { w.PoisonX = v % mul; w.PoisonY = v / mul; }
                    }
                }
                int scans = r.Next(6) == 0 ? 2 : 1;
                for (int q = 0; q < scans; q++)
                    mismatches += Frame(all, g, b, c, frame, far, m, brushRows, r);
                foreach (World w in all) { w.PoisonX = w.PoisonY = -1; }
                brushRows.Clear();
                frame++;
            }
            else if (ev < 78)
            {
                int l = r.Next(s + 1), wd = r.Next(-3, s + 2);
                if (r.Next(3) == 0) { l = 1; wd = s; }
                foreach (World w in all) { w.Left = l; w.Right = Math.Min(w.D - 1, l + wd); }
            }
            else if (ev < 88)
            {
                // a view: a window of shown rows (KeepRowMeshes hides the others) plus a few extra rows, or small moves
                int top = r.Next(1, s + 2), bottom = r.Next(top - 1, s + 2);
                bool scroll = r.Next(2) == 0;
                for (int i = 1; i <= s; i++)
                {
                    bool on = scroll ? (r.Next(12) == 0 ? !g.Shown[i] : g.Shown[i]) : (i >= top && i <= bottom) || r.Next(10) == 0;
                    foreach (World w in all) w.Shown[i] = on;
                }
            }
            else if (ev < 93)
            {
                far = r.Next(4) != 0;                  // zoom in or out across the budget's scale
            }
            else if (ev < 95)
            {
                // tiles that do not exist for a while (getMapTile == null): their entries stay, in every world
                int x = r.Next(s), y = r.Next(s);
                foreach (World w in all)
                {
                    if (w.Map[x, y] != null) { w.Removed[x, y] = w.Map[x, y]; w.Map[x, y] = null; }
                    else if (w.Removed[x, y] != null) { w.Map[x, y] = w.Removed[x, y]; w.Removed[x, y] = null; }
                }
            }
            else if (ev < 97)
            {
                // rotation: setGameCoordMapping marks every tile
                foreach (World w in all) w.MarkAll();
            }
            else if (ev < 98)
            {
                // the lazy scan forgets what it knew (TileView: a failed prefix, LazyTileScan handing over): every row counts
                // as possibly dirty, and the budget's next scan follows the game's rules. (The grid itself is only cleared
                // at a map start, with new tiles: ResetTilemap; triggerTMFullRefresh has no caller in the game.)
                foreach (World w in all) w.Rows.Forget();
            }
            else if (ev < 99)
            {
                // a map start (sometimes a new TilemapManager with a new grid), then setGameCoordMapping
                bool ng = r.Next(2) == 0;
                foreach (World w in all) { w.Reset(s, mul, ng); w.MarkAll(); }
            }
            else if (failure && !failed && step > steps / 2)
            {
                // the budget's own bookkeeping fails in its next budgeted scan
                b.Budget.FailAt = b.Budget.Scans + 1;
                failed = true;
            }
        }
        // the end: every tile back, everything in view, all columns; the budget's scans until nothing waits
        foreach (World w in all)
        {
            for (int x = 0; x < s; x++)
                for (int y = 0; y < s; y++)
                    if (w.Removed[x, y] != null) { w.Map[x, y] = w.Removed[x, y]; w.Removed[x, y] = null; }
            for (int i = 0; i <= s; i++) w.Shown[i] = true;
            w.Left = 0; w.Right = w.D - 1;
        }
        int settle = 0;
        for (; settle < c.Bound + 3; settle++)
        {
            mismatches += Frame(all, g, b, c, frame, true, mutant == 1 ? 0 : mutant, null, r);
            frame++;
            bool any = false;
            for (int i = 0; i <= s && !any; i++) any = b.Servable(i);
            if (!any) break;
        }
        int diff = 0;
        string first = null;
        for (int i = 0; i < g.D; i++)
            for (int j = 0; j < g.D; j++)
                if (g.Grid[i, j] != b.Grid[i, j]) { diff++; if (first == null) first = "grid " + i + "," + j + ": " + g.Grid[i, j] + "/" + b.Grid[i, j]; }
        for (int x = 0; x < s; x++)
            for (int y = 0; y < s; y++)
            {
                Tile tg = g.Map[x, y] ?? g.Removed[x, y], tb = b.Map[x, y] ?? b.Removed[x, y];
                if (tg == null || tb == null) continue;
                // the same in both worlds, and the newest state on screen wherever the tile ever changed
                if (tg.Chevron != tb.Chevron || tg.S0 != tb.S0 || tg.S1 != tb.S1 || tg.V0 != tb.V0 || tg.V1 != tb.V1 || (tb.V0 > 0 && tb.S0 != tb.V0) || (tb.V1 > 0 && tb.S1 != tb.V1))
                { diff++; if (first == null) first = "tile " + x + "," + y + ": chevron " + tg.Chevron + "/" + tb.Chevron + " shown " + tg.S0 + "," + tg.S1 + "/" + tb.S0 + "," + tb.S1 + " newest " + tg.V0 + "," + tg.V1 + " at row " + tg.Row + " col " + tg.Column + " grid " + g.Grid[tg.Row, tg.Column] + "/" + b.Grid[tg.Row, tg.Column] + " shown " + g.Shown[tg.Row] + " LR " + g.Left + "-" + g.Right; }
            }
        summary = "s=" + s + " N=" + n + " seed " + seed + ": " + frame + " frames, settled in " + settle + ", budget " + (b.Budget.On ? "on" : "OFF (" + (b.Budget.Failure != null ? "failure" : "?") + ")") +
                  ", " + (diff == 0 ? "same end state" : diff + " differences, first " + first) + (mismatches > 0 ? ", " + mismatches + " call mismatches" : "");
        if (failed && b.Budget.On && b.Budget.FailAt > 0 && b.Budget.Scans >= b.Budget.FailAt)
            c.Fail("budget still on after its failure");
        if (failed && !b.Budget.On && (b.Budget.Failure == null || !b.Budget.Failure.Contains("off for the rest of the session")))
            c.Fail("failure without its log line");
        return diff + mismatches;
    }

    /// <summary>One scan in every world; checks the rules on B. Returns the call mismatches of O and Z against G.</summary>
    private static int Frame(World[] all, World g, World b, Checker c, int frame, bool far, int mutant, HashSet<int> brushRows, Random r)
    {
        int s = g.S, n = s + 1;
        c.Size(n);
        bool[] servableBefore = new bool[n], newly = new bool[n];
        bool rulesKnown = c.PrevFar && far && (b.Budget.On || mutant == 2);
        for (int i = 0; i < n; i++)
        {
            servableBefore[i] = b.Servable(i);
            newly[i] = b.Shown[i] && !c.ShownBefore[i];
        }
        long beforeScans = b.Budget.Scans;
        bool wasOn = b.Budget.On;
        int logG = g.Log.Count;
        bool threw = false;
        foreach (World w in all)
        {
            try
            {
                if (w == b && mutant == 2) NaiveScan(w, frame);
                else w.Scan(frame, far);
            }
            catch (InvalidOperationException e) when (e.Message == "poison") { if (w == b) threw = true; }
        }
        if (threw && wasOn && !b.Budget.On && b.Budget.FailAt != b.Budget.Scans) c.Fail("a game exception switched the budget off");
        bool budgeted = b.Budget.Scans != beforeScans && b.Budget.On;
        int mism = 0;
        foreach (World w in new[] { all[2], all[3] })
        {
            bool same = w.Log.Count - logG == g.Log.Count - logG && w.Log.Count == g.Log.Count;
            for (int k = logG; same && k < g.Log.Count; k++) same = w.Log[k] == g.Log[k];
            if (!same) { mism++; c.Fail(w.Name + ": calls differ from the game's in frame " + frame); }
        }
        if (mutant == 3)
        {
            // negative control: the same comparison on B must find differences somewhere
            bool same = b.Log.Count == g.Log.Count;
            for (int k = 0; same && k < g.Log.Count; k++) same = b.Log[k] == g.Log[k];
            if (!same) mism++;
        }
        foreach (World w in all) { if (w != g) { w.Log.Clear(); } }
        g.Log.Clear();
        if (budgeted || mutant == 2) c.Budgeted++; else c.Plain++;
        int servedRule3 = 0;
        for (int i = 0; i < n; i++)
        {
            bool served = b.RowsThisScan.Contains(i);
            bool still = b.Servable(i);
            if (servableBefore[i] && served && !newly[i] && !(brushRows != null && brushRows.Contains(i))) servedRule3++;
            if (rulesKnown && (budgeted || mutant == 2) && servableBefore[i] && newly[i] && b.Shown[i])
            {
                c.Rule1++;
                if (!served && b.PoisonX < 0) c.Fail("row " + i + " came into view with work and was not redrawn (frame " + frame + ")");
            }
            if (rulesKnown && (budgeted || mutant == 2) && servableBefore[i] && brushRows != null && brushRows.Contains(i) && b.Shown[i])
            {
                c.Rule2++;
                if (!served && b.PoisonX < 0) c.Fail("row " + i + " marked at the brush was not redrawn (frame " + frame + ")");
            }
            if (!budgeted && mutant != 2 && still && b.PoisonX < 0)
                c.Fail("row " + i + " still has work after a scan by the game's rules (frame " + frame + ")");
            if (!still || served) c.Wait[i] = 0;
            else if (c.LastInc[i] != frame && !threw) { c.Wait[i]++; c.LastInc[i] = frame; }
            if (c.Wait[i] > c.MaxWait) c.MaxWait = c.Wait[i];
            if (c.Wait[i] > c.Bound) c.Fail("row " + i + " waited " + c.Wait[i] + " frames, bound " + c.Bound);
            c.ShownBefore[i] = b.Shown[i];
        }
        if (budgeted && far && mutant == 0 && b.Budget.RowsPerFrame > 0 && servedRule3 > b.Budget.RowsPerFrame * 2 + 2)
            c.Fail("frame " + frame + ": " + servedRule3 + " rows by the round robin");
        c.PrevFar = far && (budgeted || mutant == 2);
        if (mutant == 1 && budgeted && b.Budget.Waiting > 0 && r.Next(3) == 0)
        {
            // negative control: an entry of a waiting row disappears without its refresh (not a sea tile, which comes again)
            for (int i = 0; i < n; i++)
            {
                if (!b.Servable(i) || i % 3 == 0) continue;
                for (int j = 0; j < b.D; j++) if (b.Grid[i, j] != 0 && b.Get(b.Grid[i, j] % b.Mul, b.Grid[i, j] / b.Mul) != null) { b.Grid[i, j] = 0; return mism; }
            }
        }
        return mism;
    }

    // negative control: the first N rows with work, every frame from row 0, no rule 1 or 2
    private static readonly Dictionary<World, int> naiveFrame = new Dictionary<World, int>();
    private static readonly Dictionary<World, int> naiveUsed = new Dictionary<World, int>();

    private static void NaiveScan(World w, int frame)
    {
        w.RowsThisScan.Clear();
        if (!w.Rows.Tracks(w.Grid)) w.Rows.Track(w.Grid);
        int f; if (!naiveFrame.TryGetValue(w, out f) || f != frame) { naiveFrame[w] = frame; naiveUsed[w] = 0; }
        for (int i = 0; i <= w.S && naiveUsed[w] < w.Budget.RowsPerFrame; i++)
        {
            if (w.Rows.HasEntries(i) && w.Shown[i] && w.Rows.HasWork(i, w.Left, w.Right))
            {
                w.Rows.ServeRow(i, w.Left, w.Right, w.Mul, w);
                naiveUsed[w]++;
            }
        }
    }

    public static int RunBudget(int steps, int seed)
    {
        int bad = 0;
        long budgeted = 0, plain = 0, rule1 = 0, rule2 = 0, maxWait = 0;
        foreach (var (s, mul, n) in new[] { (40, 1000, 1), (40, 1000, 3), (80, 4096, 4), (120, 1000, 8), (160, 1000, 8), (160, 4096, 30), (60, 1000, 1000) })
        {
            for (int k = 0; k < 3; k++)
            {
                Checker c = new Checker();
                string sum;
                int d = Run(s, mul, n, steps, seed + 101 * k + s + n, 0, c, out sum, k == 2);
                Console.WriteLine("  " + sum + "; longest wait " + c.MaxWait + " frames (bound " + c.Bound + "), " + c.Budgeted + " budgeted / " + c.Plain + " game scans, " +
                                  c.Rule1 + " rows in view again, " + c.Rule2 + " brush rows" + (c.Errors > 0 ? ", " + c.Errors + " RULE ERRORS: " + string.Join(" | ", c.Messages) : ""));
                bad += d + c.Errors;
                budgeted += c.Budgeted; plain += c.Plain; rule1 += c.Rule1; rule2 += c.Rule2; maxWait = Math.Max(maxWait, c.MaxWait);
            }
        }
        Console.WriteLine("budget: " + budgeted + " budgeted scans, " + plain + " scans by the game's rules, " + rule1 + " rows redrawn on coming into view, " + rule2 +
                          " brush rows, longest wait " + maxWait + " frames: " + (bad == 0 ? "all checks pass" : bad + " FAILURES"));

        // negative controls: each must be caught
        int caught = 0;
        string[] names = { "", "an entry dropped without its refresh", "first N rows every frame (no round robin, no rule 1)", "B's calls compared with the game's" };
        for (int m = 1; m <= 3; m++)
        {
            Checker c = new Checker();
            string sum;
            int d = Run(80, 1000, 2, steps, seed + 7 * m, m, c, out sum);
            bool hit = d + c.Errors > 0;
            Console.WriteLine("negative control (" + names[m] + "): " + (hit ? "caught" : "NOT CAUGHT") + " - " + sum + (c.Errors > 0 ? "; " + c.Messages[0] : ""));
            if (hit) caught++;
        }
        if (caught != 3) bad++;
        return bad;
    }

    // ---- RadarOnlyWhenChanged ----

    public static int RunRadar(int seed)
    {
        int bad = 0;
        Random r = new Random(seed);
        RadarBytes rb = new RadarBytes();
        foreach (int count in new[] { 0, 1, 7, 8, 9, 31, 33, 124 * 124 * 4, 400 * 400 * 4 })
        {
            byte[] a = new byte[count + r.Next(0, 3) * 4];
            r.NextBytes(a);
            if (rb.Same(a, count)) { bad++; Console.WriteLine("radar: unknown texture counted as same (" + count + ")"); }
            rb.Uploaded(a, count);
            if (!rb.Same(a, count)) { bad++; Console.WriteLine("radar: same array not same (" + count + ")"); }
            byte[] copy = (byte[])a.Clone();
            if (!rb.Same(copy, count)) { bad++; Console.WriteLine("radar: equal copy not same (" + count + ")"); }
            // the same array object with other contents: every byte position class (head, 8-byte words, unrolled tail, tail bytes)
            int tested = 0;
            for (int p = 0; p < count; p += Math.Max(1, count / 97))
            {
                a[p] ^= (byte)(1 << r.Next(8));
                if (rb.Same(a, count)) { bad++; Console.WriteLine("radar: change at " + p + " of " + count + " not seen"); }
                a[p] = copy[p];
                tested++;
            }
            if (count > 0)
            {
                a[count - 1] ^= 0x80;
                if (rb.Same(a, count)) { bad++; Console.WriteLine("radar: change in the last byte not seen (" + count + ")"); }
                a[count - 1] = copy[count - 1];
            }
            // bytes behind count are not uploaded: they do not count
            if (a.Length > count) { a[a.Length - 1] ^= 1; if (!rb.Same(a, count)) { bad++; Console.WriteLine("radar: a byte behind the upload counted (" + count + ")"); } }
            if (rb.Same(a, count + 1 <= a.Length ? count + 1 : count - 1) && count > 0) { bad++; Console.WriteLine("radar: another size counted as same"); }
            if (count > 0 && rb.Same(new byte[count - 1], count)) { bad++; Console.WriteLine("radar: a short array counted as same"); }
            rb.Forget();
            if (rb.Same(copy, count)) { bad++; Console.WriteLine("radar: same after Forget"); }
            rb.Uploaded(copy, count);
            Console.WriteLine("  radar bytes " + count + ": " + tested + " single changes seen");
        }
        // negative control: a compare of the first 8 bytes only must miss a change (shows that the cases above can fail)
        byte[] x = new byte[64], y = new byte[64];
        y[40] = 1;
        bool weak = BitConverter.ToInt64(x, 0) == BitConverter.ToInt64(y, 0);
        Console.WriteLine("negative control (compare of the first 8 bytes): " + (weak ? "would miss the change at byte 40, caught by the full compare: " + !SameAfter(x, y) : "NOT CAUGHT"));
        if (!weak || SameAfter(x, y)) bad++;
        Console.WriteLine("radar: " + (bad == 0 ? "all checks pass" : bad + " FAILURES"));
        return bad;
    }

    private static bool SameAfter(byte[] uploaded, byte[] next)
    {
        RadarBytes rb = new RadarBytes();
        rb.Uploaded(uploaded, uploaded.Length);
        return rb.Same(next, next.Length);
    }

    /// <summary>Cost per call of the byte compare and the copy, next to a 64-bit hash of the same bytes and the budget's scan.</summary>
    public static int Bench()
    {
        foreach (int side in new[] { 124, 400, 1196 })
        {
            int count = side * side * 4;
            byte[] a = new byte[count], b = new byte[count];
            new Random(side).NextBytes(a);
            Buffer.BlockCopy(a, 0, b, 0, count);
            RadarBytes rb = new RadarBytes();
            rb.Uploaded(a, count);
            int reps = Math.Max(20, 200000000 / count / 4);
            bool all = true;
            rb.Same(b, count);
            Stopwatch w = Stopwatch.StartNew();
            for (int k = 0; k < reps; k++) all &= rb.Same(b, count);
            double same = w.Elapsed.TotalMilliseconds / reps;
            b[count / 2] ^= 1;
            w.Restart();
            for (int k = 0; k < reps; k++) all &= !rb.Same(b, count);
            double half = w.Elapsed.TotalMilliseconds / reps;
            w.Restart();
            for (int k = 0; k < reps; k++) rb.Uploaded(a, count);
            double copy = w.Elapsed.TotalMilliseconds / reps;
            ulong h = 0;
            w.Restart();
            for (int k = 0; k < reps; k++) h ^= Fnv(a, count);
            double hash = w.Elapsed.TotalMilliseconds / reps;
            Console.WriteLine("radar " + side + "x" + side + " (" + count + " bytes): compare, same " + same.ToString("0.0000") + " ms, differing in the middle " + half.ToString("0.0000") +
                              " ms; copy " + copy.ToString("0.0000") + " ms; 64-bit FNV hash " + hash.ToString("0.0000") + " ms" + (all ? "" : " WRONG") + " (" + (h & 1) + ")");
        }
        // the budget's scan on a 1200 map at the far zoom: 910 rows shown, 200 of them with 8 sea entries each
        {
            World w = new World("bench", 1200, 4096, 8, true);
            for (int i = 0; i <= 1200; i++) w.Shown[i] = i >= 291;
            w.Left = 200; w.Right = 600;
            Random r = new Random(5);
            int frame = 1;
            w.Scan(frame++, true);
            w.Scan(frame++, true);
            Stopwatch sw = new Stopwatch();
            int frames = 300;
            for (int k = 0; k < frames; k++)
            {
                if (k % 4 == 0)
                {
                    for (int q = 0; q < 1600; q++)
                    {
                        int x = r.Next(1, 1199), y = r.Next(1, 1199);
                        Tile t = w.Get(x, y);
                        if (t != null && t.Row >= 291 && t.Column >= 200 && t.Column <= 600 && (t.Row % 6) == 0) w.Record(x, y, false, false);
                    }
                }
                w.Log.Clear();
                sw.Start();
                w.Scan(frame++, true);
                sw.Stop();
            }
            Console.WriteLine("budget scan, 1200 map, 910 rows shown, sea in every 6th row, N = 8: " + (sw.Elapsed.TotalMilliseconds / frames).ToString("0.000") +
                              " ms per frame in .NET (model host, no Unity calls); waiting " + w.Budget.Waiting + ", longest wait " + w.Budget.LongestWait + " frames");
        }
        return 0;
    }

    private static ulong Fnv(byte[] a, int count)
    {
        ulong h = 14695981039346656037UL;
        for (int i = 0; i + 8 <= count; i += 8)
        {
            h ^= BitConverter.ToUInt64(a, i);
            h *= 1099511628211UL;
        }
        return h;
    }
}

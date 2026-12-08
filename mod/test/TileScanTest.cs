using System;
using System.Collections.Generic;
using System.Diagnostics;
using BigMapMod;

// A model of the parts of TilemapManager / GameMap that the dirty-tile scan touches. Two copies of the game run
// the same random event sequence: "Original" with the game's endTileRefresh loops (patched form: packing factor
// DirtyMul, grid DirtySize^2), "Lazy" with DirtyRows (Mark from the triggerTMTileRefresh prefix, Clean from the
// clearAllDirty postfix, Scan instead of the loops). Every RefreshTile call is logged; logs, grids and the tiles'
// chevronChanged flags must stay identical.
internal sealed class Tile { public int Row, Column; public bool Chevron = true; }

internal sealed class Game : IDirtyHost
{
    public int S, D, Mul;
    public int[,] Grid;
    public Tile[,] Map;                 // gameMap[x, y]
    public bool[] Shown;                // rowTileMaps[i].gameObject.activeSelf
    public int Left, Right;             // leftBounds / rightBounds
    public List<string> Log = new List<string>();
    public bool Lazy;
    public DirtyRows Rows = new DirtyRows();
    public int PoisonX = -1, PoisonY = -1;      // RefreshTile throws for this tile (a game exception in the middle of a scan)
    public long Visited;                        // grid cells read by the scan loops

    public Game(int s, int mul, bool lazy) { Lazy = lazy; Reset(s, mul); }

    // newMapLoaded: new gameMap, createRowsAndTiles, GenerateTileMaps -> ResetTilemap -> clearAllDirty.
    // A new grid array stands for a new TilemapManager instance.
    public void Reset(int s, int mul, bool newGrid = false)
    {
        S = s; Mul = mul; D = s + 100;
        Map = new Tile[s, s];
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
        ClearAllDirty();
    }

    public Tile GetMapTile(int x, int y) { return x > 0 && y > 0 && x < S && y < S ? Map[x, y] : null; }

    public void ClearAllDirty()
    {
        for (int i = 0; i < D; i++) for (int j = 0; j < D; j++) Grid[i, j] = 0;
        if (Lazy) { if (!Rows.Tracks(Grid)) Rows.Track(Grid); Rows.Clean(); }
    }

    // triggerTMTileRefresh (patched: 500 -> DirtySize, 1000 -> DirtyMul); with the TileView prefix in front of it on the lazy side
    public void Trigger(int lx, int ly, int row, int column, bool heightDiff)
    {
        if (Lazy)
        {
            if (!Rows.Tracks(Grid)) Rows.Track(Grid);
            else
            {
                Rows.Mark(row, column);
                if (heightDiff)
                {
                    Tile t = GetMapTile(lx + 1, ly); if (t != null) Rows.Mark(t.Row, t.Column);
                    t = GetMapTile(lx, ly + 1); if (t != null) Rows.Mark(t.Row, t.Column);
                }
            }
        }
        int num = lx + ly * Mul;
        Grid[row, column] = num;                        // throws outside the grid, like the game
        if (heightDiff)
        {
            Tile t = GetMapTile(lx + 1, ly);
            if (t != null) { t.Chevron = true; Grid[t.Row, t.Column] = lx + 1 + ly * Mul; }
            t = GetMapTile(lx, ly + 1);
            if (t != null) { t.Chevron = true; Grid[t.Row, t.Column] = lx + (ly + 1) * Mul; }
        }
    }

    public void Scan()
    {
        if (Lazy)
        {
            if (!Rows.Tracks(Grid)) Rows.Track(Grid);
            Rows.Scan(S, Left, Right, Mul, this);
            return;
        }
        for (int i = 0; i <= S; i++)
        {
            if (!Shown[i]) continue;
            for (int j = Left; j <= Right; j++)
            {
                Visited++;
                if (Grid[i, j] == 0) continue;
                int x = Grid[i, j] % Mul, y = Grid[i, j] / Mul;
                Tile t = GetMapTile(x, y);
                if (t != null)
                {
                    int num = 1;
                    if (!t.Chevron) num = 0; else t.Chevron = false;
                    for (int z = num; z >= 0; z--) RefreshTile(i, x, y, z);
                    Grid[i, j] = 0;
                }
            }
        }
    }

    void RefreshTile(int row, int x, int y, int z)
    {
        Log.Add(row + ":" + x + "," + y + "," + z);
        if (x == PoisonX && y == PoisonY) throw new InvalidOperationException("poison");
    }

    public bool RowShown(int row) { return Shown[row]; }

    public bool Refresh(int row, int x, int y)
    {
        Tile t = GetMapTile(x, y);
        if (t == null) return false;
        int num = 1;
        if (!t.Chevron) num = 0; else t.Chevron = false;
        for (int z = num; z >= 0; z--) RefreshTile(row, x, y, z);
        return true;
    }
}

internal static class Model
{
    public static int Run(int steps, int seed)
    {
        int bad = 0;
        long thrown = 0, scans = 0, refreshes = 0, origVisited = 0, sticky = 0;
        foreach (var (s, mul) in new[] { (40, 1000), (80, 4096), (120, 1000), (160, 1000) })
        {
            Random r = new Random(seed + s);
            Game a = new Game(s, mul, false), b = new Game(s, mul, true);
            for (int step = 0; step < steps; step++)
            {
                int ev = r.Next(100);
                string what;
                Exception ea = null, eb = null;
                if (ev < 45)
                {
                    // a tile record: the tile's own coordinates (processTestMap), or game coordinates with the
                    // tile's row/column (setGameCoordMapping), or a broken location / row
                    int kind = r.Next(10);
                    int x = r.Next(s), y = r.Next(s);
                    Tile t = a.GetMapTile(x, y);
                    int row, col, lx = x, ly = y;
                    if (t == null || kind == 0) { row = r.Next(a.D + 2) - 1; col = r.Next(a.D + 2) - 1; }
                    else { row = t.Row; col = t.Column; }
                    if (kind == 1) { lx = r.Next(s + 3) - 1; ly = r.Next(s + 3) - 1; }
                    if (kind == 2) { lx = 0; ly = 0; }
                    bool hd = r.Next(3) == 0;
                    what = "trigger";
                    try { a.Trigger(lx, ly, row, col, hd); } catch (IndexOutOfRangeException e) { ea = e; }
                    try { b.Trigger(lx, ly, row, col, hd); } catch (IndexOutOfRangeException e) { eb = e; }
                }
                else if (ev < 70)
                {
                    what = "scan";
                    if (r.Next(50) == 0)
                    {
                        // RefreshTile throws for the tile of a pending entry
                        var pending = new List<int>();
                        for (int i = 0; i <= s; i++) for (int j = 0; j < a.D; j++) if (a.Grid[i, j] != 0) pending.Add(a.Grid[i, j]);
                        if (pending.Count > 0) { int v = pending[r.Next(pending.Count)]; a.PoisonX = b.PoisonX = v % mul; a.PoisonY = b.PoisonY = v / mul; }
                    }
                    int before = a.Log.Count;
                    try { a.Scan(); } catch (InvalidOperationException e) { ea = e; }
                    try { b.Scan(); } catch (InvalidOperationException e) { eb = e; }
                    a.PoisonX = a.PoisonY = b.PoisonX = b.PoisonY = -1;
                    if (ea != null) thrown++;
                    scans++;
                    refreshes += a.Log.Count - before;
                }
                else if (ev < 80)
                {
                    what = "bounds";
                    int l = r.Next(s + 1), w = r.Next(-3, s + 2);
                    if (r.Next(4) == 0) { l = 1; w = s; }
                    a.Left = b.Left = l; a.Right = b.Right = Math.Min(a.D - 1, l + w);
                }
                else if (ev < 90)
                {
                    // filterRows: a window of shown rows plus random extra rows, or single flips
                    what = "rows";
                    int top = r.Next(1, s + 2), bottom = r.Next(top - 1, s + 2);
                    for (int i = 1; i <= s; i++)
                    {
                        bool on = (i >= top && i <= bottom) || r.Next(8) == 0;
                        a.Shown[i] = b.Shown[i] = on;
                    }
                    if (r.Next(3) == 0) a.Shown[0] = b.Shown[0] = !a.Shown[0];
                }
                else if (ev < 94)
                {
                    what = "chevron";
                    int x = r.Next(s), y = r.Next(s);
                    Tile ta = a.GetMapTile(x, y), tb = b.GetMapTile(x, y);
                    if (ta != null) { bool v = r.Next(2) == 0; ta.Chevron = v; tb.Chevron = v; }
                }
                else if (ev < 97)
                {
                    // tiles that do not exist (getMapTile == null) and later do again: entries left behind must be found
                    what = "holes";
                    int x = r.Next(s), y = r.Next(s);
                    if (a.Map[x, y] != null) { a.Map[x, y] = null; b.Map[x, y] = null; }
                    else { a.Map[x, y] = new Tile { Row = r.Next(1, s + 1), Column = r.Next(s / 2 + 1) }; b.Map[x, y] = new Tile { Row = a.Map[x, y].Row, Column = a.Map[x, y].Column }; }
                }
                else if (ev < 99)
                {
                    // the game clears the grid, or the lazy side forgets what it knew (MapStarting, a failed prefix)
                    what = "clear";
                    if (r.Next(2) == 0) { a.ClearAllDirty(); b.ClearAllDirty(); }
                    else b.Rows.Forget();
                }
                else
                {
                    // a new map (maybe another size, maybe a new TilemapManager with a new grid)
                    what = "reset";
                    bool ng = r.Next(2) == 0;
                    a.Reset(s, mul, ng); b.Reset(s, mul, ng);
                }
                if ((ea == null) != (eb == null) || a.Log.Count != b.Log.Count)
                {
                    Console.WriteLine("s=" + s + " step " + step + " (" + what + "): exceptions " + (ea != null) + "/" + (eb != null) + ", log " + a.Log.Count + "/" + b.Log.Count);
                    bad++;
                    break;
                }
                if (what == "scan")
                {
                    for (int k = 0; k < a.Log.Count; k++)
                    {
                        if (a.Log[k] != b.Log[k]) { Console.WriteLine("s=" + s + " step " + step + ": refresh " + k + " differs: " + a.Log[k] + " / " + b.Log[k]); bad++; goto next; }
                    }
                    a.Log.Clear(); b.Log.Clear();
                }
            }
            for (int i = 0; i < a.D; i++)
                for (int j = 0; j < a.D; j++)
                    if (a.Grid[i, j] != b.Grid[i, j]) { Console.WriteLine("s=" + s + ": grid differs at " + i + "," + j); bad++; goto next; }
            for (int x = 0; x < s; x++)
                for (int y = 0; y < s; y++)
                    if ((a.Map[x, y] == null) != (b.Map[x, y] == null) || (a.Map[x, y] != null && a.Map[x, y].Chevron != b.Map[x, y].Chevron))
                    { Console.WriteLine("s=" + s + ": tile differs at " + x + "," + y); bad++; goto next; }
            for (int i = 0; i < a.D; i++)
                for (int j = 0; j < a.D; j++)
                    if (a.Grid[i, j] != 0) sticky++;
            origVisited += a.Visited;
            next:;
        }
        Console.WriteLine("model: " + scans + " scans, " + refreshes + " RefreshTile calls compared, " + sticky + " entries left at the end, " + thrown + " scans ended by a game exception, " +
                          (bad == 0 ? "identical" : bad + " DIFFERENCES"));
        return bad;
    }

    // Per-frame cost of the scan at full zoom-out on a 1200 map: all rows shown, 480 columns, no entry set
    // (steady state), and with entries that stay because their tile does not exist.
    public static int Bench()
    {
        foreach (int left in new[] { 60, 1 })
        {
            int right = left == 1 ? 600 : 540;
            foreach (int stuck in new[] { 0, 2000 })
            {
                Game a = new Game(1200, 4096, false), b = new Game(1200, 4096, true);
                a.Left = b.Left = left; a.Right = b.Right = right;
                Random r = new Random(1);
                for (int k = 0; k < stuck; k++)
                {
                    int row = r.Next(1, 1201), col = r.Next(0, 601);
                    a.Trigger(0, 1, row, col, false); b.Trigger(0, 1, row, col, false);     // (0,1): getMapTile == null, the entry stays
                }
                b.Scan();
                foreach (Game g in new[] { a, b })
                {
                    g.Scan();
                    Stopwatch sw = Stopwatch.StartNew();
                    int n = 200;
                    for (int k = 0; k < n; k++) g.Scan();
                    Console.WriteLine((g.Lazy ? "DirtyRows" : "original ") + " columns " + left + ".." + right + ", " + stuck + " entries that stay: " +
                                      (sw.Elapsed.TotalMilliseconds / n).ToString("0.0000") + " ms per scan");
                }
            }
        }
        // ObjectPool.filterRows over 1201 x 61 containers (patched PoolChunks), view = whole map, nothing to switch
        var junk = new List<object>();
        var cont = new PoolRowM[1205 * 61];
        for (int i = 0; i < cont.Length; i++)
        {
            cont[i] = new PoolRowM { Start = (i % 61) * 20, End = (i % 61 + 1) * 20 - 1, Dict = new Dictionary<int, object>(), Parent = new object() };
            junk.Add(new byte[64]);
        }
        int calls = 200;
        Stopwatch w = Stopwatch.StartNew();
        int flips = 0;
        for (int c = 0; c < calls; c++)
            flips += PoolFilter(cont, 1200, 1, 1200, 1, 600);
        Console.WriteLine("ObjectPool.filterRows model, whole map in view: " + (w.Elapsed.TotalMilliseconds / calls).ToString("0.000") + " ms per call (" + flips + " switches)");
        GC.KeepAlive(junk);
        return 0;
    }

    sealed class PoolRowM { public int Row = -1, Start = -1, End = -1; public Dictionary<int, object> Dict; public object Parent; public bool Active = true; }

    static int PoolFilter(PoolRowM[] c, int size, int top, int bottom, int left, int right)
    {
        int n = 0;
        for (int i = 1; i < size + 1; i++)
        {
            if (i < top || i > bottom)
            {
                for (int j = 0; j < 61; j++) if (c[i * 61 + j].Active) { c[i * 61 + j].Active = false; n++; }
                continue;
            }
            for (int k = 0; k < 61; k++)
            {
                int num = i * 61 + k;
                if (left > c[num].End || right < c[num].Start) { if (c[num].Active) { c[num].Active = false; n++; } }
                else if (!c[num].Active) { c[num].Active = true; n++; }
            }
        }
        return n;
    }
}

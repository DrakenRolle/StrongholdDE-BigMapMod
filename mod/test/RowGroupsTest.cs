using System;
using System.Collections.Generic;
using System.Linq;
using BigMapMod;

/// <summary>
/// PatcherTest rowgroups &lt;steps&gt; &lt;seed&gt;: the terrain row grouping (RowGroups.cs) without the game.
///
/// A: draw order. Random maps of objects with the game's order formulas (GameMap: row * 49 + offset, offsets as in
///    addUpdateWallFillin 2, addUpdatePixie 3 / 41, addUpdateOrg and addUpdateWhiteCap 4 + column % 4 / 4, addUpdateChimp
///    8..14 (+34), addUpdateFly 15, addUpdateBuildingAnim 16 + layer / 1; row = tile row + layerDelay capped at the map
///    size; z = 200 + y + id % 10000 / 100000) and terrain rows (TilemapManager.GenerateTileMaps: row * 49; chunk centre
///    at depth 0, 0.5 or 1 for the chevron layer), sorted as Unity's 2D renderer does (order, then farther first). Checked:
///    the grouped order is the game's order with only the terrain rows of each group moved in front of the group's
///    objects; no other pair of renderers swaps; no terrain row ties with another renderer; all orders stay in 16 bit;
///    after Restore every row has the game's values.
/// B: the switch (RowGroupSwitch) over random sessions: animated zoom across the threshold, map starts with the game's
///    reuse of spare rows, maps of size 400, scenes that destroy the rows, failures injected into every row access.
///    Checked after every step: grouped exactly when it should be, every row (spare ones too) has the game's values when
///    not grouped, the template row 0 is never touched, at most one switch per zoom movement, a failure leaves the game's
///    values and one error line and nothing changes afterwards; no allocation in frames without a switch.
/// </summary>
internal static class RowGroupsTest
{
    private static int failures;
    private const int Factor = RowGrouper.Factor;

    private static void Check(bool ok, string what)
    {
        if (!ok)
        {
            failures++;
            if (failures <= 30)
                Console.WriteLine("FAIL " + what);
        }
    }

    /// <summary>Bridge.SortBaseFor (Bridge.cs; the Bridge needs Unity, so the formula is repeated here).</summary>
    private static int SortBaseFor(int stride)
    {
        return stride * 49 + 48 > 20000 ? -32000 : 0;
    }

    public static int Run(int steps, int seed)
    {
        failures = 0;
        DrawOrder(seed);
        Switch(steps, seed);
        Attacks(seed);
        Console.WriteLine(failures == 0 ? "rowgroups: ALL PASS" : "rowgroups: " + failures + " FAILURES");
        return failures == 0 ? 0 : 1;
    }

    // ------------------------------------------------------------------ A: draw order

    private sealed class Item
    {
        public bool Terrain;
        public int Row;             // terrain: its row; object: the row its order belongs to (tile row + layerDelay)
        public int Order;
        public float Dist;          // what Unity sorts equal orders by (larger = farther = earlier)
        public int Index;
    }

    private sealed class ArrayRows : IRowBinder
    {
        public int[] Order;
        public float[] Depth;
        public bool[] Gone;
        public void Bind(object rows, int last) { }
        public void Release() { }
        public bool Exists(int row) { return !Gone[row]; }
        int IRowOrders.Order(int row) { return Order[row]; }
        public void SetOrder(int row, int value) { Order[row] = value; }
        float IRowOrders.Depth(int row) { return Depth[row]; }
        public void SetDepth(int row, float z) { Depth[row] = z; }
    }

    private static List<Item> Sorted(List<Item> items)
    {
        List<Item> s = new List<Item>(items);
        s.Sort((a, b) =>
        {
            if (a.Order != b.Order) return a.Order.CompareTo(b.Order);
            if (a.Dist != b.Dist) return b.Dist.CompareTo(a.Dist);
            return a.Index.CompareTo(b.Index);
        });
        return s;
    }

    private static void DrawOrder(int seed)
    {
        Random rnd = new Random(seed);
        int maps = 0, pairs = 0;
        foreach (int size in new[] { 480, 800, 1200 })
        {
            foreach (int k in new[] { 2, 3, 4, 8, 16, 32 })
            {
                maps++;
                int sb = SortBaseFor(size);
                int objects = size * 2 + rnd.Next(size);
                List<Item> items = new List<Item>();
                float[] centre = new float[size + 1];
                ArrayRows rows = new ArrayRows { Order = new int[size + 1], Depth = new float[size + 1], Gone = new bool[size + 1] };
                for (int r = 1; r <= size; r++)
                {
                    rows.Order[r] = r * Factor + sb;
                    centre[r] = rnd.Next(3) * 0.5f;
                    items.Add(new Item { Terrain = true, Row = r, Index = items.Count });
                }
                for (int i = 0; i < objects; i++)
                {
                    int row = 1 + rnd.Next(size), col = rnd.Next(size / 2 + 1), delay = 0, off;
                    switch (rnd.Next(9))
                    {
                        case 0: off = 2; break;
                        case 1: delay = rnd.Next(3); off = rnd.Next(2) == 0 ? 3 : 41; break;
                        case 2: case 3: off = 4 + col % 4; break;
                        case 4: off = 4; break;
                        case 5: delay = rnd.Next(4); off = 8 + rnd.Next(7) + (delay > 0 || rnd.Next(4) == 0 ? 34 : 0); break;
                        case 6: delay = rnd.Next(3); off = 15; break;
                        case 7: delay = rnd.Next(3); int layer = rnd.Next(30); off = layer >= 25 ? 1 : 16 + layer; break;
                        default: off = 4 + col % 4; break;
                    }
                    int srow = Math.Min(row + delay, size);
                    int id = rnd.Next(1, 30000);
                    float y = -row * 0.25f + (float)rnd.NextDouble() * 0.5f;
                    items.Add(new Item { Terrain = false, Row = srow, Order = srow * Factor + off + sb, Dist = 200f + y + id % 10000 / 100000f, Index = items.Count });
                }
                Func<List<Item>> current = () =>
                {
                    foreach (Item it in items)
                    {
                        if (it.Terrain)
                        {
                            it.Order = rows.Order[it.Row];
                            it.Dist = rows.Depth[it.Row] + centre[it.Row];
                        }
                    }
                    return Sorted(items);
                };
                List<Item> game = current();
                RowGrouper g = new RowGrouper();
                g.Configure(k, 0.125f);
                string refused = g.Apply(rows, size, sb);
                Check(refused == null, "A " + size + "/" + k + ": apply refused: " + refused);
                List<Item> grouped = current();

                // expected: per group, its terrain rows in row order, then its objects in the game's order
                List<Item> expect = new List<Item>();
                for (int a = 1; a <= size; a += k)
                {
                    for (int r = a; r < a + k && r <= size; r++)
                        expect.Add(items[r - 1]);
                    int lo = a * Factor + sb + 1, hi = (a + k) * Factor + sb - 1;
                    foreach (Item it in game)
                        if (!it.Terrain && it.Order >= lo && it.Order <= hi)
                            expect.Add(it);
                }
                Check(expect.Count == grouped.Count, "A " + size + "/" + k + ": every renderer placed once");
                int firstDiff = -1;
                for (int i = 0; i < Math.Min(expect.Count, grouped.Count); i++)
                    if (!ReferenceEquals(expect[i], grouped[i])) { firstDiff = i; break; }
                Check(firstDiff < 0, "A " + size + "/" + k + ": grouped order = game order with the group's rows in front of its objects (first difference at " + firstDiff + ")");

                // pairs: only (object of row s, terrain row t) with GroupStart(t) <= s < t may swap
                int[] posGame = new int[items.Count], posGrouped = new int[items.Count];
                for (int i = 0; i < game.Count; i++) posGame[game[i].Index] = i;
                for (int i = 0; i < grouped.Count; i++) posGrouped[grouped[i].Index] = i;
                int bad = 0, swapped = 0;
                for (int x = 0; x < items.Count; x++)
                {
                    for (int y = 0; y < items.Count; y++)
                    {
                        if (posGame[x] >= posGame[y] || posGrouped[x] <= posGrouped[y])
                            continue;
                        swapped++;
                        Item ox = items[x], ty = items[y];
                        bool allowed = !ox.Terrain && ty.Terrain && ox.Row >= RowGrouper.GroupStart(ty.Row, k) && ox.Row < ty.Row;
                        if (!allowed) bad++;
                    }
                }
                pairs += swapped;
                Check(bad == 0, "A " + size + "/" + k + ": " + bad + " pairs swapped that are not (object, terrain row in front of it in the same group)");

                // ties: a terrain row never has the order and distance of another renderer
                var keys = new HashSet<long>();
                int ties = 0;
                foreach (Item it in grouped)
                    if (it.Terrain && !keys.Add(((long)it.Order << 32) ^ BitConverter.ToInt32(BitConverter.GetBytes(it.Dist), 0)))
                        ties++;
                foreach (Item it in grouped)
                    if (!it.Terrain && it.Order % Factor == ((sb % Factor) + Factor) % Factor)
                        ties++;
                Check(ties == 0, "A " + size + "/" + k + ": " + ties + " terrain rows tie with another renderer");
                // depth: rows of a group at least DepthStep - 1 apart (chunk centre spread 0..1)
                for (int r = 2; r <= size; r++)
                    if (RowGrouper.GroupStart(r, k) == RowGrouper.GroupStart(r - 1, k))
                        Check(rows.Depth[r - 1] - rows.Depth[r] == RowGrouper.DepthStep, "A depth step row " + r);
                Check(items.All(it => it.Order >= short.MinValue && it.Order <= short.MaxValue), "A " + size + "/" + k + ": orders in 16 bit");
                Check(rows.Order.Skip(1).All(o => (o - sb) % Factor == 0 && o >= Factor + sb && o <= size * Factor + sb), "A " + size + "/" + k + ": grouped orders are terrain orders of the game");
                Check(rows.Depth.Skip(1).All(d => d >= 0f && d <= (k - 1) * RowGrouper.DepthStep), "A depth range");

                int lost = g.Restore(rows);
                Check(lost == 0 && !g.Applied, "A restore");
                for (int r = 1; r <= size; r++)
                    Check(rows.Order[r] == r * Factor + sb && rows.Depth[r] == 0f, "A " + size + "/" + k + ": row " + r + " has the game's values after restore");
                List<Item> back = current();
                Check(back.Select(i => i.Index).SequenceEqual(game.Select(i => i.Index)), "A " + size + "/" + k + ": the game's draw order after restore");
            }
        }
        // refusals: a row with another order or depth -> nothing written
        {
            ArrayRows rows = new ArrayRows { Order = new int[481], Depth = new float[481], Gone = new bool[481] };
            for (int r = 1; r <= 480; r++) rows.Order[r] = r * Factor - 32000;
            rows.Order[300] += 1;
            RowGrouper g = new RowGrouper();
            g.Configure(8, 0.125f);
            int[] before = (int[])rows.Order.Clone();
            Check(g.Apply(rows, 480, -32000) != null && !g.Applied && rows.Order.SequenceEqual(before), "A refusal: a row with another order changes nothing");
            rows.Order[300] -= 1;
            rows.Depth[17] = 0.5f;
            Check(g.Apply(rows, 480, -32000) != null && !g.Applied && rows.Depth.Count(d => d != 0f) == 1, "A refusal: a row at another depth changes nothing");
            rows.Depth[17] = 0f;
            Check(g.Apply(rows, 480, 0) != null && !g.Applied, "A refusal: another SortBase");
            float lerped = 0.175f + (0.125f - 0.175f) * 1f;
            Check(g.Want(0.125f) && g.Want(lerped) && g.Want(0.1250001f) && !g.Want(0.13f) && !g.Want(0f), "A: the threshold (" + lerped.ToString("R") + " from the animated zoom)");
        }
        Console.WriteLine("rowgroups A: " + maps + " maps (480/800/1200 x K 2,3,4,8,16,32), " + pairs + " allowed swaps (object over terrain in front of it)");
    }

    // ------------------------------------------------------------------ B: the switch

    private sealed class Row
    {
        public int Order;
        public float Depth;
        public bool Destroyed;
    }

    private sealed class Injected : Exception
    {
        public Injected() : base("injected") { }
    }

    /// <summary>The game's TilemapManager rows (ResetTilemap / GenerateTileMaps) and the binder over them.</summary>
    private sealed class Game : IRowBinder
    {
        public Row[] Rows;
        public readonly Stack<Row> Spare = new Stack<Row>();
        public int Size, SortBase;
        public int FailIn = -1;                     // > 0: the n-th row access from now throws (once)
        private Row[] bound;

        public void Tick()
        {
            if (FailIn > 0 && --FailIn == 0)
            {
                FailIn = -1;
                throw new Injected();
            }
        }

        public void Bind(object rows, int last)
        {
            Tick();
            bound = (Row[])rows;
            if (bound.Length <= last) throw new InvalidOperationException("short");
        }

        public void Release() { bound = null; }
        public bool Exists(int row) { return bound != null && !bound[row].Destroyed; }
        private Row R(int row) { Tick(); Row r = bound[row]; if (r.Destroyed) throw new InvalidOperationException("destroyed"); return r; }
        public int Order(int row) { return R(row).Order; }
        public void SetOrder(int row, int value) { R(row).Order = value; }
        public float Depth(int row) { return R(row).Depth; }
        public void SetDepth(int row, float z) { R(row).Depth = z; }

        /// <summary>TilemapManager.GenerateTileMaps with the switch's prefix on ResetTilemap.</summary>
        public void Generate(RowGroupSwitch sw, int size)
        {
            sw.Reset(this);
            Size = size;
            SortBase = SortBaseFor(size);
            int n = Rows == null ? 0 : Rows.Length;
            if (Rows == null)
            {
                Rows = new Row[size + 1];
                Rows[0] = new Row();
                for (int i = 1; i <= size; i++) Rows[i] = Spare.Count > 0 ? Spare.Pop() : new Row();
            }
            else if (n < size + 1)
            {
                Row[] a = new Row[size + 1];
                Array.Copy(Rows, a, n);
                for (int i = n; i <= size; i++) a[i] = Spare.Count > 0 ? Spare.Pop() : new Row();
                Rows = a;
            }
            else if (n > size + 1)
            {
                Row[] a = new Row[size + 1];
                Array.Copy(Rows, a, size + 1);
                for (int i = size + 1; i < n; i++) Spare.Push(Rows[i]);
                Rows = a;
            }
            for (int i = 1; i <= size; i++)
                Rows[i].Order = i * Factor + SortBase;
        }

        /// <summary>Not a path of the game: a new rows array with fresh rows and the game's orders, the old rows put aside,
        /// without ResetTilemap (so without the switch's prefix).</summary>
        public void Swap()
        {
            Row[] a = new Row[Rows.Length];
            a[0] = Rows[0];
            for (int i = 1; i < Rows.Length; i++)
            {
                Spare.Push(Rows[i]);
                a[i] = new Row { Order = i * Factor + SortBase };
            }
            Rows = a;
        }

        /// <summary>The scene goes away with its rows (and spare rows); the next scene has new ones.</summary>
        public void NewScene(RowGroupSwitch sw, int size)
        {
            foreach (Row r in Rows) r.Destroyed = true;
            foreach (Row r in Spare) r.Destroyed = true;
            Spare.Clear();
            Rows = null;
            Generate(sw, size);
        }
    }

    private static void Switch(int steps, int seed)
    {
        Random rnd = new Random(seed * 7919 + 1);
        const float threshold = 0.125f;
        int sessions = 0, switches = 0, failuresInjected = 0, refusals = 0, failedSessions = 0, framesGrouped = 0, mapStarts = 0;
        long allocated = 0;
        float[] stepsTable = { 0.0875f, 0.125f, 0.175f, 0.25f, 0.35f, 0.5f };
        for (int done = 0; done < steps; sessions++)
        {
            RowGroupSwitch sw = new RowGroupSwitch();
            sw.Grouper.Configure(1 + rnd.Next(16), threshold);
            int k = sw.Grouper.Rows;
            Game game = new Game();
            int[] sizes = { 400, 480, 800, 1200 };
            game.Generate(sw, sizes[rnd.Next(sizes.Length)]);
            Row template = game.Rows[0];
            float scale = 0.5f, target = scale;
            bool failedSeen = false;
            int errorLines = 0;
            lostRows = 0;
            int length = 200 + rnd.Next(800);
            for (int s = 0; s < length; s++, done++)
            {
                int what = rnd.Next(100);
                if (what < 3)
                {
                    game.Generate(sw, sizes[rnd.Next(sizes.Length)]);            // map start (same scene)
                    mapStarts++;
                    template = game.Rows[0];
                }
                else if (what < 4)
                {
                    game.NewScene(sw, sizes[rnd.Next(sizes.Length)]);
                    template = game.Rows[0];
                }
                else if (what == 99)
                    game.Swap();                                                // rows replaced without ResetTilemap (not seen in the game)
                else if (what < 6 && !failedSeen && (sessions & 1) == 1 && rnd.Next(8) == 0)
                {
                    game.FailIn = 1 + rnd.Next(3000);                           // a failure somewhere in the next accesses
                    failuresInjected++;
                }
                else if (what < 16)
                    target = stepsTable[rnd.Next(stepsTable.Length)];           // the player zooms to another step
                // animated zoom: a few frames from the scale to the target (Mathf.Lerp of PerfectPixelWithZoom)
                float from = scale;
                int frames = scale == target ? 1 : 3 + rnd.Next(6);
                int flips = 0;
                for (int f = 1; f <= frames; f++)
                {
                    scale = f == frames ? target : from + (target - from) * f / frames;
                    bool was = sw.Applied;
                    bool failedBefore = sw.Failed;
                    long a0 = GC.GetAllocatedBytesForCurrentThread();
                    try
                    {
                        sw.Frame(game, game.Rows, game.Rows.Length, game.Size, game.SortBase, scale);
                    }
                    catch (Exception e)
                    {
                        Check(false, "B: Frame threw " + e.Message);
                    }
                    long a1 = GC.GetAllocatedBytesForCurrentThread();
                    if (was == sw.Applied && !(sw.Failed && !failedBefore) && sw.Info == null && sw.Warning == null && sw.Error == null)
                        allocated += a1 - a0;
                    if (was != sw.Applied) { flips++; switches++; }
                    if (sw.Applied) framesGrouped++;
                    if (sw.Error != null) { errorLines++; lostRows += Lost(sw.Error); if (Environment.GetEnvironmentVariable("RG_DEBUG") != null) Console.WriteLine("  error (session " + sessions + " step " + s + ", lost " + Lost(sw.Error) + "): " + sw.Error.Substring(0, Math.Min(200, sw.Error.Length))); sw.Error = null; }
                    if (sw.Warning != null) { refusals++; sw.Warning = null; }
                    sw.Info = null;
                    if (sw.Failed && !failedBefore)
                        failedSeen = true;
                    Verify(sw, game, template, k, scale, threshold, failedSeen);
                }
                // one zoom movement crosses the threshold at most once (after a map start it may group again first)
                Check(flips <= 1 || what < 4, "B: " + flips + " switches during one zoom movement from " + from + " to " + target);
            }
            // after the session: nothing grouped once the scale is far above the threshold
            if (!sw.Failed)
            {
                sw.Frame(game, game.Rows, game.Rows.Length, game.Size, game.SortBase, 1f);
                if (sw.Error != null) { errorLines++; lostRows += Lost(sw.Error); sw.Error = null; }     // a failure still pending
                Verify(sw, game, game.Rows[0], k, 1f, threshold, false);
            }
            Check(errorLines <= 1, "B: " + errorLines + " error lines in one session");
            if (sw.Failed) failedSessions++;
        }
        Check(allocated == 0, "B: " + allocated + " bytes allocated in frames without a switch");
        Console.WriteLine("rowgroups B: " + steps + " steps in " + sessions + " sessions, " + switches + " switches, " + failuresInjected +
                          " failures injected (" + failedSessions + " sessions ended failed), " + refusals + " refusals, " + mapStarts + " map starts, " +
                          framesGrouped + " frames grouped; bytes allocated in frames without a switch: " + allocated);
    }

    // ------------------------------------------------------------------ C: review attacks (fz_batches_review)

    /// <summary>
    /// C1: the draw order against an oracle that does not use the grouper's own idea of the result: for EVERY pair of
    /// renderers the grouped picture must keep the game's relative order, except exactly the pairs (object standing in row
    /// s, terrain row t) with GroupStart(t) &lt;= s &lt; t, which must swap. Renderers A leaves out: objects whose map tile is
    /// missing (getRow gives row 0), objects capped at the last row, renderers at fixed orders (the cursors' SetSortTop
    /// 32000 / 32001, a prefab's untouched order 0), objects with exactly equal order and depth, and chunk centres anywhere
    /// in 0..1 (not only 0 / 0.5 / 1).
    /// C2: hand-made sessions: big, normal, big, other big map; a row that refuses every write after grouping (the ungroup
    /// must report it, switch off and never write again); Abort while grouped; the switch-on scale capped at MaxScale.
    /// </summary>
    private static void Attacks(int seed)
    {
        Random rnd = new Random(seed * 31 + 5);
        int maps = 0;
        long swapsSeen = 0;
        foreach (int size in new[] { 480, 800 })
        {
            foreach (int k in new[] { 2, 4, 5, 8, 13 })
            {
                maps++;
                int sb = SortBaseFor(size);
                List<Item> items = new List<Item>();
                List<int> objRow = new List<int>();         // per item: the row an object's order belongs to (-1: terrain)
                float[] centre = new float[size + 1];
                ArrayRows rows = new ArrayRows { Order = new int[size + 1], Depth = new float[size + 1], Gone = new bool[size + 1] };
                for (int r = 1; r <= size; r++)
                {
                    rows.Order[r] = r * Factor + sb;
                    centre[r] = (float)rnd.NextDouble();
                    items.Add(new Item { Terrain = true, Row = r, Index = items.Count });
                    objRow.Add(-1);
                }
                int n = size * 2;
                for (int i = 0; i < n; i++)
                {
                    int order, row;
                    float dist = 200f + (float)rnd.NextDouble() * 300f;
                    int kind = rnd.Next(12);
                    if (kind == 0)
                    {
                        row = 0;                                                   // getRow: no map tile -> 0
                        order = 1 + rnd.Next(48) + sb;
                    }
                    else if (kind == 1)
                    {
                        row = size;                                                // capped at tilemapSize
                        order = size * Factor + 1 + rnd.Next(48) + sb;
                    }
                    else if (kind == 2)
                    {
                        order = rnd.Next(3) == 0 ? 0 : 32000 + rnd.Next(2);     // prefab order 0 / SetSortTop
                        row = (int)Math.Floor((order - sb) / (double)Factor);
                    }
                    else
                    {
                        row = 1 + rnd.Next(size);
                        order = row * Factor + 1 + rnd.Next(48) + sb;
                    }
                    if (kind == 3 && items.Count > size)
                    {
                        Item twin = items[items.Count - 1];                        // exactly equal order and depth
                        if (!twin.Terrain) { order = twin.Order; dist = twin.Dist; row = objRow[objRow.Count - 1]; }
                    }
                    items.Add(new Item { Terrain = false, Row = row, Order = order, Dist = dist, Index = items.Count });
                    objRow.Add(row);
                }
                Func<List<Item>> current = () =>
                {
                    foreach (Item it in items)
                        if (it.Terrain)
                        {
                            it.Order = rows.Order[it.Row];
                            it.Dist = rows.Depth[it.Row] + centre[it.Row];
                        }
                    return Sorted(items);
                };
                List<Item> game = current();
                RowGrouper g = new RowGrouper();
                g.Configure(k, 0.125f);
                Check(g.Apply(rows, size, sb) == null, "C1 " + size + "/" + k + ": apply");
                List<Item> grouped = current();
                int[] pg = new int[items.Count], pq = new int[items.Count];
                for (int i = 0; i < game.Count; i++) pg[game[i].Index] = i;
                for (int i = 0; i < grouped.Count; i++) pq[grouped[i].Index] = i;
                int wrong = 0;
                for (int x = 0; x < items.Count; x++)
                {
                    for (int y = x + 1; y < items.Count; y++)
                    {
                        bool gameXFirst = pg[x] < pg[y];
                        bool swap = false;
                        Item a = items[x], b = items[y];
                        if (!a.Terrain && b.Terrain)
                            swap = objRow[x] >= RowGrouper.GroupStart(b.Row, k) && objRow[x] < b.Row;
                        else if (a.Terrain && !b.Terrain)
                            swap = objRow[y] >= RowGrouper.GroupStart(a.Row, k) && objRow[y] < a.Row;
                        if (swap) swapsSeen++;
                        if ((pq[x] < pq[y]) != (gameXFirst != swap))
                        {
                            wrong++;
                            if (wrong <= 3)
                                Console.WriteLine("  C1 " + size + "/" + k + ": pair " + (a.Terrain ? "row " + a.Row : "object row " + objRow[x] + " order " + a.Order) +
                                                  " / " + (b.Terrain ? "row " + b.Row : "object row " + objRow[y] + " order " + b.Order) + " swap " + swap);
                        }
                    }
                }
                Check(wrong == 0, "C1 " + size + "/" + k + ": " + wrong + " pairs not in the expected relative order");
                Check(g.Restore(rows) == 0, "C1 restore");
                Check(current().Select(i => i.Index).SequenceEqual(game.Select(i => i.Index)), "C1 " + size + "/" + k + ": the game's draw order after restore");
            }
        }
        Console.WriteLine("rowgroups C1: " + maps + " maps, every pair checked, " + swapsSeen + " swaps expected and seen");

        // C2 a: big, normal, big, other big map in one session (rows reused through the spare stack)
        {
            RowGroupSwitch sw = new RowGroupSwitch();
            sw.Grouper.Configure(4, 0.125f);
            Game game = new Game();
            foreach (int size in new[] { 1200, 400, 1200, 800, 400, 480 })
            {
                game.Generate(sw, size);
                foreach (float s in new[] { 0.5f, 0.175f, 0.125f, 0.13f, 0.125f })
                    sw.Frame(game, game.Rows, game.Rows.Length, game.Size, game.SortBase, s);
                Check(sw.Applied == (size > 400), "C2a " + size + ": grouped exactly on big maps");
                Check(sw.Error == null && sw.Warning == null && !sw.Failed, "C2a " + size + ": no failure (" + sw.Error + sw.Warning + ")");
                sw.Info = null;
            }
            game.Generate(sw, 1200);
            int bad = 0;
            for (int r = 1; r <= 1200; r++)
                if (game.Rows[r].Order != r * Factor + game.SortBase || game.Rows[r].Depth != 0f) bad++;
            foreach (Row spare in game.Spare)
                if (spare.Depth != 0f) bad++;
            Check(bad == 0, "C2a: " + bad + " rows without the game's values after the last map start");
        }
        // C2 b: a row that refuses every write once grouped
        {
            RowGroupSwitch sw = new RowGroupSwitch();
            sw.Grouper.Configure(8, 0.125f);
            Stubborn game = new Stubborn();
            game.Generate(sw, 1200);
            sw.Frame(game, game.Rows, game.Rows.Length, game.Size, game.SortBase, 0.125f);
            Check(sw.Applied, "C2b: grouped");
            game.Refuse = 700;
            sw.Frame(game, game.Rows, game.Rows.Length, game.Size, game.SortBase, 0.5f);
            Check(!sw.Applied && sw.Failed && sw.Error != null && sw.Error.StartsWith("groups: 1 terrain rows", StringComparison.Ordinal),
                  "C2b: the ungroup reports the row it could not give back (" + sw.Error + ")");
            sw.Error = null;
            int bad = 0;
            for (int r = 1; r <= 1200; r++)
                if (r != 700 && (game.Rows[r].Order != r * Factor + game.SortBase || game.Rows[r].Depth != 0f)) bad++;
            Check(bad == 0, "C2b: " + bad + " other rows without the game's values");
            int writes = game.Writes;
            foreach (float s in new[] { 0.125f, 0.5f, 0.125f })
                sw.Frame(game, game.Rows, game.Rows.Length, game.Size, game.SortBase, s);
            game.Generate(sw, 1200);
            sw.Frame(game, game.Rows, game.Rows.Length, game.Size, game.SortBase, 0.125f);
            Check(game.Writes == writes && !sw.Applied && sw.Error == null, "C2b: nothing written after the failure (" + (game.Writes - writes) + " writes)");
        }
        // C2 c: Abort while grouped, then again
        {
            RowGroupSwitch sw = new RowGroupSwitch();
            sw.Grouper.Configure(8, 0.125f);
            Game game = new Game();
            game.Generate(sw, 1200);
            sw.Frame(game, game.Rows, game.Rows.Length, game.Size, game.SortBase, 0.125f);
            sw.Info = null;
            Check(sw.Applied, "C2c: grouped");
            sw.Abort(game, new InvalidOperationException("read failed"));
            Check(!sw.Applied && sw.Failed && sw.Error != null && sw.Error.IndexOf("read failed", StringComparison.Ordinal) > 0, "C2c: Abort gives back and reports");
            sw.Error = null;
            int bad = 0;
            for (int r = 1; r <= 1200; r++)
                if (game.Rows[r].Order != r * Factor + game.SortBase || game.Rows[r].Depth != 0f) bad++;
            Check(bad == 0, "C2c: " + bad + " rows without the game's values after Abort");
            sw.Abort(game, new InvalidOperationException("again"));
            Check(sw.Error == null, "C2c: a second Abort writes no second error line");
        }
        // C2 d: the switch-on scale is capped (the game's own scales 0.25 and up are never grouped) and NaN means never
        {
            RowGrouper g = new RowGrouper();
            g.Configure(8, 0.5f);
            Check(g.Want(0.2f) && !g.Want(0.25f) && !g.Want(0.21f), "C2d: on at 0.2 at most");
            ArrayRows rows = new ArrayRows { Order = new int[1201], Depth = new float[1201], Gone = new bool[1201] };
            for (int r = 1; r <= 1200; r++) rows.Order[r] = r * Factor - 32000;
            Check(g.Apply(rows, 1200, -32000) == null && g.Want(0.24f) && !g.Want(0.25f), "C2d: grouped, off again below 0.25");
            g.Restore(rows);
            g.Configure(8, float.NaN);
            Check(!g.Enabled && !g.Want(0.1f), "C2d: NaN = never");
        }
        Console.WriteLine("rowgroups C2: map sequence, a stubborn row, Abort, the scale cap");
    }

    /// <summary>Game rows where one row throws on every write (Refuse), counting the writes.</summary>
    private sealed class Stubborn : IRowBinder
    {
        public Row[] Rows;
        public int Size, SortBase, Refuse = -1, Writes;
        private Row[] bound;

        public void Generate(RowGroupSwitch sw, int size)
        {
            sw.Reset(this);
            Size = size;
            SortBase = SortBaseFor(size);
            if (Rows == null || Rows.Length != size + 1)
            {
                Rows = new Row[size + 1];
                for (int i = 0; i <= size; i++) Rows[i] = new Row();
            }
            for (int i = 1; i <= size; i++)
                Rows[i].Order = i * Factor + SortBase;      // the game writes orders, never depths
        }

        public void Bind(object rows, int last) { bound = (Row[])rows; }
        public void Release() { bound = null; }
        public bool Exists(int row) { return bound != null; }
        public int Order(int row) { return bound[row].Order; }
        public float Depth(int row) { return bound[row].Depth; }
        public void SetOrder(int row, int value) { Write(row); bound[row].Order = value; }
        public void SetDepth(int row, float z) { Write(row); bound[row].Depth = z; }

        private void Write(int row)
        {
            if (row == Refuse) throw new InvalidOperationException("refused");
            Writes++;
        }
    }

    private static int lostRows;

    /// <summary>The number of rows an error line says could not be given back (0 if it says none).</summary>
    private static int Lost(string error)
    {
        int at = error.IndexOf(" terrain rows could not", StringComparison.Ordinal);
        if (at < 0)
            at = error.IndexOf(" rows could not", StringComparison.Ordinal);
        if (at < 0)
            return 0;
        int start = error.LastIndexOfAny(new[] { ' ', '(' }, at - 1) + 1;
        int n;
        return int.TryParse(error.Substring(start, at - start), out n) ? n : 1 << 20;
    }

    private static void Verify(RowGroupSwitch sw, Game game, Row template, int k, float scale, float threshold, bool failed)
    {
        int wrong = 0;
        Check(template.Order == 0 && template.Depth == 0f, "B: row 0 untouched");
        bool big = game.Size > RowGroupSwitch.GameSize;
        if (sw.Failed || !big || k <= 1)
            Check(!sw.Applied, "B: grouped although failed / normal map / K = 1 (failed " + sw.Failed + ", size " + game.Size + ", K " + k + ")");
        if (!sw.Failed && big && k > 1)
        {
            if (scale <= threshold)
                Check(sw.Applied, "B: not grouped at scale " + scale);
            if (scale > threshold * RowGrouper.Hysteresis)
                Check(!sw.Applied, "B: grouped at scale " + scale);
        }
        for (int r = 1; r < game.Rows.Length; r++)
        {
            Row row = game.Rows[r];
            if (sw.Applied)
            {
                Check(row.Order == RowGrouper.GroupOrder(r, k, game.SortBase) && row.Depth == RowGrouper.DepthShift(r, k),
                      "B: row " + r + " grouped values");
            }
            else if (row.Order != r * Factor + game.SortBase || row.Depth != 0f)
            {
                wrong++;
                if (wrong > lostRows && wrong < 5)
                    Console.WriteLine("  row " + r + ": order " + row.Order + " depth " + row.Depth + ", size " + game.Size + ", K " + k + ", failed " + sw.Failed);
            }
        }
        foreach (Row spare in game.Spare)
            if (spare.Depth != 0f || !(spare.Order % Factor == 0 || (spare.Order + 32000) % Factor == 0))
                wrong++;
        // rows the switch could not give back are allowed only when its error line said so (the game rewrites their order
        // at the next map start, never their depth)
        Check(wrong <= lostRows, "B: " + wrong + " rows (spare ones included) without the game's values (error lines reported " + lostRows + ")");
    }
}

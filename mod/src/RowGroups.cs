using System;
#if !ROWGROUPS_TEST
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Tilemaps;
#endif

namespace BigMapMod
{
    /// <summary>
    /// What the row grouping needs from the game's row tilemaps (rows 1..last). Free of game references, so that the test
    /// program can drive RowGrouper with a model of the game.
    /// </summary>
    internal interface IRowOrders
    {
        /// <summary>False for a row whose tilemap no longer exists (destroyed with its scene): nothing to give back.</summary>
        bool Exists(int row);

        /// <summary>The row tilemap renderer's sortingOrder (Unity's value, SortBase included).</summary>
        int Order(int row);

        void SetOrder(int row, int value);

        /// <summary>The row tilemap's transform.localPosition.z.</summary>
        float Depth(int row);

        void SetDepth(int row, float z);
    }

    /// <summary>
    /// Terrain rows grouped in sorting order (game-free part, see RowGroups).
    ///
    /// The game gives terrain row r the order r*49 and every object standing in row r an order r*49 + 1..48 (all 48
    /// offsets are used by some kind of object), so terrain rows and objects alternate and almost every row is a draw
    /// call of its own. Grouped, the rows a..a+K-1 (a = the group's first row) all take the order a*49 of row a, so they
    /// come before the objects of row a, and consecutive rows batch. There is no free order value between the objects of
    /// row a-1 and those of row a, so the rows of a group cannot get distinct orders; their order among each other comes
    /// from the depth Unity sorts equal orders by (orthographic: farther first): row a+i moves back by (K-1-i) * DepthStep.
    /// Objects keep their orders. What differs from the game's picture: an object is drawn over the terrain of up to K-1
    /// rows in front of it, visible only where that terrain rises (buildings, walls and cliffs are terrain tiles).
    /// </summary>
    internal sealed class RowGrouper
    {
        /// <summary>The game's sorting order step per row (TilemapManager.GenerateTileMaps: row * 49).</summary>
        public const int Factor = 49;

        /// <summary>Depth between the rows of a group; more than the 0..1 spread of the row chunks' centres (cell z 0 and 1).</summary>
        public const float DepthStep = 2f;

        /// <summary>The grouping is left when the scale rises above the switch-on scale times this (animated zoom).</summary>
        public const float Hysteresis = 1.2f;

        /// <summary>The largest switch-on scale: the game's own smallest scale is 0.25 (PerfectPixelWithZoom zoom position 1),
        /// and 0.2 * Hysteresis = 0.24 stays below it, so the scales the game itself offers are never grouped.</summary>
        public const float MaxScale = 0.2f;

        private int k = 1;
        private float onScale, offScale;
        private int[] savedOrder = new int[0];
        private float[] savedDepth = new float[0];
        private int savedLast;

        /// <summary>Rows 1..Last have the grouped values (and the game's values are saved).</summary>
        public bool Applied { get; private set; }

        public int Last { get { return savedLast; } }

        public int Rows { get { return k; } }

        /// <summary>K rows per group (1 = off) at or below the camera scale `scale` (0 = never).</summary>
        public void Configure(int rows, float scale)
        {
            if (Applied)
                throw new InvalidOperationException("configure while applied");
            k = Math.Max(1, rows);
            onScale = scale > 0f ? Math.Min(scale, MaxScale) : 0f;      // (NaN -> 0: never)
            offScale = onScale * Hysteresis;
        }

        public bool Enabled { get { return k > 1 && onScale > 0f; } }

        /// <summary>Whether the rows should be grouped at this scale, with hysteresis: on at or below the scale, off only
        /// above Hysteresis times it.</summary>
        public bool Want(float scale)
        {
            if (!Enabled || !(scale > 0f))
                return false;
            // (the animated zoom ends at Mathf.Lerp(from, step, 1), which can miss the step by a rounding error)
            return scale <= (Applied ? offScale : onScale * 1.001f);
        }

        public static int GroupStart(int row, int k)
        {
            return (row - 1) / k * k + 1;
        }

        /// <summary>The grouped sorting order of a row (Unity's value).</summary>
        public static int GroupOrder(int row, int k, int sortBase)
        {
            return GroupStart(row, k) * Factor + sortBase;
        }

        /// <summary>How far back a row moves inside its group: the group's first row most, its last row not at all.</summary>
        public static float DepthShift(int row, int k)
        {
            return (GroupStart(row, k) + k - 1 - row) * DepthStep;
        }

        /// <summary>
        /// Saves the game's values of rows 1..last and writes the grouped ones. Before anything is written, every row must
        /// have the game's order row*49 + sortBase and the depth of row 1 (what the depth order rests on); otherwise
        /// nothing is changed and the reason is returned. An exception while writing leaves Applied set, so that the caller's
        /// Restore gives back every row (the saved values are complete before the first write).
        /// </summary>
        public string Apply(IRowOrders rows, int last, int sortBase)
        {
            if (Applied)
                return null;
            if (!Enabled)
                return "off";
            if (last < 1)
                return "no rows";
            if (savedOrder.Length < last + 1)
            {
                savedOrder = new int[last + 1];
                savedDepth = new float[last + 1];
            }
            float depth0 = rows.Depth(1);
            for (int r = 1; r <= last; r++)
            {
                int o = rows.Order(r);
                float d = rows.Depth(r);
                if (o != r * Factor + sortBase)
                    return "row " + r + " has sorting order " + o + ", expected " + (r * Factor + sortBase);
                if (d != depth0)
                    return "row " + r + " is at depth " + d + ", row 1 at " + depth0;
                savedOrder[r] = o;
                savedDepth[r] = d;
            }
            savedLast = last;
            Applied = true;
            for (int r = 1; r <= last; r++)
            {
                int o = GroupOrder(r, k, sortBase);
                if (o != savedOrder[r])
                    rows.SetOrder(r, o);
                float d = savedDepth[r] + DepthShift(r, k);
                if (d != savedDepth[r])
                    rows.SetDepth(r, d);
            }
            return null;
        }

        /// <summary>Gives every row its saved (the game's) values. Returns the number of rows that could not be given back
        /// (each is tried; rows that no longer exist do not count). Afterwards nothing is applied.</summary>
        public int Restore(IRowOrders rows)
        {
            if (!Applied)
                return 0;
            int failed = 0;
            for (int r = 1; r <= savedLast; r++)
            {
                try
                {
                    if (!rows.Exists(r))
                        continue;
                    if (rows.Order(r) != savedOrder[r])
                        rows.SetOrder(r, savedOrder[r]);
                    if (rows.Depth(r) != savedDepth[r])
                        rows.SetDepth(r, savedDepth[r]);
                }
                catch (Exception)
                {
                    failed++;
                }
            }
            Applied = false;
            savedLast = 0;
            return failed;
        }
    }


    /// <summary>The row tilemaps of one map as RowGroupSwitch sees them (the game's, or a model in the test program).</summary>
    internal interface IRowBinder : IRowOrders
    {
        /// <summary>Caches what the rows 1..last of this rows array need (called when grouping starts, not per frame).</summary>
        void Bind(object rows, int last);

        /// <summary>Forgets the cached rows.</summary>
        void Release();
    }

    /// <summary>
    /// When the rows are grouped (game-free, so that the test program can drive it): once per frame (Frame) and at every
    /// map start (Reset). Grouped only on big maps, at or below the configured scale (hysteresis: RowGrouper.Want), and
    /// only for the rows array and SortBase it was grouped for. A refusal (the rows do not look as expected) or any
    /// exception gives every row its game values back and switches the measure off for the session. Messages for the log
    /// are left in Info / Warning / Error (only on events, nothing is built per frame).
    /// </summary>
    internal sealed class RowGroupSwitch
    {
        /// <summary>Maps above this size are big.</summary>
        public const int GameSize = 400;

        public readonly RowGrouper Grouper = new RowGrouper();
        public bool Failed;
        public string Info, Warning, Error;

        private object boundRows;
        private int boundSortBase;
        private bool announced;

        public bool Applied { get { return Grouper.Applied; } }

        /// <summary>
        /// One frame: `rows` is the game's rows array (rowsLength its length), `size` GameMap.tilemapSize, `sortBase`
        /// Bridge.SortBase, `scale` the camera scale now.
        /// </summary>
        public void Frame(IRowBinder binder, object rows, int rowsLength, int size, int sortBase, float scale)
        {
            if (Failed)
                return;
            try
            {
                if (Grouper.Applied && (!ReferenceEquals(rows, boundRows) || size != Grouper.Last || sortBase != boundSortBase))
                    Ungroup(binder, "other rows");      // not expected: ResetTilemap has normally done it
                if (Failed)
                    return;                             // rows that could not be given back: nothing is touched again
                bool want = size > GameSize && rows != null && size < rowsLength && Grouper.Want(scale);
                if (want == Grouper.Applied)
                    return;
                if (!want)
                {
                    Ungroup(binder, null);
                    return;
                }
                binder.Bind(rows, size);
                boundRows = rows;
                boundSortBase = sortBase;
                string refused = Grouper.Apply(binder, size, sortBase);
                if (refused != null)
                {
                    Failed = true;
                    Release(binder);
                    Warning = "groups: terrain rows are not grouped for the rest of the session, they do not look as expected: " + refused;
                    return;
                }
                if (!announced)
                {
                    announced = true;
                    Info = "groups: terrain rows grouped by " + Grouper.Rows + " (" + size + " rows, camera scale " +
                           scale.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")";
                }
            }
            catch (Exception e)
            {
                Fail(binder, e);
            }
        }

        /// <summary>Map start (prefix of TilemapManager.ResetTilemap): every row gets the game's values back before the game
        /// puts rows aside, takes spare ones out and writes the orders anew.</summary>
        public void Reset(IRowBinder binder)
        {
            announced = false;
            if (!Grouper.Applied)
                return;
            try
            {
                Ungroup(binder, "map start");
            }
            catch (Exception e)
            {
                Fail(binder, e);
            }
        }

        /// <summary>A failure outside Frame / Reset (the caller's own reads): every row gets the game's values back and the
        /// measure is off for the session, as for a failure inside.</summary>
        public void Abort(IRowBinder binder, Exception e)
        {
            if (Failed && !Grouper.Applied)
                return;
            Fail(binder, e);
        }

        private void Ungroup(IRowBinder binder, string why)
        {
            int lost = Grouper.Restore(binder);
            Release(binder);
            if (lost > 0)
            {
                // such a row would refuse the next grouping anyway; off, so that nothing touches the rows again
                Failed = true;
                Error = "groups: " + lost + " terrain rows could not be given their sorting order back" + (why != null ? " (" + why + ")" : "") +
                        ", terrain may be drawn in the wrong order until the next map; grouping is off for the rest of the session";
            }
        }

        private void Release(IRowBinder binder)
        {
            boundRows = null;
            binder.Release();
        }

        private void Fail(IRowBinder binder, Exception e)
        {
            Failed = true;
            int lost = -1;
            try
            {
                lost = Grouper.Restore(binder);
            }
            catch (Exception)
            {
                // Restore tries every row by itself; this is only for a binder that fails as a whole
            }
            try
            {
                Release(binder);
            }
            catch (Exception)
            {
            }
            Error = "groups: terrain row grouping failed and is off for the rest of the session, rows are drawn as in the game" +
                    (lost != 0 ? " (" + (lost < 0 ? "not all" : lost.ToString()) + " rows could not be given back, terrain may be drawn in the wrong order until the next map)" : "") +
                    ": " + e;
        }
    }

#if !ROWGROUPS_TEST
    /// <summary>
    /// Performance with the camera far out on a big map: fewer draw calls (RowGrouper). Without any tick the user's 1200 map
    /// at scale 0.125 took 2,400 draw calls and 19 ms of render time, an empty map 40 and 4.6 ms, because tree and unit
    /// sprites sort between the terrain rows.
    ///
    /// At or below GroupRowsScale (and on big maps only) the rows are grouped; above 1.2 times that scale, at every map
    /// start (TilemapManager.ResetTilemap) and when anything fails, every row gets the game's sorting order and position
    /// back (RowGroupSwitch). GenerateTileMaps, the only place that writes the rows' order, starts with ResetTilemap, so the
    /// rows the game puts aside for later maps always carry the game's values. The hooks are only put in when the game's
    /// methods are the ones the numbers were taken from (IL fingerprints, GameShapes.RowGroups).
    /// </summary>
    internal static class RowGroups
    {
        /// <summary>Config: rows per group (1 = off) and the camera scale at or below which they are grouped (0 = never).</summary>
        public static int Rows = 1;
        public static float Scale;

        private static readonly RowGroupSwitch groups = new RowGroupSwitch();
        private static readonly GameRowOrders game = new GameRowOrders();

        public static void Hook(Harmony h)
        {
            if (Rows <= 1 || !(Scale > 0f))
            {
                Plugin.L.LogInfo("groups: terrain rows are not grouped (GroupRows = " + Rows + ", GroupRowsScale = " +
                                 Scale.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")");
                return;
            }
            try
            {
                groups.Grouper.Configure(Rows, Scale);
                BindingFlags bf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                Type tm = typeof(TilemapManager);
                MethodInfo filter = tm.GetMethod("filterRows", bf);
                MethodInfo reset = tm.GetMethod("ResetTilemap", bf);
                MethodInfo zoom = typeof(PerfectPixelWithZoom).GetMethod("getZoom", bf);
                if (filter == null || reset == null || zoom == null)
                    throw new MissingMemberException("TilemapManager.filterRows / ResetTilemap / PerfectPixelWithZoom.getZoom not found");
                // the rows' order formula, that nothing else writes or reads it, the objects' offsets (GameShapes.Checks)
                string problem = GameShapes.Problem(Bridge.Shapes, GameShapes.RowGroups);
                if (problem != null)
                    throw new InvalidOperationException(problem);
                h.Patch(reset, prefix: new HarmonyMethod(typeof(RowGroups), "BeforeReset"));
                // last, after the game's (or KeepRowMeshes') row switching of the same call
                h.Patch(filter, postfix: new HarmonyMethod(typeof(RowGroups), "AfterRows") { priority = Priority.Last });
                Plugin.L.LogInfo("groups: terrain rows grouped by " + Rows + " at camera scale " +
                                 Scale.ToString(System.Globalization.CultureInfo.InvariantCulture) + " and below (big maps)");
            }
            catch (Exception e)
            {
                Rows = 1;
                Plugin.L.LogWarning("groups: terrain row grouping not available, rows are drawn as in the game: " + e.Message);
            }
        }

        /// <summary>
        /// Postfix of TilemapManager.filterRows, which the game calls every frame (GameMap.experimentalRowManager). Groups or
        /// ungroups the rows when the scale crosses the threshold; otherwise only a few comparisons.
        /// </summary>
        public static void AfterRows(TilemapManager __instance)
        {
            if (groups.Failed)
                return;
            try
            {
                Tilemap[] rows = __instance.rowTileMaps;
                PerfectPixelWithZoom pz = PerfectPixelWithZoom.instance;
                float scale = ReferenceEquals(pz, null) ? 0f : pz.getZoom();
                // the map image export takes its picture with the game's own draw order, whatever the camera scale is
                // (its hold calls filterRows for the whole map every frame before the first picture band)
                if (ExportHold.Holding)
                    scale = 1f;
                groups.Frame(game, rows, rows != null ? rows.Length : 0, GameMap.tilemapSize, Bridge.SortBase, scale);
            }
            catch (Exception e)
            {
                // only the reads above can get here; RowGroupSwitch catches its own failures. The rows may be grouped
                // at this moment: give them back as for any other failure (Abort), not only switch off
                groups.Abort(game, e);
            }
            Report();
        }

        /// <summary>Prefix of TilemapManager.ResetTilemap (map start, editor size change).</summary>
        public static void BeforeReset()
        {
            groups.Reset(game);
            Report();
        }

        private static void Report()
        {
            if (groups.Info != null)
            {
                Plugin.L.LogInfo(groups.Info);
                groups.Info = null;
            }
            if (groups.Warning != null)
            {
                Plugin.L.LogWarning(groups.Warning);
                groups.Warning = null;
            }
            if (groups.Error != null)
            {
                Plugin.L.LogError(groups.Error);
                groups.Error = null;
            }
        }

        /// <summary>The game's row tilemaps, their renderers and transforms (cached when grouping starts, not per frame).</summary>
        private sealed class GameRowOrders : IRowBinder
        {
            private TilemapRenderer[] renderers = new TilemapRenderer[0];
            private Transform[] transforms = new Transform[0];

            public void Bind(object rowsArray, int last)
            {
                Tilemap[] rows = (Tilemap[])rowsArray;
                if (renderers.Length < last + 1)
                {
                    renderers = new TilemapRenderer[last + 1];
                    transforms = new Transform[last + 1];
                }
                for (int i = 1; i <= last; i++)
                {
                    TilemapRenderer r = rows[i].GetComponent<TilemapRenderer>();
                    if (r == null)
                        throw new InvalidOperationException("row " + i + " has no TilemapRenderer");
                    renderers[i] = r;
                    transforms[i] = rows[i].transform;
                }
            }

            public void Release()
            {
                Array.Clear(renderers, 0, renderers.Length);
                Array.Clear(transforms, 0, transforms.Length);
            }

            public bool Exists(int row)
            {
                // Unity's null: the row was destroyed with its scene
                return renderers[row] != null && transforms[row] != null;
            }

            public int Order(int row)
            {
                return renderers[row].sortingOrder;
            }

            public void SetOrder(int row, int value)
            {
                renderers[row].sortingOrder = value;
            }

            public float Depth(int row)
            {
                return transforms[row].localPosition.z;
            }

            public void SetDepth(int row, float z)
            {
                Transform t = transforms[row];
                Vector3 p = t.localPosition;
                p.z = z;
                t.localPosition = p;
            }
        }
    }
#endif
}

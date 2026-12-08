using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace BigMapMod
{
    /// <summary>
    /// Object limits of one engine (entries of the engine's tables) and what the game's Unity side needs for them.
    /// Free of game and Unity references: it is compiled into the Bridge (record buffer), the preloader patcher (which
    /// hands the limits of the session's largest engine to the Bridge) and the test program.
    ///
    /// Families (tools/limits.json): org = plants and other organic objects (trees, shrubs), rock = big rocks,
    /// bld = buildings, c4 = arrows, birds and effects. Units are not a family of the patch table: they stay at the
    /// game's 3000.
    /// </summary>
    public sealed class LimitSet
    {
        public const int GameOrg = 2000, GameRock = 2000, GameBld = 2000, GameC4 = 3000, GameUnit = 3000;

        public int Org = GameOrg, Rock = GameRock, Bld = GameBld, C4 = GameC4, Unit = GameUnit;

        /// <summary>The game's own numbers (every engine without raised limits).</summary>
        public static LimitSet Game { get { return new LimitSet(); } }

        /// <summary>From EnginePatcher.ObjectLimits (family name -> entries); families it does not name keep the game's number.</summary>
        public static LimitSet From(IDictionary<string, int> limits)
        {
            LimitSet l = new LimitSet();
            if (limits == null)
                return l;
            foreach (KeyValuePair<string, int> kv in limits)
                l.Set(kv.Key, kv.Value);
            return l;
        }

        private bool Set(string name, int value)
        {
            if (value <= 0)
                return false;
            switch (name)
            {
                case "org": Org = value; return true;
                case "rock": Rock = value; return true;
                case "bld": Bld = value; return true;
                case "c4": C4 = value; return true;
                case "unit": Unit = value; return true;
                default: return false;          // a family this code does not know about does not change anything here
            }
        }

        /// <summary>"org=18000,rock=2000,bld=16000,c4=9000,unit=3000" (the form the preloader passes in BIGMAP_LIMITS).</summary>
        public string Format()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("org=").Append(Org.ToString(CultureInfo.InvariantCulture));
            sb.Append(",rock=").Append(Rock.ToString(CultureInfo.InvariantCulture));
            sb.Append(",bld=").Append(Bld.ToString(CultureInfo.InvariantCulture));
            sb.Append(",c4=").Append(C4.ToString(CultureInfo.InvariantCulture));
            sb.Append(",unit=").Append(Unit.ToString(CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        /// <summary>The inverse of Format. Null for anything malformed (the caller then keeps what it has).</summary>
        public static LimitSet Parse(string s)
        {
            if (string.IsNullOrEmpty(s))
                return null;
            LimitSet l = new LimitSet();
            foreach (string part in s.Split(','))
            {
                int eq = part.IndexOf('=');
                int v;
                if (eq <= 0 || !int.TryParse(part.Substring(eq + 1).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ||
                    !l.Set(part.Substring(0, eq).Trim(), v))
                    return null;
            }
            return l;
        }

        /// <summary>The larger of two sets, family by family.</summary>
        public static LimitSet Max(LimitSet a, LimitSet b)
        {
            if (a == null) return b;
            if (b == null) return a;
            LimitSet l = new LimitSet();
            l.Org = Math.Max(a.Org, b.Org);
            l.Rock = Math.Max(a.Rock, b.Rock);
            l.Bld = Math.Max(a.Bld, b.Bld);
            l.C4 = Math.Max(a.C4, b.C4);
            l.Unit = Math.Max(a.Unit, b.Unit);
            return l;
        }

        /// <summary>True if every family fits into this set (a buffer sized for this set also holds the other one).</summary>
        public bool Covers(LimitSet other)
        {
            return other == null || (Org >= other.Org && Rock >= other.Rock && Bld >= other.Bld && C4 >= other.C4 && Unit >= other.Unit);
        }

        public bool Raised
        {
            get { return Org > GameOrg || Rock > GameRock || Bld > GameBld || C4 > GameC4 || Unit > GameUnit; }
        }

        // ---- the record buffer (GameMap.processTestMap reads 21 shorts per record) ----

        /// <summary>Records of room above the tile records in the game's buffers before limits were considered.</summary>
        public const int MinRecordRoom = 150000;
        /// <summary>Records that do not belong to one of the families: whitecaps (type 6) and wall fill-ins (type 7) are
        /// one per tile that has one, pixies (8, 9), the cursor (5) and the events and sounds (12 .. 25).</summary>
        public const int OtherRecords = 50000;
        /// <summary>Safety factor on the per-object counts below.</summary>
        public const int Safety = 2;
        /// <summary>Records per unit: the unit (2), teleport offset (53), flag/health/oil/target (51), next position (52).</summary>
        public const int RecordsPerUnit = 4;
        /// <summary>Records per c4 entry: the object (3) and its shadow (3 with id + 10000).</summary>
        public const int RecordsPerC4 = 2;
        /// <summary>Records per building (4: one per animation slot; the engine has 61 slots per building, the game's
        /// maps send 0.65 to 1.32 per building at a full refresh). Assumed, not a bound: used only for the estimate
        /// ObjectRecords (log/diagnostics), not for the buffer (see MaxRecordsPerBuilding).</summary>
        public const int RecordsPerBuilding = 6;

        /// <summary>Records one tick can need for the objects of an engine with these limits, before the safety factor.</summary>
        public long ObjectRecords()
        {
            return (long)Org + Rock + (long)RecordsPerUnit * Unit + (long)RecordsPerC4 * C4 + (long)RecordsPerBuilding * Bld;
        }

        /// <summary>
        /// Building-animation records one building can have in one tick: its keys are slot * L + building with slot
        /// 0..60 (pool D has 61 * L entries; int_poold slots_static: tile animations use slots 25..60), and a key makes
        /// at most one record per tick (emitter: changed picture; sweep: delete). This is a code bound, not an estimate:
        /// single buildings of the game's maps already show 12 to 17 live keys (granary, brewer, mill).
        /// </summary>
        public const int MaxRecordsPerBuilding = 61;

        /// <summary>
        /// Records of room above the tile records: the room the game's limits always had (150000, the buffers of the
        /// mod before object limits), plus, for every entry ABOVE the game's limits, the code bound of the records that
        /// entry can send in one tick (plant 1, rock 1, unit 4, c4 2, building 61). Factor 1 gives exactly the old
        /// buffer; a raised engine is never less safe per extra entry than the game's own tables.
        /// (Checker's correction: the earlier max(150000, 50000 + 2 * ObjectRecords()) assumed 6 records per building
        /// and left room for about 15 per building at 1200, so a full refresh of many granaries could overflow it.)
        /// </summary>
        public long RecordRoom()
        {
            long extra = (long)Math.Max(0, Org - GameOrg) + Math.Max(0, Rock - GameRock)
                       + (long)RecordsPerUnit * Math.Max(0, Unit - GameUnit)
                       + (long)RecordsPerC4 * Math.Max(0, C4 - GameC4)
                       + (long)MaxRecordsPerBuilding * Math.Max(0, Bld - GameBld);
            return MinRecordRoom + extra;
        }

        /// <summary>Tile records of a map of size n (one per tile at most).</summary>
        public static long TileRecords(int n)
        {
            return (long)n * (n / 2 + 1);
        }

        /// <summary>Length of each of the game's record buffers in shorts (the game's own: 5,250,000).</summary>
        public static int BufferShorts(int maxSize, LimitSet limits)
        {
            long room = (limits ?? Game).RecordRoom();
            long v = Math.Max(5250000L, 21L * (TileRecords(maxSize) + room));
            return (int)Math.Min(v, int.MaxValue);
        }

        // ---- the game's sprite pools (ObjectPool: pool 0 "general" 16000, pool 1 "org" 4000) ----

        public const int GameGeneralPool = 16000, GameOrgPool = 4000;
        /// <summary>Sprites per unit: body plus up to six extra sprites (GameMap.addUpdateChimp gameObject2..7).</summary>
        public const int SpritesPerUnit = 7;
        /// <summary>Sprites per c4 entry: the object and its shadow.</summary>
        public const int SpritesPerC4 = 2;
        /// <summary>Sprites per building: one per animation slot plus the sub-special. Assumed, see RecordsPerBuilding.</summary>
        public const int SpritesPerBuilding = 6;
        /// <summary>The game's budget for things that come per tile (whitecaps in the org pool; wall fill-ins and pixies
        /// in the general pool) on a 400 map; it grows with the map area.</summary>
        public const int PerTileBudget = 2000;

        /// <summary>ceil(n^2 / 400^2): the map area in units of a 400 map, the same rounding as the limits.</summary>
        public static int Area(int n)
        {
            long a = ((long)n * n + 159999) / 160000;
            return (int)Math.Max(1, a);
        }

        /// <summary>
        /// Upper bound for the general pool: every unit with all its sprites, every c4 entry with its shadow, the
        /// building animations, the per-tile things and the two cursor sprites. Never below the game's 16000.
        /// </summary>
        public int GeneralPoolCeiling(int n)
        {
            long v = (long)SpritesPerUnit * Unit + (long)SpritesPerC4 * C4 + (long)SpritesPerBuilding * Bld + (long)PerTileBudget * Area(n) + 2;
            return (int)Math.Min(Math.Max(GameGeneralPool, v), 1 << 24);
        }

        /// <summary>Upper bound for the org pool: every plant (and rock) plus whitecaps. Never below the game's 4000.</summary>
        public int OrgPoolCeiling(int n)
        {
            long v = (long)Org + Rock + (long)PerTileBudget * Area(n);
            return (int)Math.Min(Math.Max(GameOrgPool, v), 1 << 24);
        }

        public int PoolCeiling(int pool, int n)
        {
            return pool == 0 ? GeneralPoolCeiling(n) : OrgPoolCeiling(n);
        }

        /// <summary>Objects to add to an empty pool of `count` objects: an eighth of it, at least 1000 and at most 4000,
        /// never beyond the ceiling. 0 = the ceiling is reached.</summary>
        public static int GrowBatch(int count, int ceiling)
        {
            if (count >= ceiling)
                return 0;
            int n = Math.Min(4000, Math.Max(1000, count / 8));
            return Math.Min(n, ceiling - count);
        }

        /// <summary>The pool's array with room for n more objects; the old entries are kept at their places.</summary>
        public static T[] Enlarge<T>(T[] pool, int count, int n)
        {
            T[] bigger = new T[count + n];
            if (pool != null)
                Array.Copy(pool, bigger, Math.Min(pool.Length, bigger.Length));
            return bigger;
        }
    }
}

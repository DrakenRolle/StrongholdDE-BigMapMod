using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace BigMapMod
{
    /// <summary>
    /// The game's sprite pools on big maps with raised object limits.
    ///
    /// ObjectPool.Start fills two pools at game start: pool 0 ("general": units with their extra sprites, arrows and
    /// other c4 objects with their shadows, building animations, wall fill-ins, pixies, the two cursor sprites) with
    /// 16000 GameObjects and pool 1 ("org": plants and whitecaps) with 4000. The engine of a big map has up to 18000
    /// plants, 16000 buildings and 9000 c4 entries, and with the camera far out the game shows nearly all of them at
    /// once. When a pool is empty GetObjectForType writes "Pool Empty" to the log and returns null; the object stays
    /// invisible and every later update of it asks again (thousands of log calls per tick).
    ///
    /// Grow on demand: a prefix of GetObjectForType adds another batch of objects to a pool that is empty, but only
    /// while a big-map engine is active (Bridge.Stride > 400) and only up to a ceiling from the limits of the active
    /// engine (LimitSet.GeneralPoolCeiling / OrgPoolCeiling). The objects are made exactly as fillObjectPools makes
    /// them at start (Instantiate of the pool's prefab, the prefab's name, the game's own poolThisObject, the default
    /// material) and the pool's entry (array, Count) grows first, so a grown object cannot be told from the first
    /// ones. At the ceiling the prefix writes one warning and returns null without the game's log line. A session that
    /// never runs a big map, and every 400 map, runs the game's method unchanged (the prefix returns at its first test).
    ///
    /// The prefix is only put in when the pool methods are exactly the ones it was written for (IL fingerprints the
    /// preloader computed, pinned in GameShapes). When they are not, the preloader has already sized the pools at start
    /// for the session's largest engine instead (ShapeScan.SizePoolsAtStart), and the prefix stays off.
    /// </summary>
    internal static class PoolGrow
    {
        private static Action<ObjectPool, int, GameObject, int, int, int> poolThis;
        private static volatile int[] ceilings;         // per pool, for the active engine; null = do not grow
        private static volatile int activeSize = 400;
        private static readonly bool[] warned = new bool[2];
        private static bool failed;

        /// <summary>Objects added per pool in this session (diagnostics).</summary>
        public static readonly int[] Added = new int[2];

        public static void Hook(Harmony h)
        {
            BindingFlags bf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            Type pool = typeof(ObjectPool);
            MethodInfo get = pool.GetMethod("GetObjectForType", bf, null, new[] { typeof(int), typeof(string), typeof(int), typeof(int) }, null);
            MethodInfo put = pool.GetMethod("poolThisObject", bf, null, new[] { typeof(int), typeof(GameObject), typeof(int), typeof(int), typeof(int) }, null);
            MethodInfo fill = pool.GetMethod("fillObjectPools", bf);
            FieldInfo entries = pool.GetField("Entries", bf);
            if (fill != null)
                TimeFill(h, fill);
            int[] atStart = GameShapes.PoolsAtStart(Bridge.Shapes);
            if (atStart != null)
            {
                Plugin.L.LogWarning("pools: the preloader sized the sprite pools at start (general " + atStart[0] + ", org " + atStart[1] +
                                    " objects); they do not grow on demand in this session");
                return;
            }
            if (get == null || put == null || fill == null || entries == null || entries.FieldType != typeof(ObjPoolEntry[,]) || get.ReturnType != typeof(GameObject))
                throw new MissingMemberException("ObjectPool.GetObjectForType / poolThisObject / fillObjectPools / Entries look different than expected");
            string problem = GameShapes.Problem(Bridge.Shapes, GameShapes.Pools);
            if (problem != null)
                throw new InvalidOperationException(problem);
            poolThis = (Action<ObjectPool, int, GameObject, int, int, int>)Delegate.CreateDelegate(typeof(Action<ObjectPool, int, GameObject, int, int, int>), put);
            h.Patch(get, prefix: new HarmonyMethod(typeof(PoolGrow), "BeforeGet"));
            Plugin.L.LogInfo("pools: the sprite pools grow on demand on big maps");
        }

        private static System.Diagnostics.Stopwatch fillTime;

        /// <summary>Measures ObjectPool.fillObjectPools (the start cost of the pools; diagnostics only, any game version).</summary>
        private static void TimeFill(Harmony h, MethodInfo fill)
        {
            try
            {
                h.Patch(fill, prefix: new HarmonyMethod(typeof(PoolGrow), "BeforeFill"), postfix: new HarmonyMethod(typeof(PoolGrow), "AfterFill"));
            }
            catch (Exception e)
            {
                Plugin.L.LogWarning("pools: the start cost of the pools is not measured: " + e.Message);
            }
        }

        public static void BeforeFill()
        {
            fillTime = System.Diagnostics.Stopwatch.StartNew();
        }

        public static void AfterFill(ObjPoolEntry[,] ___Entries)
        {
            try
            {
                if (fillTime == null)
                    return;
                long ms = fillTime.ElapsedMilliseconds;
                fillTime = null;
                ObjPoolEntry[,] e = ___Entries;
                string sizes = e != null && e.GetLength(0) >= 2 && e.GetLength(1) >= 1 ? "general " + e[0, 0].Count + ", org " + e[1, 0].Count + " objects" : "sizes unknown";
                Plugin.L.LogInfo("pools: the game filled its sprite pools (" + sizes + ") in " + ms + " ms");
            }
            catch (Exception)
            {
            }
        }

        /// <summary>The engine for this map size receives the game's calls from now on (limits null: the game's).</summary>
        public static void Activate(int size, LimitSet limits)
        {
            activeSize = size;
            warned[0] = warned[1] = false;              // one warning per engine that is switched to
            if (size <= 400 || poolThis == null)
            {
                ceilings = null;
                return;
            }
            LimitSet l = limits ?? LimitSet.Game;
            ceilings = new[] { l.GeneralPoolCeiling(size), l.OrgPoolCeiling(size) };
            Plugin.L.LogInfo("pools: ceilings for map size " + size + ": general " + ceilings[0] + ", org " + ceilings[1]);
        }

        /// <summary>Prefix of ObjectPool.GetObjectForType (main thread). Parameter names are the game's.</summary>
        public static bool BeforeGet(ObjectPool __instance, int poolNo, string objectType, ObjPoolEntry[,] ___Entries, ref GameObject __result)
        {
            if (Bridge.Stride <= 400)
                return true;                                // the game's pools as they are
            int[] c = ceilings;
            ObjPoolEntry[,] e = ___Entries;
            if (c == null || failed || e == null || poolNo < 0 || poolNo >= c.Length || poolNo >= e.GetLength(0) || e.GetLength(1) < 1 ||
                e[poolNo, 0].objectsInPool > 0)
                return true;
            try
            {
                return Grow(__instance, e, poolNo, objectType, c[poolNo], ref __result);
            }
            catch (Exception ex)
            {
                failed = true;
                Plugin.L.LogError("pools: growing failed, the pools keep their size from now on: " + ex);
                return true;
            }
        }

        private static bool Grow(ObjectPool pool, ObjPoolEntry[,] e, int poolNo, string objectType, int ceiling, ref GameObject result)
        {
            UnityEngine.Object prefab = e[poolNo, 0].Prefab;
            if (prefab == null || prefab.name != objectType)
                return true;                                // the game's method decides (and says "Pool Empty")
            int count = e[poolNo, 0].Count;
            int n = LimitSet.GrowBatch(count, ceiling);
            if (n <= 0)
            {
                if (!warned[poolNo])
                {
                    warned[poolNo] = true;
                    Plugin.L.LogWarning("pools: the " + (poolNo == 0 ? "general" : "org") + " sprite pool has reached its ceiling of " + ceiling +
                                        " objects (map size " + activeSize + "); objects beyond it are not shown. This warning is written once per map size switched to.");
                }
                result = null;
                return false;                               // what the game's method returns, without a log line per object
            }
            // First the entry, so that poolThisObject has room for the new objects; then the objects, as fillObjectPools
            // makes them: Instantiate, the prefab's name, poolThisObject (inactive, under the free container, counted
            // in), the default material.
            e[poolNo, 0].pool = LimitSet.Enlarge(e[poolNo, 0].pool, count, n);
            e[poolNo, 0].Count = count + n;
            int before = e[poolNo, 0].objectsInPool;
            for (int k = 0; k < n; k++)
            {
                GameObject go = (GameObject)UnityEngine.Object.Instantiate(prefab);
                go.name = prefab.name;
                poolThis(pool, poolNo, go, 0, -1, -1);
                spriteLoader.instance.setDefaultMaterial(go);
            }
            int got = e[poolNo, 0].objectsInPool - before;
            Added[poolNo] += got;
            Plugin.L.LogInfo("pools: " + (poolNo == 0 ? "general" : "org") + " sprite pool " + count + " -> " + (count + n) +
                             " objects (map size " + activeSize + ", ceiling " + ceiling + ")");
            if (got != n)
                throw new InvalidOperationException("the pool took " + got + " of " + n + " new objects");
            return true;                                    // the game's method hands out one of them
        }
    }

    /// <summary>
    /// The editor's counters of buildings and rocks on engines with raised limits. The engine writes one value (the
    /// plant limit - 1) into structs_limit, orgs_limit and minerals_limit of its return data (code at 0x11cd74), which
    /// was right while all three limits were 2000. A postfix of EngineInterface.CopyPlayStateStruct puts the limits of
    /// the active engine into the two that differ. Display only: the game reads these fields nowhere else
    /// (OnScreenText "x/limit").
    /// </summary>
    internal static class LimitsDisplay
    {
        private static volatile LimitSet active;

        public static void Hook(Harmony h)
        {
            BindingFlags bf = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            MethodInfo copy = typeof(EngineInterface).GetMethod("CopyPlayStateStruct", bf);
            if (copy == null || copy.ReturnType != typeof(EngineInterface.PlayState))
                throw new MissingMemberException("EngineInterface.CopyPlayStateStruct not found");
            h.Patch(copy, postfix: new HarmonyMethod(typeof(LimitsDisplay), "AfterCopy"));
        }

        public static void Activate(int size, LimitSet limits)
        {
            active = size > 400 && limits != null && limits.Raised ? limits : null;
        }

        /// <summary>Postfix (simulation thread, inside the engine lock).</summary>
        public static void AfterCopy(EngineInterface.PlayState __result)
        {
            LimitSet l = active;
            if (l == null || __result == null)
                return;
            int shared = __result.orgs_limit;
            if (shared != l.Org - 1)
                return;                                     // not the value this was written for: leave it
            if (__result.structs_limit == shared && l.Bld != l.Org)
                __result.structs_limit = (short)Math.Min(short.MaxValue, l.Bld - 1);
            if (__result.minerals_limit == shared && l.Rock != l.Org)
                __result.minerals_limit = (short)Math.Min(short.MaxValue, l.Rock - 1);
        }
    }
}

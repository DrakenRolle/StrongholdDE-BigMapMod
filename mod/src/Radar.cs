using System;
using System.Reflection;
using HarmonyLib;
using Stronghold1DE;
using UnityEngine;

namespace BigMapMod
{
    /// <summary>
    /// RadarOnlyWhenChanged. For every engine buffer the game takes its radar picture over (processTestMap keeps the
    /// buffer's array in GameMap.lastRadarMap), and GameMap.ApplyRadarMap, once per frame with a buffer, hands it to the
    /// radar texture with SetPixelData and Apply and gives the texture to the UI again (MainViewModel.TestRadarMap). The
    /// radar rarely changes from one tick to the next, but every upload costs a sync with the render thread, which is
    /// busy for 100 ms and more when the camera is far out on a big map.
    ///
    /// The prefix does what ApplyRadarMap does, with one difference: when the bytes are those of the last upload to this
    /// texture, SetPixelData and Apply are left out (TestRadarMap and lastRadarMap = null still happen). The bytes are
    /// copied first and the texture gets the copy: the buffer has already gone back to the engine's pool when the game
    /// uploads it, so the engine may be writing it at that moment, and the copy is what the texture then really holds.
    /// Anything else that writes the texture (wipeRadar, a new texture from SetRadarTexturePixelSize, a map start, any
    /// other Apply that raises the texture's updateCount) makes the next call upload again.
    /// Only installed when ApplyRadarMap and the users of the radar fields are the ones it was written for (fingerprints);
    /// any failure gives the game its method back for the rest of the session and logs one line.
    /// </summary>
    internal static class RadarUpload
    {
        /// <summary>Config switch. Also cleared when the game does not look as expected or something fails.</summary>
        public static bool Enabled;

        /// <summary>Counters for the diagnostic log: uploads left out, uploads done by this hook.</summary>
        public static long Skipped, Uploads;

        private static readonly RadarBytes bytes = new RadarBytes();
        private static AccessTools.FieldRef<GameMap, byte[]> lastRadarMap;
        private static AccessTools.FieldRef<GameMap, Texture2D> radarTexture;
        private static Texture2D texture;               // the texture the last upload went to (null: none known)
        private static uint updates;                    // its updateCount right after that upload

        public static void Hook(Harmony h)
        {
            if (!Enabled)
            {
                Plugin.L.LogInfo("radar: uploaded for every game tick as in the game (RadarOnlyWhenChanged = false)");
                return;
            }
            try
            {
                BindingFlags bf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                Type gm = typeof(GameMap);
                MethodInfo apply = gm.GetMethod("ApplyRadarMap", bf);
                MethodInfo wipe = gm.GetMethod("wipeRadar", bf);
                if (apply == null || wipe == null)
                    throw new MissingMemberException("GameMap.ApplyRadarMap / wipeRadar not found");
                // ApplyRadarMap as written for, and who else reads or writes the radar texture and the buffer (GameShapes.Checks)
                string problem = GameShapes.Problem(Bridge.Shapes, GameShapes.RadarUpload);
                if (problem != null)
                    throw new InvalidOperationException(problem);
                lastRadarMap = AccessTools.FieldRefAccess<GameMap, byte[]>("lastRadarMap");
                radarTexture = AccessTools.FieldRefAccess<GameMap, Texture2D>("radarTexture");
                h.Patch(wipe, prefix: new HarmonyMethod(typeof(RadarUpload), "BeforeWipe"));
                h.Patch(apply, prefix: new HarmonyMethod(typeof(RadarUpload), "BeforeApply"));
                Plugin.L.LogInfo("radar: uploaded only when it changed (RadarOnlyWhenChanged)");
            }
            catch (Exception e)
            {
                Enabled = false;
                Plugin.L.LogWarning("radar: upload only when changed not available, the game uploads it for every tick: " + e.Message);
            }
        }

        /// <summary>A map is created or loaded: the texture's contents are not known any more.</summary>
        public static void MapStarting()
        {
            Forget();
        }

        private static void Forget()
        {
            texture = null;
            bytes.Forget();
        }

        /// <summary>Prefix of GameMap.wipeRadar, which writes zeros into the texture.</summary>
        public static void BeforeWipe()
        {
            Forget();
        }

        /// <summary>Replaces GameMap.ApplyRadarMap (see the class). The game's method runs whenever anything is unusual.</summary>
        public static bool BeforeApply(GameMap __instance)
        {
            if (!Enabled)
                return true;
            try
            {
                byte[] data = lastRadarMap(__instance);
                if (data == null)
                    return true;                        // the game's method does nothing
                Texture2D t = radarTexture(__instance);
                int count = ReferenceEquals(t, null) || t.format != TextureFormat.BGRA32 || t.mipmapCount != 1 ? -1 : t.width * t.height * 4;
                if (count < 0 || data.Length < count)
                {
                    Forget();                           // the game's method, which fails or uploads as always
                    return true;
                }
                if (ReferenceEquals(t, texture) && t.updateCount == updates && bytes.Same(data, count))
                {
                    Skipped++;
                }
                else
                {
                    Forget();
                    bytes.Uploaded(data, count);
                    t.SetPixelData(bytes.Data, 0);
                    t.Apply();
                    texture = t;
                    updates = t.updateCount;
                    Uploads++;
                }
                MainViewModel.Instance.TestRadarMap();
                lastRadarMap(__instance) = null;
                return false;
            }
            catch (Exception e)
            {
                // the game's method runs now and from here on (it repeats whatever of the above already happened)
                Enabled = false;
                Forget();
                Plugin.L.LogError("radar: upload only when changed failed and is off for the rest of the session: " + e);
                return true;
            }
        }
    }
}

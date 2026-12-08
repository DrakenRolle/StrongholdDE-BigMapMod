using System;
using System.Collections.Generic;
using System.IO;
using BepInEx;
using BepInEx.Logging;
using Mono.Cecil;

namespace BigMapMod
{
    /// <summary>BepInEx preloader entry point (BepInEx/patchers). The work is done in <see cref="PatchCore"/>.</summary>
    public static class BigMapPreloader
    {
        public const string ConfigFile = "de.bigmapmod.cfg";
        public const int DefaultSize = 800;

        private static readonly ManualLogSource Log = Logger.CreateLogSource("BigMapMod.Patcher");

        public static IEnumerable<string> TargetDLLs { get; } = new[] { "Assembly-CSharp.dll" };

        /// <summary>Reads "MapSize" from the plugin's config file (the plugin creates it on first start).</summary>
        public static int ReadConfiguredSize()
        {
            try
            {
                string cfg = Path.Combine(Paths.ConfigPath, ConfigFile);
                if (File.Exists(cfg))
                {
                    foreach (string raw in File.ReadAllLines(cfg))
                    {
                        string line = raw.Trim();
                        if (line.StartsWith("MapSize", StringComparison.OrdinalIgnoreCase) && line.Contains("="))
                        {
                            int n;
                            if (int.TryParse(line.Substring(line.IndexOf('=') + 1).Trim(), out n))
                                return n;
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Log.LogWarning("could not read " + ConfigFile + ": " + e.Message);
            }
            return DefaultSize;
        }

        /// <summary>
        /// Object limits of the engine for the configured size, from the patch table the plugin builds its engines
        /// from (the largest engine of the session: the limits never shrink with the size). The game's limits if the
        /// table has none or cannot be read; the plugin then refuses engines with raised limits, because the record
        /// buffers would be too small for them.
        /// </summary>
        public static LimitSet ReadLimits(int size)
        {
            string table = Path.Combine(Path.Combine(Paths.PluginPath, "BigMapMod"), "patch_table.bin");
            try
            {
                if (File.Exists(table))
                    return LimitSet.From(EnginePatcher.ObjectLimits(File.ReadAllBytes(table), size));
                Log.LogWarning(table + " is missing: record buffers are sized for the game's object limits");
            }
            catch (Exception e)
            {
                Log.LogWarning("could not read the object limits from " + table + ": " + e.Message);
            }
            return LimitSet.Game;
        }

        /// <summary>
        /// Size gate for the game's file lists in a session whose largest engine has map size `size`: twice the save-file
        /// buffer of that engine (the engine assembles a whole file in that buffer, so no file it writes is larger; the
        /// factor 2 covers a packer that expands incompressible data, the file header, and a patch table with more raised
        /// families than read here). Never below the game's 5,000,000. If the patch table cannot be read: the buffer
        /// without object limits times 3 (at 1200: 67.5 MB, above the 37.2 MB of the largest engine of today's table).
        /// </summary>
        public static int FileLimit(int size)
        {
            long buffer = 0, factor = 2;
            try
            {
                string table = Path.Combine(Path.Combine(Paths.PluginPath, "BigMapMod"), "patch_table.bin");
                buffer = EnginePatcher.SaveBufferBytes(File.ReadAllBytes(table), size);
            }
            catch (Exception)
            {
                buffer = EnginePatcher.GameSaveBuffer * size * size / 160000;
                factor = 3;
            }
            return (int)Math.Min(int.MaxValue, Math.Max(PatchCore.GameFileLimit, factor * buffer));
        }

        public static void Patch(ref AssemblyDefinition assembly)
        {
            string bridge = Path.Combine(Path.Combine(Paths.PluginPath, "BigMapMod"), "BigMapMod.Bridge.dll");
            string original = Path.Combine(Paths.ManagedPath, "Assembly-CSharp.dll");
            int size = ReadConfiguredSize();
            try
            {
                if (!File.Exists(bridge))
                    throw new FileNotFoundException("BigMapMod.Bridge.dll is missing in BepInEx/plugins/BigMapMod");
                if (size <= 400 || size > 1200 || size % 80 != 0)
                    throw new InvalidOperationException("MapSize " + size + " is not usable (multiple of 80 between 480 and 1200)");
                PatchCore.Run(assembly, bridge, delegate (string s) { Log.LogInfo(s); });
                LimitSet limits = ReadLimits(size);
                // IL fingerprints for the plugin's hooks, on the assembly as the game gets it (ShapeScan.cs); sizes the
                // sprite pools at start if they will not be able to grow
                string shapes = ShapeScan.Run(assembly.MainModule, size, limits, delegate (string s) { Log.LogInfo(s); },
                                              delegate (string s) { Log.LogWarning(s); }, delegate (string s) { Log.LogError(s); });
                // the file lists of the game must show the files a big-map engine writes (an optional step: a failure
                // here must not switch the whole mod off)
                try
                {
                    PatchCore.RaiseFileLimit(assembly.MainModule, FileLimit(size), delegate (string s) { Log.LogInfo(s); },
                                             delegate (string s) { Log.LogError(s); });
                }
                catch (Exception e)
                {
                    Log.LogError("file size limit NOT raised (" + e.Message + "): maps and saved games larger than 5,000,000 bytes stay " +
                                 "hidden in the game's lists");
                }
                // The bridge reads these when the game first touches it; the plugin checks BIGMAP_PATCHED.
                Environment.SetEnvironmentVariable("BIGMAP_SIZE", size.ToString());
                Environment.SetEnvironmentVariable("BIGMAP_LIMITS", limits.Format());
                Environment.SetEnvironmentVariable("BIGMAP_SHAPES", shapes);
                Environment.SetEnvironmentVariable("BIGMAP_PATCHED", "1");
                Log.LogInfo("Assembly-CSharp prepared for map size " + size + ", object limits " + limits.Format() +
                            ": record buffers of " + LimitSet.BufferShorts(size, limits) + " shorts (" +
                            limits.RecordRoom() + " records for objects)");
            }
            catch (Exception e)
            {
                Log.LogError("Patching failed, the game runs unmodified: " + e);
                Environment.SetEnvironmentVariable("BIGMAP_PATCHED", null);
                Environment.SetEnvironmentVariable("BIGMAP_SIZE", null);
                Environment.SetEnvironmentVariable("BIGMAP_LIMITS", null);
                Environment.SetEnvironmentVariable("BIGMAP_SHAPES", null);
                // throw away the half patched assembly
                assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(File.ReadAllBytes(original)));
            }
        }
    }
}

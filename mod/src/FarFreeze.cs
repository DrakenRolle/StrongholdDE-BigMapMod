using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
#if !FARFREEZE_TEST
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using HarmonyLib;
#endif

namespace BigMapMod
{
    /// <summary>
    /// Machine code of the "animations stand still far out" hook (see FarFreeze below). Free of game references so
    /// that the test program can compare it with the prototype in work/zoom/fz_anim/tools/_fzhook.py.
    ///
    /// Two places in the engine read the wall clock (timeGetTime) for nothing but animation:
    ///   TimerSite, in the draw's timer step: the animation of the terrain (sea, rivers, the chevrons of the sea
    ///     edge ...). Each of its timers steps when "now - last >= interval" and then sets last = now.
    ///   PlantSite, in the plant pass: the frame of every plant moves on when its period has passed since its last
    ///     frame (and its stamp becomes now).
    /// Far out on a big map with sea, these two make most of what the engine sends: about 3,400 terrain tiles and
    /// 5,000 tree images per picture, and every changed terrain tile makes the game rebuild its whole row.
    ///
    /// Each call becomes a call of a small stub that reads the clock through the same import slot. With its flag
    /// clear the stub remembers the value and returns it (the engine sees the real clock, as before). With its flag
    /// set it returns the value it remembered: for these two places the clock stands still, so no timer and no plant
    /// frame becomes due. When the flag is cleared again every timer and every plant takes exactly one step (they
    /// set last = now, they do not catch up the missed steps) and then run as before.
    ///
    /// What the two clocks drive is picture state: the timers are read only by the draw, the plant frame only by the
    /// plant's image functions and the draw (the plant's state changes count ticks, not the clock). Both already
    /// follow the wall clock in the unmodified game, so they differ between two runs anyway. Checked in the engine
    /// offline: with and without the freeze over 1,200 ticks, units, buildings and everything else the game is sent
    /// are the same; only images of plants, terrain tiles and white caps differ (work/zoom/fz_anim).
    /// </summary>
    internal static class FreezeHook
    {
        [DllImport("kernel32", SetLastError = true)]
        private static extern bool VirtualProtect(IntPtr address, UIntPtr size, uint protect, out uint oldProtect);

        [DllImport("kernel32")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32")]
        private static extern bool FlushInstructionCache(IntPtr process, IntPtr address, UIntPtr size);

        // Addresses in the engine's code, image relative (the patcher never moves code).
        /// <summary>call [timeGetTime] in the draw's animation timer step (0x20df0).</summary>
        public const int TimerSite = 0x20df9;
        /// <summary>call [timeGetTime] in the plant pass (0xaee80).</summary>
        public const int PlantSite = 0xaeea4;
        public static readonly int[] Sites = { TimerSite, PlantSite };

        /// <summary>
        /// Code around the two sites that must be there (instructions without data addresses in them, so the same
        /// in every engine the patcher builds): rva, bytes.
        /// </summary>
        private static readonly int[] ExpectAt = { 0x20df0, 0x20dff, 0xaee98, 0xaeea1, 0xaeeaa };
        private static readonly byte[][] Expect =
        {
            new byte[] { 0x40, 0x53, 0x48, 0x83, 0xec, 0x20, 0x48, 0x8b, 0xd9 },     // push rbx / sub rsp, 0x20 / mov rbx, rcx
            new byte[] { 0x45, 0x33, 0xc0, 0x8b, 0xd0 },                             // xor r8d, r8d / mov edx, eax
            new byte[] { 0x44, 0x8b, 0xf7 },                                         // mov r14d, edi
            new byte[] { 0x48, 0x8b, 0xd9 },                                         // mov rbx, rcx
            new byte[] { 0x8b, 0x35 },                                               // mov esi, [rip + x]
        };

        public const int DataSize = 16;                 // int flag terrain, int flag plants, uint held terrain, uint held plants
        public const int StubSize = 48;                 // one stub per site, in the order of Sites
        private const int SiteBytes = 6;                // call qword [rip + slot]

        /// <summary>
        /// The zoom moves in small steps over a fifth of a second and passes the threshold once per zoom step, but a
        /// camera standing right at it must not switch on every tick: the animations start again only when the scale
        /// is clearly above the threshold.
        /// </summary>
        public const float ReleaseFactor = 1.1f;

        /// <summary>
        /// The rule of FarFreeze: should the animations stand still at this camera scale (0: unknown)? "At or below"
        /// with a little room: the game's Lerp ends a zoom step a rounding error away from the table value (0.35 to 0.25
        /// can end at 0.25000003).
        /// </summary>
        public static bool Wanted(bool frozen, float scale, float threshold)
        {
            return threshold > 0f && scale > 0f && scale <= (frozen ? threshold * ReleaseFactor : threshold * 1.001f);
        }

        /// <summary>Reads one byte of an engine image at an image relative address (loaded module or file).</summary>
        internal delegate byte ByteAt(int rva);

        /// <summary>The hook in one loaded engine.</summary>
        internal sealed class Engine
        {
            public IntPtr Module;
            public IntPtr Data;                         // DataSize bytes, the code follows
            public int Slot;                            // image relative: the import slot of timeGetTime
            public byte[][] Original;                   // the bytes of each site before the hook
            public bool Installed;

            /// <summary>Which clocks stand still. Set it before the tick (the engine reads the flags at the sites).</summary>
            public void Set(bool terrain, bool plants)
            {
                Marshal.WriteInt32(Data, 0, terrain ? 1 : 0);
                Marshal.WriteInt32(Data, 4, plants ? 1 : 0);
            }

            public bool Terrain { get { return Marshal.ReadInt32(Data, 0) != 0; } }
            public bool Plants { get { return Marshal.ReadInt32(Data, 4) != 0; } }
            /// <summary>The clock value the terrain animation sees while it stands still (0: none seen yet).</summary>
            public uint HeldTerrain { get { return (uint)Marshal.ReadInt32(Data, 8); } }
            public uint HeldPlants { get { return (uint)Marshal.ReadInt32(Data, 12); } }
        }

        /// <summary>
        /// One stub. Windows x64: the stub is called instead of the import (rsp is 8 off the 16 byte alignment), so
        /// it reserves 0x28 bytes (alignment and the callee's shadow space) around its own call of the clock. It
        /// changes rax, rdx and the flags beyond what timeGetTime may change anyway (rax, rcx, rdx, r8 to r11), which
        /// the callers treat as lost at a call.
        ///   eax = timeGetTime()
        ///   if (flag != 0 and held != 0) return held      (0 = no value seen yet: then the real one)
        ///   held = eax; return eax
        /// </summary>
        public static byte[] Stub(long start, long flag, long held, long slot)
        {
            List<byte> c = new List<byte>();
            Raw(c, 0x48, 0x83, 0xec, 0x28);                             // sub rsp, 0x28
            Rel(c, start, slot, 0, 0xff, 0x15);                         // call [slot]         the real clock
            Raw(c, 0x48, 0x83, 0xc4, 0x28);                             // add rsp, 0x28
            Rel(c, start, flag, 1, 0x83, 0x3d); c.Add(0x00);            // cmp dword [flag], 0
            Raw(c, 0x74, 0x0d);                                         // je store
            Rel(c, start, held, 0, 0x8b, 0x15);                         // mov edx, [held]
            Raw(c, 0x85, 0xd2);                                         // test edx, edx
            Raw(c, 0x74, 0x03);                                         // je store
            Raw(c, 0x8b, 0xc2);                                         // mov eax, edx
            Raw(c, 0xc3);                                               // ret
            Rel(c, start, held, 0, 0x89, 0x05);                         // store: mov [held], eax
            Raw(c, 0xc3);                                               // ret
            return c.ToArray();
        }

        /// <summary>Both stubs (the second at start + StubSize, the gap filled with int3). data: address of the flags.</summary>
        public static byte[] Code(long data, long start, long slot)
        {
            byte[] a = Stub(start, data, data + 8, slot);
            byte[] b = Stub(start + StubSize, data + 4, data + 12, slot);
            byte[] c = new byte[StubSize + b.Length];
            for (int i = 0; i < StubSize; i++)
                c[i] = i < a.Length ? a[i] : (byte)0xcc;
            Array.Copy(b, 0, c, StubSize, b.Length);
            return c;
        }

        /// <summary>The bytes that replace a site: a call of the stub and a nop (the site's call took 6 bytes).</summary>
        public static byte[] Call(long site, long stub)
        {
            List<byte> c = new List<byte>();
            Rel(c, site, stub, 0, 0xe8);
            c.Add(0x90);
            return c.ToArray();
        }

        /// <summary>
        /// Null if the engine's code at and around both sites is the expected one and both call the import slot of
        /// timeGetTime (WINMM), otherwise what differs. slot: the import slot (image relative).
        /// </summary>
        public static string Problem(ByteAt at, out int slot)
        {
            slot = 0;
            for (int k = 0; k < ExpectAt.Length; k++)
            {
                for (int i = 0; i < Expect[k].Length; i++)
                {
                    if (at(ExpectAt[k] + i) != Expect[k][i])
                        return "the engine's code at 0x" + ExpectAt[k].ToString("x") + " looks different than expected";
                }
            }
            foreach (int site in Sites)
            {
                if (at(site) != 0xff || at(site + 1) != 0x15)
                    return "the engine's code at 0x" + site.ToString("x") + " looks different than expected";
                int s = site + SiteBytes + Int(at, site + 2);
                if (slot != 0 && s != slot)
                    return "the clock reads at 0x" + TimerSite.ToString("x") + " and 0x" + PlantSite.ToString("x") + " use different imports";
                slot = s;
            }
            string name = ImportName(at, slot);
            if (name == null || !string.Equals(name, "winmm.dll!timeGetTime", StringComparison.OrdinalIgnoreCase) || !name.EndsWith("!timeGetTime", StringComparison.Ordinal))
                return "the clock reads at 0x" + TimerSite.ToString("x") + " and 0x" + PlantSite.ToString("x") + " call " + (name ?? "an unknown import") + ", expected timeGetTime";
            return null;
        }

        /// <summary>"DLL!function" of the import slot at rva (from the image's import directory), or null.</summary>
        internal static string ImportName(ByteAt at, int rva)
        {
            int pe = Int(at, 0x3c);
            int dir = Int(at, pe + 24 + 120);                           // optional header (PE32+) data directory 1
            if (dir == 0)
                return null;
            for (int d = dir; ; d += 20)
            {
                int lookup = Int(at, d), dllName = Int(at, d + 12), first = Int(at, d + 16);
                if (dllName == 0)
                    return null;
                if (rva < first)
                    continue;
                for (int k = 0; ; k++)
                {
                    long entry = (uint)Int(at, (lookup != 0 ? lookup : first) + 8 * k) | (long)Int(at, (lookup != 0 ? lookup : first) + 8 * k + 4) << 32;
                    if (entry == 0)
                        break;
                    if (first + 8 * k != rva)
                        continue;
                    if (entry < 0)                                      // by ordinal
                        return Text(at, dllName) + "!#" + (entry & 0xffff);
                    return Text(at, dllName) + "!" + Text(at, (int)(entry & 0x7fffffff) + 2);
                }
            }
        }

        /// <summary>Checks the engine and reads where its clock import is. Throws if the engine looks different.</summary>
        public static Engine Find(IntPtr module)
        {
            int slot;
            string problem = Problem(delegate (int rva) { return Marshal.ReadByte(module, rva); }, out slot);
            if (problem != null)
                throw new InvalidOperationException(problem);
            Engine e = new Engine();
            e.Module = module;
            e.Slot = slot;
            e.Original = new byte[Sites.Length][];
            for (int i = 0; i < Sites.Length; i++)
            {
                e.Original[i] = new byte[SiteBytes];
                Marshal.Copy(new IntPtr(module.ToInt64() + Sites[i]), e.Original[i], 0, SiteBytes);
            }
            return e;
        }

        /// <summary>
        /// Puts the hook into an engine that is not running: the code goes to cave (writable, executable, within reach
        /// of 32 bit calls), both sites call it. Both flags start clear: the engine behaves as before.
        /// </summary>
        public static void Install(Engine e, IntPtr cave)
        {
            long image = e.Module.ToInt64(), data = cave.ToInt64(), code = data + DataSize;
            for (int i = 0; i < DataSize; i += 4)
                Marshal.WriteInt32(cave, i, 0);
            byte[] body = Code(data, code, image + e.Slot);
            Marshal.Copy(body, 0, new IntPtr(code), body.Length);
            e.Data = cave;
            for (int i = 0; i < Sites.Length; i++)
                Write(image + Sites[i], Call(image + Sites[i], code + i * StubSize));
            e.Installed = true;
        }

        /// <summary>Puts the engine's own bytes back at both sites (only while no tick runs).</summary>
        public static void Remove(Engine e)
        {
            if (!e.Installed)
                return;
            Marshal.WriteInt32(e.Data, 0, 0);
            Marshal.WriteInt32(e.Data, 4, 0);
            long image = e.Module.ToInt64();
            for (int i = 0; i < Sites.Length; i++)
                Write(image + Sites[i], e.Original[i]);
            e.Installed = false;
        }

        /// <summary>Writes into the engine's code.</summary>
        private static void Write(long address, byte[] bytes)
        {
            IntPtr at = new IntPtr(address);
            uint old;
            if (!VirtualProtect(at, (UIntPtr)(uint)bytes.Length, 0x40, out old))
                throw new InvalidOperationException("VirtualProtect failed (error " + Marshal.GetLastWin32Error() + ")");
            Marshal.Copy(bytes, 0, at, bytes.Length);
            VirtualProtect(at, (UIntPtr)(uint)bytes.Length, old, out old);
            FlushInstructionCache(GetCurrentProcess(), at, (UIntPtr)(uint)bytes.Length);
        }

        private static int Int(ByteAt at, int rva)
        {
            return at(rva) | at(rva + 1) << 8 | at(rva + 2) << 16 | at(rva + 3) << 24;
        }

        private static string Text(ByteAt at, int rva)
        {
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            for (int i = 0; i < 256; i++)
            {
                byte b = at(rva + i);
                if (b == 0)
                    break;
                sb.Append((char)b);
            }
            return sb.ToString();
        }

        private static void Raw(List<byte> c, params byte[] bytes)
        {
            c.AddRange(bytes);
        }

        /// <summary>
        /// An instruction with a 32 bit distance to the target, followed by tail more bytes (an immediate) that the
        /// caller adds; the distance counts from the end of the whole instruction.
        /// </summary>
        private static void Rel(List<byte> c, long start, long target, int tail, params byte[] opcode)
        {
            long next = start + c.Count + opcode.Length + 4 + tail;
            c.AddRange(opcode);
            c.AddRange(BitConverter.GetBytes(checked((int)(target - next))));
        }
    }

#if !FARFREEZE_TEST
    /// <summary>
    /// Performance with the camera far out on a big map: at or below a camera scale (config FreezeAnimationsScale)
    /// the terrain animation (sea, rivers ...) and the swaying of plants stand still, through the hook above in the
    /// loaded engine. Far out the sea alone makes the engine send thousands of changed terrain tiles with every
    /// picture, and the game rebuilds every terrain row that has one (100,000 tile cells and more per picture on a
    /// 1200 map), so each picture costs a long frame. Standing still, the engine sends no terrain tiles for the
    /// animation and about 20 plant images per picture instead of 5,000. When the camera comes back in, everything
    /// moves again from the next tick on (one step, then as before).
    ///
    /// The decision is made on the simulation thread right before each engine tick (a postfix of
    /// EditorDirector.preDLLCallActions, like PictureSkip), from the camera scale at that moment: the picture of
    /// that tick is made for the view of that scale. Single player and the editor only: multiplayer is never changed.
    /// The default lies below the smallest scale of the unmodified game (0.25 on screens up to 2560x1440, 0.5 above),
    /// so only the mod's additional zoom steps stand still.
    /// </summary>
    internal static class FarFreeze
    {
        /// <summary>What stands still far out (config FreezeAnimations).</summary>
        public enum What { TerrainAndPlants, TerrainOnly, PlantsOnly }

        /// <summary>Config: at or below this camera scale the animations stand still; 0 = never.</summary>
        public static float Scale;
        /// <summary>Config: which animations.</summary>
        public static What Parts;

        // The state, for the diagnostic log (written on the simulation thread).
        /// <summary>The hook is installed in the engine in use and may freeze.</summary>
        public static volatile bool Available;
        /// <summary>The animations stand still now.</summary>
        public static volatile bool Frozen;
        /// <summary>Stopwatch timestamp of the moment they stopped (valid while Frozen).</summary>
        public static long FrozenSince;
        /// <summary>How often they stopped in this session, and the camera scale of the last stop.</summary>
        public static int Freezes;
        public static volatile float FrozenAtScale;

        private static bool hooked;
        private static readonly Dictionary<int, FreezeHook.Engine> engines = new Dictionary<int, FreezeHook.Engine>();
        private static volatile FreezeHook.Engine active;       // the hook of the engine in use, null: nothing stands still
        private static object engineLock = new object();        // the game's lock around its engine calls
        private static int failed;
        private static bool logged;

        public static void Hook(Harmony h)
        {
            if (Scale <= 0f)
            {
                Plugin.L.LogInfo("animations: always run (FreezeAnimationsScale = 0)");
                return;
            }
            try
            {
                // what the decision reads: the camera scale (getZoom) and the game's own zoom table, below whose
                // smallest scale the default lies
                string problem = GameShapes.Problem(Bridge.Shapes, GameShapes.FarFreeze);
                if (problem != null)
                    throw new InvalidOperationException(problem);
                BindingFlags inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                BindingFlags stat = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                MethodInfo before = typeof(EditorDirector).GetMethod("preDLLCallActions", inst);
                FieldInfo gameLock = typeof(EngineInterface).GetField("threadLock", stat);
                object o = gameLock != null ? gameLock.GetValue(null) : null;
                if (before == null || o == null)
                    throw new MissingMemberException("EditorDirector.preDLLCallActions / EngineInterface.threadLock not found");
                engineLock = o;
                h.Patch(before, postfix: new HarmonyMethod(typeof(FarFreeze), "BeforeTick"));
                hooked = true;
                Plugin.L.LogInfo("animations: " + Describe() + " stand still at or below camera scale " + Scale.ToString("0.###") +
                                 " (single player and editor; installed with each big map engine)");
            }
            catch (Exception e)
            {
                Plugin.L.LogWarning("animations: not available, they always run: " + e.Message);
            }
        }

        private static string Describe()
        {
            return Parts == What.TerrainOnly ? "the terrain animations" : Parts == What.PlantsOnly ? "the plants" : "the terrain animations and the plants";
        }

        /// <summary>Puts the hook into a freshly loaded engine (it has not run yet). Without it nothing stands still.</summary>
        public static void Install(IntPtr module, int size)
        {
            if (!hooked || engines.ContainsKey(size) || Volatile.Read(ref failed) != 0)
                return;
            try
            {
                FreezeHook.Engine e = FreezeHook.Find(module);
                int pe = Marshal.ReadInt32(module, 0x3C);
                long imageSize = (uint)Marshal.ReadInt32(module, pe + 24 + 56);
                IntPtr cave = RowWindow.Allocate(module.ToInt64(), imageSize);
                if (cave == IntPtr.Zero)
                    throw new InvalidOperationException("no free memory near the engine");
                FreezeHook.Install(e, cave);
                engines[size] = e;
                Plugin.L.LogInfo("animations: freeze installed in the engine for map size " + size);
            }
            catch (Exception e)
            {
                Plugin.L.LogWarning("animations: not available for map size " + size + ", they always run: " + e.Message);
            }
        }

        /// <summary>
        /// The engine for this map size receives the game's calls from now on (400: the original, no hook). Called
        /// with the engine lock held, so no tick is running.
        /// </summary>
        public static void Activate(int size)
        {
            try
            {
                FreezeHook.Engine e = null;
                if (Volatile.Read(ref failed) == 0)
                    engines.TryGetValue(size, out e);
                // Only the active engine ever has its flags set, and every engine starts with its animations running
                // (BeforeTick only writes the flags when its decision changes).
                FreezeHook.Engine old = active;
                if (old != null)
                    old.Set(false, false);
                if (e != null)
                    e.Set(false, false);
                active = e;
                Frozen = false;
                Available = e != null;
            }
            catch (Exception ex)
            {
                Fail(ex);
            }
        }

        /// <summary>
        /// Postfix of EditorDirector.preDLLCallActions: on the simulation thread with the engine lock held, the engine
        /// tick follows at once. Sets the flags for the scale this tick's picture is made for. Only plain field reads
        /// of the game's objects: this runs on the simulation thread.
        /// </summary>
        public static void BeforeTick()
        {
            FreezeHook.Engine e = active;
            if (e == null)
                return;
            try
            {
                bool frozen = Frozen;
                float z = 0f;
                bool want = false;
                PerfectPixelWithZoom pz = PerfectPixelWithZoom.instance;
                Director d = Director.instance;
                if (!ReferenceEquals(pz, null) && !ReferenceEquals(d, null) && !d.MultiplayerGame)
                {
                    z = pz.getZoom();
                    want = FreezeHook.Wanted(frozen, z, Scale);
                }
                if (want == frozen)
                    return;
                e.Set(want && Parts != What.PlantsOnly, want && Parts != What.TerrainOnly);
                if (want)
                {
                    FrozenSince = Stopwatch.GetTimestamp();
                    FrozenAtScale = z;
                    Freezes++;
                }
                Frozen = want;
                if (want && !logged)
                {
                    logged = true;
                    Plugin.L.LogInfo("animations: " + Describe() + " stand still from camera scale " + z.ToString("0.###") +
                                     " on (first time in this session)");
                }
            }
            catch (Exception ex)
            {
                Fail(ex);
            }
        }

        /// <summary>Something is not as expected: the engines get their own code back and everything runs as in the game.</summary>
        private static void Fail(Exception ex)
        {
            if (Interlocked.Exchange(ref failed, 1) != 0)
                return;
            active = null;
            Frozen = false;
            Available = false;
            try
            {
                lock (engineLock)
                {
                    foreach (FreezeHook.Engine e in engines.Values)
                        FreezeHook.Remove(e);
                }
            }
            catch (Exception)
            {
                // the flags are clear: the stubs pass the real clock on
            }
            Plugin.L.LogError("animations: failed, they always run from now on: " + ex);
        }
    }
#endif
}

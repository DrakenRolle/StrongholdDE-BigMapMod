using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using BigMapMod;

// PatcherTest fzcode <data> <start> <slot>          prints the two clock stubs (second at start + StubSize) and the calls
//                                                    at both sites for image base 0x180000000 (hex), like
//                                                    work/zoom/fz_anim/tools/_fzhook.py
// PatcherTest freeze <engine.dll>                    loads the engine, installs the freeze hook and checks with the real
//                                                    clock that the flags hold the draw's animation timers and the plant
//                                                    clock still and let them go on with one step
// PatcherTest fzsizes <orig.dll> <patch_table.bin>   builds the engines 480..1200 in memory and checks both sites in each
public static class FarFreezeTest
{
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryW(string path);

    [DllImport("kernel32", SetLastError = true)]
    private static extern IntPtr VirtualAlloc(IntPtr address, UIntPtr size, uint type, uint protect);

    [DllImport("winmm")]
    private static extern uint timeGetTime();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint ClockFn();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ObjectFn(IntPtr self);

    private static int bad;

    private static void Check(bool ok, string what)
    {
        Console.WriteLine(what + ": " + (ok ? "ok" : "WRONG"));
        if (!ok) bad++;
    }

    /// <summary>args: "fzcode", data, start, slot (decimal).</summary>
    public static int Code(string[] args)
    {
        long data = long.Parse(args[1]), start = long.Parse(args[2]), slot = long.Parse(args[3]);
        Console.WriteLine(Hex(FreezeHook.Code(data, start, slot)));
        Console.WriteLine(Hex(FreezeHook.Call(0x180000000L + FreezeHook.TimerSite, start)));
        Console.WriteLine(Hex(FreezeHook.Call(0x180000000L + FreezeHook.PlantSite, start + FreezeHook.StubSize)));
        return 0;
    }

    public static int Run(string dll)
    {
        bad = 0;
        IntPtr module = LoadLibraryW(Path.GetFullPath(dll));
        if (module == IntPtr.Zero)
        {
            Console.WriteLine("LoadLibrary failed: " + Marshal.GetLastWin32Error());
            return 1;
        }
        long image = module.ToInt64();
        FreezeHook.Engine e = FreezeHook.Find(module);
        string name = FreezeHook.ImportName(delegate (int rva) { return Marshal.ReadByte(module, rva); }, e.Slot);
        Console.WriteLine("clock import slot 0x{0:x} ({1})", e.Slot, name);
        int pe = Marshal.ReadInt32(module, 0x3C);
        long size = (uint)Marshal.ReadInt32(module, pe + 24 + 56);
        IntPtr cave = IntPtr.Zero;
        for (long a = (image + size + 0xFFFF) & ~0xFFFFL; cave == IntPtr.Zero && a < image + 0x60000000; a += 0x10000)
            cave = VirtualAlloc(new IntPtr(a), (UIntPtr)0x1000u, 0x3000, 0x40);
        FreezeHook.Install(e, cave);
        long code = cave.ToInt64() + FreezeHook.DataSize;

        // both sites call their stub (call rel32 + nop), each stub calls the clock through the engine's import slot
        bool sites = true;
        for (int i = 0; i < FreezeHook.Sites.Length; i++)
        {
            int site = FreezeHook.Sites[i];
            long stub = code + i * FreezeHook.StubSize;
            if (Marshal.ReadByte(module, site) != 0xe8 || image + site + 5 + Marshal.ReadInt32(module, site + 1) != stub ||
                Marshal.ReadByte(module, site + 5) != 0x90 || Marshal.ReadByte(new IntPtr(stub), 4) != 0xff ||
                stub + 10 + Marshal.ReadInt32(new IntPtr(stub), 6) != image + e.Slot)
                sites = false;
        }
        Check(sites, "both clock reads go to stubs that call timeGetTime through the engine's own import");

        // the stubs themselves, against the real clock
        ClockFn terrain = (ClockFn)Marshal.GetDelegateForFunctionPointer(new IntPtr(code), typeof(ClockFn));
        ClockFn plants = (ClockFn)Marshal.GetDelegateForFunctionPointer(new IntPtr(code + FreezeHook.StubSize), typeof(ClockFn));
        uint t0 = terrain(), real0 = timeGetTime();
        Check(e.HeldTerrain == t0 && Near(t0, real0), "flags clear: the real clock (" + t0 + " / " + real0 + "), remembered");
        e.Set(true, false);
        Thread.Sleep(60);
        uint t1 = terrain(), p1 = plants(), real1 = timeGetTime();
        Check(t1 == t0 && Near(p1, real1) && real1 - t0 >= 50, "terrain flag: the terrain clock stands at " + t1 + ", the plant clock runs (" + p1 + ")");
        e.Set(true, true);
        Thread.Sleep(60);
        uint t2 = terrain(), p2 = plants();
        Check(t2 == t0 && p2 == p1, "both flags: both clocks stand still");
        e.Set(false, false);
        uint t3 = terrain(), p3 = plants(), real3 = timeGetTime();
        Check(Near(t3, real3) && Near(p3, real3) && e.HeldTerrain == t3 && e.HeldPlants == p3, "flags clear again: both clocks run");

        // The engine's own timer step (0x20df0) on the draw's view object, through the patched site. Offsets from
        // the cmp of the 180 ms gate (cmp edx, [rbx + gate] at 0x20e13): gate + 4 its last step, gate + 0x64 its
        // flag "animate in this picture", gate + 0x78 the count of the 5 ms timer T0.
        long view = image + 0x4b702 + 7 + RowHook.Operand(module, 0x4b702, 0x48, 0x8d, 0x0d);
        int gate = RowHook.Operand(module, 0x20e13, 0x3b, 0x93);
        IntPtr v = new IntPtr(view);
        ObjectFn step = (ObjectFn)Marshal.GetDelegateForFunctionPointer(new IntPtr(image + 0x20df0), typeof(ObjectFn));
        Console.WriteLine("view object 0x{0:x}, gate interval {1} ms at +0x{2:x}", view - image, Marshal.ReadInt32(v, gate), gate);
        step(v);
        Thread.Sleep(200);
        int c0 = Marshal.ReadInt32(v, gate + 0x78);
        step(v);
        Check(Marshal.ReadInt32(v, gate + 0x64) == 1 && Marshal.ReadInt32(v, gate + 0x78) == c0 + 1, "running: after 200 ms the gate opens and T0 steps");
        e.Set(true, false);
        int c1 = Marshal.ReadInt32(v, gate + 0x78), last1 = Marshal.ReadInt32(v, gate + 4);
        Thread.Sleep(200);
        step(v);
        step(v);
        Check(Marshal.ReadInt32(v, gate + 0x64) == 0 && Marshal.ReadInt32(v, gate + 0x78) == c1 && Marshal.ReadInt32(v, gate + 4) == last1,
              "frozen: 200 ms later neither the gate nor T0 steps");
        e.Set(false, false);
        step(v);
        bool once = Marshal.ReadInt32(v, gate + 0x64) == 1 && Marshal.ReadInt32(v, gate + 0x78) == c1 + 1;
        step(v);
        Check(once && Marshal.ReadInt32(v, gate + 0x64) == 0, "released: exactly one step of the gate and of T0, no catching up");

        // The plant pass (0xaee80) on the engine's plant table (no map loaded: no plant, it only reads the clock
        // into its stamp, mov [plant now], eax at 0xaeeb4).
        long table = image + 0x82a78 + 7 + RowHook.Operand(module, 0x82a78, 0x48, 0x8d, 0x0d);
        IntPtr stamp = new IntPtr(image + 0xaeeb4 + 6 + RowHook.Operand(module, 0xaeeb4, 0x89, 0x05));
        ObjectFn pass = (ObjectFn)Marshal.GetDelegateForFunctionPointer(new IntPtr(image + 0xaee80), typeof(ObjectFn));
        pass(new IntPtr(table));
        uint s0 = (uint)Marshal.ReadInt32(stamp);
        Check(Near(s0, timeGetTime()), "plant pass, running: its clock stamp is the real clock");
        e.Set(false, true);
        Thread.Sleep(60);
        pass(new IntPtr(table));
        Check((uint)Marshal.ReadInt32(stamp) == s0, "plant pass, plant flag: its clock stamp stands still");
        e.Set(false, false);
        pass(new IntPtr(table));
        Check(Near((uint)Marshal.ReadInt32(stamp), timeGetTime()) && (uint)Marshal.ReadInt32(stamp) - s0 >= 50, "plant pass, released: real clock again");

        // what the plugin does if anything fails: the engine's own bytes come back
        FreezeHook.Remove(e);
        bool restored = true;
        for (int i = 0; i < FreezeHook.Sites.Length; i++)
        {
            for (int k = 0; k < e.Original[i].Length; k++)
            {
                if (Marshal.ReadByte(module, FreezeHook.Sites[i] + k) != e.Original[i][k])
                    restored = false;
            }
        }
        step(v);
        pass(new IntPtr(table));
        Check(restored && Near((uint)Marshal.ReadInt32(stamp), timeGetTime()), "removed: the engine's own bytes are back and it runs");
        return bad;
    }

    /// <summary>
    /// The switch rule (FreezeHook.Wanted) on the zoom as PerfectPixelWithZoom makes it: each zoom step moves the scale
    /// from where it is to the next value of the table over 0.2 s (Mathf.Lerp in Update, once per frame); the engine
    /// ticks every 1/90 s and reads the scale of that moment. Out from 1 to 0.125 step by step, a rest, back in, at
    /// 15 and 60 frames per second, for the default threshold 0.2 and for 0.25.
    /// </summary>
    public static int Policy()
    {
        bad = 0;
        float[] path = { 1f, 0.7f, 0.5f, 0.35f, 0.25f, 0.175f, 0.125f, 0.125f, 0.175f, 0.25f, 0.35f, 0.5f, 0.7f, 1f, 0.7f, 0.5f, 0.35f, 0.25f, 0.175f, 0.25f, 0.175f };
        float[] game = { 0.25f, 0.35f, 0.5f, 0.7f, 1f };            // the unmodified game's own scales (map-locked camera)
        foreach (float threshold in new[] { 0.2f, 0.25f })
        {
            foreach (int fps in new[] { 15, 60 })
            {
                int freezes = 0, releases = 0, wrongStill = 0, wrongGame = 0;
                float highestFrozen = 0f;
                bool frozen = false;
                float shown = path[0], from = path[0];
                double frameMs = 1000.0 / fps, nextFrame = 0, nextTick = 0, stepStart = 0;
                int target = 0;
                for (double t = 0; t < path.Length * 600.0; t += 1.0)
                {
                    int k = (int)(t / 600.0);
                    if (k != target)
                    {
                        target = k;                                 // a zoom step: SetUpSmoovZoom + Zoom
                        from = shown;
                        stepStart = t;
                    }
                    if (t >= nextFrame)
                    {
                        nextFrame += frameMs;                       // Update: Lerp with the clamped interpolation
                        float u = (float)Math.Min(1.0, (t - stepStart) / 200.0);
                        shown = from + (path[target] - from) * u;
                    }
                    if (t >= nextTick)
                    {
                        nextTick += 1000.0 / 90;
                        bool want = FreezeHook.Wanted(frozen, shown, threshold);
                        if (want && !frozen) freezes++;
                        if (!want && frozen) releases++;
                        frozen = want;
                        if (frozen && shown > highestFrozen) highestFrozen = shown;
                        bool resting = t - stepStart > 250;
                        if (resting && frozen != (shown <= threshold * 1.001f))
                            wrongStill++;
                        if (resting && frozen && Array.IndexOf(game, (float)Math.Round(shown, 3)) >= 0 && shown > threshold * 1.001f)
                            wrongGame++;
                    }
                }
                // 0.2: still below 0.25 on the way out, moving again on the way to 0.25, twice more for 0.25 -> 0.175 -> 0.25
                // -> 0.175; 0.25: still from 0.25 on, moving again on the way to 0.35, and still from the second 0.25 on
                int expect = threshold < 0.25f ? 3 : 2;
                Check(freezes == expect && releases == expect - 1 && wrongStill == 0 && wrongGame == 0 &&
                      highestFrozen <= threshold * FreezeHook.ReleaseFactor + 1e-4f,
                      "threshold " + threshold + ", " + fps + " frames/s: " + freezes + " stops, " + releases + " starts (expected " + expect +
                      " and " + (expect - 1) + "), highest frozen scale " + highestFrozen.ToString("0.###") +
                      ", at rest always as the threshold says, never still at a scale of the game above the threshold");
            }
        }
        Check(!FreezeHook.Wanted(false, 0.2f, 0f) && !FreezeHook.Wanted(true, 0.1f, 0f) && !FreezeHook.Wanted(false, 0f, 0.2f),
              "threshold 0 or an unknown scale: never");
        return bad;
    }

    /// <summary>The engines the mod builds (480..1200) from the original and the patch table: both sites as expected.</summary>
    public static int Sizes(string orig, string tablePath)
    {
        byte[] original = File.ReadAllBytes(orig);
        byte[] table = File.ReadAllBytes(tablePath);
        int failures = 0;
        int[] sizes = { 400, 480, 560, 640, 720, 800, 880, 960, 1040, 1120, 1200 };
        foreach (int n in sizes)
        {
            byte[] img = n == 400 ? original : EnginePatcher.Apply(original, table, n);
            int slot;
            string problem = FreezeHook.Problem(delegate (int rva) { return ByteAt(img, rva); }, out slot);
            string name = problem == null ? FreezeHook.ImportName(delegate (int rva) { return ByteAt(img, rva); }, slot) : "";
            Console.WriteLine((n == 400 ? "original" : "N=" + n) + ": " + (problem ?? "both sites as expected, slot 0x" + slot.ToString("x") + " " + name));
            if (problem != null)
                failures++;
        }
        return failures;
    }

    /// <summary>A byte of a PE file at an image relative address (0 outside the file's sections, as in memory).</summary>
    private static byte ByteAt(byte[] f, int rva)
    {
        int pe = BitConverter.ToInt32(f, 0x3c);
        if (rva < 0x400)
            return f[rva];
        int n = BitConverter.ToUInt16(f, pe + 6), sec = pe + 24 + BitConverter.ToUInt16(f, pe + 20);
        for (int i = 0; i < n; i++)
        {
            int o = sec + 40 * i;
            int vs = BitConverter.ToInt32(f, o + 8), va = BitConverter.ToInt32(f, o + 12), rs = BitConverter.ToInt32(f, o + 16), rp = BitConverter.ToInt32(f, o + 20);
            if (rva >= va && rva < va + Math.Max(vs, rs))
                return rva - va < rs ? f[rp + rva - va] : (byte)0;
        }
        return 0;
    }

    private static bool Near(uint a, uint b)
    {
        return (int)(a - b) < 20 && (int)(b - a) < 20;
    }

    private static string Hex(byte[] b)
    {
        return BitConverter.ToString(b).Replace("-", "").ToLowerInvariant();
    }
}

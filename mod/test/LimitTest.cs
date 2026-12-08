using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using BigMapMod;

// PatcherTest limitcode <data> <start> <image base> <layer> <tiles> <delta>
//                                     prints the old-files hook code and the call at its site (hex), like tools/_limhook.py
//                                     (split 2000, 2000 rocks, plant record 0x9c, file object offsets 0x3c / 0x374 / 0x54,
//                                     capacity 100, plant limit 2000 + delta)
// PatcherTest limit <engine.dll> <N> <patch_table.bin>
//                                     loads the engine, finds and installs the hook with the plant limit of the table,
//                                     and runs it on made-up file objects (plant sections of several sizes); for an
//                                     engine without raised plants it checks that the hook refuses
// PatcherTest guard <engine.dll> <N> <orig.dll> <list>
//                                     the section guard of the engine over every file of the list that is an N map
public static class LimitTest
{
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryW(string path);

    [DllImport("kernel32", SetLastError = true)]
    private static extern IntPtr VirtualAlloc(IntPtr address, UIntPtr size, uint type, uint protect);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void StubFn(IntPtr fileObject, IntPtr rcx, IntPtr code);

    public static int Code(string[] args)
    {
        long data = long.Parse(args[1]), start = long.Parse(args[2]), image = long.Parse(args[3]);
        LimitHook.Engine e = new LimitHook.Engine();
        e.Layer = long.Parse(args[4]);
        e.Tiles = int.Parse(args[5]);
        e.Split = 2000;
        e.Limit = 2000 + int.Parse(args[6]);
        e.Rocks = 2000;
        Console.WriteLine(Hex(LimitHook.Code(data, start, image, e)));
        Console.WriteLine(Hex(LimitHook.Call(image + LimitHook.Site, start)));
        return 0;
    }

    // layout of the test page
    private const int ProbeData = 0x400, ProbeCode = 0x420, Probe = 0x600, Stub = 0x700, Rec = 0x780;

    public static int Run(string dll, int n, string tablePath)
    {
        byte[] table = File.ReadAllBytes(tablePath);
        Dictionary<string, int> lim = EnginePatcher.ObjectLimits(table, n), orig = EnginePatcher.ObjectLimits(table, 400);
        int limit = lim["org"], split = orig["org"], rocks = orig.ContainsKey("rock") ? orig["rock"] : split;   // as OldFiles.Install: the game's rock count
        Console.WriteLine("table: plant limit " + limit + " at N=" + n + " (game " + split + "), " + rocks + " big rocks");
        IntPtr module = LoadLibraryW(Path.GetFullPath(dll));
        if (module == IntPtr.Zero)
        {
            Console.WriteLine("LoadLibrary failed: " + Marshal.GetLastWin32Error());
            return 1;
        }
        long image = module.ToInt64();
        // the plant limit the engine itself was built with (mov ebx, limit at 0x472ae)
        int engineLimit = Marshal.ReadByte(module, 0x472ae) == 0xbb ? Marshal.ReadInt32(module, 0x472af) : -1;
        LimitHook.Engine e;
        try
        {
            e = LimitHook.Find(module, n, limit, split, rocks);
        }
        catch (InvalidOperationException ex)
        {
            // wanted: the table's limit is the game's own, or the engine was built without raised plants
            bool expected = limit == split || engineLimit == split;
            Console.WriteLine("refused: " + ex.Message + " (engine's own plant limit " + engineLimit + ")" +
                (expected ? " - expected, an engine without raised plants: ok" : " - UNEXPECTED"));
            return expected ? 0 : 1;
        }
        if (limit == split || engineLimit == split)
        {
            Console.WriteLine("the hook was accepted for an engine with the game's plant limit: WRONG");
            return 1;
        }
        Console.WriteLine("layer 0x{0:x} tiles {1} limit {2} record 0x{3:x} file object: count +0x{4:x} ids +0x{5:x} sizes +0x{6:x} capacity {7} sync 0x{8:x}",
            e.Layer - image, e.Tiles, e.Limit, e.Record, e.CountOffset, e.IdsOffset, e.SizesOffset, e.Capacity, e.Sync.ToInt64() - image);
        int pe = Marshal.ReadInt32(module, 0x3C);
        long size = (uint)Marshal.ReadInt32(module, pe + 24 + 56);
        IntPtr cave = IntPtr.Zero;
        for (long a = (image + size + 0xFFFF) & ~0xFFFFL; cave == IntPtr.Zero && a < image + 0x60000000; a += 0x10000)
            cave = VirtualAlloc(new IntPtr(a), (UIntPtr)0x1000u, 0x3000, 0x40);
        LimitHook.Install(module, e, cave);
        int bad = 0;
        long code = cave.ToInt64() + LimitHook.DataSize;
        byte[] expect = LimitHook.Code(cave.ToInt64(), code, image, e);
        bool placed = Marshal.ReadByte(module, LimitHook.Site) == 0xe8 && image + LimitHook.Site + 5 + Marshal.ReadInt32(module, LimitHook.Site + 1) == code;
        for (int i = 0; i < expect.Length; i++)
            if (Marshal.ReadByte(new IntPtr(code), i) != expect[i]) placed = false;
        Console.WriteLine("the loader's call goes to the hook (" + expect.Length + " bytes): " + (placed ? "ok" : "WRONG"));
        if (!placed) bad++;
        if (code + expect.Length > cave.ToInt64() + ProbeData)
        {
            Console.WriteLine("the hook does not fit the test page: WRONG");
            return 1;
        }

        // A second copy of the code whose final jump lands on a probe that records rcx, rsp and rbx, and a stub
        // that calls a hook the way the loader does: rbx = file object, rcx = the call's argument.
        long probe = cave.ToInt64() + Probe;
        byte[] probeCode = LimitHook.Code(cave.ToInt64() + ProbeData, cave.ToInt64() + ProbeCode, probe - LimitHook.Target, e);
        if (ProbeCode + probeCode.Length > Probe)
        {
            Console.WriteLine("the probe copy does not fit the test page: WRONG");
            return 1;
        }
        Marshal.Copy(probeCode, 0, new IntPtr(cave.ToInt64() + ProbeCode), probeCode.Length);
        List<byte> p = new List<byte>();
        Rel(p, probe, cave.ToInt64() + Rec, 0x48, 0x89, 0x0d);         // mov [rec], rcx
        Rel(p, probe, cave.ToInt64() + Rec + 8, 0x48, 0x89, 0x25);     // mov [rec+8], rsp
        Rel(p, probe, cave.ToInt64() + Rec + 16, 0x48, 0x89, 0x1d);    // mov [rec+16], rbx
        p.Add(0xc3);
        Marshal.Copy(p.ToArray(), 0, new IntPtr(probe), p.Count);
        long stub = cave.ToInt64() + Stub;
        List<byte> s = new List<byte>();
        s.AddRange(new byte[] { 0x53, 0x48, 0x89, 0xcb, 0x48, 0x89, 0xd1, 0x48, 0x83, 0xec, 0x20 });  // push rbx; mov rbx, rcx; mov rcx, rdx; sub rsp, 32
        Rel(s, stub, cave.ToInt64() + Rec + 24, 0x48, 0x89, 0x25);     // mov [rec+24], rsp
        s.AddRange(new byte[] { 0x41, 0xff, 0xd0, 0x48, 0x83, 0xc4, 0x20, 0x5b, 0xc3 });              // call r8; add rsp, 32; pop rbx; ret
        Marshal.Copy(s.ToArray(), 0, new IntPtr(stub), s.Count);
        StubFn run = (StubFn)Marshal.GetDelegateForFunctionPointer(new IntPtr(stub), typeof(StubFn));

        // The layer gets a pattern of every kind of word (around every plant limit a file of the cases can have);
        // the words around it are remembered.
        IntPtr layer = new IntPtr(e.Layer);
        int rec = e.Record, L = e.Limit;
        int[] fileLimits = { split, 3000, L / 2, L - 1, L, L + 1000 };
        List<short> kinds = new List<short> { 0, 1, 7, -1, -2000, short.MaxValue, short.MinValue };
        foreach (int f in fileLimits)
            foreach (int d in new[] { -1, 0, 1, 500, rocks - 1, rocks, rocks + 1 })
                if (f + d <= short.MaxValue) kinds.Add((short)(f + d));
        short[] pattern = new short[e.Tiles];
        for (int i = 0; i < pattern.Length; i++)
            pattern[i] = kinds[(i * 7 + i / 13) % kinds.Count];
        byte[] before = new byte[64], after = new byte[64];
        Marshal.Copy(new IntPtr(e.Layer - 64), before, 0, 64);
        Marshal.Copy(new IntPtr(e.Layer + 2L * e.Tiles), after, 0, 64);
        IntPtr file = Marshal.AllocHGlobal(0x1000);
        IntPtr sync = new IntPtr(0x1234567);

        // name, section ids, size of 3014 in the file, count (null: the number of ids)
        object[][] cases =
        {
            new object[] { "old file (1001 1004 1014 1038)", new[] { 1001, 1004, 1014, 1038 }, 0, null },
            new object[] { "this engine's file (1004 1014 3014)", new[] { 1004, 1014, 3014 }, L * rec, null },
            new object[] { "this engine's file, 3014 first", new[] { 3014, 1004, 1014 }, L * rec, null },
            new object[] { "3014 with 2000 plants", new[] { 1004, 3014 }, split * rec, null },
            new object[] { "3014 with 3000 plants", new[] { 1004, 3014, 1038 }, 3000 * rec, null },
            new object[] { "3014 with L/2 plants", new[] { 3014, 1004 }, (L / 2) * rec, null },
            new object[] { "3014 with L-1 plants", new[] { 1004, 3014 }, (L - 1) * rec, null },
            new object[] { "3014 with L+1000 plants (larger)", new[] { 1004, 3014 }, (L + 1000) * rec, null },
            new object[] { "3014 not whole records", new[] { 1004, 3014 }, 3000 * rec + 1, null },
            new object[] { "3014 empty", new[] { 1004, 3014 }, 0, null },
            new object[] { "3014 with 1999 plants", new[] { 1004, 3014 }, 1999 * rec, null },
            new object[] { "3014 too large for a word", new[] { 1004, 3014 }, (32768 - rocks + 1) * rec, null },
            new object[] { "3014 size negative", new[] { 1004, 3014 }, -rec * 100, null },
            new object[] { "3014 and 1014, 3014 counts", new[] { 1014, 1004, 3014 }, 3000 * rec, null },
            new object[] { "no layer (1014 1038)", new[] { 1014, 1038 }, 0, null },
            new object[] { "no layer (3014)", new[] { 3014, 1038 }, 3000 * rec, null },
            new object[] { "no plant table (1004 1038)", new[] { 1004, 1038 }, 0, null },
            new object[] { "no sections", new int[0], 0, null },
            new object[] { "count above capacity", new[] { 1004, 1014 }, 0, e.Capacity + 1 },
            new object[] { "negative count", new[] { 1004, 1014 }, 0, -1 },
            new object[] { "full header, 1014 last", Full(e.Capacity, 1014), 0, null },
            new object[] { "full header, 3014 last", Full(e.Capacity, 3014), 3000 * rec, null },
        };
        int calls = 0, shifted = 0, larger = 0, unusable = 0;
        foreach (object[] c in cases)
        {
            string name = (string)c[0];
            int[] ids = (int[])c[1];
            int size3014 = (int)c[2];
            int count = c[3] == null ? ids.Length : (int)c[3];
            // the model: L_file (0 nothing known, -1 unusable), and what the hook does
            int scan = count < 0 || count > e.Capacity ? 0 : count;
            bool hasLayer = false, has1014 = false, has3014 = false;
            for (int i = 0; i < scan && i < ids.Length; i++)
            {
                hasLayer |= ids[i] == 1004;
                has1014 |= ids[i] == 1014;
                has3014 |= ids[i] == 3014;
            }
            int lf = 0;
            if (scan > 0 && hasLayer && has3014)
            {
                uint sz = (uint)size3014;
                long entries = sz / (uint)rec;
                lf = sz % (uint)rec != 0 || entries < split || entries > 32768 - rocks ? -1 : (int)entries;
            }
            else if (scan > 0 && hasLayer && has1014)
                lf = split;
            bool moves = lf > 0 && lf < L;
            calls++;
            if (moves) shifted++;
            if (lf > L) larger++;
            if (lf < 0) unusable++;

            for (int i = 0; i < 0x1000; i += 4)
                Marshal.WriteInt32(file, i, 0);
            Marshal.WriteInt32(file, e.CountOffset, count);
            for (int i = 0; i < ids.Length && i < e.Capacity; i++)
            {
                Marshal.WriteInt32(file, e.IdsOffset + 4 * i, ids[i]);
                Marshal.WriteInt32(file, e.SizesOffset + 4 * i, ids[i] == 3014 ? size3014 : 4000 + i);
            }
            Marshal.Copy(pattern, 0, layer, pattern.Length);
            for (int i = 0; i < 32; i++)
                Marshal.WriteByte(cave, Rec + i, 0);
            run(file, sync, new IntPtr(cave.ToInt64() + ProbeCode));
            short[] got = new short[e.Tiles];
            Marshal.Copy(layer, got, 0, got.Length);
            int wrong = 0, expectMoved = 0;
            for (int i = 0; i < got.Length; i++)
            {
                short w = pattern[i];
                bool rock = moves && w >= lf && w < lf + rocks;
                if (rock) expectMoved++;
                short want = rock ? (short)(w + (L - lf)) : w;
                if (got[i] != want) wrong++;
            }
            long stubRsp = Marshal.ReadInt64(cave, Rec + 24), probeRsp = Marshal.ReadInt64(cave, Rec + 8);
            bool regs = Marshal.ReadInt64(cave, Rec) == sync.ToInt64() && probeRsp == stubRsp - 8 && (probeRsp & 15) == 8 &&
                        Marshal.ReadInt64(cave, Rec + 16) == file.ToInt64();
            int[] cnt = new int[6];
            for (int i = 0; i < 6; i++)
                cnt[i] = Marshal.ReadInt32(cave, ProbeData + 4 * i);
            bool counters = cnt[0] == calls && cnt[1] == shifted && (!moves || cnt[2] == expectMoved) && cnt[3] == lf && cnt[4] == larger && cnt[5] == unusable;
            bool ok = wrong == 0 && regs && counters;
            Console.WriteLine("  " + name + ": L_file " + cnt[3] + (moves ? ", moved " + cnt[2] + " words" : ", nothing moved") + ", rcx/rsp/rbx at the target " +
                (regs ? "ok" : "WRONG") + ", counters " + cnt[0] + "/" + cnt[1] + "/" + cnt[4] + "/" + cnt[5] + ": " +
                (ok ? "ok" : "WRONG (" + wrong + " words wrong, model L_file " + lf + ")"));
            if (!ok) bad++;
        }
        byte[] before2 = new byte[64], after2 = new byte[64];
        Marshal.Copy(new IntPtr(e.Layer - 64), before2, 0, 64);
        Marshal.Copy(new IntPtr(e.Layer + 2L * e.Tiles), after2, 0, 64);
        bool outside = Same(before, before2) && Same(after, after2);
        Console.WriteLine("the 64 bytes before and after the layer are untouched: " + (outside ? "ok" : "WRONG"));
        if (!outside) bad++;

        // The installed code with the engine's own target: this engine's file (nothing moves), through to 0x196f0 and back.
        Marshal.WriteInt32(file, e.CountOffset, 2);
        Marshal.WriteInt32(file, e.IdsOffset, 1004);
        Marshal.WriteInt32(file, e.IdsOffset + 4, 3014);
        Marshal.WriteInt32(file, e.SizesOffset + 4, L * rec);
        Marshal.Copy(pattern, 0, layer, pattern.Length);
        run(file, e.Sync, new IntPtr(code));
        short[] g = new short[e.Tiles];
        Marshal.Copy(layer, g, 0, g.Length);
        bool real = e.Loads == 1 && e.Shifted == 0 && e.LastFileLimit == L;
        for (int i = 0; i < g.Length; i++)
            if (g[i] != pattern[i]) real = false;
        Console.WriteLine("installed hook, this engine's file, engine's own target: returned, nothing moved, counters " + e.Loads + "/" + e.Shifted + ", L_file " +
            e.LastFileLimit + ": " + (real ? "ok" : "WRONG"));
        if (!real) bad++;
        for (int i = 0; i < e.Tiles; i++)
            Marshal.WriteInt16(layer, 2 * i, 0);
        Marshal.FreeHGlobal(file);
        Console.WriteLine(bad == 0 ? "LIMIT HOOK OK" : "LIMIT HOOK: " + bad + " checks failed");
        return bad;
    }

    /// <summary>The guard over a list of files; output lines as tools gscan.py --norm prints them.</summary>
    public static int Guard(string dll, int n, string origDll, string list)
    {
        IntPtr module = LoadLibraryW(Path.GetFullPath(dll)), orig = LoadLibraryW(Path.GetFullPath(origDll));
        if (module == IntPtr.Zero || orig == IntPtr.Zero)
        {
            Console.WriteLine("LoadLibrary failed: " + Marshal.GetLastWin32Error());
            return 1;
        }
        LimitHook.Guard g = LimitHook.ReadGuard(module, orig);
        List<string> rooms = new List<string>();
        foreach (KeyValuePair<int, int> r in g.Rooms)
            rooms.Add(r.Key + ":" + r.Value);
        rooms.Sort(StringComparer.Ordinal);
        List<string> legacy = new List<string>();
        foreach (KeyValuePair<int, int[]> r in g.Legacy)
            legacy.Add(r.Key + ":" + string.Join(",", Array.ConvertAll(r.Value, x => x.ToString())));
        legacy.Sort(StringComparer.Ordinal);
        Console.WriteLine("rooms " + string.Join(" ", rooms.ToArray()));
        Console.WriteLine("legacy " + string.Join(" ", legacy.ToArray()));
        Regex longRe = new Regex(@"^section (\d+) has (\d+) bytes, the engine's table (\d+)$"), legRe = new Regex(@"^section (\d+) is not read"),
              bufRe = new Regex(@"^the file has (\d+) bytes of section data, the engine's buffer (\d+)$");
        foreach (string path in File.ReadAllLines(list))
        {
            if (path.Trim().Length == 0)
                continue;
            byte[] data = File.ReadAllBytes(path);
            if (Detect(data) != n)
                continue;
            List<string> problems = LimitHook.Check(data, n, g);
            string verdict;
            if (problems == null)
                verdict = "none";
            else if (problems.Count == 0)
                verdict = "fits";
            else
            {
                List<string> parts = new List<string>();
                foreach (string pr in problems)
                {
                    Match m = longRe.Match(pr), m2 = legRe.Match(pr), m3 = bufRe.Match(pr);
                    parts.Add(m.Success ? "long:" + m.Groups[1].Value + ":" + m.Groups[2].Value + ":" + m.Groups[3].Value :
                              m2.Success ? "legacy:" + m2.Groups[1].Value :
                              m3.Success ? "buffer:" + m3.Groups[1].Value + ":" + m3.Groups[2].Value : "?" + pr);
                }
                verdict = "refuse " + string.Join(" ", parts.ToArray());
            }
            Console.WriteLine(verdict + "\t" + path);
        }
        return 0;
    }

    private static int Detect(byte[] data)
    {
        for (int n = 480; n <= 1600; n += 80)
        {
            uint t = (uint)(n * (n / 2 + 1));
            uint[] sig = { 2 * t, 2 * t, 2 * t, 4 * t, t, t };
            byte first = (byte)sig[0];
            for (int p = 0; p + 24 <= data.Length; p++)
            {
                if (data[p] != first) continue;
                int k = 0;
                while (k < 6 && BitConverter.ToUInt32(data, p + 4 * k) == sig[k]) k++;
                if (k == 6) return n;
            }
        }
        return 400;
    }

    private static int[] Full(int capacity, int plants)
    {
        int[] ids = new int[capacity];
        for (int i = 0; i < capacity; i++)
            ids[i] = 1100 + i;
        ids[0] = 1004;
        ids[capacity - 1] = plants;
        return ids;
    }

    private static bool Same(byte[] a, byte[] b)
    {
        for (int i = 0; i < a.Length; i++)
            if (a[i] != b[i]) return false;
        return true;
    }

    private static void Rel(List<byte> c, long start, long target, params byte[] opcode)
    {
        long next = start + c.Count + opcode.Length + 4;
        c.AddRange(opcode);
        c.AddRange(BitConverter.GetBytes(checked((int)(target - next))));
    }

    private static string Hex(byte[] b)
    {
        return BitConverter.ToString(b).Replace("-", "").ToLowerInvariant();
    }
}

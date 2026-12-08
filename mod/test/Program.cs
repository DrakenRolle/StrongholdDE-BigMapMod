using System;
using System.IO;
using System.Runtime.InteropServices;
using BigMapMod;

// usage: PatcherTest <original.dll> <patch_table.bin> <N> <reference.dll> [more N/reference pairs]
//        PatcherTest hook <data> <start> <image base>      prints the row hook code (hex) and its jump
//        PatcherTest fade <engine.dll>                     loads the engine, prints where the fade pass finds its data
//                                                          and runs the pass on a few made-up units
//        PatcherTest paintcode <data> <start> <image base> prints the paint hook code (hex) and the call at its first site
//        PatcherTest paint <engine.dll>                    loads the engine, installs the paint hook and checks it
//        PatcherTest picturecode <data> <start> <image base>   prints the picture stubs, the hash code and the call at
//                                                          the first site (hex), like tools/_pichook.py
//        PatcherTest picture <engine.dll>                  loads the engine, installs the picture hooks and checks them
//        PatcherTest limitcode <data> <start> <image base> <layer> <tiles> <delta>
//                                                          prints the old-files hook code and the call at its site (hex),
//                                                          like tools/_limhook.py
//        PatcherTest limit <engine.dll> <N> <patch_table.bin>  loads the engine, installs the old-files hook with the
//                                                          table's plant limit and checks it (refusal for N = 400)
//        PatcherTest guard <engine.dll> <N> <orig.dll> <list>  the section guard of the engine over every file of the list
//                                                          that is an N map (one line per file, like gscan.py)
//        PatcherTest policy                                checks the picture-skip rule (PicturePolicy)
//        PatcherTest tilescan <steps> <seed>               the lazy dirty-tile scan against a model of the game's scan
//        PatcherTest tilebench                             cost of both scans at full zoom-out on a 1200 map
//        PatcherTest rowkeep <steps> <seed>                KeepRowMeshes (RowKeeper) against the game's TilemapManager.filterRows
//        PatcherTest boxes <steps> <seed>                  the lazy / incremental object filter (ObjectFilter) against the
//                                                          game's ObjectPool.filterRows, with object traffic between the views
//        PatcherTest rowattack <steps> <seed>              RowKeeper against what each view's arguments say, with size changes
//                                                          before the rows, the game's tile scan taking over and a dirty-tile scan
//        PatcherTest boxattack <steps> <seed>              ObjectFilter against what each view's arguments say, views at the edges
//        PatcherTest perflog [print]                     the report lines of PerfLog from fixed numbers (print: only show them)
//        PatcherTest rowgroups <steps> <seed>              terrain row grouping (RowGroups): draw order of random maps against
//                                                          the game's, and the switch over random sessions with failures
//        PatcherTest mapimage <out folder>                 the map image export's geometry, band assembly (PNG files for
//                                                          check_mapimage.py), orientation test and file names
//        PatcherTest perflogattack [seed]                  PerfLog's container count, frame kinds and per-row number against own models
//        PatcherTest fzcode <data> <start> <slot>          prints the freeze hook's clock stubs and the calls at its two sites (hex),
//                                                          like work/zoom/fz_anim/tools/_fzhook.py
//        PatcherTest freeze <engine.dll>                   loads the engine, installs the freeze hook and checks that it holds the
//                                                          draw's animation timers and the plant clock and lets them go on
//        PatcherTest fzsizes <orig.dll> <patch_table.bin>  the freeze hook's sites in every engine the mod builds (480..1200)
//        PatcherTest fzpolicy                              the freeze switch on modelled zoom steps (no flapping, game scales run)
//        PatcherTest budget <steps> <seed>                 TileRedrawRowsPerFrame (RowBudget) against the game's rules, with negative controls
//        PatcherTest radar [seed]                          RadarOnlyWhenChanged's byte compare (RadarBytes), with a negative control
//        PatcherTest budgetbench                           cost of the radar compare / copy / hash and of a budgeted scan
public static class Program
{
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryW(string path);

    private static int Fade(string dll)
    {
        IntPtr module = LoadLibraryW(Path.GetFullPath(dll));
        if (module == IntPtr.Zero)
        {
            Console.WriteLine("LoadLibrary failed: " + Marshal.GetLastWin32Error());
            return 1;
        }
        RowHook.Fade f = RowHook.FindFade(module);
        long image = module.ToInt64();
        Console.WriteLine("units 0x{0:x} frame 0x{1:x} stamps 0x{2:x}", f.Units.ToInt64() - image, f.Frame.ToInt64() - image, f.Stamps.ToInt64() - image);
        // unit: countdown, alive, frame it was drawn in -> expected countdown after the pass for frame 7
        int[,] units = { { 5, 15, 1, 6, 14 }, { 6, 15, 1, 7, 15 }, { 7, 1, 1, 0, 1 }, { 8, 9, 0, 0, 9 }, { 2999, 2, 1, 3, 1 }, { 9, 0, 1, 0, 0 } };
        for (int k = 0; k < units.GetLength(0); k++)
        {
            Marshal.WriteInt32(f.Units, units[k, 0] * 0x414 + 0x300, units[k, 1]);
            Marshal.WriteInt16(f.Units, units[k, 0] * 0x414 + 0x324, (short)units[k, 2]);
            Marshal.WriteInt32(f.Stamps, units[k, 0] * 4, units[k, 3]);
        }
        int n = RowHook.CountDown(f, 7);
        int bad = n == 2 ? 0 : 1;
        for (int k = 0; k < units.GetLength(0); k++)
        {
            if (Marshal.ReadInt32(f.Units, units[k, 0] * 0x414 + 0x300) != units[k, 4])
                bad++;
        }
        Console.WriteLine("pass counted down " + n + " units (expected 2): " + (bad == 0 ? "ok" : "WRONG"));
        return bad;
    }

    [DllImport("kernel32", SetLastError = true)]
    private static extern IntPtr VirtualAlloc(IntPtr address, UIntPtr size, uint type, uint protect);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void Hooked(IntPtr mapObject);

    private static int Paint(string dll)
    {
        IntPtr module = LoadLibraryW(Path.GetFullPath(dll));
        if (module == IntPtr.Zero)
        {
            Console.WriteLine("LoadLibrary failed: " + Marshal.GetLastWin32Error());
            return 1;
        }
        long image = module.ToInt64();
        PaintHook.Engine e = PaintHook.Find(module);
        Console.WriteLine("map 0x{0:x} first 0x{1:x} second 0x{2:x}", e.MapObject.ToInt64() - image, e.FlagFirst.ToInt64() - image, e.FlagSecond.ToInt64() - image);
        int pe = Marshal.ReadInt32(module, 0x3C);
        long size = (uint)Marshal.ReadInt32(module, pe + 24 + 56);
        IntPtr cave = IntPtr.Zero;
        for (long a = (image + size + 0xFFFF) & ~0xFFFFL; cave == IntPtr.Zero && a < image + 0x60000000; a += 0x10000)
            cave = VirtualAlloc(new IntPtr(a), (UIntPtr)0x1000u, 0x3000, 0x40);
        PaintHook.Install(module, e, cave);
        int bad = 0;
        long code = cave.ToInt64() + PaintHook.DataSize;
        foreach (int site in PaintHook.Sites)
        {
            if (Marshal.ReadByte(module, site) != 0xe8 || image + site + 5 + Marshal.ReadInt32(module, site + 1) != code)
                bad++;
        }
        Console.WriteLine("the " + PaintHook.Sites.Length + " calls go to the hook: " + (bad == 0 ? "ok" : "WRONG"));

        // What "everything changed" writes: 3 into the table of changed tiles (lea r9, [rcx + table]; mov edx, tiles)
        int table = Marshal.ReadInt32(module, PaintHook.Refresh + 4 + 3), tiles = Marshal.ReadInt32(module, PaintHook.Refresh + 0x15 + 1);
        IntPtr changed = new IntPtr(e.MapObject.ToInt64() + table);
        Hooked hooked = (Hooked)Marshal.GetDelegateForFunctionPointer(new IntPtr(code), typeof(Hooked));

        // enabled: the call is only counted
        Marshal.WriteByte(changed, 0, 0);
        Marshal.WriteByte(changed, tiles - 1, 0);
        Marshal.WriteInt32(e.FlagFirst, 0);
        Marshal.WriteInt32(e.FlagSecond, 0);
        e.Enable(true);
        hooked(e.MapObject);
        hooked(e.MapObject);
        bool counted = e.Skipped == 2 && Marshal.ReadByte(changed, 0) == 0 && Marshal.ReadByte(changed, tiles - 1) == 0;
        Console.WriteLine("enabled: counted " + e.Skipped + " calls (expected 2), nothing marked: " + (counted ? "ok" : "WRONG"));
        if (!counted) bad++;

        // the plugin's flush: everything is marked, both pass flags are set
        PaintHook.Flush(e);
        bool flushed = e.Flushed == 2 && Marshal.ReadByte(changed, 0) == 3 && Marshal.ReadByte(changed, tiles - 1) == 3 &&
                       Marshal.ReadInt32(e.FlagFirst) == 1 && Marshal.ReadInt32(e.FlagSecond) == 1;
        Console.WriteLine("flush: " + tiles + " tiles marked, flags set: " + (flushed ? "ok" : "WRONG"));
        if (!flushed) bad++;

        // disabled: the call does what it always did
        Marshal.WriteByte(changed, 0, 0);
        Marshal.WriteByte(changed, tiles - 1, 0);
        e.Enable(false);
        hooked(e.MapObject);
        bool original = e.Skipped == 2 && Marshal.ReadByte(changed, 0) == 3 && Marshal.ReadByte(changed, tiles - 1) == 3;
        Console.WriteLine("disabled: the engine's own function runs: " + (original ? "ok" : "WRONG"));
        if (!original) bad++;
        return bad;
    }

    public static int Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "mapimage")
            return MapImageTest.Run(args[1]);
        if (args.Length == 2 && args[0] == "fade")
            return Fade(args[1]);
        if (args.Length == 2 && args[0] == "paint")
            return Paint(args[1]);
        if (args.Length == 2 && args[0] == "picture")
            return PictureTest.Run(args[1]);
        if (args.Length == 4 && args[0] == "picturecode")
            return PictureTest.Code(args);
        if (args.Length == 7 && args[0] == "limitcode")
            return LimitTest.Code(args);
        if (args.Length == 4 && args[0] == "limit")
            return LimitTest.Run(args[1], int.Parse(args[2]), args[3]);
        if (args.Length == 5 && args[0] == "guard")
            return LimitTest.Guard(args[1], int.Parse(args[2]), args[3], args[4]);
        if (args.Length == 1 && args[0] == "policy")
            return PicturePolicyTest.Run();
        if (args.Length == 3 && args[0] == "tilescan")
            return Model.Run(int.Parse(args[1]), int.Parse(args[2]));
        if (args.Length == 3 && args[0] == "rowkeep")
            return ViewFilterTest.RunRows(int.Parse(args[1]), int.Parse(args[2]));
        if (args.Length == 3 && args[0] == "boxes")
            return ViewFilterTest.RunBoxes(int.Parse(args[1]), int.Parse(args[2]));
        if (args.Length == 3 && args[0] == "rowattack")
            return ReviewAttackTest.RunRows(int.Parse(args[1]), int.Parse(args[2]));
        if (args.Length == 3 && args[0] == "boxattack")
            return ReviewAttackTest.RunBoxes(int.Parse(args[1]), int.Parse(args[2]));
        if (args.Length >= 1 && args.Length <= 2 && args[0] == "perflog")
            return PerfLogTest.Run(args.Length == 2 && args[1] == "print") == 0 ? 0 : 1;
        if (args.Length >= 1 && args.Length <= 2 && args[0] == "perflogattack")
            return PerfLogAttack.Run(args.Length == 2 ? int.Parse(args[1]) : 1) == 0 ? 0 : 1;
        if (args.Length == 3 && args[0] == "rowgroups")
            return RowGroupsTest.Run(int.Parse(args[1]), int.Parse(args[2]));
        if (args.Length == 1 && args[0] == "tilebench")
            return Model.Bench();
        if (args.Length == 4 && args[0] == "fzcode")
            return FarFreezeTest.Code(args);
        if (args.Length == 2 && args[0] == "freeze")
            return FarFreezeTest.Run(args[1]);
        if (args.Length == 3 && args[0] == "fzsizes")
            return FarFreezeTest.Sizes(args[1], args[2]);
        if (args.Length == 1 && args[0] == "fzpolicy")
            return FarFreezeTest.Policy();
        if (args.Length == 3 && args[0] == "budget")
            return BudgetTest.RunBudget(int.Parse(args[1]), int.Parse(args[2])) == 0 ? 0 : 1;
        if (args.Length >= 1 && args.Length <= 2 && args[0] == "radar")
            return BudgetTest.RunRadar(args.Length == 2 ? int.Parse(args[1]) : 1) == 0 ? 0 : 1;
        if (args.Length == 1 && args[0] == "budgetbench")
            return BudgetTest.Bench();
        if (args.Length == 4 && args[0] == "paintcode")
        {
            long data = long.Parse(args[1]), start = long.Parse(args[2]), image = long.Parse(args[3]);
            Console.WriteLine(BitConverter.ToString(PaintHook.Code(data, start, image)).Replace("-", "").ToLowerInvariant());
            Console.WriteLine(BitConverter.ToString(PaintHook.Call(image + PaintHook.Sites[0], start)).Replace("-", "").ToLowerInvariant());
            return 0;
        }
        if (args.Length == 4 && args[0] == "hook")
        {
            long data = long.Parse(args[1]), start = long.Parse(args[2]), image = long.Parse(args[3]);
            Console.WriteLine(BitConverter.ToString(RowHook.Code(data, start, image)).Replace("-", "").ToLowerInvariant());
            Console.WriteLine(BitConverter.ToString(RowHook.Jump(image + RowHook.Site, start)).Replace("-", "").ToLowerInvariant());
            return 0;
        }
        byte[] original = File.ReadAllBytes(args[0]);
        byte[] table = File.ReadAllBytes(args[1]);
        int failures = 0;
        for (int i = 2; i + 1 < args.Length; i += 2)
        {
            int n = int.Parse(args[i]);
            byte[] reference = File.ReadAllBytes(args[i + 1]);
            byte[] patched;
            try
            {
                patched = EnginePatcher.Apply(original, table, n);
            }
            catch (EnginePatcher.PatchException e)
            {
                Console.WriteLine("N=" + n + ": patcher refused: " + e.Message);
                failures++;
                continue;
            }
            bool same = patched.Length == reference.Length;
            int firstDiff = -1;
            if (same)
            {
                for (int k = 0; k < patched.Length; k++)
                {
                    if (patched[k] != reference[k]) { same = false; firstDiff = k; break; }
                }
            }
            Console.WriteLine("N=" + n + ": " + (same ? "identical to the Python reference" : "DIFFERENT (first difference at file offset " + firstDiff + ")"));
            if (!same) failures++;
        }
        return failures;
    }
}

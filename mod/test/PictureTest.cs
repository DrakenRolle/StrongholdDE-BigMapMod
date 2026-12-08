using System;
using System.IO;
using System.Runtime.InteropServices;
using BigMapMod;

// PatcherTest picturecode <data> <start> <image base>   prints the picture stubs, the hash code (placed at data + HashOffset),
//                                                       the call at the first site and the frame start stub (placed at
//                                                       data + FrameStubOffset, queue at 0x563f0c), all hex, like tools/_pichook.py
// PatcherTest picture <engine.dll>                      loads the engine, installs both hooks and checks them
public static class PictureTest
{
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryW(string path);

    [DllImport("kernel32", SetLastError = true)]
    private static extern IntPtr VirtualAlloc(IntPtr address, UIntPtr size, uint type, uint protect);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint HashFn(int a, int b, int c, int d, int e, int f, int g);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void FrameStartFn(IntPtr output);

    /// <summary>args: "picturecode", data, start, image base (decimal).</summary>
    public static int Code(string[] args)
    {
        long data = long.Parse(args[1]), start = long.Parse(args[2]), image = long.Parse(args[3]);
        Console.WriteLine(Hex(PictureHook.Code(data, start, image)));
        Console.WriteLine(Hex(PictureHook.HashCode(data + PictureHook.HashOffset)));
        Console.WriteLine(Hex(PictureHook.Call(image + PictureHook.Sites[0], start)));
        Console.WriteLine(Hex(PictureHook.FrameStartCode(data, data + PictureHook.FrameStubOffset, image, 0x563f0c)));
        return 0;
    }

    public static int Run(string dll)
    {
        IntPtr module = LoadLibraryW(Path.GetFullPath(dll));
        if (module == IntPtr.Zero)
        {
            Console.WriteLine("LoadLibrary failed: " + Marshal.GetLastWin32Error());
            return 1;
        }
        long image = module.ToInt64();
        PictureHook.Engine e = PictureHook.Find(module);
        Console.WriteLine("picture counter 0x{0:x}", e.Frame.ToInt64() - image);
        int pe = Marshal.ReadInt32(module, 0x3C);
        long size = (uint)Marshal.ReadInt32(module, pe + 24 + 56);
        IntPtr cave = IntPtr.Zero;
        for (long a = (image + size + 0xFFFF) & ~0xFFFFL; cave == IntPtr.Zero && a < image + 0x60000000; a += 0x10000)
            cave = VirtualAlloc(new IntPtr(a), (UIntPtr)0x1000u, 0x3000, 0x40);
        PictureHook.Install(module, e, cave, true);
        int bad = 0;

        // Each call goes to a stub that tests the skip flag (cmp dword [rip+x], 0 at the start) and then jumps to
        // the site's original target (jmp rel32 at +9). The frame start (site 0) has its own, longer stub.
        long code = cave.ToInt64() + PictureHook.DataSize;
        long frameStub = cave.ToInt64() + PictureHook.FrameStubOffset;
        if (PictureHook.Code(cave.ToInt64(), code, image).Length != PictureHook.Sites.Length * PictureHook.StubSize)
            bad++;
        for (int i = 0; i < PictureHook.Sites.Length; i++)
        {
            int site = PictureHook.Sites[i];
            IntPtr stub = new IntPtr(i == 0 ? frameStub : code + i * PictureHook.StubSize);
            if (Marshal.ReadByte(module, site) != 0xe8 || image + site + 5 + Marshal.ReadInt32(module, site + 1) != stub.ToInt64() ||
                Marshal.ReadByte(stub, 0) != 0x83 || Marshal.ReadByte(stub, 1) != 0x3d ||
                stub.ToInt64() + 7 + Marshal.ReadInt32(stub, 2) != cave.ToInt64() || Marshal.ReadByte(stub, 9) != 0xe9 ||
                stub.ToInt64() + 14 + Marshal.ReadInt32(stub, 10) != image + PictureHook.Targets[i])
                bad++;
        }
        Console.WriteLine("the " + PictureHook.Sites.Length + " calls go to stubs that test the flag and go on to the original: " + (bad == 0 ? "ok" : "WRONG"));

        long hash = cave.ToInt64() + PictureHook.HashOffset;
        bool jump = e.FastHash && Marshal.ReadByte(module, PictureHook.Hash) == 0xe9 &&
                    image + PictureHook.Hash + 5 + Marshal.ReadInt32(module, PictureHook.Hash + 1) == hash;
        Console.WriteLine("the hash jumps to its replacement: " + (jump ? "ok" : "WRONG"));
        if (!jump) bad++;

        // The engine's hash entry (through the jump) against the formula in C#, on fixed inputs that cover signs,
        // the high bits and single-field changes.
        HashFn fn = (HashFn)Marshal.GetDelegateForFunctionPointer(new IntPtr(image + PictureHook.Hash), typeof(HashFn));
        int[][] inputs =
        {
            new[] { 0, 0, 0, 0, 0, 0, 0 },
            new[] { 1, 0, 0, 0, 0, 0, 0 },
            new[] { 0, 0, 0, 0, 0, 0, 1 },
            new[] { -1, -1, -1, -1, -1, -1, -1 },
            new[] { int.MinValue, int.MaxValue, 7, -7, 0x1234567, -0x7654321, 400 },
            new[] { 599, 601, 0x5a, 3, 0x8000, 0x10001, -2 },
            new[] { 12345, 0, 600, 1199, 255, 0x3f00, 65535 },
        };
        int wrong = 0;
        foreach (int[] v in inputs)
        {
            uint got = fn(v[0], v[1], v[2], v[3], v[4], v[5], v[6]);
            uint want = PictureHook.HashOf(v[0], v[1], v[2], v[3], v[4], v[5], v[6]);
            if (got != want)
            {
                wrong++;
                Console.WriteLine("  hash(" + string.Join(",", v) + ") = 0x" + got.ToString("x8") + ", expected 0x" + want.ToString("x8"));
            }
        }
        Random r = new Random(5);
        for (int k = 0; k < 10000; k++)
        {
            int[] v = new int[7];
            for (int j = 0; j < 7; j++)
                v[j] = r.Next(int.MinValue, int.MaxValue);
            if (fn(v[0], v[1], v[2], v[3], v[4], v[5], v[6]) != PictureHook.HashOf(v[0], v[1], v[2], v[3], v[4], v[5], v[6]))
                wrong++;
        }
        Console.WriteLine("hash on " + (inputs.Length + 10000) + " inputs equals the formula: " + (wrong == 0 ? "ok" : "WRONG (" + wrong + ")"));
        if (wrong != 0) bad++;

        // The first stub in front of the engine's own frame start (an engine without a map: nothing pending, the
        // function only counts the picture and swaps its lists). Its argument is the output object, as at the site.
        long output = image + 0x4b5a0 + 7 + RowHook.Operand(module, 0x4b5a0, 0x48, 0x8d, 0x0d);    // lea rcx, [output]
        FrameStartFn start = (FrameStartFn)Marshal.GetDelegateForFunctionPointer(new IntPtr(frameStub), typeof(FrameStartFn));
        int before = e.Picture;
        e.Skip(true);
        start(new IntPtr(output));
        bool skipped = e.Picture == before;
        e.Skip(false);
        start(new IntPtr(output));
        bool counted = e.Picture == before + 1;
        Console.WriteLine("skip on: no picture, skip off: picture counted: " + (skipped && counted ? "ok" : "WRONG"));
        if (!(skipped && counted)) bad++;

        // Records written between two ticks wait in the output's queue; the tick's count includes them. With skip
        // on the stub must still copy them to the front of the game's buffer, and nothing more.
        const int queued = 2, record = 42;
        IntPtr outp = new IntPtr(output), queue = new IntPtr(output + e.Staging);
        IntPtr buffer = Marshal.AllocHGlobal(record * (queued + 1));
        long oldPointer = Marshal.ReadInt64(outp, 0);
        int oldCount = Marshal.ReadInt32(outp, 8);
        byte[] oldQueue = new byte[record * queued];
        Marshal.Copy(queue, oldQueue, 0, oldQueue.Length);
        for (int i = 0; i < record * queued; i++)
            Marshal.WriteByte(queue, i, (byte)(i + 1));
        for (int i = 0; i < record * (queued + 1); i++)
            Marshal.WriteByte(buffer, i, 0xee);
        Marshal.WriteInt64(outp, 0, buffer.ToInt64());
        Marshal.WriteInt32(outp, 8, queued);
        before = e.Picture;
        e.Skip(true);
        start(outp);
        e.Skip(false);
        bool handed = e.Picture == before && Marshal.ReadInt32(outp, 8) == queued && Marshal.ReadInt64(outp, 0) == buffer.ToInt64();
        for (int i = 0; i < record * (queued + 1); i++)
        {
            if (Marshal.ReadByte(buffer, i) != (i < record * queued ? (byte)(i + 1) : (byte)0xee))
                handed = false;
        }
        Marshal.WriteInt32(outp, 8, 0);
        e.Skip(true);
        Marshal.WriteByte(buffer, 0, 0xee);
        start(outp);                                        // nothing queued: the buffer is not touched
        e.Skip(false);
        if (Marshal.ReadByte(buffer, 0) != 0xee)
            handed = false;
        Marshal.Copy(oldQueue, 0, queue, oldQueue.Length);
        Marshal.WriteInt64(outp, 0, oldPointer);
        Marshal.WriteInt32(outp, 8, oldCount);
        Marshal.FreeHGlobal(buffer);
        Console.WriteLine("skip on: the records queued between ticks still reach the game's buffer: " + (handed ? "ok" : "WRONG"));
        if (!handed) bad++;
        return bad;
    }

    private static string Hex(byte[] b)
    {
        return BitConverter.ToString(b).Replace("-", "").ToLowerInvariant();
    }
}

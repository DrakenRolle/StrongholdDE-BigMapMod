using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace BigMapMod
{
    /// <summary>
    /// Machine code of the "paint fast in the editor" hook (see EditorPaint in Plugin.cs). Free of game references
    /// so that the test program can compare it with the prototype in tools/_painthook.py.
    ///
    /// When terrain is painted, the engine applies the brush and marks the tiles around it as changed. That is all
    /// it does in a running game. In the editor every one of the seven paint functions then also asks for the whole
    /// map to be worked out again, which is what makes painting slow on a big map (the work grows with the map, not
    /// with the brush). The hook sits on these seven calls: while it is enabled it only counts them, and the plugin
    /// asks for the whole map once the stroke is over.
    /// </summary>
    internal static class PaintHook
    {
        [DllImport("kernel32", SetLastError = true)]
        private static extern bool VirtualProtect(IntPtr address, UIntPtr size, uint protect, out uint oldProtect);

        [DllImport("kernel32")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32")]
        private static extern bool FlushInstructionCache(IntPtr process, IntPtr address, UIntPtr size);

        // Addresses in the engine's code, image relative (the patcher never moves code).
        public const int Refresh = 0x27a70;             // void (map object): everything changed
        /// <summary>The calls of Refresh in the paint functions (call rel32).</summary>
        public static readonly int[] Sites = { 0xc664, 0xc86c, 0xcad8, 0xccfc, 0xcf15, 0xd120, 0xd661 };

        public const int DataSize = 16;                 // int enabled, int count of the calls left out
        private const int Enabled = 0, Count = 4;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void RefreshFn(IntPtr mapObject);

        /// <summary>The hook in one loaded engine.</summary>
        internal sealed class Engine
        {
            public IntPtr Data;                         // DataSize bytes, the code follows
            public IntPtr MapObject;                    // what the paint functions pass to Refresh
            public IntPtr FlagFirst, FlagSecond;        // "run this pass over the changed rows in the next tick"
            public RefreshFn RefreshAll;
            public int Flushed;                         // value of the counter the whole map was last asked for
            public int LastCount, LastPaint;            // counter at the last tick, time of the last tick that painted

            public int Skipped { get { return Marshal.ReadInt32(Data, Count); } }

            public void Enable(bool on) { Marshal.WriteInt32(Data, Enabled, on ? 1 : 0); }
        }

        /// <summary>data: address of the hook's data; start: address the code is placed at.</summary>
        public static byte[] Code(long data, long start, long imageBase)
        {
            List<byte> c = new List<byte>();
            Rel(c, start, data + Enabled, 0x8b, 0x05);                  // mov eax, [enabled]     (rax is free at a call)
            c.Add(0x85); c.Add(0xc0);                                   // test eax, eax
            c.Add(0x74); c.Add(0x07);                                   // je original
            Rel(c, start, data + Count, 0xff, 0x05);                    // inc dword [count]
            c.Add(0xc3);                                                // ret
            Rel(c, start, imageBase + Refresh, 0xe9);                   // original: jmp Refresh  (rcx untouched)
            return c.ToArray();
        }

        /// <summary>The bytes of a call at site that goes to code.</summary>
        public static byte[] Call(long site, long code)
        {
            List<byte> c = new List<byte>();
            Rel(c, site, code, 0xe8);
            return c.ToArray();
        }

        /// <summary>
        /// Checks that the engine's code is the expected one and reads from it where this engine keeps its data
        /// (the patcher moves data, the instructions carry the addresses).
        /// </summary>
        public static Engine Find(IntPtr module)
        {
            long image = module.ToInt64();
            foreach (int site in Sites)
            {
                if (site + 5 + RowHook.Operand(module, site, 0xe8) != Refresh)
                    throw new InvalidOperationException("the engine's code at 0x" + site.ToString("x") + " looks different than expected");
            }
            Engine e = new Engine();
            long map = image + 0xc65d + 7 + RowHook.Operand(module, 0xc65d, 0x48, 0x8d, 0x0d);     // lea rcx, [map object]
            e.MapObject = new IntPtr(map);
            e.FlagSecond = new IntPtr(image + 0xc669 + 10 + RowHook.Operand(module, 0xc669, 0xc7, 0x05));  // mov dword [flag], 1
            e.FlagFirst = new IntPtr(map + RowHook.Operand(module, 0x43ad9, 0x83, 0xb9));          // cmp dword [rcx + flag], 0
            e.RefreshAll = (RefreshFn)Marshal.GetDelegateForFunctionPointer(new IntPtr(image + Refresh), typeof(RefreshFn));
            return e;
        }

        /// <summary>
        /// Puts the hook into an engine that is not running: the code goes to cave (writable, executable, within
        /// reach of 32 bit jumps), the seven calls are pointed at it. The hook starts disabled.
        /// </summary>
        public static void Install(IntPtr module, Engine e, IntPtr cave)
        {
            long image = module.ToInt64(), data = cave.ToInt64(), code = data + DataSize;
            for (int i = 0; i < DataSize; i += 4)
                Marshal.WriteInt32(cave, i, 0);
            byte[] body = Code(data, code, image);
            Marshal.Copy(body, 0, new IntPtr(code), body.Length);
            e.Data = cave;
            foreach (int site in Sites)
            {
                IntPtr at = new IntPtr(image + site);
                byte[] call = Call(image + site, code);
                uint old;
                if (!VirtualProtect(at, (UIntPtr)(uint)call.Length, 0x40, out old))
                    throw new InvalidOperationException("VirtualProtect failed (error " + Marshal.GetLastWin32Error() + ")");
                Marshal.Copy(call, 0, at, call.Length);
                VirtualProtect(at, (UIntPtr)(uint)call.Length, old, out old);
                FlushInstructionCache(GetCurrentProcess(), at, (UIntPtr)(uint)call.Length);
            }
        }

        /// <summary>
        /// What the paint functions do after their own marking in the editor: everything counts as changed, and
        /// the passes over the changed rows run in the next tick. Only with the engine's lock held.
        /// </summary>
        public static void Flush(Engine e)
        {
            e.Flushed = e.LastCount = e.Skipped;
            Marshal.WriteInt32(e.FlagFirst, 1);
            Marshal.WriteInt32(e.FlagSecond, 1);
            e.RefreshAll(e.MapObject);
        }

        /// <summary>An instruction that ends with a 32 bit distance from its own end to the target.</summary>
        private static void Rel(List<byte> c, long start, long target, params byte[] opcode)
        {
            long next = start + c.Count + opcode.Length + 4;
            c.AddRange(opcode);
            c.AddRange(BitConverter.GetBytes(checked((int)(target - next))));
        }
    }
}

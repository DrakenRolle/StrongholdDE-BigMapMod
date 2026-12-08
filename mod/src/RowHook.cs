using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace BigMapMod
{
    /// <summary>
    /// Machine code of the "draw only a window of map rows" hook (see RowWindow in Plugin.cs). Kept free of game
    /// references so that the test program can compare it with the prototype in tools/_winhook.py.
    ///
    /// The engine's draw function walks over all map rows in screen order. At the start of a row (Site) it tests
    /// the number of columns and enters the column loop. The hook replaces that test by a jump to this code, which
    /// lets rows outside two windows [R0, R1) and [S0, S1) take the short way to the end of the row. It keeps the
    /// two things the skipped part would have left behind for the next row: the advance in the table of tiles and
    /// the "width" state.
    /// </summary>
    internal static class RowHook
    {
        // Addresses inside the draw function, image relative (the patcher never moves code).
        public const int Site = 0x1c9a8;        // test edx, edx / jle Empty      edx = number of columns of the row
        public const int Cont = 0x1c9b0;        // the column loop
        public const int Empty = 0x1eb38;       // a row without columns
        public const int Tail = 0x1f69a;        // end of a row

        /// <summary>The eight bytes at Site that the jump replaces.</summary>
        public static readonly byte[] SiteBytes = { 0x85, 0xd2, 0x0f, 0x8e, 0x88, 0x21, 0x00, 0x00 };

        /// <summary>data: address of the four int32 R0, R1, S0, S1; start: address the code is placed at.</summary>
        public static byte[] Code(long data, long start, long imageBase)
        {
            List<byte> c = new List<byte>();
            Raw(c, 0x8b, 0x84, 0x24, 0x9c, 0x00, 0x00, 0x00);           // mov eax, [rsp+0x9c]      current row
            Rel(c, start, data, 0x3b, 0x05);                            // cmp eax, [R0]
            int j1 = c.Count; Raw(c, 0x7c, 0x00);                       // jl second
            Rel(c, start, data + 4, 0x3b, 0x05);                        // cmp eax, [R1]
            int j2 = c.Count; Raw(c, 0x7c, 0x00);                       // jl draw
            c[j1 + 1] = (byte)(c.Count - (j1 + 2));                     // second:
            Rel(c, start, data + 8, 0x3b, 0x05);                        // cmp eax, [S0]
            int j3 = c.Count; Raw(c, 0x7c, 0x00);                       // jl skip
            Rel(c, start, data + 12, 0x3b, 0x05);                       // cmp eax, [S1]
            int j4 = c.Count; Raw(c, 0x7d, 0x00);                       // jge skip
            c[j2 + 1] = (byte)(c.Count - (j2 + 2));                     // draw:
            Raw(c, 0x85, 0xd2);                                         // test edx, edx            (the replaced instructions)
            Rel(c, start, imageBase + Empty, 0x0f, 0x8e);               // jle Empty
            Rel(c, start, imageBase + Cont, 0xe9);                      // jmp Cont
            c[j3 + 1] = (byte)(c.Count - (j3 + 2));                     // skip:
            c[j4 + 1] = (byte)(c.Count - (j4 + 2));
            Raw(c, 0x33, 0xc0);                                         // xor eax, eax
            Raw(c, 0x3b, 0x94, 0x24, 0x98, 0x00, 0x00, 0x00);           // cmp edx, [rsp+0x98]
            Raw(c, 0x0f, 0x95, 0xc0);                                   // setne al
            Raw(c, 0x03, 0x84, 0x24, 0xb4, 0x00, 0x00, 0x00);           // add eax, [rsp+0xb4]
            Raw(c, 0x48, 0x98);                                         // cdqe
            Raw(c, 0x48, 0x89, 0x84, 0x24, 0xa0, 0x00, 0x00, 0x00);     // mov [rsp+0xa0], rax      table advance of this row
            Raw(c, 0x8b, 0xfa);                                         // mov edi, edx             width state for the next row
            Rel(c, start, imageBase + Tail, 0xe9);                      // jmp Tail
            return c.ToArray();
        }

        /// <summary>The bytes that replace SiteBytes: a jump to the hook code, padded with nops.</summary>
        public static byte[] Jump(long site, long code)
        {
            List<byte> c = new List<byte>();
            Rel(c, site, code, 0xe9);
            while (c.Count < SiteBytes.Length)
                c.Add(0x90);
            return c.ToArray();
        }

        // ---- the fade pass (see RowWindow.AfterTick) ----

        // The engine's table of units.
        private const int UnitCount = 3000, UnitSize = 0x414;
        private const int UnitFade = 0x300;             // int: 0 shown, 1 hidden, more: shown for that many frames
        private const int UnitAlive = 0x324;            // short

        /// <summary>Where one engine keeps what the fade pass needs.</summary>
        internal sealed class Fade
        {
            public IntPtr Units;        // the table of units
            public IntPtr Stamps;       // per unit: the number of the last frame it was drawn in
            public IntPtr Frame;        // the number of the current frame
            public int LastFrame = -1;
        }

        /// <summary>
        /// Reads from the engine's code where its data is. The patcher moves data but never code, so the
        /// instructions are where they are in the original, with the addresses of this engine in them.
        /// </summary>
        public static Fade FindFade(IntPtr module)
        {
            long image = module.ToInt64();
            long units = image + 0x1e34d + 7 + Operand(module, 0x1e34d, 0x48, 0x8d, 0x3d);         // lea rdi, [units]
            long output = image + 0x1e339 + 7 + Operand(module, 0x1e339, 0x48, 0x8d, 0x0d);        // lea rcx, [output]
            Fade f = new Fade();
            f.Units = new IntPtr(units);
            f.Frame = new IntPtr(output + Operand(module, 0x11ecda, 0xff, 0x83));                  // inc dword [output + frame]
            f.Stamps = new IntPtr(output + Operand(module, 0x11d7de, 0x42, 0x89, 0x84, 0xa3));     // mov [output + unit * 4 + stamps], eax
            return f;
        }

        /// <summary>The 32 bit operand that follows the given instruction bytes at this place in the engine's code.</summary>
        internal static int Operand(IntPtr module, int rva, params byte[] opcode)
        {
            for (int i = 0; i < opcode.Length; i++)
            {
                if (Marshal.ReadByte(module, rva + i) != opcode[i])
                    throw new InvalidOperationException("the engine's code at 0x" + rva.ToString("x") + " looks different than expected");
            }
            return Marshal.ReadInt32(module, rva + opcode.Length);
        }

        /// <summary>
        /// What the draw loop does to a unit it draws while the unit is "shown for n more frames", for the units
        /// it did not draw in the given frame. Returns how many there were.
        /// </summary>
        public static int CountDown(Fade f, int frame)
        {
            int n = 0;
            for (int i = 1; i < UnitCount; i++)
            {
                int unit = i * UnitSize;
                int left = Marshal.ReadInt32(f.Units, unit + UnitFade);
                if (left > 1 && Marshal.ReadInt16(f.Units, unit + UnitAlive) != 0 && Marshal.ReadInt32(f.Stamps, i * 4) != frame)
                {
                    Marshal.WriteInt32(f.Units, unit + UnitFade, left - 1);
                    n++;
                }
            }
            return n;
        }

        private static void Raw(List<byte> c, params byte[] bytes)
        {
            c.AddRange(bytes);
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

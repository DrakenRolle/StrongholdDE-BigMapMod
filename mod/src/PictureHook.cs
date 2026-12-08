using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace BigMapMod
{
    /// <summary>
    /// Machine code of the "picture skip" and "fast change hash" hooks (see PictureSkip.cs). Free of game references
    /// so that the test program can compare it with the prototype in tools/_pichook.py.
    ///
    /// Every engine tick (DLL_RunTick) runs the simulation and then makes a "picture": it walks over every tile in
    /// view, works out its record, hashes it and sends what changed. On a big map zoomed far out the picture costs
    /// about 27 ms and the simulation about 1 ms. Picture skip: four calls inside DLL_RunTick go through small stubs
    /// that leave the call out while the skip flag is set. The four are everything that belongs to the picture: the
    /// output's frame start (picture counter + 1, swap of the lists of drawn objects), the draw, the ambient sounds
    /// (which count what the draw saw) and the deletion pass (objects of the last picture that were not drawn again).
    /// Because the counter and the lists stay as they are, a tick without a picture is invisible to the engine's
    /// output: the next picture is compared with the last one that was actually sent.
    ///
    /// The frame start does one more thing that has nothing to do with the picture: records the engine wrote
    /// between two ticks (the sound and the message of a click, for example) wait in a queue inside the output
    /// object, and the frame start copies them to the front of the buffer the game gave this tick. The count of
    /// records already includes them. So its stub does that copy itself when it leaves the frame start out;
    /// otherwise those records would be lost and the game would read whatever the buffer held before.
    ///
    /// Fast change hash: the engine hashes seven numbers per tile (and per object) with a CRC table only to see
    /// whether the record changed since it was last sent. A multiply-xor hash of the same numbers does that job
    /// in a fraction of the time.
    /// </summary>
    internal static class PictureHook
    {
        [DllImport("kernel32", SetLastError = true)]
        private static extern bool VirtualProtect(IntPtr address, UIntPtr size, uint protect, out uint oldProtect);

        [DllImport("kernel32")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32")]
        private static extern bool FlushInstructionCache(IntPtr process, IntPtr address, UIntPtr size);

        // Addresses in the engine's code, image relative (the patcher never moves code).
        /// <summary>The calls (call rel32) inside DLL_RunTick (0x4b3f0) that make the picture.</summary>
        public static readonly int[] Sites = { 0x4b5a7, 0x4b709, 0x4b715, 0x4b753 };
        /// <summary>What they call: frame start, draw, ambient sounds, deletion pass.</summary>
        public static readonly int[] Targets = { 0x11eca0, 0x1c6d0, 0x2fd0, 0x119f50 };
        /// <summary>The change hash: uint (seven int), a leaf function without branches.</summary>
        public const int Hash = 0x119720;

        /// <summary>
        /// Its only two callers. Both turn the 32 bit result into a 64 bit number (mov r8d, eax / mov ecx, eax) and
        /// compare it with the one stored at the last picture, where -1 (all 64 bits set) means "not sent". No
        /// result of the hash can be -1, the replacement keeps that.
        /// </summary>
        private static readonly int[] HashCalls = { 0x11d0d0, 0x11e74d };

        /// <summary>The first instruction of the hash (mov [rsp+8], rbx), which the jump to the replacement takes.</summary>
        private static readonly byte[] HashEntry = { 0x48, 0x89, 0x5c, 0x24, 0x08 };

        public const int DataSize = 16;                 // int skip
        public const int StubSize = 15;                 // one stub per site, in the order of Sites
        public const int HashOffset = 96;               // from the start of the hook's page: the replacement hash
        public const int FrameStubOffset = 256;         // from the start of the hook's page: the stub of Sites[0]

        /// <summary>The engine's memcpy (rcx destination, rdx source, r8 bytes), which the frame start calls at 0x11ecd5.</summary>
        public const int MemCopy = 0x123190;
        private const int RecordBytes = 42;             // one record of the output: 21 shorts

        // The odd multipliers of the replacement hash (64 bit golden ratio, xxHash and murmur3 constants).
        private const ulong K0 = 0x9E3779B97F4A7C15, K1 = 0xC2B2AE3D27D4EB4F, K2 = 0x165667B19E3779F9,
                            K3 = 0xD6E8FEB86659FD93, K4 = 0xFF51AFD7ED558CCD;

        /// <summary>The hook in one loaded engine.</summary>
        internal sealed class Engine
        {
            public IntPtr Data;                         // DataSize bytes (int skip), the code follows
            public IntPtr Frame;                        // int: the engine's picture counter
            public bool FastHash;                       // the hash replacement is installed
            public int Staging;                         // in the output object: the queue of records written between ticks

            /// <summary>While on, the engine's ticks run the simulation only. Set it before the tick.</summary>
            public void Skip(bool on) { Marshal.WriteInt32(Data, 0, on ? 1 : 0); }

            /// <summary>Goes up by one with every tick that made a picture.</summary>
            public int Picture { get { return Marshal.ReadInt32(Frame); } }
        }

        /// <summary>
        /// The four stubs, StubSize bytes each. data: address of the hook's data; start: address the code is placed
        /// at. A stub replaces the call's target: with skip set it returns to DLL_RunTick at once, otherwise it jumps
        /// to the target, which then returns to DLL_RunTick itself (the arguments in rcx/rdx are untouched).
        /// The first of them is not used: the frame start has its own stub, FrameStartCode.
        /// </summary>
        public static byte[] Code(long data, long start, long imageBase)
        {
            List<byte> c = new List<byte>();
            foreach (int target in Targets)
            {
                Rel(c, start, data, 1, 0x83, 0x3d); c.Add(0x00);       // cmp dword [skip], 0
                c.Add(0x75); c.Add(0x05);                               // jne skipped
                Rel(c, start, imageBase + target, 0, 0xe9);             // jmp target
                c.Add(0xc3);                                            // skipped: ret
            }
            return c.ToArray();
        }

        /// <summary>
        /// The stub of the frame start (Sites[0], rcx = the output object). Without skip it jumps to the frame start.
        /// With skip it does the one thing of the frame start that a tick without a picture still needs, exactly as
        /// the engine does it at 0x11eca6..0x11ecd5: if records are queued (count at output + 8), it copies them
        /// from the queue (output + staging) to the game's buffer (the pointer at output + 0, which DLL_RunTick has
        /// just set), through the engine's own memcpy, which returns to DLL_RunTick.
        /// </summary>
        public static byte[] FrameStartCode(long data, long start, long imageBase, int staging)
        {
            List<byte> c = new List<byte>();
            Rel(c, start, data, 1, 0x83, 0x3d); c.Add(0x00);           // cmp dword [skip], 0
            c.Add(0x75); c.Add(0x05);                                   // jne queued
            Rel(c, start, imageBase + Targets[0], 0, 0xe9);             // jmp frame start
            Raw(c, 0x48, 0x63, 0x41, 0x08);                             // queued: movsxd rax, dword [rcx+8]
            Raw(c, 0x85, 0xc0);                                         // test eax, eax
            Raw(c, 0x7e, 0x13);                                         // jle done
            Raw(c, 0x48, 0x8d, 0x91);                                   // lea rdx, [rcx+staging]
            c.AddRange(BitConverter.GetBytes(staging));
            Raw(c, 0x48, 0x8b, 0x09);                                   // mov rcx, [rcx]
            Raw(c, 0x4c, 0x6b, 0xc0, RecordBytes);                      // imul r8, rax, 42
            Rel(c, start, imageBase + MemCopy, 0, 0xe9);                // jmp memcpy
            Raw(c, 0xc3);                                               // done: ret
            return c.ToArray();
        }

        /// <summary>
        /// The replacement hash. Windows x64: the seven 32 bit arguments in ecx, edx, r8d, r9d and on the stack at
        /// rsp+0x28/0x30/0x38, the result in eax. It changes only rax, rcx, rdx, r9, r10, r11 and the flags (the
        /// original changes all of these and r8), touches no memory but its stack arguments and calls nothing.
        ///   h = (a | b &lt;&lt; 32) * K0 ^ (c | d &lt;&lt; 32) * K1 ^ (e | f &lt;&lt; 32) * K2 ^ g * K3;  h ^= h &gt;&gt; 29;
        ///   result = (h * K4) &gt;&gt; 32
        /// The upper half of rax ends up zero, as with the original, so the callers' 64 bit view of it is never -1.
        /// The code has no addresses in it, start is where it is placed.
        /// </summary>
        public static byte[] HashCode(long start)
        {
            List<byte> c = new List<byte>();
            Raw(c, 0x8b, 0xc1);                                         // mov eax, ecx
            Raw(c, 0x48, 0xc1, 0xe2, 0x20);                             // shl rdx, 32
            Raw(c, 0x48, 0x0b, 0xc2);                                   // or rax, rdx              a | b << 32
            Raw(c, 0x45, 0x8b, 0xd0);                                   // mov r10d, r8d
            Raw(c, 0x49, 0xc1, 0xe1, 0x20);                             // shl r9, 32
            Raw(c, 0x4d, 0x0b, 0xd1);                                   // or r10, r9               c | d << 32
            Raw(c, 0x44, 0x8b, 0x5c, 0x24, 0x28);                       // mov r11d, [rsp+0x28]
            Raw(c, 0x8b, 0x4c, 0x24, 0x30);                             // mov ecx, [rsp+0x30]
            Raw(c, 0x48, 0xc1, 0xe1, 0x20);                             // shl rcx, 32
            Raw(c, 0x4c, 0x0b, 0xd9);                                   // or r11, rcx              e | f << 32
            Raw(c, 0x8b, 0x54, 0x24, 0x38);                             // mov edx, [rsp+0x38]      g
            Mul(c, K0, 0x48, 0x0f, 0xaf, 0xc1);                         // imul rax, rcx
            Mul(c, K1, 0x4c, 0x0f, 0xaf, 0xd1);                         // imul r10, rcx
            Mul(c, K2, 0x4c, 0x0f, 0xaf, 0xd9);                         // imul r11, rcx
            Mul(c, K3, 0x48, 0x0f, 0xaf, 0xd1);                         // imul rdx, rcx
            Raw(c, 0x49, 0x33, 0xc2);                                   // xor rax, r10
            Raw(c, 0x4c, 0x33, 0xda);                                   // xor r11, rdx
            Raw(c, 0x49, 0x33, 0xc3);                                   // xor rax, r11
            Raw(c, 0x48, 0x8b, 0xd0);                                   // mov rdx, rax
            Raw(c, 0x48, 0xc1, 0xea, 0x1d);                             // shr rdx, 29
            Raw(c, 0x48, 0x33, 0xc2);                                   // xor rax, rdx
            Mul(c, K4, 0x48, 0x0f, 0xaf, 0xc1);                         // imul rax, rcx
            Raw(c, 0x48, 0xc1, 0xe8, 0x20);                             // shr rax, 32
            Raw(c, 0xc3);                                               // ret
            return c.ToArray();
        }

        /// <summary>The formula of HashCode in C#, for the test program.</summary>
        public static uint HashOf(int a, int b, int c, int d, int e, int f, int g)
        {
            ulong h = ((uint)a | (ulong)(uint)b << 32) * K0 ^ ((uint)c | (ulong)(uint)d << 32) * K1 ^
                      ((uint)e | (ulong)(uint)f << 32) * K2 ^ (uint)g * K3;
            h ^= h >> 29;
            return (uint)((h * K4) >> 32);
        }

        /// <summary>The bytes of a call at site that goes to code.</summary>
        public static byte[] Call(long site, long code)
        {
            List<byte> c = new List<byte>();
            Rel(c, site, code, 0, 0xe8);
            return c.ToArray();
        }

        /// <summary>
        /// Checks that the engine's code is the expected one and reads where this engine keeps its picture counter
        /// (the patcher moves data, the instructions carry the addresses).
        /// </summary>
        public static Engine Find(IntPtr module)
        {
            for (int i = 0; i < Sites.Length; i++)
            {
                if (Sites[i] + 5 + RowHook.Operand(module, Sites[i], 0xe8) != Targets[i])
                    throw new InvalidOperationException("the engine's code at 0x" + Sites[i].ToString("x") + " looks different than expected");
            }
            foreach (int site in HashCalls)
            {
                if (site + 5 + RowHook.Operand(module, site, 0xe8) != Hash)
                    throw new InvalidOperationException("the engine's code at 0x" + site.ToString("x") + " looks different than expected");
            }
            for (int i = 0; i < HashEntry.Length; i++)
            {
                if (Marshal.ReadByte(module, Hash + i) != HashEntry[i])
                    throw new InvalidOperationException("the engine's code at 0x" + Hash.ToString("x") + " looks different than expected");
            }
            Engine e = new Engine();
            e.Frame = RowHook.FindFade(module).Frame;           // inc dword [output + frame] in the frame start
            // The frame start's copy of the queued records, and the end of the tick that points the output back at
            // the queue: movsxd rax, [rcx+8] / ... / lea rdx, [rcx+staging] / mov rcx, [rcx] / imul r8, rax, 42 / call memcpy
            byte[] count = { 0x48, 0x63, 0x41, 0x08 };          // movsxd rax, dword [rcx+8]
            for (int i = 0; i < count.Length; i++)
            {
                if (Marshal.ReadByte(module, 0x11eca6 + i) != count[i])
                    throw new InvalidOperationException("the engine's code at 0x11eca6 looks different than expected");
            }
            e.Staging = RowHook.Operand(module, 0x11ecc7, 0x48, 0x8d, 0x91);
            if (0x11ecd5 + 5 + RowHook.Operand(module, 0x11ecd5, 0xe8) != MemCopy ||
                RowHook.Operand(module, 0x1199a0, 0x48, 0x8d, 0x81) != e.Staging)
                throw new InvalidOperationException("the engine's frame start looks different than expected");
            return e;
        }

        /// <summary>
        /// Puts the hooks into an engine that is not running: the code goes to cave (one page, writable, executable,
        /// within reach of 32 bit jumps), the four calls are pointed at the stubs, and with fastHash the hash jumps
        /// to its replacement. Skip starts off, so the engine behaves as before until the plugin sets it.
        /// </summary>
        public static void Install(IntPtr module, Engine e, IntPtr cave, bool fastHash)
        {
            long image = module.ToInt64(), data = cave.ToInt64(), code = data + DataSize;
            for (int i = 0; i < DataSize; i += 4)
                Marshal.WriteInt32(cave, i, 0);
            byte[] stubs = Code(data, code, image);
            Marshal.Copy(stubs, 0, new IntPtr(code), stubs.Length);
            e.Data = cave;
            long frameStub = data + FrameStubOffset;
            byte[] frame = FrameStartCode(data, frameStub, image, e.Staging);
            Marshal.Copy(frame, 0, new IntPtr(frameStub), frame.Length);
            Write(image + Sites[0], Call(image + Sites[0], frameStub));
            for (int i = 1; i < Sites.Length; i++)
                Write(image + Sites[i], Call(image + Sites[i], code + i * StubSize));
            if (fastHash)
            {
                // Before the first tick, so that every hash the engine stores comes from the same function.
                long hash = data + HashOffset;
                byte[] body = HashCode(hash);
                Marshal.Copy(body, 0, new IntPtr(hash), body.Length);
                List<byte> jump = new List<byte>();
                Rel(jump, image + Hash, hash, 0, 0xe9);
                Write(image + Hash, jump.ToArray());
                e.FastHash = true;
            }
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

        private static void Raw(List<byte> c, params byte[] bytes)
        {
            c.AddRange(bytes);
        }

        /// <summary>mov rcx, k followed by the multiply that uses rcx.</summary>
        private static void Mul(List<byte> c, ulong k, params byte[] imul)
        {
            c.Add(0x48); c.Add(0xb9);
            c.AddRange(BitConverter.GetBytes(k));
            c.AddRange(imul);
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
}

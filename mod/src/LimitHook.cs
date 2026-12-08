using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace BigMapMod
{
    /// <summary>
    /// Machine code of the "old files" loader hook (see OldFiles in Plugin.cs) and the section guard (Guard below).
    /// Free of game references so that the test program can compare it with the prototype in tools/_limhook.py.
    ///
    /// The tile object layer (save section 1004) holds one word per tile: 0 nothing, 1 .. L-1 a plant, L + j big rock
    /// j, where L is the plant limit of the engine that wrote the file. The file does not say which L that was, but its
    /// plant table does: an engine with a raised plant limit saves its plants as section 3014 with L entries (1014 is
    /// only a load-only alias in it), a file written with the game's limit has 1014 (2000 entries) and no 3014.
    ///
    /// The engine's loader (0x64a0) reads all sections of a file and then calls 0x196f0 (0x6b99). That call goes
    /// through this code, before anything else in the engine looks at the layer:
    ///   L_file = size of 3014 (as the file's header lists it, the length the loader copied) / plant record, if the
    ///   file has 3014; else 2000 if it has 1014; a file without the layer or without a plant table is left alone.
    ///   A 3014 size that is not whole records, below 2000 entries or too large for a 16 bit word: left alone, counted.
    ///   L_file == L: nothing to do. L_file &gt; L: nothing can be repaired here (the loader has already written past
    ///   the plant table; the guard keeps such files away from the engine): left alone, counted.
    ///   L_file &lt; L: every layer word L_file + j with 0 &lt;= j &lt; rocks gets L - L_file added. Other words stay as they
    ///   are, so no word is ever moved twice or beyond L + rocks - 1.
    /// Then it jumps to 0x196f0, which returns to the loader. Every load of a map or a saved game goes through 0x64a0
    /// (six callers, all with the main section directory); a file the loader gives up on returns before 0x6b99.
    /// </summary>
    internal static class LimitHook
    {
        [DllImport("kernel32", SetLastError = true)]
        private static extern bool VirtualProtect(IntPtr address, UIntPtr size, uint protect, out uint oldProtect);

        [DllImport("kernel32")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32")]
        private static extern bool FlushInstructionCache(IntPtr process, IntPtr address, UIntPtr size);

        // Addresses in the engine's code, image relative (the patcher never moves code).
        public const int Site = 0x6b99;                 // call rel32 at the end of the loader, all sections read
        public const int Target = 0x196f0;              // what it calls (its only argument is rcx)
        private const int CountAt = 0x6a51;             // mov ecx, [rbx + count]                  sections in the file
        private const int IdsAt = 0x6a6c;               // cmp dword [rbx + r10*4 + ids], 0x447   their ids
        private const int NextAt = 0x6afb;              // cmp dword [rbx + r10*4 + compressed], 0 the array after the ids
        private const int SizesAt = 0x6b44;             // mov edx, [rbx + r10*4 + sizes]         length of a raw copy
        private const int SkipAt = 0x6a7a;              // cmp dword [rbx + r10*4 + sizes], 4     (id 0x447 with more is skipped)
        private const int OffsetsAt = 0x6b0c;           // movsxd rdx, [rbx + r10*4 + offsets]    place in the blob
        private const int HeaderAt = 0x6a1d;            // lea rdx, [rbx + header]                 the file's header goes there
        private const int SyncAt = 0x6b8e;              // lea rcx, [sync object]                  argument of the call
        private const int LayerAt = 0x472a7;            // lea r8, [tile object layer]
        private const int LimitAt = 0x472ae;            // mov ebx, plant limit                    (tile word split)
        private const int DirectoryAt = 0x157bc;        // lea rdx, [section directory]            (a loader call)
        private const int BufferAt = 0x64c7;            // mov ecx, imm32: the loader's buffer for the section data
                                                        // (0x6a28 reads the header's first dword, that many bytes, into it)

        /// <summary>Instructions whose bytes have no address in them: rbx is the loader's file object from its
        /// start to its end (mov rbx, rcx; uses at the site; the epilogue is the only place that restores it).</summary>
        private static readonly int[] FixedAt = { 0x64b0, 0x6b7d, 0x6b95, 0x6aa8 };
        private static readonly byte[][] FixedBytes =
        {
            new byte[] { 0x48, 0x8b, 0xd9 },                                    // mov rbx, rcx
            new byte[] { 0x48, 0x8b, 0x4b, 0x10 },                              // mov rcx, [rbx+0x10]
            new byte[] { 0x48, 0x89, 0x6b, 0x10 },                              // mov [rbx+0x10], rbp
            new byte[] { 0x41, 0x5f, 0x41, 0x5d, 0x41, 0x5c, 0x5d, 0x5b, 0xc3 }, // pop r15, r13, r12, rbp, rbx; ret
        };

        public const int OldId = 1014, NewId = 3014, LayerId = 1004;
        public const int DataSize = 32;                 // int loads seen, loads shifted, words moved by the last shift,
                                                        // L_file of the last load (0 none, -1 bad), files with L_file > L,
                                                        // files with an unusable 3014 size, 2 unused
        private const int Calls = 0, Rebased = 4, Moved = 8, Last = 12, Bigger = 16, Bad = 20;

        /// <summary>The loader's file object: where it keeps the header of the file it reads.</summary>
        internal sealed class Layout
        {
            public int CountOffset = 0x3c, IdsOffset = 0x374, SizesOffset = 0x54, CompressedOffset = 0x504,
                       OffsetsOffset = 0x694, HeaderOffset = 0x38, Capacity = 100, SkipId = 0x447, SkipMax = 4;

            /// <summary>Length of the header as the file stores it in front of the header (0x7f4).</summary>
            public int HeaderLength { get { return OffsetsOffset + 4 * Capacity - HeaderOffset + 8; } }
        }

        /// <summary>What the hook needs from one engine, and the hook in it once installed.</summary>
        internal sealed class Engine
        {
            public IntPtr Data;                         // DataSize bytes, the code follows
            public long Layer;                          // address of the tile object layer
            public IntPtr Sync;                         // the argument the loader passes at the site
            public int Tiles;                           // words in the layer: N * (N / 2 + 1)
            public int Limit, Split, Rocks;             // plant limit of the engine, of the game, big rocks
            public int Record = 0x9c;                   // bytes per plant (directory size of 3014 / Limit)
            public int CountOffset = 0x3c, IdsOffset = 0x374, SizesOffset = 0x54, Capacity = 100;     // the loader's file object

            public int Delta { get { return Limit - Split; } }
            public int Loads { get { return Marshal.ReadInt32(Data, Calls); } }
            public int Shifted { get { return Marshal.ReadInt32(Data, Rebased); } }
            public int LastMoved { get { return Marshal.ReadInt32(Data, Moved); } }
            public int LastFileLimit { get { return Marshal.ReadInt32(Data, Last); } }
            public int Larger { get { return Marshal.ReadInt32(Data, Bigger); } }
            public int Unusable { get { return Marshal.ReadInt32(Data, Bad); } }
        }

        /// <summary>data: address of the hook's data; start: address the code is placed at.</summary>
        public static byte[] Code(long data, long start, long imageBase, Engine e)
        {
            List<byte> c = new List<byte>();
            Dictionary<string, int> labels = new Dictionary<string, int>();
            List<KeyValuePair<int, string>> fix8 = new List<KeyValuePair<int, string>>(), fix32 = new List<KeyValuePair<int, string>>();
            c.Add(0x51);                                                // push rcx           argument of the original call
            Raw(c, 0x31, 0xc0);                                         // xor eax, eax
            Rel(c, start, data + Last, 0x89, 0x05);                     // mov [last], eax    nothing known yet
            Raw(c, 0x8b, 0x8b); Int(c, e.CountOffset);                  // mov ecx, [rbx+count]
            Raw(c, 0x81, 0xf9); Int(c, e.Capacity);                     // cmp ecx, capacity
            J32(c, fix32, "done", 0x0f, 0x87);                          // ja done            (also a negative count)
            Raw(c, 0x31, 0xd2);                                         // xor edx, edx       k
            Raw(c, 0x45, 0x31, 0xc9);                                   // xor r9d, r9d       1 old plants, 2 layer, 4 new plants
            labels["loop"] = c.Count;
            Raw(c, 0x39, 0xca);                                         // cmp edx, ecx
            J8(c, fix8, "scanned", 0x7d);                               // jge scanned
            Raw(c, 0x44, 0x8b, 0x84, 0x93); Int(c, e.IdsOffset);        // mov r8d, [rbx+rdx*4+ids]
            Raw(c, 0x41, 0x81, 0xf8); Int(c, NewId);                    // cmp r8d, 3014
            Raw(c, 0x75, 0x0b);                                         // jne +11
            Raw(c, 0x41, 0x83, 0xc9, 0x04);                             // or r9d, 4
            Raw(c, 0x8b, 0x84, 0x93); Int(c, e.SizesOffset);            // mov eax, [rbx+rdx*4+sizes]   size of 3014
            Raw(c, 0x41, 0x81, 0xf8); Int(c, OldId);                    // cmp r8d, 1014
            Raw(c, 0x75, 0x04);                                         // jne +4
            Raw(c, 0x41, 0x83, 0xc9, 0x01);                             // or r9d, 1
            Raw(c, 0x41, 0x81, 0xf8); Int(c, LayerId);                  // cmp r8d, 1004
            Raw(c, 0x75, 0x04);                                         // jne +4
            Raw(c, 0x41, 0x83, 0xc9, 0x02);                             // or r9d, 2
            Raw(c, 0xff, 0xc2);                                         // inc edx
            Raw(c, 0xeb, (byte)(sbyte)(labels["loop"] - (c.Count + 2)));  // jmp loop
            labels["scanned"] = c.Count;
            Raw(c, 0x41, 0xf6, 0xc1, 0x02);                             // test r9b, 2
            J32(c, fix32, "done", 0x0f, 0x84);                          // jz done            no layer in the file
            Raw(c, 0x41, 0xf6, 0xc1, 0x04);                             // test r9b, 4
            J8(c, fix8, "new", 0x75);                                   // jnz new
            Raw(c, 0x41, 0xf6, 0xc1, 0x01);                             // test r9b, 1
            J32(c, fix32, "done", 0x0f, 0x84);                          // jz done            no plant table in the file
            Raw(c, 0xb8); Int(c, e.Split);                              // mov eax, 2000      L_file of an old file
            J8(c, fix8, "have", 0xeb);                                  // jmp have
            labels["new"] = c.Count;
            Raw(c, 0x31, 0xd2);                                         // xor edx, edx
            Raw(c, 0xb9); Int(c, e.Record);                             // mov ecx, record
            Raw(c, 0xf7, 0xf1);                                         // div ecx            eax = entries, edx = rest
            Raw(c, 0x85, 0xd2);                                         // test edx, edx
            J32(c, fix32, "bad", 0x0f, 0x85);                           // jnz bad            not whole plant records
            Raw(c, 0x3d); Int(c, e.Split);                              // cmp eax, 2000
            J32(c, fix32, "bad", 0x0f, 0x82);                           // jb bad             fewer than the game's (also 0)
            Raw(c, 0x3d); Int(c, 32768 - e.Rocks);                      // cmp eax, 32768 - rocks
            J32(c, fix32, "bad", 0x0f, 0x87);                           // ja bad             L_file + j would not fit a word
            labels["have"] = c.Count;
            Rel(c, start, data + Last, 0x89, 0x05);                     // mov [last], eax
            Raw(c, 0x3d); Int(c, e.Limit);                              // cmp eax, L
            J32(c, fix32, "done", 0x0f, 0x84);                          // je done            written with this limit
            J32(c, fix32, "bigger", 0x0f, 0x87);                        // ja bigger
            Raw(c, 0x41, 0xb9); Int(c, e.Limit);                        // mov r9d, L
            Raw(c, 0x41, 0x29, 0xc1);                                   // sub r9d, eax       delta = L - L_file
            Raw(c, 0x89, 0xc1);                                         // mov ecx, eax       L_file
            Raw(c, 0x49, 0xba); c.AddRange(BitConverter.GetBytes(e.Layer));  // mov r10, layer
            Raw(c, 0x41, 0xbb); Int(c, e.Tiles);                        // mov r11d, tiles
            Raw(c, 0x31, 0xc0);                                         // xor eax, eax       words moved
            labels["l2"] = c.Count;
            Raw(c, 0x45, 0x0f, 0xbf, 0x02);                             // movsx r8d, word [r10]
            Raw(c, 0x41, 0x29, 0xc8);                                   // sub r8d, ecx       rock index j of the file
            Raw(c, 0x41, 0x81, 0xf8); Int(c, e.Rocks);                  // cmp r8d, rocks
            Raw(c, 0x73, 0x06);                                         // jae next           (plants, empty, j out of range)
            Raw(c, 0x66, 0x45, 0x01, 0x0a);                             // add word [r10], r9w
            Raw(c, 0xff, 0xc0);                                         // inc eax
            Raw(c, 0x49, 0x83, 0xc2, 0x02);                             // next: add r10, 2
            Raw(c, 0x41, 0xff, 0xcb);                                   // dec r11d
            Raw(c, 0x75, (byte)(sbyte)(labels["l2"] - (c.Count + 2)));  // jnz l2
            Rel(c, start, data + Rebased, 0xff, 0x05);                  // inc dword [rebased]
            Rel(c, start, data + Moved, 0x89, 0x05);                    // mov [moved], eax
            J8(c, fix8, "done", 0xeb);                                  // jmp done
            labels["bigger"] = c.Count;
            Rel(c, start, data + Bigger, 0xff, 0x05);                   // bigger: inc dword [bigger]
            J8(c, fix8, "done", 0xeb);                                  // jmp done
            labels["bad"] = c.Count;
            Raw(c, 0x83, 0xc8, 0xff);                                   // bad: or eax, -1
            Rel(c, start, data + Last, 0x89, 0x05);                     // mov [last], eax
            Rel(c, start, data + Bad, 0xff, 0x05);                      // inc dword [bad]
            labels["done"] = c.Count;
            Rel(c, start, data + Calls, 0xff, 0x05);                    // done: inc dword [calls]
            c.Add(0x59);                                                // pop rcx
            Rel(c, start, imageBase + Target, 0xe9);                    // jmp original target
            foreach (KeyValuePair<int, string> f in fix8)
            {
                int d = labels[f.Value] - (f.Key + 1);
                if (d < -128 || d > 127)
                    throw new InvalidOperationException("short jump out of range");
                c[f.Key] = (byte)(sbyte)d;
            }
            foreach (KeyValuePair<int, string> f in fix32)
                Fix(c, f.Key, labels[f.Value]);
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
        /// Checks that the engine's code is the expected one and reads from it where this engine keeps what the hook
        /// needs (the patcher moves data, the instructions carry the addresses). n: map size; limit: the engine's
        /// plant limit (EnginePatcher.ObjectLimits(table, n)["org"]); split: the game's own (the same for n = 400);
        /// rocks: entries of the big rock table. Throws InvalidOperationException with the reason if the hook does
        /// not fit this engine or is not needed (limit = split).
        /// </summary>
        public static Engine Find(IntPtr module, int n, int limit, int split, int rocks)
        {
            if (limit <= split)
                throw new InvalidOperationException("the plant limit " + limit + " is the game's own, old files need no change");
            if (rocks <= 0 || (long)limit + rocks - 1 > short.MaxValue)
                throw new InvalidOperationException("plant limit " + limit + " and " + rocks + " big rocks do not fit the 16 bit tile word");
            long image = module.ToInt64();
            if (Site + 5 + RowHook.Operand(module, Site, 0xe8) != Target)
                throw Different(Site);
            for (int i = 0; i < FixedAt.Length; i++)
            {
                for (int k = 0; k < FixedBytes[i].Length; k++)
                {
                    if (Marshal.ReadByte(module, FixedAt[i] + k) != FixedBytes[i][k])
                        throw Different(FixedAt[i]);
                }
            }
            Layout lay = FileLayout(module);
            Engine e = new Engine();
            e.CountOffset = lay.CountOffset;
            e.IdsOffset = lay.IdsOffset;
            e.SizesOffset = lay.SizesOffset;
            e.Capacity = lay.Capacity;
            e.Sync = new IntPtr(image + SyncAt + 7 + RowHook.Operand(module, SyncAt, 0x48, 0x8d, 0x0d));
            e.Layer = image + LayerAt + 7 + RowHook.Operand(module, LayerAt, 0x4c, 0x8d, 0x05);
            int engineLimit = RowHook.Operand(module, LimitAt, 0xbb);
            if (engineLimit != limit)
                throw new InvalidOperationException("the engine's plant limit is " + engineLimit + ", the patch table says " + limit);
            e.Limit = limit;
            e.Split = split;
            e.Rocks = rocks;
            e.Tiles = checked(n * (n / 2 + 1));
            CheckDirectory(DirectoryOf(module), e, n);
            return e;
        }

        /// <summary>The loader's file object, read from its instructions.</summary>
        public static Layout FileLayout(IntPtr module)
        {
            Layout l = new Layout();
            if (Marshal.ReadByte(module, CountAt) != 0x8b || Marshal.ReadByte(module, CountAt + 1) != 0x4b)
                throw Different(CountAt);
            l.CountOffset = Marshal.ReadByte(module, CountAt + 2);                  // disp8, 0x3c
            l.IdsOffset = RowHook.Operand(module, IdsAt, 0x42, 0x81, 0xbc, 0x93);
            l.SkipId = Marshal.ReadInt32(module, IdsAt + 8);                        // 0x447
            l.CompressedOffset = RowHook.Operand(module, NextAt, 0x42, 0x83, 0xbc, 0x93);
            l.Capacity = (l.CompressedOffset - l.IdsOffset) / 4;
            l.SizesOffset = Disp8(module, SizesAt, 0x42, 0x8b, 0x54, 0x93);        // 0x54
            if (Disp8(module, SkipAt, 0x42, 0x83, 0x7c, 0x93) != l.SizesOffset)
                throw Different(SkipAt);
            l.SkipMax = Marshal.ReadByte(module, SkipAt + 5);                       // 4
            l.OffsetsOffset = RowHook.Operand(module, OffsetsAt, 0x4a, 0x63, 0x94, 0x93);
            l.HeaderOffset = Disp8(module, HeaderAt, 0x48, 0x8d, 0x53);             // 0x38
            if (l.Capacity <= 0 || l.Capacity > 1000 || l.CountOffset >= 0x80 || !(l.HeaderOffset < l.CountOffset && l.CountOffset < l.SizesOffset) ||
                l.SizesOffset + 4 * l.Capacity > l.IdsOffset || l.OffsetsOffset < l.CompressedOffset + 4 * l.Capacity)
                throw new InvalidOperationException("the loader's file object looks different than expected");
            return l;
        }

        private static IntPtr DirectoryOf(IntPtr module)
        {
            return new IntPtr(module.ToInt64() + DirectoryAt + 7 + RowHook.Operand(module, DirectoryAt, 0x48, 0x8d, 0x15));
        }

        /// <summary>One entry of the section directory (24 bytes: pointer, int not-saved, int size, short compressed,
        /// short id; a null pointer ends it).</summary>
        internal struct Entry
        {
            public long Pointer;
            public int NotSaved, Size, Id;
        }

        public static List<Entry> Directory(IntPtr module)
        {
            IntPtr dir = DirectoryOf(module);
            List<Entry> list = new List<Entry>();
            for (int k = 0; ; k++)
            {
                if (k >= 200)
                    throw new InvalidOperationException("the engine's section directory has no end");
                int at = 24 * k;
                Entry e = new Entry();
                e.Pointer = Marshal.ReadInt64(dir, at);
                if (e.Pointer == 0)
                    return list;
                e.NotSaved = Marshal.ReadInt32(dir, at + 8);
                e.Size = Marshal.ReadInt32(dir, at + 12);
                e.Id = Marshal.ReadInt16(dir, at + 18);
                list.Add(e);
            }
        }

        /// <summary>
        /// The section directory must have the layer as section 1004 with the size of an n map, must save the plants
        /// as 3014, and 1014 may only be a load-only alias of the same table; 3014 holds Limit plant records, 1014
        /// Split of the same size. Otherwise the engine would write files the hook takes for old ones.
        /// </summary>
        private static void CheckDirectory(IntPtr dir, Engine e, int n)
        {
            int layers = 0, saved = 0, aliases = 0, plantsSize = 0;
            long plants = 0;
            List<Entry> aliasEntries = new List<Entry>();
            for (int k = 0; ; k++)
            {
                if (k >= 200)
                    throw new InvalidOperationException("the engine's section directory has no end");
                int at = 24 * k;
                long ptr = Marshal.ReadInt64(dir, at);
                if (ptr == 0)
                    break;
                Entry x = new Entry();
                x.Pointer = ptr;
                x.NotSaved = Marshal.ReadInt32(dir, at + 8);
                x.Size = Marshal.ReadInt32(dir, at + 12);
                x.Id = Marshal.ReadInt16(dir, at + 18);
                if (x.Id == LayerId)
                {
                    layers++;
                    if (ptr != e.Layer || x.NotSaved != 0 || (long)x.Size != 2L * e.Tiles)
                        throw new InvalidOperationException("section " + LayerId + " is not the tile layer of a " + n + " map");
                }
                else if (x.Id == NewId && x.NotSaved == 0)
                {
                    saved++;
                    plants = ptr;
                    plantsSize = x.Size;
                }
                else if (x.Id == OldId)
                {
                    if (x.NotSaved == 0)
                        throw new InvalidOperationException("the engine still saves its plants as section " + OldId);
                    aliases++;
                    aliasEntries.Add(x);
                }
            }
            if (layers != 1 || saved != 1 || aliases == 0)
                throw new InvalidOperationException("the engine does not save its plants as section " + NewId + " with " + OldId + " as a load-only alias");
            int record = plantsSize / e.Limit;
            if (record <= 0 || (long)record * e.Limit != plantsSize)
                throw new InvalidOperationException("section " + NewId + " (" + plantsSize + " bytes) does not hold " + e.Limit + " plant records");
            foreach (Entry a in aliasEntries)
            {
                if (a.Pointer != plants)
                    throw new InvalidOperationException("section " + OldId + " does not load into the plant table");
                if ((long)a.Size != (long)record * e.Split)
                    throw new InvalidOperationException("section " + OldId + " (" + a.Size + " bytes) does not hold " + e.Split + " plant records");
            }
            e.Record = record;
        }

        /// <summary>
        /// Puts the hook into an engine that has not loaded anything yet: the code goes to cave (writable,
        /// executable, within reach of 32 bit jumps), the call at the site is pointed at it.
        /// </summary>
        public static void Install(IntPtr module, Engine e, IntPtr cave)
        {
            long image = module.ToInt64(), data = cave.ToInt64(), code = data + DataSize;
            for (int i = 0; i < DataSize; i += 4)
                Marshal.WriteInt32(cave, i, 0);
            byte[] body = Code(data, code, image, e);
            Marshal.Copy(body, 0, new IntPtr(code), body.Length);
            e.Data = cave;
            IntPtr at = new IntPtr(image + Site);
            byte[] call = Call(image + Site, code);
            uint old;
            if (!VirtualProtect(at, (UIntPtr)(uint)call.Length, 0x40, out old))
                throw new InvalidOperationException("VirtualProtect failed (error " + Marshal.GetLastWin32Error() + ")");
            Marshal.Copy(call, 0, at, call.Length);
            VirtualProtect(at, (UIntPtr)(uint)call.Length, old, out old);
            FlushInstructionCache(GetCurrentProcess(), at, (UIntPtr)(uint)call.Length);
        }

        /// <summary>
        /// The section guard: the engine's loader copies every section of a file with the length the file gives, into
        /// the table its section directory names, without comparing it with the table's size. A file written by an
        /// engine with larger object tables (other limits for this map size) would overwrite what follows the table.
        /// The guard reads, before a file goes to an engine, the file's list of sections and refuses the file if a
        /// section of an object table is longer than the table in this engine.
        ///
        /// Object tables are recognised in the engine's own directory: every raised family has its new id (saved)
        /// and its old id (load-only alias) at the same pointer, as the game itself does with 1013/2013, 1015/2015
        /// and 1025/2025. So every id whose pointer has more than one directory entry is covered, with the largest
        /// size at that pointer as its room; a later family is covered without a change here. Other sections are not
        /// judged (their size follows the map size, and files of the same size have the same tiles).
        ///
        /// Legacy ids: with the game's own engine's directory, every id that engine knows and this one does not
        /// (1013, 1025, 1027 in a raised engine) is mapped to the ids of the same table this engine knows; a file
        /// with such an id and none of those would load that table empty here (e.g. no buildings): refused too.
        ///
        /// Section data: the loader reads as many bytes as the header's first dword says into a buffer of fixed size
        /// (the save buffer of this engine, allocated at 0x64c7) without comparing them: a file whose section data is
        /// longer than that buffer is refused (an engine writes at most its own buffer; only damaged or made-up files).
        /// </summary>
        internal sealed class Guard
        {
            public Layout Layout;
            public long Buffer;                         // bytes of the loader's section data buffer (0: not checked)
            public Dictionary<int, int> Rooms = new Dictionary<int, int>();
            public Dictionary<int, int[]> Legacy = new Dictionary<int, int[]>();
        }

        /// <summary>Reads the guard from a loaded engine; original: the game's own engine (IntPtr.Zero: no legacy check).</summary>
        public static Guard ReadGuard(IntPtr module, IntPtr original)
        {
            Guard g = new Guard();
            g.Layout = FileLayout(module);
            if (Marshal.ReadByte(module, BufferAt) != 0xb9)
                throw Different(BufferAt);
            g.Buffer = (uint)Marshal.ReadInt32(module, BufferAt + 1);
            List<Entry> dir = Directory(module);
            Dictionary<long, int> largest = new Dictionary<long, int>(), entries = new Dictionary<long, int>();
            HashSet<int> known = new HashSet<int>();
            foreach (Entry x in dir)
            {
                int s;
                largest[x.Pointer] = largest.TryGetValue(x.Pointer, out s) ? Math.Max(s, x.Size) : x.Size;
                entries[x.Pointer] = entries.TryGetValue(x.Pointer, out s) ? s + 1 : 1;
            }
            foreach (Entry x in dir)
            {
                if (known.Add(x.Id) && entries[x.Pointer] > 1)
                    g.Rooms[x.Id] = largest[x.Pointer];             // the first entry of an id is the one the loader takes
            }
            if (original != IntPtr.Zero)
            {
                List<Entry> orig = Directory(original);
                // An id that shares its table with another id in the GAME's directory is an object table too, also
                // when this engine has only one entry left at that pointer (2015, the units: the grp family reused
                // the entry of its alias 1015). Its room is this engine's own table.
                Dictionary<long, int> origEntries = new Dictionary<long, int>();
                foreach (Entry x in orig)
                {
                    int s;
                    origEntries[x.Pointer] = origEntries.TryGetValue(x.Pointer, out s) ? s + 1 : 1;
                }
                HashSet<int> shared = new HashSet<int>();
                foreach (Entry x in orig)
                {
                    if (origEntries[x.Pointer] > 1)
                        shared.Add(x.Id);
                }
                HashSet<int> first = new HashSet<int>();
                foreach (Entry x in dir)
                {
                    if (first.Add(x.Id) && shared.Contains(x.Id) && !g.Rooms.ContainsKey(x.Id))
                        g.Rooms[x.Id] = largest[x.Pointer];
                }
                foreach (Entry x in orig)
                {
                    if (known.Contains(x.Id) || g.Legacy.ContainsKey(x.Id))
                        continue;
                    SortedSet<int> same = new SortedSet<int>();
                    foreach (Entry y in orig)
                    {
                        if (y.Pointer == x.Pointer && known.Contains(y.Id))
                            same.Add(y.Id);
                    }
                    int[] a = new int[same.Count];
                    same.CopyTo(a);
                    g.Legacy[x.Id] = a;
                }
            }
            return g;
        }

        /// <summary>Offset of the header (what the loader copies to its file object) of an n map in the file, or -1.
        /// Found as EngineManager.DetectSize finds the map size: the sizes of the first sections are 2T, 2T, 2T, 4T, T,
        /// T; the header length (0x7f4) must stand in front of it.</summary>
        public static int HeaderOf(byte[] data, int n, Layout l)
        {
            uint t = (uint)(n * (n / 2 + 1));
            uint[] sig = { 2 * t, 2 * t, 2 * t, 4 * t, t, t };
            int end = data.Length - 24;
            for (int p = 0; p <= end; p++)
            {
                int k = 0;
                while (k < 6 && BitConverter.ToUInt32(data, p + 4 * k) == sig[k]) k++;
                if (k < 6)
                    continue;
                int h = p - (l.SizesOffset - l.HeaderOffset);
                if (h < 4 || BitConverter.ToInt32(data, h - 4) != l.HeaderLength || (long)h + l.HeaderLength - 4 > data.Length)
                    return -1;
                return h;
            }
            return -1;
        }

        /// <summary>
        /// Why the file must not go to the engine: one text per problem; empty: it fits; null: no judgement (no
        /// header of an n map found, or a section count the loader would not read) - the file then loads as before.
        /// </summary>
        public static List<string> Check(byte[] data, int n, Guard g)
        {
            Layout l = g.Layout;
            int h = HeaderOf(data, n, l);
            if (h < 0)
                return null;
            int count = BitConverter.ToInt32(data, h + l.CountOffset - l.HeaderOffset);
            if (count < 0 || count > l.Capacity)
                return null;
            long blob = (long)h + l.HeaderLength - 4;
            int[] ids = new int[count];
            for (int k = 0; k < count; k++)
                ids[k] = At(data, h, l, l.IdsOffset, k);
            List<string> problems = new List<string>();
            long dataLength = (uint)BitConverter.ToInt32(data, h);              // what 0x6a28 reads into the buffer
            if (g.Buffer > 0 && dataLength > g.Buffer)
                problems.Add("the file has " + dataLength + " bytes of section data, the engine's buffer " + g.Buffer);
            for (int k = 0; k < count; k++)
            {
                long size = (uint)At(data, h, l, l.SizesOffset, k);
                if (ids[k] == l.SkipId && size > l.SkipMax)
                    continue;                                       // the loader skips it (0x6a7a)
                int room;
                if (!g.Rooms.TryGetValue(ids[k], out room))
                    continue;                                       // not an object table, or unknown: skipped
                long length = size;
                if (At(data, h, l, l.CompressedOffset, k) != 0)
                {
                    long s = blob + At(data, h, l, l.OffsetsOffset, k);
                    if (s >= blob && s + 4 <= data.Length)
                        length = Math.Max(length, (uint)BitConverter.ToInt32(data, (int)s));   // the stream's own output length
                }
                if (length > room)
                    problems.Add("section " + ids[k] + " has " + length + " bytes, the engine's table " + room);
            }
            foreach (int id in ids)
            {
                int[] successors;
                if (!g.Legacy.TryGetValue(id, out successors))
                    continue;
                bool has = false;
                foreach (int s in successors)
                    has |= Array.IndexOf(ids, s) >= 0;
                if (!has)
                    problems.Add("section " + id + " is not read by this engine and the file has no " +
                        (successors.Length == 0 ? "other section for that table" : "section " + string.Join("/", Array.ConvertAll(successors, x => x.ToString()))));
            }
            return problems;
        }

        private static int At(byte[] data, int h, Layout l, int offset, int k)
        {
            return BitConverter.ToInt32(data, h + offset - l.HeaderOffset + 4 * k);
        }

        private static int Disp8(IntPtr module, int rva, params byte[] opcode)
        {
            for (int i = 0; i < opcode.Length; i++)
            {
                if (Marshal.ReadByte(module, rva + i) != opcode[i])
                    throw Different(rva);
            }
            return Marshal.ReadByte(module, rva + opcode.Length);
        }

        private static Exception Different(int rva)
        {
            return new InvalidOperationException("the engine's code at 0x" + rva.ToString("x") + " looks different than expected");
        }

        private static void Raw(List<byte> c, params byte[] bytes)
        {
            c.AddRange(bytes);
        }

        private static void Int(List<byte> c, int v)
        {
            c.AddRange(BitConverter.GetBytes(v));
        }

        private static void J8(List<byte> c, List<KeyValuePair<int, string>> fix, string label, byte op)
        {
            c.Add(op);
            c.Add(0);
            fix.Add(new KeyValuePair<int, string>(c.Count - 1, label));
        }

        private static void J32(List<byte> c, List<KeyValuePair<int, string>> fix, string label, params byte[] op)
        {
            c.AddRange(op);
            Int(c, 0);
            fix.Add(new KeyValuePair<int, string>(c.Count - 4, label));
        }

        /// <summary>The rel32 at offset at (4 bytes) so that it reaches offset to.</summary>
        private static void Fix(List<byte> c, int at, int to)
        {
            byte[] d = BitConverter.GetBytes(to - (at + 4));
            for (int i = 0; i < 4; i++)
                c[at + i] = d[i];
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

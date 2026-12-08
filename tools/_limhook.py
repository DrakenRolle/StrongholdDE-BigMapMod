"""Prototype of the 'old files' loader hook, the same code the mod puts into a loaded engine (mod/src/LimitHook.cs),
and of the section guard (SectionGuard in LimitHook.cs).

An engine with plant limit L stores a big rock j in the tile object layer (save section 1004) as L + j. The file does
not say which L wrote it, but its plant table does: a file written with a raised limit has section 3014 with L_file
entries of the engine's plant record (0x9c bytes, read from the engine's section directory), a file written with the
game's limit has 1014 (2000 entries) and no 3014. At the end of the engine's loader (0x64a0), after every section of
the file has been read and before anything else runs, the call at 0x6b99 goes through this code:
  - L_file = (size of section 3014 as the file's header lists it) / record, if the file has 3014; else 2000 if it has
    1014; a file without the layer (1004) or without a plant table is left alone;
  - a 3014 size that is not a multiple of the record, below 2000 entries or so large that L_file + rocks - 1 does not
    fit a 16 bit word: the layer is left alone and the file counted as 'bad';
  - L_file == L_engine: nothing to do; L_file > L_engine: nothing can be repaired here (the loader has already
    written past the plant table, the section guard stops such files before they reach the engine): left alone,
    counted as 'bigger';
  - L_file < L_engine: every layer word L_file + j with 0 <= j < rocks gets L_engine - L_file added. Other words
    (plants 1 .. L_file - 1, empty tiles, values the file cannot hold) stay: no word is moved twice or beyond
    L_engine + rocks - 1.
Then it jumps to the call's own target. Everything that depends on the layout (the layer, the section directory, the
file object fields, the plant record size) is read from the engine's own instructions and directory.

The file object of the loader (rbx): count at +0x3c, then arrays of `capacity` dwords: +0x54 size (the length the
loader copies, 0x6b44; equal to the decompressed length of a compressed section), +0x374 id, +0x504 compressed,
+0x694 offset in the blob. The file's header is copied to +0x38 (0x6a1d).

    h = Hook(e, N, limit)       e: Engine of harness.py, freshly loaded (no load yet); limit = plant limit of the engine
    h.calls, h.rebased, h.moved  loads seen, loads that were shifted, words moved by the last shift
    h.last, h.bigger, h.bad      L_file of the last load (0: no layer/plants, -1: bad size), files with L_file > L,
                                 files with an unusable 3014 size

    g = guard_engine(base)      reads the section directory and the loader's file layout from a loaded engine
    too_long(data, N, g)        sections of a file (bytes) that are longer than the room the engine has for them:
                                [] = fits, None = no header of an N map found (no judgement)

    python _limhook.py <data> <start> <image base> <layer> <tiles> <delta>   prints the code and the call at the site
                         (split 2000, rocks 2000, record 0x9c, offsets 0x3c/0x374/0x54, capacity 100, limit 2000 + delta)
"""
import ctypes, struct

SITE = 0x6b99                   # call rel32 at the end of the loader 0x64a0 (all sections read, rbx = file object)
TARGET = 0x196f0                # what it calls (argument rcx only)
LOADER = 0x64a0
OLD_ID, NEW_ID, LAYER_ID = 1014, 3014, 1004
DATA_SIZE = 32                  # int calls, rebased, moved, last file limit, bigger, bad, 2 unused
CALLS, REBASED, MOVED, LAST, BIGGER, BAD = 0, 4, 8, 12, 16, 20

# Fingerprints: (rva, bytes that must be there).  The operands after some of them are read.
FIXED = [
    (0x64b0, bytes.fromhex("488bd9")),          # mov rbx, rcx          rbx = file object for the whole loader
    (0x6b7d, bytes.fromhex("488b4b10")),        # mov rcx, [rbx+0x10]   (still rbx right before the site)
    (0x6b95, bytes.fromhex("48896b10")),        # mov [rbx+0x10], rbp
    (0x6aa8, bytes.fromhex("415f415d415c5d5bc3")),  # epilogue: rbx is restored only there (callee-saved in between)
]
COUNT_AT = 0x6a51               # mov ecx, [rbx+count]        8b 4b disp8
IDS_AT = 0x6a6c                 # cmp dword [rbx+r10*4+ids], 0x447     42 81 bc 93 disp32 imm32
NEXT_AT = 0x6afb                # cmp dword [rbx+r10*4+compressed], 0  42 83 bc 93 disp32 00   (array after the ids)
SIZES_AT = 0x6b44               # mov edx, [rbx+r10*4+sizes]  42 8b 54 93 disp8   length of the raw copy
SKIP_AT = 0x6a7a                # cmp dword [rbx+r10*4+sizes], 4   42 83 7c 93 disp8 imm8  (id 0x447 with more is skipped)
OFFS_AT = 0x6b0c                # movsxd rdx, [rbx+r10*4+offsets]  4a 63 94 93 disp32
HEADER_AT = 0x6a1d              # lea rdx, [rbx+header]       48 8d 53 disp8   the file's header goes there
SYNC_AT = 0x6b8e                # lea rcx, [rip+x]  the argument of the call at the site
LAYER_AT = 0x472a7              # lea r8, [rip+layer]
LIMIT_AT = 0x472ae              # mov ebx, plant limit        (tile word split, patched to L)
DIR_AT = 0x157bc                # lea rdx, [rip+directory]    argument of the loader call at 0x157ca
BUFFER_AT = 0x64c7              # mov ecx, imm32: the loader's buffer for the section data (0x6a28 reads the header's
                                # first dword, that many bytes, into it without a bound)


def T(N):
    return N * (N // 2 + 1)


def build(data, start, base, layer, tiles, limit, split=2000, rocks=2000, record=0x9c, count_off=0x3c, ids_off=0x374,
          sizes_off=0x54, capacity=100):
    c = bytearray()
    fix8, fix32 = [], []

    def rel(op, target):                        # instruction ending with rel32 to target
        nxt = start + len(c) + len(op) + 4
        c.extend(op + struct.pack("<i", target - nxt))

    def j8(op, label):                          # short jump to a label, fixed below
        c.extend(op + b"\0"); fix8.append((len(c) - 1, label))

    def j32(op, label):                         # near jump to a label, fixed below
        c.extend(op + b"\0\0\0\0"); fix32.append((len(c) - 4, label))

    labels = {}
    c += b"\x51"                                                    # push rcx           argument of the original call
    c += b"\x31\xc0"                                                # xor eax, eax
    rel(b"\x89\x05", data + LAST)                                   # mov [last], eax    nothing known yet
    c += b"\x8b\x8b" + struct.pack("<i", count_off)                 # mov ecx, [rbx+count]  sections in the file
    c += b"\x81\xf9" + struct.pack("<i", capacity)                  # cmp ecx, capacity
    j32(b"\x0f\x87", "done")                                        # ja done            (also negative counts)
    c += b"\x31\xd2"                                                # xor edx, edx       k
    c += b"\x45\x31\xc9"                                            # xor r9d, r9d       1 old plants, 2 layer, 4 new plants
    labels["loop"] = len(c)
    c += b"\x39\xca"                                                # cmp edx, ecx
    j8(b"\x7d", "scanned")                                          # jge scanned
    c += b"\x44\x8b\x84\x93" + struct.pack("<i", ids_off)           # mov r8d, [rbx+rdx*4+ids]
    c += b"\x41\x81\xf8" + struct.pack("<i", NEW_ID)                # cmp r8d, 3014
    c += b"\x75\x0b"                                                # jne +11
    c += b"\x41\x83\xc9\x04"                                        # or r9d, 4
    c += b"\x8b\x84\x93" + struct.pack("<i", sizes_off)             # mov eax, [rbx+rdx*4+sizes]   size of 3014
    c += b"\x41\x81\xf8" + struct.pack("<i", OLD_ID)                # cmp r8d, 1014
    c += b"\x75\x04"                                                # jne +4
    c += b"\x41\x83\xc9\x01"                                        # or r9d, 1
    c += b"\x41\x81\xf8" + struct.pack("<i", LAYER_ID)              # cmp r8d, 1004
    c += b"\x75\x04"                                                # jne +4
    c += b"\x41\x83\xc9\x02"                                        # or r9d, 2
    c += b"\xff\xc2"                                                # inc edx
    c += b"\xeb" + struct.pack("<b", labels["loop"] - (len(c) + 2))  # jmp loop
    labels["scanned"] = len(c)
    c += b"\x41\xf6\xc1\x02"                                        # test r9b, 2
    j32(b"\x0f\x84", "done")                                        # jz done            no layer in the file
    c += b"\x41\xf6\xc1\x04"                                        # test r9b, 4
    j8(b"\x75", "new")                                              # jnz new
    c += b"\x41\xf6\xc1\x01"                                        # test r9b, 1
    j32(b"\x0f\x84", "done")                                        # jz done            no plant table in the file
    c += b"\xb8" + struct.pack("<i", split)                         # mov eax, 2000      L_file of an old file
    j8(b"\xeb", "have")                                             # jmp have
    labels["new"] = len(c)
    c += b"\x31\xd2"                                                # xor edx, edx
    c += b"\xb9" + struct.pack("<i", record)                        # mov ecx, record
    c += b"\xf7\xf1"                                                # div ecx            eax = entries, edx = rest
    c += b"\x85\xd2"                                                # test edx, edx
    j32(b"\x0f\x85", "bad")                                         # jnz bad            not whole plant records
    c += b"\x3d" + struct.pack("<i", split)                         # cmp eax, 2000
    j32(b"\x0f\x82", "bad")                                         # jb bad             fewer than the game's (also 0)
    c += b"\x3d" + struct.pack("<i", 32768 - rocks)                 # cmp eax, 32768 - rocks
    j32(b"\x0f\x87", "bad")                                         # ja bad             L_file + j would not fit a word
    labels["have"] = len(c)
    rel(b"\x89\x05", data + LAST)                                   # mov [last], eax
    c += b"\x3d" + struct.pack("<i", limit)                         # cmp eax, L
    j32(b"\x0f\x84", "done")                                        # je done            written with this limit
    j32(b"\x0f\x87", "bigger")                                      # ja bigger
    c += b"\x41\xb9" + struct.pack("<i", limit)                     # mov r9d, L
    c += b"\x41\x29\xc1"                                            # sub r9d, eax       delta = L - L_file
    c += b"\x89\xc1"                                                # mov ecx, eax       L_file
    c += b"\x49\xba" + struct.pack("<Q", layer)                     # mov r10, layer
    c += b"\x41\xbb" + struct.pack("<I", tiles)                     # mov r11d, tiles
    c += b"\x31\xc0"                                                # xor eax, eax       words moved
    labels["l2"] = len(c)
    c += b"\x45\x0f\xbf\x02"                                        # movsx r8d, word [r10]
    c += b"\x41\x29\xc8"                                            # sub r8d, ecx       rock index j of the file
    c += b"\x41\x81\xf8" + struct.pack("<i", rocks)                 # cmp r8d, rocks
    c += b"\x73\x06"                                                # jae next           (plants, empty, j out of range)
    c += b"\x66\x45\x01\x0a"                                        # add word [r10], r9w
    c += b"\xff\xc0"                                                # inc eax
    c += b"\x49\x83\xc2\x02"                                        # next: add r10, 2
    c += b"\x41\xff\xcb"                                            # dec r11d
    c += b"\x75" + struct.pack("<b", labels["l2"] - (len(c) + 2))   # jnz l2
    rel(b"\xff\x05", data + REBASED)                                # inc dword [rebased]
    rel(b"\x89\x05", data + MOVED)                                  # mov [moved], eax
    j8(b"\xeb", "done")                                             # jmp done
    labels["bigger"] = len(c)
    rel(b"\xff\x05", data + BIGGER)                                 # bigger: inc dword [bigger]
    j8(b"\xeb", "done")                                             # jmp done
    labels["bad"] = len(c)
    c += b"\x83\xc8\xff"                                            # bad: or eax, -1
    rel(b"\x89\x05", data + LAST)                                   # mov [last], eax
    rel(b"\xff\x05", data + BAD)                                    # inc dword [bad]
    labels["done"] = len(c)
    rel(b"\xff\x05", data + CALLS)                                  # done: inc dword [calls]
    c += b"\x59"                                                    # pop rcx
    rel(b"\xe9", base + TARGET)                                     # jmp original target
    for at, lab in fix8:
        d = labels[lab] - (at + 1)
        assert -128 <= d <= 127
        c[at] = d & 0xFF
    for at, lab in fix32:
        c[at:at + 4] = struct.pack("<i", labels[lab] - (at + 4))
    return bytes(c)


def call(site, code):
    return b"\xe8" + struct.pack("<i", code - (site + 5))


class Refused(Exception):
    pass


def _reader(base):
    def rd(rva, n):
        return ctypes.string_at(base + rva, n)

    def i32(rva):
        return struct.unpack("<i", rd(rva, 4))[0]

    def expect(rva, raw):
        if rd(rva, len(raw)) != raw:
            raise Refused("the engine's code at %#x looks different than expected" % rva)
    return rd, i32, expect


def directory(base):
    """the engine's section directory: list of (ptr, z, size, compressed, id) in its order, and its address"""
    rd, i32, expect = _reader(base)
    expect(DIR_AT, b"\x48\x8d\x15")
    d = base + DIR_AT + 7 + i32(DIR_AT + 3)
    out = []
    for k in range(200):
        ptr, z, size, comp, ident = struct.unpack("<QIIHh", ctypes.string_at(d + 24 * k, 20))
        if not ptr:
            return out, d
        out.append((ptr, z, size, comp, ident))
    raise Refused("the engine's section directory has no end")


def file_layout(base):
    """offsets of the loader's file object, read from its instructions"""
    rd, i32, expect = _reader(base)
    expect(COUNT_AT, b"\x8b\x4b")
    count_off = rd(COUNT_AT + 2, 1)[0]
    expect(IDS_AT, b"\x42\x81\xbc\x93")
    ids_off = i32(IDS_AT + 4)
    skip_id = i32(IDS_AT + 8)
    expect(NEXT_AT, b"\x42\x83\xbc\x93")
    comp_off = i32(NEXT_AT + 4)
    capacity = (comp_off - ids_off) // 4
    expect(SIZES_AT, b"\x42\x8b\x54\x93")
    sizes_off = rd(SIZES_AT + 4, 1)[0]
    expect(SKIP_AT, b"\x42\x83\x7c\x93")
    if rd(SKIP_AT + 4, 1)[0] != sizes_off:
        raise Refused("the engine's code at %#x looks different than expected" % SKIP_AT)
    skip_max = rd(SKIP_AT + 5, 1)[0]
    expect(OFFS_AT, b"\x4a\x63\x94\x93")
    offs_off = i32(OFFS_AT + 4)
    expect(HEADER_AT, b"\x48\x8d\x53")
    header_off = rd(HEADER_AT + 3, 1)[0]
    if not (0 < capacity <= 1000) or count_off >= 0x80 or not (header_off < count_off < sizes_off) \
            or sizes_off + 4 * capacity > ids_off or offs_off < comp_off + 4 * capacity:
        raise Refused("the loader's file object looks different than expected")
    return dict(count_off=count_off, ids_off=ids_off, comp_off=comp_off, capacity=capacity, sizes_off=sizes_off,
                skip_id=skip_id, skip_max=skip_max, offs_off=offs_off, header_off=header_off)


def find(base, N, limit, base_limit=2000, rocks=2000):
    """Reads and checks what the hook needs from a loaded engine (base = module handle). Raises Refused."""
    rd, i32, expect = _reader(base)
    if limit <= base_limit:
        raise Refused("plant limit %d is the game's own: old files need no change" % limit)
    if limit + rocks - 1 > 32767:
        raise Refused("plant limit %d + %d rocks does not fit the 16 bit tile word" % (limit, rocks))
    expect(SITE, b"\xe8")
    if SITE + 5 + i32(SITE + 1) != TARGET:
        raise Refused("the engine's code at %#x looks different than expected" % SITE)
    for rva, raw in FIXED:
        expect(rva, raw)
    lay = file_layout(base)
    expect(SYNC_AT, b"\x48\x8d\x0d")
    expect(LAYER_AT, b"\x4c\x8d\x05")
    layer = base + LAYER_AT + 7 + i32(LAYER_AT + 3)
    expect(LIMIT_AT, b"\xbb")
    if i32(LIMIT_AT + 1) != limit:
        raise Refused("the engine's plant limit is %d, the patch table says %d" % (i32(LIMIT_AT + 1), limit))
    ents, d = directory(base)
    tiles = T(N)
    seen = {}
    for ptr, z, size, comp, ident in ents:
        seen.setdefault(ident, []).append((ptr, z, size))
    lay_ = seen.get(LAYER_ID, [])
    if len(lay_) != 1 or lay_[0][0] != layer or lay_[0][1] != 0 or lay_[0][2] != 2 * tiles:
        raise Refused("section %d is not the tile layer of a %d map" % (LAYER_ID, N))
    new = [e for e in seen.get(NEW_ID, []) if e[1] == 0]
    old = seen.get(OLD_ID, [])
    if len(new) != 1 or not old or any(e[1] == 0 or e[0] != new[0][0] for e in old):
        raise Refused("the engine does not save its plants as section %d (with %d as a load-only alias)" % (NEW_ID, OLD_ID))
    record = new[0][2] // limit
    if record <= 0 or new[0][2] != limit * record or any(e[2] != base_limit * record for e in old):
        raise Refused("the plant sections %d / %d do not hold %d / %d records of one size" % (NEW_ID, OLD_ID, limit, base_limit))
    return dict(layer=layer, tiles=tiles, limit=limit, split=base_limit, rocks=rocks, record=record,
                count_off=lay["count_off"], ids_off=lay["ids_off"], sizes_off=lay["sizes_off"], capacity=lay["capacity"],
                directory=d)


class Hook:
    def __init__(self, e, N, limit, base_limit=2000, rocks=2000, install=True):
        base = self.base = e.dll._handle
        self.f = find(base, N, limit, base_limit, rocks)
        self.f["delta"] = limit - base_limit            # (as before: delta of an old file)
        if not install:
            return
        k32 = ctypes.WinDLL("kernel32")
        k32.VirtualAlloc.restype = ctypes.c_void_p
        k32.VirtualAlloc.argtypes = [ctypes.c_void_p, ctypes.c_size_t, ctypes.c_uint32, ctypes.c_uint32]
        k32.VirtualProtect.argtypes = [ctypes.c_void_p, ctypes.c_size_t, ctypes.c_uint32, ctypes.POINTER(ctypes.c_uint32)]
        pe = struct.unpack_from("<I", ctypes.string_at(base + 0x3C, 4))[0]
        size = struct.unpack_from("<I", ctypes.string_at(base + pe + 24 + 56, 4))[0]
        a = (base + size + 0xFFFF) & ~0xFFFF
        cave = None
        for k in range(4000):
            cave = k32.VirtualAlloc(a + k * 0x10000, 0x1000, 0x3000, 0x40)
            if cave:
                break
        assert cave
        self.cave = cave
        f = self.f
        ctypes.memset(cave, 0, DATA_SIZE)
        self.code = build(cave, cave + DATA_SIZE, base, f["layer"], f["tiles"], f["limit"], f["split"], f["rocks"],
                          f["record"], f["count_off"], f["ids_off"], f["sizes_off"], f["capacity"])
        ctypes.memmove(cave + DATA_SIZE, self.code, len(self.code))
        old = ctypes.c_uint32()
        c = call(base + SITE, cave + DATA_SIZE)
        k32.VirtualProtect(base + SITE, 5, 0x40, ctypes.byref(old))
        ctypes.memmove(base + SITE, c, 5)
        k32.VirtualProtect(base + SITE, 5, old.value, ctypes.byref(old))

    def _i(self, off):
        return ctypes.c_int32.from_address(self.cave + off).value

    calls = property(lambda self: self._i(CALLS))
    rebased = property(lambda self: self._i(REBASED))
    moved = property(lambda self: self._i(MOVED))
    last = property(lambda self: self._i(LAST))
    bigger = property(lambda self: self._i(BIGGER))
    bad = property(lambda self: self._i(BAD))


# ---------------------------------------------------------------- section guard (SectionGuard in LimitHook.cs)

def rooms(entries, everything=False):
    """{id: room} of the object tables: ids of the directory entries whose pointer has more than one entry (a table
    with an old and a new id: the alias scheme of every raised family). Room = the largest size at that pointer (the
    alias of a raised table keeps the old size, the table behind it is the raised one). Only the first entry of an id
    counts (the loader takes the first match, 0x6ac0). everything=True: every id (only for statistics)."""
    by_ptr, n_ptr = {}, {}
    for ptr, z, size, comp, ident in entries:
        by_ptr[ptr] = max(by_ptr.get(ptr, 0), size)
        n_ptr[ptr] = n_ptr.get(ptr, 0) + 1
    out, seen = {}, set()
    for ptr, z, size, comp, ident in entries:
        if ident in seen:
            continue
        seen.add(ident)
        if everything or n_ptr[ptr] > 1:
            out[ident] = by_ptr[ptr]
    return out


def legacy_groups(entries, orig_entries):
    """{id: ids}: for every id of the game's own engine (orig_entries) that this engine does not know, the ids the
    game's engine loads into the same table (same pointer) and this engine knows. A file with such an id and none of
    those would load that table empty in this engine (e.g. 1013 without 2013: no buildings)."""
    known = {e[4] for e in entries}
    by_ptr = {}
    for ptr, z, size, comp, ident in orig_entries:
        by_ptr.setdefault(ptr, []).append(ident)
    out = {}
    for ptr, z, size, comp, ident in orig_entries:
        if ident not in known and ident not in out:
            out[ident] = sorted({i for i in by_ptr[ptr] if i in known})
    return out


def guard_engine(base, orig_base=None, everything=False):
    """what the guard needs from a loaded engine (raises Refused if the engine is not the expected one);
    orig_base: the game's own engine (for the legacy ids), None: no legacy check"""
    g = file_layout(base)
    rd, i32, expect = _reader(base)
    expect(BUFFER_AT, b"\xb9")
    g["buffer"] = i32(BUFFER_AT + 1) & 0xFFFFFFFF
    ents, d = directory(base)
    g["rooms"] = rooms(ents, everything)
    g["legacy"] = {}
    if orig_base:
        orig = directory(orig_base)[0]
        # an id that shares its table with another id in the GAME's directory is an object table too, also when
        # this engine has only one entry left at that pointer (2015, the units: the grp family reused the entry of
        # its alias 1015); its room is this engine's own table
        n_ptr, by_ptr = {}, {}
        for ptr, z, size, comp, ident in orig:
            n_ptr[ptr] = n_ptr.get(ptr, 0) + 1
        shared = {ident for ptr, z, size, comp, ident in orig if n_ptr[ptr] > 1}
        for ptr, z, size, comp, ident in ents:
            by_ptr[ptr] = max(by_ptr.get(ptr, 0), size)
        seen = set()
        for ptr, z, size, comp, ident in ents:
            if ident in seen:
                continue
            seen.add(ident)
            if ident in shared and ident not in g["rooms"]:
                g["rooms"][ident] = by_ptr[ptr]
        g["legacy"] = legacy_groups(ents, orig)
    return g


def header_at(data, N, g):
    """offset of the file's header (what the loader copies to the file object's +header_off) of an N map, or None"""
    t = T(N)
    p = data.find(struct.pack("<6I", 2 * t, 2 * t, 2 * t, 4 * t, t, t))
    if p < 0:
        return None
    h = p - (g["sizes_off"] - g["header_off"])
    hl = g["offs_off"] + 4 * g["capacity"] - g["header_off"] + 8   # 0x7f4: header length as the file stores it
    if h < 4 or struct.unpack_from("<I", data, h - 4)[0] != hl or h + hl - 4 > len(data):
        return None
    return h


def too_long(data, N, g):
    """What stops this file from loading into the engine: [("long", id, length, room)] sections the loader would
    write past their table, [("legacy", id, ids)] sections this engine drops without a successor in the file,
    [("buffer", length, buffer)] section data longer than the loader's buffer (damaged or made-up files only).
    [] = fits; None = no judgement (no header of an N map, a section count the loader would not read)."""
    h = header_at(data, N, g)
    if h is None:
        return None
    hl = g["offs_off"] + 4 * g["capacity"] - g["header_off"] + 8
    at = lambda off, k: struct.unpack_from("<i", data, h + off - g["header_off"] + 4 * k)[0]
    count = at(g["count_off"], 0)
    if count < 0 or count > g["capacity"]:
        return None
    blob = h + hl - 4
    out = []
    data_length = struct.unpack_from("<I", data, h)[0]               # what 0x6a28 reads into the buffer
    if g.get("buffer") and data_length > g["buffer"]:
        out.append(("buffer", data_length, g["buffer"]))
    ids = [at(g["ids_off"], k) for k in range(count)]
    for k in range(count):
        ident, size = ids[k], at(g["sizes_off"], k) & 0xFFFFFFFF
        if ident == g["skip_id"] and size > g["skip_max"]:
            continue                                            # the loader skips it (0x6a7a)
        room = g["rooms"].get(ident)
        if room is None:
            continue                                            # not an object table, or unknown: skipped
        length = size
        if at(g["comp_off"], k) != 0:
            s = blob + at(g["offs_off"], k)
            if blob <= s and s + 4 <= len(data):
                length = max(length, struct.unpack_from("<I", data, s)[0])   # the stream's own output length
        if length > room:
            out.append(("long", ident, length, room))
    for ident in ids:
        grp = g["legacy"].get(ident)
        if grp is not None and not any(i in ids for i in grp):
            out.append(("legacy", ident, grp))
    return out


if __name__ == "__main__":
    import sys
    data, start, base, layer, tiles, delta = [int(v) for v in sys.argv[1:7]]
    print(build(data, start, base, layer, tiles, 2000 + delta).hex())
    print(call(base + SITE, start).hex())

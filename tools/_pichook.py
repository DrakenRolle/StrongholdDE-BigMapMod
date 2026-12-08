"""Prototype of the 'picture skip' and 'fast change hash' hooks, the same code the mod puts into the loaded engine
(mod/src/PictureHook.cs). While skip is set, DLL_RunTick runs the simulation but makes no picture (frame start,
draw, ambient sounds and deletion pass are left out). The fast hash replaces the CRC-table change hash 0x119720.
The frame start has its own stub: without a picture it still copies the records the engine queued between two
ticks (sounds, messages of a click) into the buffer the game gave the tick; the tick's record count includes them.

    h = Hook(e, fast_hash=True)     e: Engine of harness.py, freshly loaded (no tick yet)
    h.skip.value = 1                the next ticks make no picture
    h.picture                       the engine's picture counter

    python _pichook.py <data> <start> <image base>      prints the stubs, the hash code, the call at the first site
                                                        and the frame start stub (queue at 0x563f0c)
"""
import ctypes, struct

SITES = [0x4b5a7, 0x4b709, 0x4b715, 0x4b753]           # call rel32 inside DLL_RunTick
TARGETS = [0x11eca0, 0x1c6d0, 0x2fd0, 0x119f50]         # frame start, draw, ambient sounds, deletion pass
HASH = 0x119720
HASH_CALLS = [0x11d0d0, 0x11e74d]
HASH_ENTRY = bytes.fromhex("48895c2408")
DATA_SIZE, STUB_SIZE, HASH_OFFSET, FRAME_STUB_OFFSET = 16, 15, 96, 256
MEMCPY = 0x123190                                        # the engine's memcpy, called by the frame start at 0x11ecd5
K = [0x9E3779B97F4A7C15, 0xC2B2AE3D27D4EB4F, 0x165667B19E3779F9, 0xD6E8FEB86659FD93, 0xFF51AFD7ED558CCD]


def build(data, start, base):
    """The four stubs: cmp dword [skip], 0 / jne ret / jmp target / ret."""
    c = bytearray()
    for t in TARGETS:
        c += b"\x83\x3d" + struct.pack("<i", data - (start + len(c) + 7)) + b"\x00"
        c += b"\x75\x05"
        c += b"\xe9" + struct.pack("<i", base + t - (start + len(c) + 5))
        c += b"\xc3"
    return bytes(c)


def frame_stub(data, start, base, staging):
    """The stub of the frame start (rcx = output object): without skip jmp to it; with skip only its copy of the
    queued records, memcpy(*output, output + staging, count * 42), as at 0x11eca6..0x11ecd5."""
    c = bytearray()
    c += b"\x83\x3d" + struct.pack("<i", data - (start + 7)) + b"\x00"            # cmp dword [skip], 0
    c += b"\x75\x05"                                                             # jne queued
    c += b"\xe9" + struct.pack("<i", base + TARGETS[0] - (start + len(c) + 5))   # jmp frame start
    c += bytes.fromhex("48634108" "85c0" "7e13")                                 # queued: movsxd rax, [rcx+8] / test / jle done
    c += bytes.fromhex("488d91") + struct.pack("<i", staging)                    # lea rdx, [rcx+staging]
    c += bytes.fromhex("488b09" "4c6bc02a")                                      # mov rcx, [rcx] / imul r8, rax, 42
    c += b"\xe9" + struct.pack("<i", base + MEMCPY - (start + len(c) + 5))       # jmp memcpy
    c += b"\xc3"                                                                # done: ret
    return bytes(c)


def hash_code(start):
    """The replacement hash (position independent, start only for symmetry with the C# code)."""
    def mul(k, imul):
        return bytes.fromhex("48b9") + struct.pack("<Q", k) + bytes.fromhex(imul)
    return (bytes.fromhex("8bc1" "48c1e220" "480bc2" "458bd0" "49c1e120" "4d0bd1" "448b5c2428" "8b4c2430" "48c1e120"
                          "4c0bd9" "8b542438")
            + mul(K[0], "480fafc1") + mul(K[1], "4c0fafd1") + mul(K[2], "4c0fafd9") + mul(K[3], "480fafd1")
            + bytes.fromhex("4933c2" "4c33da" "4933c3" "488bd0" "48c1ea1d" "4833c2")
            + mul(K[4], "480fafc1") + bytes.fromhex("48c1e820" "c3"))


def ref(vals):
    """The formula of hash_code."""
    m = (1 << 64) - 1
    a, b, c, d, e, f, g = [v & 0xFFFFFFFF for v in vals]
    h = ((a | b << 32) * K[0] ^ (c | d << 32) * K[1] ^ (e | f << 32) * K[2] ^ g * K[3]) & m
    h ^= h >> 29
    return ((h * K[4]) & m) >> 32


def call(site, code):
    return b"\xe8" + struct.pack("<i", code - (site + 5))


class Hook:
    def __init__(self, e, fast_hash=True):
        base = self.base = e.dll._handle
        k32 = ctypes.WinDLL("kernel32")
        k32.VirtualAlloc.restype = ctypes.c_void_p
        k32.VirtualAlloc.argtypes = [ctypes.c_void_p, ctypes.c_size_t, ctypes.c_uint32, ctypes.c_uint32]
        k32.VirtualProtect.argtypes = [ctypes.c_void_p, ctypes.c_size_t, ctypes.c_uint32, ctypes.POINTER(ctypes.c_uint32)]

        def i32(rva):
            return struct.unpack("<i", ctypes.string_at(base + rva, 4))[0]

        def expect(rva, raw):
            assert ctypes.string_at(base + rva, len(raw)) == raw, hex(rva)
        for s, t in zip(SITES, TARGETS):
            expect(s, b"\xe8")
            assert s + 5 + i32(s + 1) == t, hex(s)
        for s in HASH_CALLS:
            expect(s, b"\xe8")
            assert s + 5 + i32(s + 1) == HASH, hex(s)
        expect(HASH, HASH_ENTRY)
        # the picture counter, read as RowHook.FindFade does: lea rcx, [output] / inc dword [output + frame]
        expect(0x1e339, b"\x48\x8d\x0d")
        expect(0x11ecda, b"\xff\x83")
        output = base + 0x1e339 + 7 + i32(0x1e339 + 3)
        self.frame = ctypes.c_int32.from_address(output + i32(0x11ecda + 2))
        # the frame start's copy of the queued records and the end of the tick that points the output at the queue
        expect(0x11eca6, bytes.fromhex("48634108"))
        expect(0x11ecc7, bytes.fromhex("488d91"))
        expect(0x11ecd5, b"\xe8")
        expect(0x1199a0, bytes.fromhex("488d81"))
        staging = self.staging = i32(0x11ecc7 + 3)
        assert 0x11ecd5 + 5 + i32(0x11ecd5 + 1) == MEMCPY and i32(0x1199a0 + 3) == staging

        pe = struct.unpack_from("<I", ctypes.string_at(base + 0x3C, 4))[0]
        size = struct.unpack_from("<I", ctypes.string_at(base + pe + 24 + 56, 4))[0]
        a = (base + size + 0xFFFF) & ~0xFFFF
        cave = None
        for k in range(0x6000):                         # above the image, then below it (as RowWindow.Allocate)
            cave = k32.VirtualAlloc(a + k * 0x10000, 0x1000, 0x3000, 0x40)
            if cave:
                break
        if not cave:
            a = (base & ~0xFFFF) - 0x10000
            for k in range(0x6000):
                if a - k * 0x10000 <= max(0x10000, base + size - 0x60000000):
                    break
                cave = k32.VirtualAlloc(a - k * 0x10000, 0x1000, 0x3000, 0x40)
                if cave:
                    break
        assert cave
        self.cave = cave
        code = cave + DATA_SIZE
        stubs = build(cave, code, base)
        ctypes.memmove(code, stubs, len(stubs))
        self.skip = ctypes.c_int32.from_address(cave)
        self.skip.value = 0
        old = ctypes.c_uint32()

        def write(addr, raw):
            k32.VirtualProtect(addr, len(raw), 0x40, ctypes.byref(old))
            ctypes.memmove(addr, raw, len(raw))
            k32.VirtualProtect(addr, len(raw), old.value, ctypes.byref(old))
        fs = cave + FRAME_STUB_OFFSET
        body = frame_stub(cave, fs, base, staging)
        ctypes.memmove(fs, body, len(body))
        write(base + SITES[0], call(base + SITES[0], fs))
        for i, s in enumerate(SITES):
            if i:
                write(base + s, call(base + s, code + i * STUB_SIZE))
        self.fast_hash = fast_hash
        if fast_hash:
            h = cave + HASH_OFFSET
            body = hash_code(h)
            ctypes.memmove(h, body, len(body))
            write(base + HASH, b"\xe9" + struct.pack("<i", h - (base + HASH + 5)))

    @property
    def picture(self):
        return self.frame.value


if __name__ == "__main__":
    import sys
    data, start, base = [int(v) for v in sys.argv[1:4]]
    print(build(data, start, base).hex())
    print(hash_code(data + HASH_OFFSET).hex())
    print(call(base + SITES[0], start).hex())
    print(frame_stub(data, data + FRAME_STUB_OFFSET, base, 0x563f0c).hex())

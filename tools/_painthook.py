"""Prototype of the 'paint fast in the editor' hook, the same code the mod puts into the loaded engine
(mod/src/PaintHook.cs). While it is enabled, the seven paint functions do not ask for the whole map any more
(they only count), flush() asks for it once.

    h = Hook(e)         e: Engine of harness.py, freshly loaded
    h.enabled.value = 1
    h.count.value       number of whole-map requests left out
    h.flush()
"""
import ctypes, struct

REFRESH = 0x27a70
SITES = [0xc664, 0xc86c, 0xcad8, 0xccfc, 0xcf15, 0xd120, 0xd661]


def build(data, start, base):
    c = bytearray()

    def rel(op, target):
        nxt = start + len(c) + len(op) + 4
        c.extend(op + struct.pack("<i", target - nxt))
    rel(b"\x8b\x05", data)              # mov eax, [enabled]
    c.extend(b"\x85\xc0\x74\x07")       # test eax, eax / je original
    rel(b"\xff\x05", data + 4)          # inc dword [count]
    c.extend(b"\xc3")                   # ret
    rel(b"\xe9", base + REFRESH)        # original: jmp Refresh
    return bytes(c)


class Hook:
    def __init__(self, e, install=True):
        """install=False: only find the engine's data, the code stays as it is (refresh() still works)."""
        base = self.base = e.dll._handle
        k32 = ctypes.WinDLL("kernel32")
        k32.VirtualAlloc.restype = ctypes.c_void_p
        k32.VirtualAlloc.argtypes = [ctypes.c_void_p, ctypes.c_size_t, ctypes.c_uint32, ctypes.c_uint32]
        k32.VirtualProtect.argtypes = [ctypes.c_void_p, ctypes.c_size_t, ctypes.c_uint32, ctypes.POINTER(ctypes.c_uint32)]

        def i32(rva):
            return struct.unpack("<i", ctypes.string_at(base + rva, 4))[0]
        for s in SITES:
            assert ctypes.string_at(base + s, 1) == b"\xe8" and s + 5 + i32(s + 1) == REFRESH, hex(s)
        assert ctypes.string_at(base + 0xc65d, 3) == b"\x48\x8d\x0d" and ctypes.string_at(base + 0xc669, 2) == b"\xc7\x05"
        assert ctypes.string_at(base + 0x43ad9, 2) == b"\x83\xb9"
        self.map_object = base + 0xc65d + 7 + i32(0xc65d + 3)
        self.flag_second = base + 0xc669 + 10 + i32(0xc669 + 2)
        self.flag_first = self.map_object + i32(0x43ad9 + 2)
        self._refresh = ctypes.CFUNCTYPE(None, ctypes.c_void_p)(base + REFRESH)
        self.flushed = 0
        if not install:
            return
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
        code = build(cave, cave + 16, base)
        ctypes.memmove(cave + 16, code, len(code))
        self.enabled = ctypes.c_int32.from_address(cave)
        self.count = ctypes.c_int32.from_address(cave + 4)
        old = ctypes.c_uint32()
        for s in SITES:
            call = b"\xe8" + struct.pack("<i", cave + 16 - (base + s + 5))
            k32.VirtualProtect(base + s, 5, 0x40, ctypes.byref(old))
            ctypes.memmove(base + s, call, 5)
            k32.VirtualProtect(base + s, 5, old.value, ctypes.byref(old))

    def refresh(self):
        """Everything counts as changed, the passes run in the next tick."""
        ctypes.c_int32.from_address(self.flag_first).value = 1
        ctypes.c_int32.from_address(self.flag_second).value = 1
        self._refresh(self.map_object)

    def flush(self):
        """What the plugin does when a stroke is over (PaintHook.Flush). Returns False if nothing was left out."""
        if self.count.value == self.flushed:
            return False
        self.flushed = self.count.value
        self.refresh()
        return True


if __name__ == "__main__":
    import sys
    data, start, base = [int(v) for v in sys.argv[1:4]]
    print(build(data, start, base).hex())
    print((b"\xe8" + struct.pack("<i", start - (base + SITES[0] + 5))).hex())

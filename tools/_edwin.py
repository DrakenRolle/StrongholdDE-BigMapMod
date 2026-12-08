"""python _edwin.py <dll> <N> <mapper> <brush> full|local|hook <out.npz>
Paints a stroke of terrain in the editor (press, hold over 12 positions, release) and stores what the screen shows
and the engine's static memory. 'local' leaves out the "refresh the whole map" call that the seven paint handlers
make in editor mode (so only the engine's own local marking is at work) and does one full refresh after the release.
'hook' does the same with the mod's hook (_painthook.py) the way the plugin drives it: enabled all the time, the
whole map is asked for right after the release action."""
import ctypes, os, struct, sys
import numpy as np
dll, N, item, brush, mode, out = sys.argv[1], int(sys.argv[2]), int(sys.argv[3]), int(sys.argv[4]), sys.argv[5], sys.argv[6]
HERE = os.path.dirname(os.path.abspath(__file__))
src = open(os.path.join(HERE, "harness.py"), encoding="utf-8").read().replace("\nmain()\n", "\n")
ns = {}
sys.argv = [sys.argv[0], dll, "none"]
exec(compile(src, "harness.py", "exec"), ns)
c_int = ctypes.c_int
e = ns["Engine"](os.path.abspath(dll))
base = e.dll._handle
hook = None
if mode == "hook":
    import _painthook
    hook = _painthook.Hook(e)
    hook.enabled.value = 1
k32 = ctypes.WinDLL("kernel32")
k32.VirtualProtect.argtypes = [ctypes.c_void_p, ctypes.c_size_t, ctypes.c_uint32, ctypes.POINTER(ctypes.c_uint32)]
SITES = [0xc664, 0xc86c, 0xcad8, 0xccfc, 0xcf15, 0xd120, 0xd661]       # call 0x27a70 in the paint handlers
REFRESH = 0x27a70


def i32(rva):
    return struct.unpack("<i", ctypes.string_at(base + rva, 4))[0]


for s in SITES:
    assert hook or (ctypes.string_at(base + s, 1) == b"\xe8" and s + 5 + i32(s + 1) == REFRESH), hex(s)
assert ctypes.string_at(base + 0xc65d, 3) == b"\x48\x8d\x0d" and ctypes.string_at(base + 0xc669, 2) == b"\xc7\x05"
assert ctypes.string_at(base + 0x43ad9, 2) == b"\x83\xb9"
MAPOBJ = base + 0xc65d + 7 + i32(0xc65d + 3)               # lea rcx, [map object]
FLAG_TRANS = base + 0xc669 + 10 + i32(0xc669 + 2)          # mov dword [..], 1
FLAG_FIRST = MAPOBJ + i32(0x43ad9 + 2)                     # cmp dword [rcx + ..], 0


def poke(rva, data):
    old = ctypes.c_uint32()
    k32.VirtualProtect(base + rva, len(data), 0x40, ctypes.byref(old))
    ctypes.memmove(base + rva, data, len(data))
    k32.VirtualProtect(base + rva, len(data), old.value, ctypes.byref(old))


screen = {}
times = []


def tick(cx, cy):
    import time
    a = time.perf_counter()
    n = e.tick(cx, cy)
    times.append((time.perf_counter() - a) * 1000)
    if n > 0:
        a = np.array(e.mem[:n * 21], dtype=np.int16).reshape(n, 21)
        t = a[a[:, 0] == 0]
        for row in t:
            screen[(int(row[1]), int(row[2]))] = row[3:].tobytes()


def shot():
    keys = sorted(screen)
    return np.array(keys, dtype=np.int32), np.frombuffer(b"".join(screen[k] for k in keys), dtype=np.int16).reshape(len(keys), 18)


e.new_map(N)
c = N // 2
x0, y0 = int(os.environ.get("X0", c - 30)), int(os.environ.get("Y0", c - 10))
for t in range(6):
    tick(c, c)
if mode == "local":
    saved = [ctypes.string_at(base + s, 5) for s in SITES]
    for s in SITES:
        poke(s, b"\x0f\x1f\x44\x00\x00")
del times[:]
e.dll.DLL_StartMapAction(c_int(item))
e.action(item, x0, y0, brush, 1, False, False, 1)
for s in range(12):
    tick(c, c)
    e.action(item, x0 + 2 * s, y0 + s, brush, 1, False, False, 2)
tick(c, c)
paint_ms = sum(times) / len(times)
k1, s1 = shot()
e.action(item, x0 + 24, y0 + 12, brush, 1, False, False, 3)
if hook:
    assert hook.count.value > 0 or item in (24,), "the hook saw no paint call"
    hook.flush()
tick(c, c)
if mode == "local":
    for s, b in zip(SITES, saved):
        poke(s, b)
    ctypes.c_int32.from_address(FLAG_FIRST).value = 1
    ctypes.c_int32.from_address(FLAG_TRANS).value = 1
    ctypes.CFUNCTYPE(None, ctypes.c_void_p)(base + REFRESH)(MAPOBJ)
for t in range(6):
    tick(c, c)
k2, s2 = shot()
pe = struct.unpack_from("<I", ctypes.string_at(base + 0x3C, 4))[0]
nsec = struct.unpack_from("<H", ctypes.string_at(base + pe + 6, 2))[0]
opt = struct.unpack_from("<H", ctypes.string_at(base + pe + 20, 2))[0]
mem = {}
for k in range(nsec):
    hdr = ctypes.string_at(base + pe + 24 + opt + 40 * k, 40)
    vsz, va = struct.unpack_from("<II", hdr, 8)
    if struct.unpack_from("<I", hdr, 36)[0] & 0x80000000:
        mem["mem_%x" % va] = np.frombuffer(ctypes.string_at(base + va, vsz), dtype=np.uint8)
np.savez(out, k1=k1, s1=s1, k2=k2, s2=s2, radar=np.frombuffer(e.radar, dtype=np.uint8).copy(), **mem)
if os.environ.get("TIMES"):
    print(" ".join("%.0f" % t for t in times))
print("%s N=%d mapper %d brush %d %s: tick while painting %.1f ms (max %.1f), %d tiles on screen" % (
    os.path.basename(dll), N, item, brush, mode, paint_ms, max(times), len(k2)))

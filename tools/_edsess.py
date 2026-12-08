"""python _edsess.py <dll> <N> full|hook <name>      an editing session with many tools, saved as test/out/<name>.map,
                                                    screen + radar + static memory in %TEMP%/<name>.npz
   python _edsess.py <dll> <N> load <name>          loads test/out/<name>.map into a fresh engine, screen + radar
                                                    in %TEMP%/<name>_load.npz
'hook': with the mod's paint hook, driven like the plugin does (whole map asked for after each release).
env EARLY=1: the map is saved right after the last release action, before any tick (and with the hook before the
whole map was asked for) - the worst case for a save while a refresh is still owed."""
import ctypes, os, struct, sys, time
import numpy as np
dll, N, mode, name = sys.argv[1], int(sys.argv[2]), sys.argv[3], sys.argv[4]
HERE = os.path.dirname(os.path.abspath(__file__))
src = open(os.path.join(HERE, "harness.py"), encoding="utf-8").read().replace("\nmain()\n", "\n")
ns = {}
sys.argv = [sys.argv[0], dll, "none"]
exec(compile(src, "harness.py", "exec"), ns)
c_int = ctypes.c_int
win = None
if os.environ.get("WIN"):                  # WIN=r0,r1: with the mod's row window (only these rows are drawn) during
    import _winhook                         # the session; at the end the window is opened completely
    e, win = _winhook.load(dll)
else:
    e = ns["Engine"](os.path.abspath(dll))
base = e.dll._handle
hook = None
if mode == "hook":
    import _painthook
    hook = _painthook.Hook(e)
    hook.enabled.value = 1
EARLY = os.environ.get("EARLY") == "1"
screen = {}
times = []
c = N // 2


def tick():
    a = time.perf_counter()
    n = e.tick(c, c)
    times.append((time.perf_counter() - a) * 1000)
    if n > 0:
        a = np.array(e.mem[:n * 21], dtype=np.int16).reshape(n, 21)
        for row in a[a[:, 0] == 0]:
            screen[(int(row[1]), int(row[2]))] = row[3:].tobytes()


def stroke(item, brush, x0, y0, dx, dy, steps=8, last=False):
    e.dll.DLL_StartMapAction(c_int(item))
    e.action(item, x0, y0, brush, 1, False, False, 1)
    for s in range(1, steps + 1):
        tick()
        e.action(item, x0 + dx * s, y0 + dy * s, brush, 1, False, False, 2)
    tick()
    e.action(item, x0 + dx * steps, y0 + dy * steps, brush, 1, False, False, 3)
    if last and EARLY:
        return
    if hook:
        hook.flush()
    for t in range(3):
        tick()


def place(item, x, y):
    e.dll.DLL_StartMapAction(c_int(item))
    e.action(item, x, y, 1, 1, False, True, 0)
    e.action(item, x, y, 1, 1, False, False, 1)
    e.action(item, x, y, 1, 1, False, False, 0)
    e.action(0, x, y, 0, 1, False, False, 0)
    if hook:
        hook.flush()
    for t in range(2):
        tick()


path = os.path.join(ns["OUT"], name + ".map")
if mode == "load":
    print("load ->", e.load_save(path)[0])
    for t in range(8):
        tick()
    out = os.path.join(os.environ["TEMP"], name + "_load.npz")
else:
    e.new_map(N)
    for t in range(6):
        tick()
    del times[:]
    if win:
        win[0], win[1] = [int(v) for v in os.environ["WIN"].split(",")]
    stroke(2, 4, c - 40, c - 20, 3, 1)             # raise
    stroke(36, 5, c - 30, c - 30, 2, 3)            # mountain across it
    stroke(14, 3, c - 45, c + 5, 4, -2)            # river through both
    stroke(4, 4, c + 10, c - 25, 1, 3)             # sea
    stroke(3, 4, c - 35, c - 18, 3, 1)             # lower part of the raised land
    stroke(37, 3, c + 20, c + 10, -3, 1)           # hill
    stroke(10, 3, c - 20, c + 20, 3, 0)            # rocky
    stroke(11, 2, c - 20, c + 26, 3, 0)            # stones
    stroke(12, 2, c - 20, c + 30, 3, 0)            # boulders
    stroke(17, 3, c + 5, c + 25, 2, 1)             # marsh
    stroke(6, 3, c - 50, c - 40, 3, 0)             # forest
    stroke(24, 3, c + 30, c - 30, 1, 1)            # plateau
    stroke(23, 4, c - 30, c - 28, 3, 2)            # equalise
    stroke(21, 3, c - 10, c - 35, 2, 0)            # min
    stroke(22, 3, c - 10, c - 42, 2, 0)            # max
    stroke(5, 3, c + 12, c - 20, 1, 2)             # land back into the sea
    place(206, c - 60, c)                          # big rock
    place(41, c - 62, c + 6)                       # oak
    place(220, c - 64, c + 10)                     # deer
    stroke(2, 6, c - 5, c + 40, 3, 1, last=True)   # one more big raise
    if not EARLY:
        for t in range(int(os.environ.get("TAIL", "6"))):
            tick()
    if os.environ.get("EXTRA"):                    # EXTRA=n: n more whole-map refreshes, then the same strokes again
        import _painthook
        r = hook or _painthook.Hook(e, install=False)
        for k in range(int(os.environ["EXTRA"])):
            r.refresh()
            for t in range(3):
                tick()
        stroke(3, 5, c - 40, c - 22, 3, 1)         # lower the first raise again
        stroke(23, 6, c - 30, c - 28, 3, 2)        # equalise across the mountain
        stroke(5, 4, c + 10, c - 25, 1, 3)         # land over the sea
        stroke(2, 3, c - 45, c + 5, 4, -2)         # raise along the river
        for t in range(6):
            tick()
    if win:
        win[0], win[1] = 0, 1 << 30
        for t in range(8):
            tick()
    print("save ->", e.save(path))
    out = os.path.join(os.environ["TEMP"], name + ".npz")
keys = sorted(screen)
k = np.array(keys, dtype=np.int32)
s = np.frombuffer(b"".join(screen[q] for q in keys), dtype=np.int16).reshape(len(keys), 18)
mem = {}
if os.environ.get("MEM") == "1":           # the engine's static memory, for _edwincmp.py
    pe = struct.unpack_from("<I", ctypes.string_at(base + 0x3C, 4))[0]
    nsec = struct.unpack_from("<H", ctypes.string_at(base + pe + 6, 2))[0]
    opt = struct.unpack_from("<H", ctypes.string_at(base + pe + 20, 2))[0]
    for i in range(nsec):
        hdr = ctypes.string_at(base + pe + 24 + opt + 40 * i, 40)
        vsz, va = struct.unpack_from("<II", hdr, 8)
        if struct.unpack_from("<I", hdr, 36)[0] & 0x80000000:
            mem["mem_%x" % va] = np.frombuffer(ctypes.string_at(base + va, vsz), dtype=np.uint8)
np.savez(out, k2=k, s2=s, k1=k, s1=s, radar=np.frombuffer(e.radar, dtype=np.uint8).copy(), **mem)
ts = sorted(times)
print("%s N=%d %s: %d ticks, total %.1f s, median %.1f ms, max %.1f ms%s" % (
    os.path.basename(dll), N, mode, len(times), sum(times) / 1000, ts[len(ts) // 2], ts[-1],
    ", hook left out %d whole-map requests" % hook.count.value if hook else ""))

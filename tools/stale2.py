"""python stale2.py <patched_dll> <ticks> [map]
Makes the ABANDONED part of .data inaccessible and logs every instruction that still touches it
(reads or writes) - each one is a reference the patcher missed."""
import collections, ctypes, json, os, struct, sys
dll, ticks = sys.argv[1], int(sys.argv[2])
MAP = sys.argv[3] if len(sys.argv) > 3 else None
src = open(os.path.join(os.path.dirname(__file__), "harness.py"), encoding="utf-8").read().replace("\nmain()\n", "\n")
ns = {}
sys.argv = [sys.argv[0], dll, "none"]
exec(compile(src, "harness.py", "exec"), ns)
t = json.load(open(os.path.join(os.path.dirname(__file__), "..", "patch", "patch_table.json")))
e = ns["Engine"](os.path.abspath(dll))
base = e.dll._handle
lo = (base + t["cut"] + 0xFFF) & ~0xFFF
hi = (base + t["data_end"]) & ~0xFFF
k32 = ctypes.WinDLL("kernel32")
k32.VirtualProtect.argtypes = [ctypes.c_void_p, ctypes.c_size_t, ctypes.c_uint32, ctypes.POINTER(ctypes.c_uint32)]
old = ctypes.c_uint32()
hits = collections.Counter(); first = {}
ExcP = ns["_ExcPointers"]
armed = [True]
@ctypes.WINFUNCTYPE(ctypes.c_long, ctypes.POINTER(ExcP))
def veh(ep):
    rec = ep.contents.rec.contents
    ctx = ep.contents.ctx
    if rec.code == 0xC0000005 and lo <= rec.info[1] < hi:
        rip = (rec.addr or 0) - base
        hits[rip] += 1
        first.setdefault(rip, (rec.info[1] - base, rec.info[0]))
        k32.VirtualProtect(lo, hi - lo, 0x04, ctypes.byref(old))
        fl = ctypes.c_uint32.from_address(ctx + 0x44); fl.value |= 0x100
        return -1
    if rec.code == 0x80000004 and armed[0]:
        k32.VirtualProtect(lo, hi - lo, 0x01, ctypes.byref(old))
        return -1
    return 0
k32.AddVectoredExceptionHandler.restype = ctypes.c_void_p
k32.AddVectoredExceptionHandler(1, veh)
k32.VirtualProtect(lo, hi - lo, 0x01, ctypes.byref(old))
r = e.load_map(MAP)[1] if MAP else e.new_map(400)
print("map ->", r[:2], flush=True)
for k in range(ticks):
    e.tick((k * 37) % e.size, (k * 53) % e.size)
armed[0] = False
k32.VirtualProtect(lo, hi - lo, 0x04, ctypes.byref(old))
print("instructions touching abandoned data: %d (accesses %d)" % (len(hits), sum(hits.values())))
for rip, n in hits.most_common(40):
    a, w = first[rip]
    print("   img+%#x  x%d  %s old address %#x" % (rip, n, "write" if w else "read", a))

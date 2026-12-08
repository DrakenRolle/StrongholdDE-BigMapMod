"""python watch.py <dll> <N> <size> <s1_addr_hex> <len>
Write-watch on an engine memory range (given as ORIGINAL address, mapped to the patched layout):
logs which instructions write into the range while a new editor map of <size> is created."""
import bisect, collections, ctypes, json, os, struct, sys
dll, N, size, length = sys.argv[1], int(sys.argv[2]), int(sys.argv[3]), int(sys.argv[5])
addr, _, plus = sys.argv[4].partition("+")
addr, plus = int(addr, 16), int(plus or 0)
MAP = sys.argv[6] if len(sys.argv) > 6 else None
src = open(os.path.join(os.path.dirname(__file__), "harness.py"), encoding="utf-8").read().replace("\nmain()\n", "\n")
ns = {}
sys.argv = [sys.argv[0], dll, "none"]
exec(compile(src, "harness.py", "exec"), ns)
import build_patch as bp
t = json.load(open(os.path.join(os.path.dirname(__file__), "..", "patch", "patch_table.json")))
gp, cum, tot = bp.layout(t, N, 0x30ee000)
raw = open(dll, "rb").read(4096); pe = struct.unpack_from("<I", raw, 0x3C)[0]; nsec = struct.unpack_from("<H", raw, pe + 6)[0]; sec = pe + 24 + struct.unpack_from("<H", raw, pe + 20)[0]
nr = [struct.unpack_from("<I", raw, sec + k * 40 + 12)[0] for k in range(nsec) if raw[sec + k * 40:sec + k * 40 + 7] == b".bigmap"]
def F(a):
    if not nr or a < t["cut"]: return a
    k = bisect.bisect_right(gp, a)
    return nr[0] + (a - t["cut"]) + (cum[k - 1] if k else 0)
e = ns["Engine"](os.path.abspath(dll))
base = e.dll._handle
lo = base + F(addr) + plus; hi = lo + length
plo = lo & ~0xFFF; phi = (hi + 0xFFF) & ~0xFFF
k32 = ctypes.WinDLL("kernel32")
k32.VirtualProtect.argtypes = [ctypes.c_void_p, ctypes.c_size_t, ctypes.c_uint32, ctypes.POINTER(ctypes.c_uint32)]
old = ctypes.c_uint32()
hits = collections.Counter(); first = {}
state = {"armed": True}
ExcP = ns["_ExcPointers"]
@ctypes.WINFUNCTYPE(ctypes.c_long, ctypes.POINTER(ExcP))
def veh(ep):
    rec = ep.contents.rec.contents
    ctx = ep.contents.ctx
    if rec.code == 0xC0000005 and rec.info[0] == 1 and plo <= rec.info[1] < phi:
        tgt = rec.info[1]
        if lo <= tgt < hi:
            rip = (rec.addr or 0) - base
            hits[rip] += 1
            first.setdefault(rip, tgt - lo)
        k32.VirtualProtect(plo, phi - plo, 0x04, ctypes.byref(old))
        fl = ctypes.c_uint32.from_address(ctx + 0x44); fl.value |= 0x100       # trap flag
        return -1
    if rec.code == 0x80000004 and state["armed"]:
        k32.VirtualProtect(plo, phi - plo, 0x02, ctypes.byref(old))
        return -1
    return 0
k32.AddVectoredExceptionHandler.restype = ctypes.c_void_p
k32.AddVectoredExceptionHandler(1, veh)
k32.VirtualProtect(plo, phi - plo, 0x02, ctypes.byref(old))
print("watching img+%#x..+%#x" % (F(addr), F(addr) + length), flush=True)
r = e.load_map(MAP)[1] if MAP else e.new_map(size)
for _ in range(int(os.environ.get("WATCH_TICKS", "0"))):      # optionally keep watching during the first ticks
    e.tick(N // 2, N // 2)
if os.environ.get("PAINT"):      # PAINT=mapper,brush[,ticks]: only what painting terrain writes (press, hold, release)
    pv = [int(v) for v in os.environ["PAINT"].split(",")]
    for _ in range(6):
        e.tick(N // 2, N // 2)
    hits.clear(); first.clear()
    e.dll.DLL_StartMapAction(ctypes.c_int(pv[0]))
    e.action(pv[0], N // 2 - 30, N // 2 - 10, pv[1], 1, False, False, 1)
    for k in range(pv[2] if len(pv) > 2 else 4):
        e.tick(N // 2, N // 2)
        e.action(pv[0], N // 2 - 30 + k, N // 2 - 10, pv[1], 1, False, False, 2)
    e.action(pv[0], N // 2 - 26, N // 2 - 10, pv[1], 1, False, False, 3)
    for _ in range(3):
        e.tick(N // 2, N // 2)
state["armed"] = False
k32.VirtualProtect(plo, phi - plo, 0x04, ctypes.byref(old))
print("new map ->", r[:2])
for rip, n in hits.most_common(20):
    print("   writer img+%#x  writes=%d  first offset in range=%d" % (rip, n, first[rip]))

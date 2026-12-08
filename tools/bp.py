"""python bp.py <dll> <size> <ticks> <rva_hex>[:expr,expr...] ...
Breakpoint logger for the engine in the test harness. For every breakpoint the hit count and the values of the
given expressions at the first hits and at the last hits are printed. Expressions: a register (rax..r15, efl) or
a memory read  [reg+hexoff]:4  (size 1,2,4,8). 'trace' as first rva argument prints the last 40 hits in order.
env PLACE=item,brush,fx,fy places an editor item (at that fraction of the map) before the ticks."""
import collections, ctypes, os, struct, sys
dll, size, ticks = sys.argv[1], int(sys.argv[2]), int(sys.argv[3])
specs = sys.argv[4:]
src = open(os.path.join(os.path.dirname(os.path.abspath(__file__)), "harness.py"), encoding="utf-8").read().replace("\nmain()\n", "\n")
ns = {}
sys.argv = [sys.argv[0], dll, "none"]
exec(compile(src, "harness.py", "exec"), ns)
REG = {"rax": 0x78, "rcx": 0x80, "rdx": 0x88, "rbx": 0x90, "rsp": 0x98, "rbp": 0xA0, "rsi": 0xA8, "rdi": 0xB0,
       "r8": 0xB8, "r9": 0xC0, "r10": 0xC8, "r11": 0xD0, "r12": 0xD8, "r13": 0xE0, "r14": 0xE8, "r15": 0xF0, "rip": 0xF8}
e = ns["Engine"](os.path.abspath(dll))
base = e.dll._handle
k32 = ctypes.WinDLL("kernel32")
k32.VirtualProtect.argtypes = [ctypes.c_void_p, ctypes.c_size_t, ctypes.c_uint32, ctypes.POINTER(ctypes.c_uint32)]
old = ctypes.c_uint32()
bps = {}
for sp in specs:
    a, _, ex = sp.partition(":")
    bps[int(a, 16)] = [x for x in ex.split(",") if x]
orig = {}
def poke(rva, b):
    k32.VirtualProtect(base + rva, 1, 0x40, ctypes.byref(old))
    ctypes.c_ubyte.from_address(base + rva).value = b
for rva in bps:
    orig[rva] = ctypes.c_ubyte.from_address(base + rva).value
def ev(ctx, x):
    if x == "efl":
        return ctypes.c_uint32.from_address(ctx + 0x44).value
    if x.startswith("["):
        inner, _, sz = x[1:].partition("]")
        sz = int(sz.lstrip(":") or 4)
        reg, _, off = inner.partition("+")
        addr = ctypes.c_uint64.from_address(ctx + REG[reg]).value + (int(off, 16) if off else 0)
        return int.from_bytes(ctypes.string_at(addr, sz), "little", signed=True)
    v = ctypes.c_int64.from_address(ctx + REG[x]).value
    return v
hits = collections.Counter(); first = collections.defaultdict(list); last = collections.defaultdict(lambda: collections.deque(maxlen=6))
trace = collections.deque(maxlen=60)
ALL = [] if os.environ.get('BP_DUMP') else None
pending = [None]
ExcP = ns["_ExcPointers"]
@ctypes.WINFUNCTYPE(ctypes.c_long, ctypes.POINTER(ExcP))
def veh(ep):
    rec = ep.contents.rec.contents
    ctx = ep.contents.ctx
    if rec.code == 0x80000003:
        rva = (rec.addr or 0) - base
        if rva in bps:
            vals = tuple(ev(ctx, x) for x in bps[rva])
            hits[rva] += 1
            if len(first[rva]) < 6: first[rva].append(vals)
            last[rva].append(vals)
            trace.append((rva, vals))
            if ALL is not None: ALL.append((rva,) + vals)
            poke(rva, orig[rva])
            ctypes.c_uint64.from_address(ctx + 0xF8).value = base + rva
            fl = ctypes.c_uint32.from_address(ctx + 0x44); fl.value |= 0x100
            pending[0] = rva
            return -1
    if rec.code == 0x80000004 and pending[0] is not None:
        poke(pending[0], 0xCC)
        pending[0] = None
        return -1
    return 0
k32.AddVectoredExceptionHandler.restype = ctypes.c_void_p
k32.AddVectoredExceptionHandler(1, veh)
print("new map ->", e.new_map(size)[:2], flush=True)
cx = cy = size // 2
if os.environ.get("PLACE"):      # PLACE=item,brush,fx,fy: place an editor item first (breakpoints armed from then on)
    it, br, fx, fy = os.environ["PLACE"].split(",")
    cx, cy = int(float(fx) * size), int(float(fy) * size)
    for k in range(6):
        e.tick(cx, cy)
    for rva in bps: poke(rva, 0xCC)
    c_int = ctypes.c_int
    e.dll.DLL_StartMapAction(c_int(int(it)))
    e.action(int(it), cx, cy, int(br), 1, False, True, 0)
    e.action(int(it), cx, cy, int(br), 1, False, False, 1)
    e.action(int(it), cx, cy, int(br), 1, False, False, 0)
paint = [int(v) for v in os.environ["PAINT"].split(",")] if os.environ.get("PAINT") else None   # PAINT=mapper,brush
if paint:
    for k in range(6):
        e.tick(cx, cy)
    e.dll.DLL_StartMapAction(ctypes.c_int(paint[0]))
    e.action(paint[0], cx - 50, cy - 20, paint[1], 1, False, False, 1)
for rva in bps: poke(rva, 0xCC)
for k in range(ticks):
    if paint:
        e.action(paint[0], cx - 50 + k, cy - 20 + k // 2, paint[1], 1, False, False, 2)
    n = e.tick(cx, cy)
    print("tick %d -> %d records" % (k, n))
for rva in bps: poke(rva, orig[rva])
for rva in sorted(bps):
    print("bp %#x %s: hits %d" % (rva, bps[rva], hits[rva]))
    print("    first:", first[rva])
    print("    last :", list(last[rva]))
if ALL is not None:
    import pickle
    pickle.dump(ALL, open(os.environ["BP_DUMP"], "wb"))
print("last hits in order:")
for rva, vals in list(trace)[-40:]:
    print("    %#x %s" % (rva, vals))

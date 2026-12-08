"""python rwatch.py <dll(N=400 layout)> <map> <orig_base_hex> <stride> <field_off> <field_len> <count> <ticks>
Read/write watch on one field of an array of structures (ORIGINAL address of element 0, mapped to the patched
layout of an N=400 engine): which instructions read and which write the field while the map runs?"""
import collections, ctypes, json, os, struct, sys
dll, MAP = sys.argv[1], sys.argv[2]
obase, stride, foff, flen, count, ticks = int(sys.argv[3], 16), int(sys.argv[4], 0), int(sys.argv[5], 0), int(sys.argv[6]), int(sys.argv[7]), int(sys.argv[8])
first_el = int(os.environ.get("FIRST", "1"))
src = open(os.path.join(os.path.dirname(os.path.abspath(__file__)), "harness.py"), encoding="utf-8").read().replace("\nmain()\n", "\n")
ns = {}
sys.argv = [sys.argv[0], dll, "none"]
exec(compile(src, "harness.py", "exec"), ns)
t = json.load(open(os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "patch", "patch_table.json")))
raw = open(dll, "rb").read(4096); pe = struct.unpack_from("<I", raw, 0x3C)[0]; nsec = struct.unpack_from("<H", raw, pe + 6)[0]; sec = pe + 24 + struct.unpack_from("<H", raw, pe + 20)[0]
nr = [struct.unpack_from("<I", raw, sec + k * 40 + 12)[0] for k in range(nsec) if raw[sec + k * 40:sec + k * 40 + 7] == b".bigmap"]
F = (lambda a: nr[0] + a - t["cut"]) if nr else (lambda a: a)
e = ns["Engine"](os.path.abspath(dll))
base = e.dll._handle
arr = base + F(obase)
lo = arr + first_el * stride; hi = arr + (first_el + count) * stride
plo = lo & ~0xFFF; phi = (hi + 0xFFF) & ~0xFFF
k32 = ctypes.WinDLL("kernel32")
k32.VirtualProtect.argtypes = [ctypes.c_void_p, ctypes.c_size_t, ctypes.c_uint32, ctypes.POINTER(ctypes.c_uint32)]
old = ctypes.c_uint32()
reads, writes = collections.Counter(), collections.Counter()
state = {"armed": False}
ExcP = ns["_ExcPointers"]


@ctypes.WINFUNCTYPE(ctypes.c_long, ctypes.POINTER(ExcP))
def veh(ep):
    rec = ep.contents.rec.contents
    ctx = ep.contents.ctx
    if rec.code == 0xC0000005 and plo <= rec.info[1] < phi and state["armed"]:
        o = (rec.info[1] - arr) % stride
        # an access of up to 8 bytes that touches the field
        if o < foff + flen and o + 8 > foff and o >= foff - 7:
            rip = (rec.addr or 0) - base
            (writes if rec.info[0] == 1 else reads)[(rip, o)] += 1
        k32.VirtualProtect(plo, phi - plo, 0x04, ctypes.byref(old))
        fl = ctypes.c_uint32.from_address(ctx + 0x44); fl.value |= 0x100       # trap flag
        return -1
    if rec.code == 0x80000004:
        if state["armed"]:
            k32.VirtualProtect(plo, phi - plo, 0x01, ctypes.byref(old))
        return -1
    return 0


k32.AddVectoredExceptionHandler.restype = ctypes.c_void_p
k32.AddVectoredExceptionHandler(1, veh)
print("load ->", e.load_map(MAP)[1][:2], flush=True)
c = e.size // 2
for _ in range(int(os.environ.get("WARMUP", "20"))):
    e.tick(c, c)
state["armed"] = True
k32.VirtualProtect(plo, phi - plo, 0x01, ctypes.byref(old))
for k in range(ticks):
    e.tick(c, c)
state["armed"] = False
k32.VirtualProtect(plo, phi - plo, 0x04, ctypes.byref(old))
print("field +%#x of %d structures from index %d, %d ticks" % (foff, count, first_el, ticks))
for name, d in (("READ", reads), ("WRITE", writes)):
    agg = collections.Counter()
    for (rip, o), n in d.items():
        agg[rip] += n
    for rip, n in agg.most_common(40):
        print("   %-5s img+%#x  x%d" % (name, rip, n))

"""python peek.py <dll> <N> <size> <s1_addr_hex>:<fmt>:<count>[:<elem_offset>] ...   (fmt h=int16 i=int32 B=uint8)
Creates a new editor map of <size> and prints engine memory at the given original addresses (mapped to the new layout)."""
import bisect, ctypes, json, struct, sys, os
sys.argv_saved = sys.argv[:]
dll, N, size = sys.argv[1], int(sys.argv[2]), int(sys.argv[3])
specs = sys.argv[4:]
sys.argv = [sys.argv[0], dll, "none"]
import importlib.util
spec = importlib.util.spec_from_file_location("harness_mod", os.path.join(os.path.dirname(__file__), "harness.py"))
src = open(spec.origin, encoding="utf-8").read().replace("\nmain()\n", "\n")
ns = {}
exec(compile(src, spec.origin, "exec"), ns)
import build_patch as bp
t = json.load(open(os.path.join(os.path.dirname(__file__), "..", "patch", "patch_table.json")))
gp, cum, tot = bp.layout(t, N, 0x30ee000)
e = ns["Engine"](os.path.abspath(dll))
base = e.dll._handle
raw = open(dll, "rb").read(4096)
pe = struct.unpack_from("<I", raw, 0x3C)[0]
nsec = struct.unpack_from("<H", raw, pe + 6)[0]
opt = pe + 24
sec = opt + struct.unpack_from("<H", raw, pe + 20)[0]
new_rva = None
for k in range(nsec):
    name, vsz, va = struct.unpack_from("<8sII", raw, sec + k * 40)
    if name.startswith(b".bigmap"): new_rva = va
def F(a):
    if new_rva is None or a < t["cut"]: return a
    k = bisect.bisect_right(gp, a)
    return new_rva + (a - t["cut"]) + (cum[k - 1] if k else 0)
print("new map ->", e.new_map(size)[:2])
for sp in specs:
    parts = sp.split(":")
    a = int(parts[0], 16); fmt = parts[1]; cnt = int(parts[2]); eo = int(parts[3]) if len(parts) > 3 else 0
    sz = struct.calcsize(fmt)
    buf = ctypes.string_at(base + F(a) + eo * sz, cnt * sz)
    print("%#x[+%d] -> img+%#x: %s" % (a, eo, F(a) + eo * sz, list(struct.unpack("<%d%s" % (cnt, fmt), buf))))

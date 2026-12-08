"""python memdiff.py <orig_dll> <relocated_dll(N=400)> <ticks>
Runs both engines side by side with identical calls and compares their static data variable by variable."""
import bisect, ctypes, json, os, pickle, struct, sys
a_dll, b_dll, ticks = sys.argv[1], sys.argv[2], int(sys.argv[3])
map_path = sys.argv[4] if len(sys.argv) > 4 else None
src = open(os.path.join(os.path.dirname(__file__), "harness.py"), encoding="utf-8").read().replace("\nmain()\n", "\n")
ns = {}
sys.argv = [sys.argv[0], a_dll, "none"]
exec(compile(src, "harness.py", "exec"), ns)
import pelib
t = json.load(open(os.path.join(os.path.dirname(__file__), "..", "patch", "patch_table.json")))
L = pickle.load(open(os.path.join(pelib.WORK, "layout.pkl"), "rb"))
syms = L["syms"]
pe = pelib.PE(pelib.S1_DLL)
_, dva, dvsz, _, drsz, _ = pe.sec[".data"]
cut, end = t["cut"], t["data_end"]
raw = open(b_dll, "rb").read(4096)
pe_off = struct.unpack_from("<I", raw, 0x3C)[0]
nsec = struct.unpack_from("<H", raw, pe_off + 6)[0]
sec = pe_off + 24 + struct.unpack_from("<H", raw, pe_off + 20)[0]
new_rva = [struct.unpack_from("<I", raw, sec + k * 40 + 12)[0] for k in range(nsec) if raw[sec + k * 40:sec + k * 40 + 7] == b".bigmap"][0]
A = ns["Engine"](os.path.abspath(a_dll)); B = ns["Engine"](os.path.abspath(b_dll))
ba, bb = A.dll._handle, B.dll._handle
def compare(label):
    ma = ctypes.string_at(ba + dva, end - dva)
    mb = ctypes.string_at(bb + dva, cut - dva) + ctypes.string_at(bb + new_rva, end - cut)
    if ma == mb:
        print(label, "identical"); return
    diffs = []
    n = len(ma) & ~7
    import array
    qa = array.array("Q"); qa.frombytes(ma[:n])
    qb = array.array("Q"); qb.frombytes(mb[:n])
    step = 512
    for blk in range(0, len(qa), step):
        if qa[blk:blk + step] != qb[blk:blk + step]:
            for j in range(blk, min(len(qa), blk + step)):
                va_, vb_ = qa[j], qb[j]
                if va_ == vb_:
                    continue
                ra = va_ - ba
                if 0 <= ra < 0x40000000:
                    fa = ra if ra < cut else new_rva + (ra - cut)
                    if vb_ - bb == fa:
                        continue
                diffs.append(dva + j * 8)
                if len(diffs) > 200000:
                    break
        if len(diffs) > 200000:
            break
    print(label, "differing 8-byte cells:", len(diffs))
    seen = []
    for d in diffs:
        k = bisect.bisect_right(syms, d) - 1
        if not seen or seen[-1][0] != syms[k]:
            seen.append([syms[k], d, 1])
        else:
            seen[-1][2] += 1
    for s_, first, cnt in seen[:25]:
        o = first - dva
        print("   symbol %#09x (+%#x) cells=%d  orig=%s reloc=%s" % (s_, first - s_, cnt, ma[o:o + 8].hex(), mb[o:o + 8].hex()))
compare("after load:")
if map_path:
    A.load_map(map_path); B.load_map(map_path)
else:
    A.new_map(400); B.new_map(400)
compare("after map setup:")
for k in range(ticks):
    A.tick((k * 37) % 400, (k * 53) % 400); B.tick((k * 37) % 400, (k * 53) % 400)
    if k in (0, 1, 2, 5, 10, 20, 39, 80, 150, 299):
        compare("after tick %d:" % k)

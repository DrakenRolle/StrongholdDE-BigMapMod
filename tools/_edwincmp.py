"""python _edwincmp.py <full.npz> <local.npz> <N>: compares two runs of _edwin.py."""
import bisect, json, os, pickle, struct, sys
import numpy as np
import build_patch as bp, pelib
A, B, N = np.load(sys.argv[1]), np.load(sys.argv[2]), int(sys.argv[3])
for tag, what in (("1", "while painting (before the final refresh)"), ("2", "at the end")):
    ka, sa, kb, sb = A["k" + tag], A["s" + tag], B["k" + tag], B["s" + tag]
    da = {tuple(k): v.tobytes() for k, v in zip(ka.tolist(), sa)}
    db = {tuple(k): v.tobytes() for k, v in zip(kb.tolist(), sb)}
    diff = [k for k in da if db.get(k) != da[k]] + [k for k in db if k not in da]
    print("screen %s: %d tiles, %d differ" % (what, len(da), len(diff)))
    if diff:
        xs, ys = [k[0] for k in diff], [k[1] for k in diff]
        print("     differing tiles in x %d..%d, y %d..%d; first: %s" % (min(xs), max(xs), min(ys), max(ys), sorted(diff)[:6]))
        for k in sorted(diff)[:4]:
            print("       %s full %s | local %s" % (k, np.frombuffer(da[k], dtype=np.int16)[:6].tolist() if k in da else None, np.frombuffer(db[k], dtype=np.int16)[:6].tolist() if k in db else None))
if "radar" in A.files and "radar" in B.files:
    print("radar at the end: %d bytes differ" % int((A["radar"] != B["radar"]).sum()))
table = json.load(open(os.path.join(bp.OUTDIR, "patch_table.json")))
L = pickle.load(open(os.path.join(pelib.WORK, "layout.pkl"), "rb"))
syms = sorted(L["syms"])
pe = pelib.PE(pelib.S1_DLL)
salign = struct.unpack_from("<I", pe.data, pe.opt + 32)[0]
new_rva = (pe.sizeofimage + salign - 1) // salign * salign
cut = table["cut"]
gp, cum, tot = bp.layout(table, N, new_rva)
patched = any(k == "mem_%x" % new_rva for k in A.files)


def F(a):
    if a < cut or not patched:
        return a
    k = bisect.bisect_right(gp, a)
    return new_rva + (a - cut) + (cum[k - 1] if k else 0)


fs = [F(s) for s in syms]
out = {}
for name in A.files:
    if not name.startswith("mem_"):
        continue
    va = int(name[4:], 16)
    idx = np.nonzero(A[name] != B[name])[0]
    for i in idx.tolist():
        k = bisect.bisect_right(fs, va + i) - 1
        out.setdefault(syms[k], []).append(va + i - fs[k])
print("static memory: %d bytes differ in %d arrays" % (sum(len(v) for v in out.values()), len(out)))
for s in sorted(out, key=lambda s: -len(out[s]))[:40]:
    v = out[s]
    print("   %#9x  %7d bytes  offsets %#x..%#x" % (s, len(v), v[0], v[-1]))

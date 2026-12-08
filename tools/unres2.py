"""python unres2.py [min_disp]: unresolved register-relative operands with a large displacement (reachable code),
with the Crusader displacement of the aligned instruction. Candidates for member offsets the patcher missed."""
import bisect, collections, glob, json, os, pickle, sys
import pelib
from pelib import *
import reach
from ctx import Ctx
import build_patch as bp
W = pelib.WORK
S = pickle.load(open(os.path.join(W, "sites.pkl"), "rb"))
K = pickle.load(open(os.path.join(W, "consts.pkl"), "rb"))
c = Ctx(frozenset(r for (r, kind) in K["sites"] if kind == "imm"))
s = c.s1
pe, dis = s.pe, {"funcs": s.funcs}
t = json.load(open(os.path.join(bp.OUTDIR, "patch_table.json")))
patched = set(x[0] for x in t["addr"]) | set(x[0] for x in t["const"])
aligned = dict(c.pairs())
lo = int(sys.argv[1], 16) if len(sys.argv) > 1 else 0x1800
flowp = sorted(glob.glob(os.path.join(W, "flow13_s1_*.pkl")), key=os.path.getmtime)[-1]
FL = pickle.load(open(flowp, "rb"))
starts = [f[0] for f in s.funcs]
R, _ = reach.reachable(pe, dis, FL["func_of"])
n = 0
for rva, d, why in sorted(S["unresolved"]):
    if abs(d) < lo:
        continue
    k = bisect.bisect_right(starts, rva) - 1
    if starts[k] not in R:
        continue
    i = s.ins[rva]
    if i[I_BASE] in ("rsp", "rbp") and abs(d) < 0x20000:
        continue
    fo = pe.off(rva + i[I_DISPOFF])
    if fo in patched:
        continue
    sc = aligned.get(rva)
    scd = c.sc.ins[sc][I_DISP] if sc else None
    if scd == d:
        continue                     # same in Crusader: not a member behind a map array (or not an offset at all)
    n += 1
    print("%#09x %-7s %-44s disp=%#x sc=%s  %s" % (rva, i[I_MNEM], i[I_OPSTR][:44], d, "%#x" % scd if scd is not None else "unaligned", why))
print("candidates:", n)

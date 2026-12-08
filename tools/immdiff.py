"""python immdiff.py [min]: immediates that differ between Stronghold and Crusader in aligned instructions
and that the patch table does not touch. Large ones are candidates for member offsets loaded as immediates."""
import json, os, pickle, sys
import pelib
from pelib import *
from ctx import Ctx
import build_patch as bp
K = pickle.load(open(os.path.join(pelib.WORK, "consts.pkl"), "rb"))
c = Ctx(frozenset(r for (r, kind) in K["sites"] if kind == "imm"))
s = c.s1
t = json.load(open(os.path.join(bp.OUTDIR, "patch_table.json")))
patched = set(x[0] for x in t["addr"]) | set(x[0] for x in t["const"]) | set(x[0] for x in t["div"]) | set(x[1] for x in t["div"]) | set(x[0] for x in t.get("scale2", []))
lo = int(sys.argv[1]) if len(sys.argv) > 1 else 0x8000
n = 0
for a, b in sorted(c.pairs()):
    i, j = s.ins[a], c.sc.ins[b]
    v, w = i[I_IMM], j[I_IMM]
    if v is None or w is None or v == w or i[I_MNEM] == "call" or i[I_MNEM].startswith("j"):
        continue
    if abs(v) < lo:
        continue
    fo = s.pe.off(i[I_ADDR] + i[I_IMMOFF])
    if fo in patched:
        continue
    n += 1
    print("%#09x  %-6s %-40s s1=%d (%#x)  sc=%d (%#x)" % (a, i[I_MNEM], i[I_OPSTR][:40], v, v & 0xFFFFFFFF, w, w & 0xFFFFFFFF))
print("unpatched differing immediates >= %#x: %d" % (lo, n))

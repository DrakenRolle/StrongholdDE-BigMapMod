"""Immediates / non-address displacements that look like a*T(400)+c but are not in the patch table yet."""
import json, os, pickle, sys, collections
import pelib
from pelib import *
pe = PE(S1_DLL); dis = disassemble(pe, "s1")
t = json.load(open(os.path.join(os.path.dirname(pelib.WORK), "patch", "patch_table.json")))
done = {x[0] for x in t["const"]} | {x[0] for x in t["addr"]} | {x[0] for x in t.get("check", [])}
out = []
for f in dis["funcs"]:
    for i in f[2]:
        if i[I_MNEM].startswith("j") or i[I_MNEM] in ("call", "(bad)", "int3"): continue
        for kind, v, off, sz in (("imm", i[I_IMM], i[I_IMMOFF], i[I_IMMSZ]), ("disp", i[I_DISP] if i[I_MEMKIND] == 2 else None, i[I_DISPOFF], i[I_DISPSZ])):
            if v is None or sz != 4: continue
            av = abs(v)
            if av < 80000 or av > 40 * 80400: continue
            a = (av + 64) // 80400
            c = av - a * 80400
            if a >= 1 and abs(c) <= 64:
                fo = pe.off(i[I_ADDR] + off)
                if fo not in done:
                    out.append((i[I_ADDR], kind, v, a, c, i[I_MNEM], i[I_OPSTR]))
print("unpatched T-like constants:", len(out))
for x in out[:60]:
    print("  %#x %-4s %9d = %d*T%+d   %s %s" % x)
pickle.dump(out, open(os.path.join(pelib.WORK, "tlike.pkl"), "wb"))

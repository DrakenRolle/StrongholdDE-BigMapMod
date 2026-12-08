"""Functions with large stack frames (map-sized local arrays): frame size S1 vs Crusader."""
import os, pickle, sys
import pelib
from pelib import *
from ctx import Ctx
c = Ctx()
s = c.s1
pairs = dict(c.pairs())
rows = []
for f in s.funcs:
    lst = f[2]
    for k, i in enumerate(lst[:40]):
        if i[I_MNEM] == "mov" and i[I_OPSTR].startswith("eax,") and i[I_IMM] is not None and i[I_IMM] >= 0x8000:
            nxt = lst[k + 1:k + 4]
            if any(x[I_MNEM] == "call" for x in nxt) and any(x[I_MNEM] == "sub" and x[I_OPSTR].replace(" ", "") == "rsp,rax" for x in nxt):
                sc = pairs.get(i[I_ADDR])
                v2 = c.sc.ins[sc][I_IMM] if sc else None
                # rsp-relative displacements in the function
                e = s.entry_of(i[I_ADDR])
                disps = sorted(set(x[I_DISP] for g in s.funcs if s.func_of.get(g[0]) == e for x in g[2] if x[I_MEMKIND] == 2 and x[I_BASE] == "rsp" and x[I_DISP] is not None and x[I_DISP] >= 0x1000))
                rows.append((f[0], i[I_ADDR], i[I_IMM], v2, disps))
print("functions with stack frames >= 32 KB:", len(rows))
for fa, rva, v, v2, disps in rows:
    print("  f%#x frame %8d (%d*T%+d)  SC frame %s   big rsp disps: %s" % (fa, v, v // 80400, v % 80400, v2, [d for d in disps][:8]))
pickle.dump(rows, open(os.path.join(pelib.WORK, "frames.pkl"), "wb"))

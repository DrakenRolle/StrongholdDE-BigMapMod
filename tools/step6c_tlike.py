"""Step 6c: constants of the form a*T(400)+c that the pairwise fit missed (misaligned / unaligned code,
or the Crusader counterpart was changed for other reasons). Output work/tlike.pkl: [(rva, kind, formula, why)]"""
import collections, os, pickle
import pelib
from ctx import Ctx
from pelib import *
c = Ctx()
s, sc = c.s1, c.sc
K = pickle.load(open(os.path.join(pelib.WORK, "consts.pkl"), "rb"))
have = set(K["sites"])
pairs = dict(c.pairs())
out = []
stat = collections.Counter()
for f in s.funcs:
    for i in f[2]:
        mn = i[I_MNEM]
        if mn.startswith("j") or mn in ("call", "(bad)", "int3"):
            continue
        for kind, v, sz in (("imm", pelib.simm(i), i[I_IMMSZ]), ("disp", i[I_DISP] if i[I_MEMKIND] == 2 else None, i[I_DISPSZ])):
            if v is None or sz != 4 or (i[I_ADDR], kind) in have:
                continue
            av = abs(v)
            if av < 80000 or av > 40 * 80400:
                continue
            a = (av + 64) // 80400
            cc = av - a * 80400
            if a < 1 or abs(cc) > 64:
                continue
            if kind == "disp" and s.addr_of(i) is not None:
                continue
            sgn = 1 if v > 0 else -1
            r2 = pairs.get(i[I_ADDR])
            v2 = None
            if r2 is not None:
                j = sc.ins[r2]
                v2 = pelib.simm(j) if kind == "imm" else j[I_DISP]
            if v2 == v:
                stat["same-in-crusader"] += 1
                continue
            if v2 is not None and abs(v2) == a * 320800 + cc:
                out.append((i[I_ADDR], kind, (sgn * a, 0, 0, 0, sgn * cc), "confirmed"))
                stat["confirmed"] += 1
            elif abs(cc) <= 8 and i[I_BASE] != "rsp":
                out.append((i[I_ADDR], kind, (sgn * a, 0, 0, 0, sgn * cc), "by-value"))
                stat["by-value"] += 1
            else:
                stat["open"] += 1
                print("   open: %#x %s %s  %s=%d (=%d*T%+d) crusader=%s" % (i[I_ADDR], mn, i[I_OPSTR], kind, v, a, cc, v2))
print("T-like constants beyond the pairwise fit:", dict(stat))
pickle.dump(out, open(os.path.join(pelib.WORK, "tlike.pkl"), "wb"))

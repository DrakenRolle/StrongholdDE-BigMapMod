"""Candidate map constants in S1DE code that has no aligned Crusader counterpart."""
import collections, os, pickle
import pelib
from ctx import Ctx
from pelib import *
c = Ctx()
s1 = c.s1
with open(os.path.join(pelib.WORK, "consts.pkl"), "rb") as f:
    K = pickle.load(f)
sites, vs = K["sites"], K["value_stats"]
aligned = set(r1 for r1, r2 in c.pairs())
# per (kind,value): dominant formula and purity
dom = {}
for (kind, v), st in vs.items():
    forms = [(n, f) for f, n in st.items() if isinstance(f, tuple)]
    if not forms: continue
    n, f = max(forms)
    tot = sum(st.values())
    dom[(kind, v)] = (f, n, tot)
# per (mnemonic,value) stats in aligned code for imm
mstat = collections.defaultdict(collections.Counter)
for r1, r2 in c.pairs():
    a = s1.ins[r1]
    if a[I_IMM] is not None and ("imm", pelib.simm(a)) in dom:
        mstat[(a[I_MNEM], pelib.simm(a))]["map" if (r1, "imm") in sites else "not"] += 1
BR = ("call", "loop", "loope", "loopne", "jrcxz", "jecxz")
# An aligned instruction only settles the question when Crusader has the SAME value there (then it is not a
# map constant) or a fitting formula (then it is in 'sites'). Aligned to a different, unrelated value means the
# alignment is off at that spot: such sites are judged like unaligned ones.
pair_of = dict(c.pairs())
def settled(i, kind):
    r2 = pair_of.get(i[I_ADDR])
    if r2 is None:
        return False
    j = c.sc.ins[r2]
    v1 = pelib.simm(i) if kind == "imm" else i[I_DISP]
    v2 = pelib.simm(j) if kind == "imm" else (j[I_DISP] if j[I_MEMKIND] == 2 else None)
    return v1 == v2 or (i[I_ADDR], kind) in sites
un = collections.defaultdict(list)
for f in s1.funcs:
    for i in f[2]:
        if i[I_MNEM] in ("int3", "nop", "(bad)"): continue
        mn = i[I_MNEM]
        if i[I_IMM] is not None and not (mn.startswith("j") or mn in BR) and ("imm", pelib.simm(i)) in dom and not settled(i, "imm"):
            un[("imm", pelib.simm(i))].append(i)
        if i[I_MEMKIND] == 2 and i[I_DISP] is not None and ("disp", i[I_DISP]) in dom and s1.addr_of(i) is None and i[I_BASE] != "rsp"                 and not settled(i, "disp"):
            un[("disp", i[I_DISP])].append(i)
print("%-5s %9s %-20s aligned(map/total)  unaligned  by-mnemonic(unaligned: mnem n [aligned map/not])" % ("kind", "value", "formula"))
tot_pure = tot_mixed = 0
for (kind, v), lst in sorted(un.items(), key=lambda kv: -len(kv[1])):
    f, n, tot = dom[(kind, v)]
    pure = n == tot or (tot - n) <= max(1, tot // 30)
    if pure: tot_pure += len(lst)
    else: tot_mixed += len(lst)
    bym = collections.Counter(i[I_MNEM] for i in lst)
    desc = " ".join("%s:%d[%d/%d]" % (m, k, mstat[(m, v)]["map"], mstat[(m, v)]["not"]) for m, k in bym.most_common(6)) if kind == "imm" else ""
    print("%-5s %9d %-20s %5d/%-5d %9d  %s %s" % (kind, v, f, n, tot, len(lst), "PURE " if pure else "MIXED", desc))
print("unaligned candidate sites: pure-value %d, mixed-value %d" % (tot_pure, tot_mixed))
with open(os.path.join(pelib.WORK, "unaligned.pkl"), "wb") as fh:
    pickle.dump({"un": {k: [i[I_ADDR] for i in v] for k, v in un.items()}, "dom": dom, "mstat": {k: dict(v) for k, v in mstat.items()}}, fh)

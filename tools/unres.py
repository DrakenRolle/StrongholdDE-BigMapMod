"""python unres.py [func_hex ...]  - unresolved pointer-relative operands (reachable code), grouped by function and base register"""
import bisect, collections, os, pickle, sys
import pelib
from pelib import *
import reach
W = pelib.WORK
S = pickle.load(open(os.path.join(W, "sites.pkl"), "rb"))
pe = PE(S1_DLL); dis = disassemble(pe, "s1")
ins = {}; chunk = {}
starts = [f[0] for f in dis["funcs"]]
for f in dis["funcs"]:
    for i in f[2]:
        ins[i[I_ADDR]] = i
import glob
flowp = sorted(glob.glob(os.path.join(W, "flow13_s1_*.pkl")), key=os.path.getmtime)[-1]
FL = pickle.load(open(flowp, "rb"))
func_of = FL["func_of"]
R, _ = reach.reachable(pe, dis, func_of)
def entry(rva):
    k = bisect.bisect_right(starts, rva) - 1
    return func_of.get(starts[k], starts[k]), starts[k] in R
want = set(int(a, 16) for a in sys.argv[1:])
g = collections.defaultdict(list)
for rva, d, why in S["unresolved"]:
    e, ok = entry(rva)
    if not ok: continue
    g[e].append((rva, d, why))
if not want:
    for e, lst in sorted(g.items(), key=lambda x: -len(x[1])):
        regs = collections.Counter(ins[r][I_BASE] for r, d, w in lst)
        print("f%#x: %d sites, bases %s, disp range %#x..%#x" % (e, len(lst), dict(regs), min(d for r, d, w in lst), max(d for r, d, w in lst)))
else:
    for e in want:
        for rva, d, why in sorted(g.get(e, [])):
            i = ins[rva]
            print("  %#x %-7s %-50s %s" % (rva, i[I_MNEM], i[I_OPSTR], why))

if not want:
    print("\n--- groups that a growing object could explain")
    L = pickle.load(open(os.path.join(W, "layout.pkl"), "rb"))
    syms, grow = L["syms"], L["grow"]
    symset = set(syms)
    gpoints = sorted(set([min(syms[i] for i in grow)] + [syms[i + 1] for i in grow]))
    def crosses(a, b):
        lo, hi = (a, b) if a <= b else (b, a)
        k = bisect.bisect_right(gpoints, lo)
        return k < len(gpoints) and gpoints[k] <= hi
    this = collections.Counter()
    objs = set()
    for crva, (t_, val) in FL["callarg"].items():
        if val and val[0] == "OBJ":
            objs.add(val[1] + (val[2] or 0))
    for a, v in FL["leaobj"].items():
        objs.add(v)
    objs = sorted(o for o in objs if o in symset)
    for e, lst in sorted(g.items(), key=lambda x: -len(x[1])):
        byreg = collections.defaultdict(set)
        for rva, d, why in lst:
            i = ins[rva]
            if i[I_MNEM] == "lea" and not i[I_INDEX]:
                continue          # may be plain arithmetic
            byreg[i[I_BASE]].add(d)
        for reg, ds in byreg.items():
            best = []
            for O in objs:
                hit = sum(1 for d in ds if (O + d) in symset)
                cr = sum(1 for d in ds if (O + d) in symset and crosses(O, O + d))
                if cr and hit * 2 >= len(ds):
                    best.append((hit, cr, O))
            best.sort(reverse=True)
            if best:
                print("f%#x %s: %d distinct disps (%#x..%#x); candidates: %s" % (e, reg, len(ds), min(ds), max(ds),
                      ", ".join("%#x hit %d cross %d" % (O, h, c) for h, c, O in best[:4])))

"""python unres5.py: unpatched register-relative operands (and add/sub/mov immediates) in functions that use an
object with growing arrays, whose value is a moved member offset of that object (exact symbol or inside an array)."""
import bisect, collections, json, os, pickle, sys
import pelib
from pelib import *
import build_patch as bp
W = pelib.WORK
S = pickle.load(open(os.path.join(W, "sites.pkl"), "rb"))
L = pickle.load(open(os.path.join(W, "layout.pkl"), "rb"))
syms = L["syms"]
symset = set(syms)
pe = PE(S1_DLL)
dis = disassemble(pe, "s1")
t = json.load(open(os.path.join(bp.OUTDIR, "patch_table.json")))
N = 800
gp, cum, tot = bp.layout(t, N, 0x30ee000)
cut = t["cut"]


def F(a):
    if a < cut:
        return a
    k = bisect.bisect_right(gp, a)
    return 0x30ee000 + (a - cut) + (cum[k - 1] if k else 0)


far = collections.defaultdict(int)
base_at = {}
for rva, off, size, kind, A, base, cc, tag in S["sites"]:
    if kind in ("rel", "adv+", "adv-", "scl+", "scl-"):
        far[base] = max(far[base], A - base)
        base_at[rva] = base
patched = set(x[0] for x in t["addr"]) | set(x[0] for x in t["const"])
exact_only = "exact" in sys.argv
n = 0
for fn in dis["funcs"]:
    lst = fn[2]
    bases = set(base_at[i[I_ADDR]] for i in lst if i[I_ADDR] in base_at)
    bases = [b for b in bases if F(b + far[b]) - F(b) != far[b]]
    if not bases:
        continue
    for k, i in enumerate(lst):
        cand = []
        d = i[I_DISP]
        if d is not None and i[I_MEMKIND] == 2 and i[I_BASE] not in ("rsp", "rip") and d >= 0x800:
            cand.append(("disp", d, i[I_DISPOFF]))
        v = i[I_IMM]
        if v is not None and i[I_IMMSZ] == 4 and i[I_MNEM] in ("add", "sub", "mov", "lea") and abs(v) >= 0x800 and "ptr" not in i[I_OPSTR]:
            cand.append(("imm", abs(v), i[I_IMMOFF]))
        for kind, val, off in cand:
            fo = pe.off(i[I_ADDR] + off)
            if fo in patched:
                continue
            for b in bases:
                A = b + val
                if val > far[b] + 0x100 or F(A) - F(b) == val:
                    continue
                if exact_only and A not in symset:
                    continue
                n += 1
                print("%#09x %-7s %-46s %s=%#x object %#x%s" % (i[I_ADDR], i[I_MNEM], i[I_OPSTR][:46], kind, val, b, " (exact symbol)" if A in symset else ""))
print("candidates:", n)

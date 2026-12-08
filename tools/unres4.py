"""python unres4.py: unresolved register-relative operands whose displacement lies close to the field value of a
patched object-relative site in the same function (same array, other element/field) - missed sites."""
import bisect, collections, json, os, pickle, sys
import pelib
from pelib import *
import build_patch as bp
W = pelib.WORK
S = pickle.load(open(os.path.join(W, "sites.pkl"), "rb"))
pe = PE(S1_DLL)
dis = disassemble(pe, "s1")
t = json.load(open(os.path.join(bp.OUTDIR, "patch_table.json")))
gps = sorted(g[0] for g in t["growth"])
N = 800
gp, cum, tot = bp.layout(t, N, 0x30ee000)
cut = t["cut"]


def F(a):
    if a < cut:
        return a
    k = bisect.bisect_right(gp, a)
    return 0x30ee000 + (a - cut) + (cum[k - 1] if k else 0)


site_at = {}
for rva, off, size, kind, A, base, cc, tag in S["sites"]:
    if kind == "rel" and F(A) - F(base) != A - base:
        site_at[rva] = (A - base - cc, base, A)
patched = set(x[0] for x in t["addr"]) | set(x[0] for x in t["const"])
n = 0
for fn in dis["funcs"]:
    lst = fn[2]
    rel = [(k, site_at[i[I_ADDR]]) for k, i in enumerate(lst) if i[I_ADDR] in site_at]
    if not rel:
        continue
    for k, i in enumerate(lst):
        d = i[I_DISP]
        if d is None or i[I_MEMKIND] != 2 or abs(d) < 0x1000 or i[I_ADDR] in site_at or i[I_BASE] in ("rsp", "rip"):
            continue
        fo = pe.off(i[I_ADDR] + i[I_DISPOFF])
        if fo in patched:
            continue
        near = [(abs(k - k2), v) for k2, v in rel if abs(v[0] - d) <= 0x40 and abs(k - k2) <= 60]
        if near:
            near.sort()
            v = near[0][1]
            n += 1
            print("%#09x %-7s %-46s disp=%#x ~ site field %#x (object %#x, %d insns away)" % (
                i[I_ADDR], i[I_MNEM], i[I_OPSTR][:46], d, v[0], v[1], near[0][0]))
print("candidates:", n)

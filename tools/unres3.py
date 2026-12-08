"""python unres3.py: unresolved member offsets (displacements and immediates) that could belong to an object with
growing map arrays: object + offset is a known symbol and a growth point lies in between."""
import bisect, collections, glob, json, os, pickle, re, sys
import pelib
from pelib import *
import build_patch as bp
W = pelib.WORK
L = pickle.load(open(os.path.join(W, "layout.pkl"), "rb"))
syms, grow = L["syms"], L["grow"]
symset = set(syms)
t = json.load(open(os.path.join(bp.OUTDIR, "patch_table.json")))
gps = sorted(g[0] for g in t["growth"])
objs = {}
for fo, size, kind, A, base, cc, nip, tag in t["addr"]:
    if kind >= 2:
        objs[base] = max(objs.get(base, 0), A - base)
objs = {b: far for b, far in objs.items() if any(b < g <= b + far for g in gps)}


def crosses(a, b):
    k = bisect.bisect_right(gps, a)
    return k < len(gps) and gps[k] <= b


def cands(off):
    out = []
    for O in sorted(objs):
        A = O + off
        if off <= 0 or not crosses(O, A):
            continue
        k = bisect.bisect_right(syms, A) - 1
        exact = A in symset
        near = A - syms[k] if k >= 0 else None
        if exact or (near is not None and near <= 16 and off <= objs[O] + 0x1000):
            out.append("%#x%s" % (O, "" if exact else "(+%d)" % near))
    return out


n = 0
for path, pat in ((os.path.join(W, "unres2.txt"), r"(0x[0-9a-f]+) (\S+)\s+(.*?)\s+disp=(-?0x[0-9a-f]+) sc=(\S+)"),
                  (os.path.join(W, "immdiff.txt"), r"(0x[0-9a-f]+)\s+(\S+)\s+(.*?)\s+s1=(-?\d+) \(0x[0-9a-f]+\)\s+sc=(-?\d+)")):
    for l in open(path):
        m = re.match(pat, l)
        if not m:
            continue
        off = int(m.group(4), 0)
        if off >= 1 << 31:
            off -= 1 << 32
        c = cands(abs(off))
        if c:
            n += 1
            print("%s %-7s %-44s off=%#x sc=%s | %s" % (m.group(1), m.group(2), m.group(3)[:44], off, m.group(5), ", ".join(c)))
print("candidates:", n)

"""Step 7: S1DE data symbols (every referenced static address) and their sizes; flag map-sized ones."""
import bisect, collections, os, pickle, sys
import pelib
from ctx import Ctx
from pelib import *
c = Ctx()
s = c.s1
refs = collections.Counter(); idxrefs = collections.Counter(); reffuncs = collections.defaultdict(set)
for f in s.funcs:
    for i in f[2]:
        if i[I_MEMKIND]:
            a = s.addr_of(i)
            if a and s.dva <= a[0] <= s.dva + s.dvsz:
                refs[a[0]] += 1
                reffuncs[a[0]].add(s.entry_of(i[I_ADDR]))
                if i[I_INDEX]: idxrefs[a[0]] += 1
# pointer values that are materialised in registers (bases of later small-displacement accesses)
for rva, pv in s.flow["origin"].items():
    if pv[0] == "OBJ":
        for a in (pv[1], pv[1] + (pv[2] or 0)):
            if s.dva <= a <= s.dva + s.dvsz: refs[a] += 0
    elif pv[0] == "THIS":
        O = s.this_of(rva)
        if O is not None:
            for a in (O + pv[1], O + pv[1] + (pv[2] or 0)):
                if s.dva <= a <= s.dva + s.dvsz: refs[a] += 0
for rva in s.flow["leaobj"].values():
    if s.dva <= rva <= s.dva + s.dvsz: refs[rva] += 0
# pointers stored in data (relocations)
for r in s.pe.relocs():
    v = s.pe.u64(r) - s.pe.imagebase
    if s.dva <= v <= s.dva + s.dvsz: refs[v] += 0
keys = sorted(refs)
with open(os.path.join(pelib.WORK, "anchors.pkl"), "rb") as fh:
    A = pickle.load(fh)
mono = A["mono"]; mk = [m[0] for m in mono]
def sc_growth(a, b):
    """SC growth between the monotone anchors enclosing [a,b)."""
    i = bisect.bisect_right(mk, a) - 1; j = bisect.bisect_left(mk, b)
    if i < 0 or j >= len(mk): return None
    return (mono[j][1] - mono[i][1]) - (mono[j][0] - mono[i][0]), mono[i][0], mono[j][0]
with open(os.path.join(pelib.WORK, "callcat_s1.pkl"), "rb") as fh:
    cat = pickle.load(fh)["cat"]
rows = []
end = s.dva + s.dvsz
for k, a in enumerate(keys):
    nxt = keys[k + 1] if k + 1 < len(keys) else end
    L = nxt - a
    if L < 1500: continue
    kind = ""
    for q, name in ((80400, "T"), (160000, "S")):
        r = L % q
        if r <= 8 or q - r <= 8:
            kind = "%d%s%+d" % (round(L / q), name, L - round(L / q) * q)
            break
    if not kind and L % 1600 == 0: kind = "%dG?" % (L // 1600)
    elif not kind and L % 400 == 0: kind = "%dN?" % (L // 400)
    g = sc_growth(a, nxt)
    rows.append((a, L, kind, g, refs[a], idxrefs[a], a in cat))
print("S1 symbols >= 1500 bytes: %d, total %.1f MB" % (len(rows), sum(r[1] for r in rows) / 1e6))
tk = [r for r in rows if r[2] and r[2][-1] != "?"]
print("T/S sized: %d symbols, %.1f MB" % (len(tk), sum(r[1] for r in tk) / 1e6))
with open(os.path.join(pelib.WORK, "symbols.pkl"), "wb") as fh:
    # functions that contain map-size constants confirmed by the Crusader comparison
    K_ = pickle.load(open(os.path.join(pelib.WORK, "consts.pkl"), "rb"))
    mapfuncs = set(s.entry_of(r) for (r, kind) in K_["sites"])
    pickle.dump({"keys": keys, "rows": rows, "refs": refs, "idxrefs": idxrefs,
                 "reffuncs": {k: v for k, v in reffuncs.items()}, "mapfuncs": mapfuncs}, fh)
sel = rows if "-a" in sys.argv else [r for r in rows if not (r[2] and r[2][-1] != "?")]
print("addr       size      class        refs idx cat | SC growth over enclosing anchors")
for a, L, kind, g, n, ni, incat in sel:
    gs = "%+d [%#x..%#x]" % g if g else "n/a"
    print("%#09x %9d  %-11s %4d %4d %s | %s" % (a, L, kind, n, ni, "C" if incat else " ", gs))

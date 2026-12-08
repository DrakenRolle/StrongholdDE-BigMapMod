"""python unres6.py [json]: unpatched operands/immediates whose base register provably (linear backward scan inside
the code chunk) holds the address of an object with growing arrays, so that the member offset moves in the big layout.
With 'json' the result is written to work/missed_sites.json."""
import bisect, collections, json, os, pickle, sys
import pelib
from pelib import *
from ctx import Ctx
import build_patch as bp
W = pelib.WORK
K = pickle.load(open(os.path.join(W, "consts.pkl"), "rb"))
c = Ctx(frozenset(r for (r, kind) in K["sites"] if kind == "imm"))
s = c.s1
pe = s.pe
t = json.load(open(os.path.join(bp.OUTDIR, "patch_table.json")))
N = 800
gp, cum, tot = bp.layout(t, N, 0x30ee000)
cut, data_end = t["cut"], t["data_end"]


def F(a):
    if a < cut:
        return a
    k = bisect.bisect_right(gp, a)
    return 0x30ee000 + (a - cut) + (cum[k - 1] if k else 0)


patched = set(x[0] for x in t["addr"]) | set(x[0] for x in t["const"])
R64 = {}
for r in "abcd":
    R64["e%sx" % r] = "r%sx" % r
for r in ("si", "di", "bp", "sp"):
    R64["e" + r] = "r" + r
for k in range(8, 16):
    R64["r%dd" % k] = "r%d" % k
for r in list(R64.values()):
    R64[r] = r


def opregs(i):
    """registers of the operands in order, from the signature 'r:rax;m:...;i'"""
    out = []
    for p in i[I_SIG].split(";"):
        if p.startswith("r:"):
            out.append(R64.get(p[2:]))
        else:
            out.append(None)
    return out


def origin(lst, k, reg, this, depth=0):
    acc = 0
    j = k - 1
    while j >= 0 and depth < 6:
        i = lst[j]
        if reg in i[I_WRITES]:
            mn = i[I_MNEM]
            ops = opregs(i)
            if not ops or ops[0] != reg:
                return None
            if mn == "lea" and i[I_MEMKIND] == 1:
                return i[I_TARGET] + acc
            if mn == "lea" and i[I_MEMKIND] == 2:
                d = i[I_DISP] or 0
                for r2 in (i[I_BASE], i[I_INDEX] if i[I_SCALE] == 1 else None):
                    if not r2 or r2 not in R64:
                        continue
                    o = origin(lst, j, R64[r2], this, depth + 1)
                    if o:
                        return o + d + acc
                return None
            if mn == "mov" and len(ops) == 2 and ops[1]:
                o = origin(lst, j, ops[1], this, depth + 1)
                return o + acc if o else None
            if mn in ("add", "sub") and i[I_IMM] is not None and len(ops) >= 1 and i[I_MEMKIND] == 0:
                acc += i[I_IMM] if mn == "add" else -i[I_IMM]
                j -= 1
                continue
            if mn == "add" and len(ops) == 2 and ops[1]:
                o = origin(lst, j, ops[1], this, depth + 1)
                if o:
                    return o + acc
                j -= 1
                continue
            return None
        if i[I_MNEM] == "call" and reg in ("rax", "rcx", "rdx", "r8", "r9", "r10", "r11"):
            return None
        j -= 1
    if j < 0 and reg == "rcx" and this:
        return this + acc
    return None


out = []
for fn in s.funcs:
    lst = fn[2]
    if not lst:
        continue
    e = s.entry_of(lst[0][I_ADDR])
    th = s.this.get(e, ([], 0))[0]
    this = list(th)[0] if len(th) == 1 and lst[0][I_ADDR] == e else None
    for k, i in enumerate(lst):
        items = []
        d = i[I_DISP]
        if d is not None and i[I_MEMKIND] == 2 and i[I_BASE] in R64 and i[I_BASE] not in ("rsp",) and abs(d) >= 0x400 and i[I_DISPSZ] == 4:
            items.append(("disp", d, i[I_DISPOFF], [R64[i[I_BASE]]] + ([R64[i[I_INDEX]]] if i[I_INDEX] in R64 and i[I_SCALE] == 1 else [])))
        v = i[I_IMM]
        if v is not None and i[I_IMMSZ] == 4 and i[I_MNEM] in ("add", "sub") and i[I_MEMKIND] == 0 and abs(v) >= 0x400:
            ops = opregs(i)
            if ops and ops[0] and ops[0] != "rsp":
                items.append(("imm", v if i[I_MNEM] == "add" else -v, i[I_IMMOFF], [ops[0]]))
        for kind, val, off, regs in items:
            fo = pe.off(i[I_ADDR] + off)
            if fo in patched:
                continue
            for reg in regs:
                o = origin(lst, k, reg, this)
                if o is None:
                    continue
                A = o + val
                if o == 0:
                    if cut <= A < data_end:
                        out.append((i[I_ADDR], kind, off, A, 0, "image relative"))
                    break
                if o < cut:
                    break
                if F(A) - F(o) != A - o:
                    out.append((i[I_ADDR], kind, off, A, o, "object relative"))
                break
for rva, kind, off, A, o, why in out:
    i = s.ins[rva]
    print("%#09x %-7s %-46s %s -> A=%#x base=%#x (%s)" % (rva, i[I_MNEM], i[I_OPSTR][:46], kind, A, o, why))
print("missed sites found:", len(out))
if "json" in sys.argv:
    json.dump([[rva, kind, off, A, o] for rva, kind, off, A, o, why in out], open(os.path.join(W, "missed_sites.json"), "w"))

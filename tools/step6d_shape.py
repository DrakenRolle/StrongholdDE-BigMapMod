"""Step 6d: decide unaligned constant candidates by comparing each function with its Crusader counterpart.

For a candidate instruction (say  add rdx, 0xc8  in function F) all instructions of the same shape
(add rdx, <imm>) are listed in F and in the Crusader function that F corresponds to (step 2b), in code
order. If both lists have the same length the candidate is decided by position: Crusader has the
800-value there (map constant) or the same value (not a map constant). Otherwise the counts decide:

  * Crusader never has the S1 value in this shape but has the 800-value at least as often  -> map constant
  * Crusader has the S1 value at least as often and no additional 800-values                -> not one

The comparison is tried with exact operands first and then with register names blanked (the two
compilers allocate registers differently, e.g.  add rdx, 0xc8  <->  add edx, 0x190).
Output work/shape.pkl: {(rva, kind): True | False}
"""
import collections
import os
import pickle
import re

import pelib
from ctx import Ctx, SKIP
from pelib import *
import build_patch as bp

c = Ctx()
s1, sc = c.s1, c.sc
with open(os.path.join(pelib.WORK, "unaligned.pkl"), "rb") as f:
    U = pickle.load(f)
with open(os.path.join(pelib.WORK, "pairs_fn.pkl"), "rb") as f:
    ENTRY = pickle.load(f)["entry"]
dom = U["dom"]
REG = re.compile(r"\b(r[a-z0-9]+|e[a-z]{2}|[a-ds][xilh]l?|[sb]pl?|[sd]il?)\b")


def groups(side):
    g = collections.defaultdict(list)
    for k, f in enumerate(side.funcs):
        g[side.func_of.get(f[0], f[0])].append(k)
    return g


G1, G2 = groups(s1), groups(sc)


def shape(i, kind):
    """(mnemonic, operands with the constant blanked) - registers stay."""
    ops = i[I_OPSTR]
    if kind == "imm":
        head, _, tail = ops.rpartition(",")
        return (i[I_MNEM], "imm", head.strip())
    return (i[I_MNEM], "disp", re.sub(r"[+-] (0x[0-9a-f]+|\d+)\]", "+ #]", ops))


def loose(sh):
    return (sh[0], sh[1], REG.sub("R", sh[2]))


def value(i, kind):
    return pelib.simm(i) if kind == "imm" else (i[I_DISP] if i[I_MEMKIND] == 2 else None)


_seq = {}


def seqs(side, tag, e, ks, kind):
    """{shape: [(rva, value)]} and the same for loose shapes, for one function."""
    key = (tag, e, kind)
    r = _seq.get(key)
    if r is None:
        ex = collections.defaultdict(list)
        lo = collections.defaultdict(list)
        for k in sorted(ks):
            for i in side.funcs[k][2]:
                if i[I_MNEM] in SKIP:
                    continue
                v = value(i, kind)
                if v is None:
                    continue
                sh = shape(i, kind)
                ex[sh].append((i[I_ADDR], v))
                lo[loose(sh)].append((i[I_ADDR], v))
        r = _seq[key] = (ex, lo)
    return r


def decide(rva, kind, v, v2):
    e1 = s1.entry_of(rva)
    e2 = ENTRY.get(e1)
    if e2 is None:
        return None, "function without Crusader counterpart"
    A = seqs(s1, "s1", e1, G1[e1], kind)
    B = seqs(sc, "sc", e2, G2[e2], kind)
    sh0 = shape(s1.ins[rva], kind)
    for lo in (0, 1):
        sh = loose(sh0) if lo else sh0
        qa, qb = A[lo].get(sh, ()), B[lo].get(sh, ())
        tag = " (registers blanked)" if lo else ""
        if qa and len(qa) == len(qb):
            w = qb[[r for r, _ in qa].index(rva)][1]
            same = sum(1 for x, y in zip(qa, qb) if x[1] == y[1])
            if w == v2:
                return True, "by position" + tag
            if w == v and same * 2 >= len(qa):
                return False, "by position" + tag
        n1 = sum(1 for _, x in qa if x == v)
        m1 = sum(1 for _, x in qa if x == v2)
        n2 = sum(1 for _, x in qb if x == v)
        m2 = sum(1 for _, x in qb if x == v2)
        if n1 and n2 == 0 and m2 >= n1 + m1:
            return True, "by count" + tag
        if n1 and m2 == m1 and n2 >= n1:
            return False, "by count" + tag
    return None, "undecided"


res = {}
stat = collections.Counter()
for (kind, v), rvas in U["un"].items():
    f = dom[(kind, v)][0]
    v2 = bp.const_value(f, 800)
    if v2 == v:
        continue
    for rva in rvas:
        d, why = decide(rva, kind, v, v2)
        stat[why] += 1
        if d is not None:
            res[(rva, kind)] = d
print("unaligned candidates decided against the Crusader function:", dict(stat))
print("   map constants: %d, not map constants: %d" % (sum(1 for x in res.values() if x), sum(1 for x in res.values() if not x)))
with open(os.path.join(pelib.WORK, "shape.pkl"), "wb") as f:
    pickle.dump(res, f)
if __name__ == "__main__":
    import sys
    if "-v" in sys.argv:
        for (rva, kind), d in sorted(res.items()):
            if d:
                i = s1.ins[rva]
                print("   MAP %#x %s %s" % (rva, i[I_MNEM], i[I_OPSTR]))

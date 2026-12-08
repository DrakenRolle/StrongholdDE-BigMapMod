"""Step 2b: function-level matching and alignment (after step 2 and flow.py).

Step 2 matches code chunk by chunk. Where the two compilers split a function into different chunks
(an extra early-out, a merged tail, hot/cold splitting), chunks stay unmatched although the function
exists in both games. Here whole functions (all chunks of one entry) are compared instead:

  * a function with some matched chunks belongs to the Crusader function most of them point to;
  * a function without any matched chunk is searched between its matched neighbours in link order.

The concatenated functions are aligned and the pairs that step 2 did not already have are stored.
Output: work/pairs_fn.pkl  {"pairs": [(rva1, rva2)], "entry": {s1_entry: sc_entry}}
"""
import collections
import difflib
import os
import pickle

import pelib
from ctx import Ctx, SKIP, _tok_exact, _tok_loose
from pelib import *

MIN_UNPAIRED = 3       # unpaired instructions that make a function worth a second look
WINDOW = 400           # chunks between the matched neighbours in Crusader
MIN_RATIO = 0.6

c = Ctx()
s1, sc = c.s1, c.sc
base = c.pairs(extra=False)
paired1 = set(r1 for r1, _ in base)
paired2 = set(r2 for _, r2 in base)
rmatch = {v[0]: k for k, v in c.match.items()}


def groups(side):
    g = collections.defaultdict(list)
    ent = {}
    for k, f in enumerate(side.funcs):
        e = side.func_of.get(f[0], f[0])
        g[e].append(k)
        ent[k] = e
    return g, ent


G1, E1 = groups(s1)
G2, E2 = groups(sc)
start1 = {f[0]: k for k, f in enumerate(s1.funcs)}
start2 = {f[0]: k for k, f in enumerate(sc.funcs)}


def body(side, ks):
    return [i for k in sorted(ks) for i in side.funcs[k][2] if i[I_MNEM] not in SKIP]


def mnem(ins):
    return [i[I_MNEM] for i in ins]


def align(a_ins, b_ins):
    """Like ctx._align, but a pair needs a neighbour: single matching instructions are not trusted."""
    a = [_tok_exact(i) for i in a_ins]
    b = [_tok_exact(i) for i in b_ins]
    out = []
    sm = difflib.SequenceMatcher(None, a, b, autojunk=False)
    for tag, i1, i2, j1, j2 in sm.get_opcodes():
        if tag == "equal":
            if i2 - i1 >= 2:
                out.extend(zip(a_ins[i1:i2], b_ins[j1:j2]))
        elif tag == "replace":
            la = [_tok_loose(i) for i in a_ins[i1:i2]]
            lb = [_tok_loose(i) for i in b_ins[j1:j2]]
            if la == lb:
                out.extend(zip(a_ins[i1:i2], b_ins[j1:j2]))
            elif len(la) * len(lb) < 4000000:
                sm2 = difflib.SequenceMatcher(None, la, lb, autojunk=False)
                for x, y, n in sm2.get_matching_blocks():
                    if n >= 3:
                        out.extend(zip(a_ins[i1 + x:i1 + x + n], b_ins[j1 + y:j1 + y + n]))
    return out


entry = {}
how = collections.Counter()
todo = []
for e1, ks in G1.items():
    ins1 = body(s1, ks)
    unp = sum(1 for i in ins1 if i[I_ADDR] not in paired1)
    if unp < MIN_UNPAIRED:
        continue
    votes = collections.Counter()
    for k in ks:
        m = c.match.get(k)
        if m:
            votes[E2[m[0]]] += len(s1.funcs[k][2])
    e2 = None
    if votes:
        (best, w), = votes.most_common(1)
        if w * 10 >= sum(votes.values()) * 6:
            e2 = best
            how["by matched chunks"] += 1
        else:
            how["chunks point to several functions"] += 1
            continue
    else:
        k0 = start1.get(e1, min(ks))
        a = k0 - 1
        while a >= 0 and a not in c.match:
            a -= 1
        b = k0 + 1
        while b < len(s1.funcs) and (b not in c.match or E1[b] == e1):
            b += 1
        if a < 0 or b >= len(s1.funcs):
            how["no matched neighbours"] += 1
            continue
        lo, hi = c.match[a][0], c.match[b][0]
        if not (0 < hi - lo <= WINDOW):
            how["neighbours out of order"] += 1
            continue
        cands = set()
        for k in range(lo, hi + 1):
            e = E2[k]
            if all(x not in rmatch for x in G2[e]):
                cands.add(e)
        ma = mnem(ins1)
        scored = []
        for e in cands:
            mb = mnem(body(sc, G2[e]))
            if not mb or min(len(ma), len(mb)) * 2 < max(len(ma), len(mb)):
                continue
            sm = difflib.SequenceMatcher(None, ma, mb, autojunk=False)
            if sm.quick_ratio() < MIN_RATIO:
                continue
            scored.append((sm.ratio(), e))
        scored.sort(reverse=True)
        if not scored or scored[0][0] < MIN_RATIO or (len(scored) > 1 and scored[0][0] - scored[1][0] < 0.08):
            how["no clear candidate"] += 1
            continue
        e2 = scored[0][1]
        how["by position and similarity"] += 1
    entry[e1] = e2
    todo.append((e1, e2, ins1))

extra = []
seen2 = set()
for e1, e2, ins1 in todo:
    ins2 = body(sc, G2[e2])
    for x, y in align(ins1, ins2):
        if x[I_ADDR] in paired1 or y[I_ADDR] in paired2 or y[I_ADDR] in seen2:
            continue
        paired1.add(x[I_ADDR])
        seen2.add(y[I_ADDR])
        extra.append((x[I_ADDR], y[I_ADDR]))

# entries of fully matched functions too (for step 6d)
for e1, ks in G1.items():
    if e1 in entry:
        continue
    votes = collections.Counter()
    for k in ks:
        m = c.match.get(k)
        if m:
            votes[E2[m[0]]] += len(s1.funcs[k][2])
    if votes:
        entry[e1] = votes.most_common(1)[0][0]

with open(os.path.join(pelib.WORK, "pairs_fn.pkl"), "wb") as f:
    pickle.dump({"pairs": extra, "entry": entry}, f, protocol=pickle.HIGHEST_PROTOCOL)
print("function-level matching:", dict(how))
print("function-level alignment: %d additional instruction pairs (chunk level: %d), %d functions with a Crusader counterpart" % (
    len(extra), len(base), len(entry)))

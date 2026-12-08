"""Step 4: static-address anchors S1DE <-> Crusader DE and growth of the intervals between them."""
import collections
import os
import pickle
import sys

import pelib
from ctx import Ctx
from pelib import *

c = Ctx()
s1, sc = c.s1, c.sc
print("this-resolution S1DE: %d functions, %d singleton" % (len(s1.this), sum(1 for v in s1.this.values() if len(v[0]) == 1)))
print("this-resolution SCDE: %d functions, %d singleton" % (len(sc.this), sum(1 for v in sc.this.values() if len(v[0]) == 1)))

pair_addr = collections.defaultdict(collections.Counter)   # A1 -> Counter(A2)
unres1 = 0
res_how = collections.Counter()
for r1, r2 in c.pairs():
    a = s1.ins[r1]
    b = sc.ins[r2]
    if not a[I_MEMKIND] or not b[I_MEMKIND]:
        continue
    x = s1.addr_of(a)
    y = sc.addr_of(b)
    if x and y:
        if s1.dva <= x[0] < s1.dva + s1.dvsz:
            pair_addr[x[0]][y[0]] += 1
            res_how[x[1], y[1]] += 1
    elif a[I_DISPSZ] == 4 and a[I_DISP] is not None and abs(a[I_DISP]) >= 0x1000 and a[I_BASE] != "rsp":
        unres1 += 1
print("anchor candidates (distinct S1 .data addresses): %d ; resolution kinds: %s" % (len(pair_addr), dict(res_how.most_common(8))))
print("aligned large-displacement operands not resolved to a static address on both sides:", unres1)

# functional consistency
anch = {}
amb = 0
for a1, cnt in pair_addr.items():
    (b1, n1), = cnt.most_common(1)
    tot = sum(cnt.values())
    if n1 / tot < 0.8:
        amb += 1
        continue
    if not (sc.dva <= b1 < sc.dva + sc.dvsz):
        continue
    anch[a1] = (b1, n1, tot)
print("consistent anchors: %d, ambiguous dropped: %d" % (len(anch), amb))

xs = sorted(anch)
# longest increasing subsequence on partner addresses to drop reordered outliers
import bisect
seq = [anch[a][0] for a in xs]
tails = []
tails_idx = []
prev = [-1] * len(seq)
for k, v in enumerate(seq):
    j = bisect.bisect_left(tails, v)
    if j == len(tails):
        tails.append(v)
        tails_idx.append(k)
    else:
        tails[j] = v
        tails_idx[j] = k
    prev[k] = tails_idx[j - 1] if j > 0 else -1
lis = []
k = tails_idx[-1]
while k >= 0:
    lis.append(k)
    k = prev[k]
lis.reverse()
print("order-preserving anchors (LIS): %d of %d" % (len(lis), len(xs)))
mono = [(xs[k], seq[k]) for k in lis]
with open(os.path.join(pelib.WORK, "anchors.pkl"), "wb") as f:
    pickle.dump({"anch": anch, "mono": mono}, f)

TOL = 64


def fit(L1, L2):
    """Return (kind, alpha, beta, g, gamma): S1 interval length as polynomial alpha*T(N)+beta*N+g*(N/10)^2+gamma."""
    if L1 == L2:
        return ("same", 0, 0, 0, L1)
    D = L2 - L1
    # sector grid (N/10)^2
    if D % 4800 == 0:
        g = D // 4800
        gam = L1 - g * 1600
        if g > 0 and abs(gam) <= TOL:
            return ("G", 0, 0, g, gam)
    if D % 400 == 0:
        al = int(round(D / 240400.0))
        for a_ in (al, al - 1, al + 1):
            be = (D - a_ * 240400) // 400
            gam = L1 - a_ * 80400 - be * 400
            if abs(gam) <= TOL and a_ >= 0 and abs(be) <= 16 * max(1, a_) + 64:
                return ("T" if a_ else "N", a_, be, 0, gam)
    return ("other", 0, 0, 0, L1)


hist = collections.Counter()
rows = []
for (a1, b1), (a2, b2) in zip(mono, mono[1:]):
    L1, L2 = a2 - a1, b2 - b1
    k = fit(L1, L2)
    hist[k[0]] += 1
    rows.append((a1, L1, b1, L2, k))
print("interval classes:", dict(hist))
print("S1 span covered by anchors: %#x..%#x" % (mono[0][0], mono[-1][0]))
for kind in ("T", "N", "G", "other"):
    sel = [r for r in rows if r[4][0] == kind]
    print("%-6s %4d intervals, S1 bytes %10d, SC bytes %10d" % (kind, len(sel), sum(r[1] for r in sel), sum(r[3] for r in sel)))
oth = [r for r in rows if r[4][0] == "other"]
print("'other' with SC larger and L1>=400: %d ; SC smaller: %d ; L1<400: %d" % (
    sum(1 for r in oth if r[3] > r[1] and r[1] >= 400), sum(1 for r in oth if r[3] < r[1]), sum(1 for r in oth if r[1] < 400)))
with open(os.path.join(pelib.WORK, "intervals.pkl"), "wb") as f:
    pickle.dump(rows, f)
if "-v" in sys.argv:
    for r in rows:
        if r[4][0] != "same":
            print("   s1 %#09x len %9d | sc %#09x len %9d | %s a=%d b=%d g=%d c=%d" % (r[0], r[1], r[2], r[3], r[4][0], r[4][1], r[4][2], r[4][3], r[4][4]))
else:
    print("largest 'other' intervals:")
    for r in sorted(oth, key=lambda r: -r[1])[:40]:
        print("   s1 %#09x len %9d | sc %#09x len %9d | diff %d" % (r[0], r[1], r[2], r[3], r[3] - r[1]))

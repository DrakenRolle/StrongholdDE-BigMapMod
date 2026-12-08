"""Step 8: new static-data layout for StrongholdDE.dll.

Every referenced static address is a symbol. For each interval between consecutive symbols a growth
polynomial is derived:   growth(N) = a*(T(N)-T(400)) + b*(N/2-200) + g*((N/10)^2-1600)
Evidence: Crusader partner addresses (anchors) and the S1DE interval length itself.
Output: work/layout.pkl  {syms: [rva...], grow: {index: (a,b,g)}, flags: [...]}
"""
import bisect
import collections
import os
import pickle
import sys

import pelib
from pelib import *

W = pelib.WORK
with open(os.path.join(W, "symbols.pkl"), "rb") as f:
    S = pickle.load(f)
with open(os.path.join(W, "anchors.pkl"), "rb") as f:
    A = pickle.load(f)
keys = S["keys"]
mono = dict(A["mono"])
s1 = PE(S1_DLL)
_, dva, dvsz, _, drsz, _ = s1.sec[".data"]
end = dva + dvsz
if keys[-1] != end:
    keys.append(end)
T4, DT, DN, DG = 80400, 240400, 200, 4800


def t_like(l):
    """(alpha, gamma) if l looks like alpha*T(400) plus a small tail."""
    a = (l + 8) // T4
    if a >= 1:
        gam = l - a * T4
        if -8 <= gam <= 4096:
            return a, gam
    return None


grow = {}
flags = []
trusted = [k for k in keys if k in mono]
kidx = {k: i for i, k in enumerate(keys)}
stats = collections.Counter()
BSS = dva + drsz


def enclosing_D(i):
    a_, b_ = keys[i], keys[i + 1]
    lo = bisect.bisect_right(trusted, a_) - 1
    hi = bisect.bisect_left(trusted, b_)
    if lo < 0 or hi >= len(trusted):
        return None
    return (mono[trusted[hi]] - mono[trusted[lo]]) - (trusted[hi] - trusted[lo])


def s_like(l):
    k = (l + 8) // 160000
    if k >= 1 and -8 <= l - k * 160000 <= 64:
        return k
    return None


# pass 1: S1-centric - tile sized (T) and coordinate sized (N^2) symbols
for i in range(len(keys) - 1):
    a_ = keys[i]
    if a_ < BSS:
        continue
    l = keys[i + 1] - a_
    k = s_like(l)
    if k:
        D = enclosing_D(i)
        if D is not None and D < k * 480000:
            flags.append(("S-noSC", a_, l, D))       # 160000-multiple by coincidence (object arrays)
        else:
            grow[i] = (2 * k, -4 * k, 0)
            stats["S"] += 1
            continue
    t = t_like(l)
    if t:
        al, gam = t
        be = 2 * (-(-gam // 400)) if gam >= 200 else 0     # generous tail growth, kept a multiple of 400 bytes per N-step
        grow[i] = (al, be, 0)
        stats["T"] += 1
        D = enclosing_D(i)
        if D is not None and D <= 0:
            flags.append(("T-noSC", a_, l, D))
limit_like = {}
accepted_inner = set()
reffuncs = S.get("reffuncs", {})
mapfuncs = S.get("mapfuncs", set())


NEAR = 64


def map_code_uses(i_lo, i_hi, near=True):
    """True if a function that contains confirmed map-size constants references a symbol in keys[i_lo:i_hi]
    or one of the symbols right next to it (an array is often entered through an element a few bytes in,
    and its first element or the field behind it is what the map code names)."""
    lo, hi = i_lo, i_hi
    while near and lo > 0 and keys[i_lo] - keys[lo - 1] <= NEAR:
        lo -= 1
    while near and hi < len(keys) - 1 and keys[hi] - keys[i_hi] < NEAR:
        hi += 1
    for i in range(lo, hi):
        if reffuncs.get(keys[i], set()) & mapfuncs:
            return True
    return False


rejected = []


# pass 2: small linear / sector arrays, only with exact Crusader confirmation on both ends
for A1, A2 in zip(trusted, trusted[1:]):
    i1, i2 = kidx[A1], kidx[A2]
    if i2 != i1 + 1 or i1 in grow or A1 < BSS:
        continue
    l = A2 - A1
    D = (mono[A2] - mono[A1]) - l
    if D <= 0:
        continue
    done = False
    if D % DN == 0:
        # general quadratic fit: l = al*T(400) + be*200 + gam, Crusader growth = al*240400 + be*200
        al = int(round(D / float(DT)))
        for a_ in (al, al - 1, al + 1):
            if a_ < 1:
                continue
            be = (D - a_ * DT) // DN
            gam = l - a_ * T4 - be * DN
            if abs(be) <= 8 * a_ + 8 and -64 <= gam <= 64 and be % 2 == 0:
                grow[i1] = (a_, be, 0)
                stats["Q"] += 1
                done = True
                break
    if done:
        continue
    # a growth that is a round number of thousands may just as well be an object limit that Crusader doubled:
    # then the symbol itself has to be used by map code, not only a neighbour
    if not map_code_uses(i1, i1 + 1, near=D % 1000 != 0):
        # doubled in Crusader, but no map code touches it (e.g. file tables that went from 100 to 200 entries)
        stats["doubled-but-not-map"] += 1
        rejected.append((A1, l, D))
        continue
    if D % DG == 0 and abs(l - (D // DG) * 1600) <= 128:
        grow[i1] = (0, 0, D // DG)
        stats["G"] += 1
    elif D % DN == 0 and abs(l - D) <= 128:
        if D % 1000 == 0 and D % 6400 != 0:
            limit_like[i1] = (0, D // DN, 0)
            continue
        grow[i1] = (0, D // DN, 0)
        stats["N"] += 1
# limit-like linear intervals: accept only as inner part of a geometric array (neighbour is a T/Q/S interval)
changed_ = True
while changed_:
    changed_ = False
    for i in sorted(limit_like):
        if i in grow:
            continue
        for j in (i + 1, i - 1):
            if j in grow and (grow[j][0] >= 1 or j in accepted_inner):
                grow[i] = limit_like[i]
                accepted_inner.add(i)
                stats["N-inner"] += 1
                changed_ = True
                break
stats["limit-skipped"] = sum(1 for i in limit_like if i not in grow)
# pass 3: spans of several symbols between two trusted anchors that grew as one geometric array
spans = []
for A1, A2 in zip(trusted, trusted[1:]):
    i1, i2 = kidx[A1], kidx[A2]
    if i2 <= i1 + 1 or A1 < BSS or any(i in grow for i in range(i1, i2)):
        continue
    l = A2 - A1
    D = (mono[A2] - mono[A1]) - l
    if D <= 0 or D % DN:
        continue
    f_ = None
    if D % DG == 0 and abs(l - (D // DG) * 1600) <= 128:
        f_ = (0, 0, D // DG)
    elif abs(l - D) <= 128:
        f_ = (0, D // DN, 0)
    else:
        al = int(round(D / float(DT)))
        for a_ in (al, al - 1, al + 1):
            if a_ < 1:
                continue
            be = (D - a_ * DT) // DN
            gam = l - a_ * T4 - be * DN
            if abs(be) <= 8 * a_ + 8 and -64 <= gam <= 128 and be % 2 == 0:
                f_ = (a_, be, 0)
                break
    if f_ and f_[0] == 0 and not map_code_uses(i1, i2):
        stats["doubled-but-not-map"] += 1
        rejected.append((A1, l, D))
        f_ = None
    if f_:
        grow[i2 - 1] = f_
        stats["span"] += 1
        spans.append((A1, l, D, f_, [keys[i] - A1 for i in range(i1 + 1, i2)]))
for A1, l, D, f_, inner in spans:
    print("span %#09x len %7d SC+%d -> %s ; inner symbol offsets: %s" % (A1, l, D, f_, inner[:14]))
# residual: symbols that are large, not classified, and where Crusader grew
for i in range(len(keys) - 1):
    a_ = keys[i]
    l = keys[i + 1] - a_
    if a_ < BSS or i in grow or l < 1500:
        continue
    lo_ = bisect.bisect_right(trusted, a_) - 1
    hi_ = bisect.bisect_left(trusted, keys[i + 1])
    if 0 <= lo_ and hi_ < len(trusted) and any(k in grow for k in range(kidx[trusted[lo_]], kidx[trusted[hi_]])):
        continue          # the enclosing anchor interval is already explained
    D = enclosing_D(i)
    if D is None or D > 0:
        flags.append(("resid", a_, l, D))

tot = {}
for N in (800, 1000, 1200):
    TN = N * (N // 2 + 1)
    tot[N] = sum(a * (TN - T4) + b * (N // 2 - 200) + g * ((N // 10) ** 2 - 1600) for a, b, g in grow.values())
print("symbols: %d, trusted anchors: %d" % (len(keys), len(trusted)))
print("interval stats:", dict(stats))
print("growing intervals: %d ; total growth: %s" % (len(grow), {n: "%.1f MB" % (v / 1e6) for n, v in tot.items()}))
print("tile-array bytes in S1 (sum alpha*80400): %.2f MB" % (sum(a for a, b, g in grow.values() if b >= 0) * T4 / 1e6))
print("first growing symbol: %#x, last: %#x" % (keys[min(grow)], keys[max(grow)]))
res = [f_ for f_ in flags if f_[0] == "resid"]
print("flags: %d T-like without Crusader growth, %d residual large symbols (%.1f MB)" % (
    sum(1 for f_ in flags if f_[0] == "T-noSC"), len(res), sum(f_[2] for f_ in res) / 1e6))
with open(os.path.join(W, "layout.pkl"), "wb") as f:
    pickle.dump({"syms": keys, "grow": grow, "flags": flags}, f)
if "-j" in sys.argv:
    for A1, l, D in rejected:
        print("not-map %#09x len %7d SC+%d" % (A1, l, D))
if "-f" in sys.argv:
    for fl in sorted(flags, key=lambda x: -x[2]):
        print("%-7s %#09x len %8d  SC growth of enclosing interval %s   (len = %d*T%+d)" % (fl[0], fl[1], fl[2], fl[3], fl[2] // T4, fl[2] % T4))
if "-g" in sys.argv:
    for i in sorted(grow):
        print("grow  %#09x len %8d  a=%d b=%d g=%d" % (keys[i], keys[i + 1] - keys[i], grow[i][0], grow[i][1], grow[i][2]))

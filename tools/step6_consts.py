"""Step 6: map-size dependent constants (immediates and non-address displacements).

For every aligned instruction pair the S1DE value v1 and the Crusader value v2 are fitted to
    v(N) = a*T(N) + b*(N/2) + g*(N/10)^2 + m*(N/10) + c        with T(N) = N*(N/2+1)
The fit is only accepted when it is tight (small c) - everything else is a game difference.
Output: work/consts.pkl
"""
import collections
import os
import pickle
import sys

import pelib
from ctx import Ctx
from pelib import *

c = Ctx()
s1, sc = c.s1, c.sc
BR = ("call", "loop", "loope", "loopne", "jrcxz", "jecxz")
GEO_B = {1, 2, 4, 8, 16, 3, 6, 12}      # multiples of N/2 that are plausible strides / dimensions


def fit(v1, v2):
    """Return formula tuple (a, b, g, m, c) or None."""
    if v1 == v2:
        return None
    sgn = 1
    if v1 < 0 and v2 < 0:
        v1, v2, sgn = -v1, -v2, -1
    if v1 <= 0 or v2 <= 0:
        return None
    D = v2 - v1
    # T family
    a = int(round(D / 240400.0))
    if a >= 1:
        rem = D - a * 240400
        if rem % 200 == 0:
            b = rem // 200
            cc = v1 - a * 80400 - b * 200
            if abs(cc) <= 4 and abs(b) <= 8 * a:
                return (sgn * a, sgn * b, 0, 0, sgn * cc)
            if b == 0 and abs(cc) <= 512:
                # exact multiple of the tile-count difference: tile-array offset plus a small constant
                return (sgn * a, 0, 0, 0, sgn * cc)
    # sector grid
    if D % 4800 == 0:
        g = D // 4800
        cc = v1 - g * 1600
        if g >= 1 and abs(cc) <= 2:
            return (0, 0, sgn * g, 0, sgn * cc)
    if D % 40 == 0 and D // 40 in (1, 2):
        m = D // 40
        cc = v1 - m * 40
        if abs(cc) <= 2:
            return (0, 0, 0, sgn * m, sgn * cc)
    # linear
    if D % 200 == 0:
        b = D // 200
        cc = v1 - b * 200
        if b >= 1 and abs(cc) <= 4:
            return (0, sgn * b, 0, 0, sgn * cc)
    return None


def ev(f, N):
    a, b, g, m, cc = f
    return a * (N * (N // 2 + 1)) + b * (N // 2) + g * (N // 10) ** 2 + m * (N // 10) + cc


sites = {}          # (rva1, 'imm'|'disp') -> formula
value_stats = collections.defaultdict(collections.Counter)   # (kind, v1) -> Counter(formula or 'same' or 'junk')
for r1, r2 in c.pairs():
    a = s1.ins[r1]
    b = sc.ins[r2]
    mn = a[I_MNEM]
    if a[I_IMM] is not None and b[I_IMM] is not None and not (mn.startswith("j") or mn in BR):
        va, vb = pelib.simm(a), pelib.simm(b)
        f = fit(va, vb)
        if f:
            assert ev(f, 400) == va and ev(f, 800) == vb
            sites[(r1, "imm")] = f
        value_stats[("imm", va)][f if f else ("same" if va == vb else "junk")] += 1
    if a[I_MEMKIND] == 2 and b[I_MEMKIND] == 2 and a[I_DISP] is not None and b[I_DISP] is not None:
        if s1.addr_of(a) is None and sc.addr_of(b) is None and a[I_BASE] != "rsp":
            f = fit(a[I_DISP], b[I_DISP])
            if f:
                sites[(r1, "disp")] = f
            value_stats[("disp", a[I_DISP])][f if f else ("same" if a[I_DISP] == b[I_DISP] else "junk")] += 1

forms = collections.Counter()
for k, f in sites.items():
    forms[(k[1], f)] += 1
print("aligned map-constant sites: %d (%d imm, %d disp)" % (len(sites), sum(1 for k in sites if k[1] == "imm"), sum(1 for k in sites if k[1] == "disp")))
print("%-5s %-22s %10s %10s %6s   %s" % ("kind", "formula(a,b,g,m,c)", "v(400)", "v(800)", "sites", "note"))
for (kind, f), n in sorted(forms.items(), key=lambda kv: -kv[1]):
    note = ""
    if f[0] == 0 and f[2] == 0 and f[3] == 0 and abs(f[1]) not in GEO_B:
        note = "LIMIT? (not geometric)"
    v4 = ev(f, 400)
    st = value_stats[(kind, v4)]
    same = st.get("same", 0)
    junk = st.get("junk", 0)
    print("%-5s %-22s %10d %10d %6d   same-in-both=%d junk=%d %s" % (kind, f, v4, ev(f, 800), n, same, junk, note))

with open(os.path.join(pelib.WORK, "consts.pkl"), "wb") as fh:
    pickle.dump({"sites": sites, "value_stats": dict(value_stats)}, fh)

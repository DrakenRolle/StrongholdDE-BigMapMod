"""Step 2: match functions between StrongholdDE.dll and CrusaderDE.dll.

Output: work/match.pkl  -> dict s1_func_index -> (sc_func_index, ratio, how)
"""
import collections
import difflib
import os
import pickle
import sys
import time

import pelib
from pelib import *

s1, d1, sc, d2 = pelib.load_both()
F1 = d1["funcs"]
F2 = d2["funcs"]
X1 = pelib.FuncIndex(d1)
X2 = pelib.FuncIndex(d2)

_intern = {}


def tid(s):
    v = _intern.get(s)
    if v is None:
        v = _intern[s] = len(_intern)
    return v


def tokens(ins_list):
    ex = []
    mn = []
    for i in ins_list:
        m = i[I_MNEM]
        if m in ("int3", "nop", "(bad)"):
            continue
        sig = i[I_SIG]
        d = i[I_DISP]
        if i[I_MEMKIND] == 2 and d is not None and -0x400 < d < 0x400:
            sig += "@%d" % d
        ex.append(tid(m + " " + sig))
        mn.append(tid(m))
    return tuple(ex), tuple(mn)


T1 = [tokens(f[2]) for f in F1]
T2 = [tokens(f[2]) for f in F2]

match = {}      # i1 -> (i2, ratio, how)
rmatch = {}     # i2 -> i1


def add(i1, i2, ratio, how):
    if i1 in match or i2 in rmatch:
        return False
    match[i1] = (i2, ratio, how)
    rmatch[i2] = i1
    return True


def uniq_pass(sel, minlen, how):
    a = collections.defaultdict(list)
    b = collections.defaultdict(list)
    for i, t in enumerate(T1):
        if i not in match and len(t[sel]) >= minlen:
            a[t[sel]].append(i)
    for i, t in enumerate(T2):
        if i not in rmatch and len(t[sel]) >= minlen:
            b[t[sel]].append(i)
    n = 0
    for k, la in a.items():
        lb = b.get(k)
        if lb and len(la) == 1 and len(lb) == 1:
            n += add(la[0], lb[0], 1.0, how)
    return n


def ratio(i1, i2, sel=0):
    a = T1[i1][sel]
    b = T2[i2][sel]
    if not a or not b:
        return 0.0
    la, lb = len(a), len(b)
    if min(la, lb) / max(la, lb) < 0.5:
        return 0.0
    sm = difflib.SequenceMatcher(None, a, b, autojunk=False)
    if sm.real_quick_ratio() < 0.5 or sm.quick_ratio() < 0.5:
        return 0.0
    return sm.ratio()


def aligned(i1, i2):
    """Yield aligned instruction pairs (ins1, ins2) of two matched functions."""
    a_ins = [i for i in F1[i1][2] if i[I_MNEM] not in ("int3", "nop", "(bad)")]
    b_ins = [i for i in F2[i2][2] if i[I_MNEM] not in ("int3", "nop", "(bad)")]
    a = T1[i1][0]
    b = T2[i2][0]
    if a == b:
        return list(zip(a_ins, b_ins))
    sm = difflib.SequenceMatcher(None, a, b, autojunk=False)
    out = []
    for x, y, n in sm.get_matching_blocks():
        for k in range(n):
            out.append((a_ins[x + k], b_ins[y + k]))
    return out


t0 = time.time()
# seeds: exports by name
e1 = s1.exports()
e2 = sc.exports()
n = 0
for name, r1 in e1.items():
    if name in e2:
        i1 = X1.find(r1)
        i2 = X2.find(e2[name])
        if i1 is not None and i2 is not None and F1[i1][0] == r1 and F2[i2][0] == e2[name]:
            n += add(i1, i2, ratio(i1, i2), "export")
print("export seeds:", n)
print("unique exact hash (>=6 insns):", uniq_pass(0, 6, "exact"))
print("unique mnemonic hash (>=10 insns):", uniq_pass(1, 10, "mnem"))

done_prop = set()


def propagate():
    global done_prop
    rounds = 0
    while True:
        rounds += 1
        added = 0
        for i1 in list(match.keys()):
            if i1 in done_prop:
                continue
            done_prop.add(i1)
            i2 = match[i1][0]
            # call / code-pointer propagation
            for a, b in aligned(i1, i2):
                ta, tb = a[I_TARGET], b[I_TARGET]
                if ta is None or tb is None:
                    continue
                c1 = X1.find(ta)
                c2 = X2.find(tb)
                if c1 is None or c2 is None or c1 in match or c2 in rmatch:
                    continue
                if F1[c1][0] != ta or F2[c2][0] != tb:
                    continue
                r = ratio(c1, c2)
                small = len(T1[c1][0]) < 12
                if r >= (0.9 if small else 0.55):
                    added += add(c1, c2, r, "call")
            # neighbours in link order
            for dlt in (1, -1):
                c1, c2 = i1 + dlt, i2 + dlt
                steps = 0
                while 0 <= c1 < len(F1) and 0 <= c2 < len(F2) and c1 not in match and c2 not in rmatch and steps < 40:
                    r = ratio(c1, c2)
                    small = len(T1[c1][0]) < 12
                    if r >= (0.95 if small else 0.7):
                        added += add(c1, c2, r, "neigh")
                        c1 += dlt
                        c2 += dlt
                        steps += 1
                    else:
                        break
        print("round %d: +%d (total %d) %.0fs" % (rounds, added, len(match), time.time() - t0))
        if not added:
            break



propagate()

# ---- global similarity pass for functions that changed more (mnemonic 3-gram vectors)
import numpy as np

DIM = 16384


def gram_vec(mn):
    v = np.zeros(DIM, dtype=np.float32)
    for k in range(len(mn) - 2):
        v[((mn[k] * 1000003 + mn[k + 1]) * 1000003 + mn[k + 2]) % DIM] += 1.0
    return v


def global_pass(minlen, cos_min, ratio_min):
    u1 = [i for i in range(len(F1)) if i not in match and len(T1[i][1]) >= minlen]
    u2 = [i for i in range(len(F2)) if i not in rmatch and len(T2[i][1]) >= minlen]
    if not u1 or not u2:
        return 0
    A = np.stack([gram_vec(T1[i][1]) for i in u1])
    B = np.stack([gram_vec(T2[i][1]) for i in u2])
    df = (A > 0).sum(0) + (B > 0).sum(0)
    idf = np.log((len(u1) + len(u2) + 1.0) / (df + 1.0)).astype(np.float32)
    A = np.sqrt(A) * idf
    B = np.sqrt(B) * idf
    A /= np.linalg.norm(A, axis=1, keepdims=True) + 1e-9
    B /= np.linalg.norm(B, axis=1, keepdims=True) + 1e-9
    S = A @ B.T
    best1 = S.argmax(1)
    best2 = S.argmax(0)
    n = 0
    order = np.argsort(-S.max(1))
    for x in order:
        y = best1[x]
        c = float(S[x, y])
        if c < cos_min or best2[y] != x:
            continue
        i1, i2 = u1[x], u2[y]
        a, b = T1[i1][1], T2[i2][1]
        sm = difflib.SequenceMatcher(None, a, b, autojunk=False)
        r = sm.ratio() if len(a) * len(b) < 4_000_000 else sm.quick_ratio()
        if r >= ratio_min:
            n += add(i1, i2, r, "global")
    return n


for minlen, cmin, rmin in ((40, 0.55, 0.5), (15, 0.7, 0.6), (40, 0.4, 0.45), (8, 0.85, 0.8)):
    print("global pass minlen=%d cos>=%.2f: +%d" % (minlen, cmin, global_pass(minlen, cmin, rmin)))
    propagate()

print("unique exact hash (>=3 insns):", uniq_pass(0, 3, "exact3"))

with open(os.path.join(pelib.WORK, "match.pkl"), "wb") as f:
    pickle.dump(match, f)

# ---- report
tot_ins = sum(len(t[0]) for t in T1)
m_ins = sum(len(T1[i][0]) for i in match)
print("S1DE functions matched: %d of %d (%.1f%%), covering %.1f%% of instructions"
      % (len(match), len(F1), 100.0 * len(match) / len(F1), 100.0 * m_ins / tot_ins))
hist = collections.Counter()
for i1, (i2, r, how) in match.items():
    hist[how, "identical" if T1[i1][0] == T2[i2][0] else ("r>=.9" if r >= 0.9 else "r<.9")] += 1
for k, v in sorted(hist.items()):
    print("   %-8s %-10s %5d" % (k[0], k[1], v))

MAPC = {399, 400, 80400}
site_m = site_u = 0
for i1, f in enumerate(F1):
    c = sum(1 for i in f[2] if i[I_IMM] in MAPC)
    if i1 in match:
        site_m += c
    else:
        site_u += c
print("immediates 399/400/80400 in matched functions: %d, in unmatched: %d" % (site_m, site_u))
unm = [(len(T1[i][0]), F1[i][0]) for i in range(len(F1)) if i not in match]
unm.sort(reverse=True)
print("largest unmatched S1DE functions (insns, rva):", ["%d@%#x" % u for u in unm[:15]])
print("unmatched instruction total:", sum(u[0] for u in unm))

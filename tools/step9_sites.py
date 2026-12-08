"""Step 9: resolve every memory operand of StrongholdDE.dll to (static address, base origin).

Output work/sites.pkl:
  sites: [(insn_rva, field_off, field_size, kind, A, base, c)]
      kind 'rip'  : new disp = F(A) - next_ip
      kind 'abs'  : new disp = F(A)                     (ImageBase relative)
      kind 'rel'  : new disp = F(A) - F(base) - c       (object pointer relative)
      kind 'adv+'/'adv-': immediate of add/sub reg, imm32 that advances a pointer
  unresolved: [(insn_rva, disp, why)]   operands that could not be attributed to an object
"""
import bisect
import collections
import os
import pickle
import sys

import pelib
from ctx import Ctx
from pelib import *

W = pelib.WORK
with open(os.path.join(W, "consts.pkl"), "rb") as f:
    K = pickle.load(f)
mapconst = frozenset(r for (r, kind) in K["sites"] if kind == "imm")
c = Ctx(mapconst)
s, sc = c.s1, c.sc
with open(os.path.join(W, "layout.pkl"), "rb") as f:
    L = pickle.load(f)
with open(os.path.join(W, "anchors.pkl"), "rb") as f:
    AN = pickle.load(f)
syms = L["syms"]
symset = set(syms)
grow = L["grow"]
cut = min(syms[i] for i in grow)                  # everything from here on moves to the new section
gpoints = sorted(set([cut] + [syms[i + 1] for i in grow]))   # the cut is a discontinuity as well
gends = sorted(set(syms[i + 1] for i in grow))
anch = {a: v[0] for a, v in AN["anch"].items()}
mono = dict(AN["mono"])
mk = sorted(mono)
DEND = s.dva + s.dvsz


def crosses(a, b):
    """True if a growth point lies in (min, max] of the two addresses."""
    lo, hi = (a, b) if a <= b else (b, a)
    k = bisect.bisect_right(gpoints, lo)
    return k < len(gpoints) and gpoints[k] <= hi


def partner(a):
    """Crusader address of S1 address a if it can be derived from anchors."""
    if a in anch:
        return anch[a]
    k = bisect.bisect_right(mk, a)
    if 0 < k < len(mk):
        lo, hi = mk[k - 1], mk[k]
        if mono[lo] - lo == mono[hi] - hi:
            return a + (mono[lo] - lo)
    return None


# ---- candidate objects: every static address that is used as a singleton first argument
maxoff = collections.defaultdict(int)
for rva, (kind, v) in s.flow["memcls"].items():
    if kind in ("this", "this8"):
        t = s.this.get(s.entry_of(rva))
        if t and len(t[0]) == 1:
            O = next(iter(t[0]))
            maxoff[O] = max(maxoff[O], v)
ALLOBJ = sorted(O for O in maxoff if s.dva <= O < DEND)
BIGOBJ = [O for O in ALLOBJ if crosses(O, O + maxoff[O])]
OPART = {O: partner(O) for O in ALLOBJ}
print("static objects: %d, of which %d contain growth points" % (len(ALLOBJ), len(BIGOBJ)))

pairs = dict(c.pairs())


def sc_off(r2):
    """Offset of the Crusader operand relative to its own first argument / base register."""
    j = sc.ins[r2]
    cl2 = sc.flow["memcls"].get(r2)
    if cl2 and cl2[0] in ("this", "this8"):
        return cl2[1]
    if cl2 is None and j[I_MEMKIND] == 2:
        return j[I_DISP]
    return None


# ---- group operands by (function, base identity) for everything that is not resolved to a static address
groups = collections.defaultdict(list)       # key -> [(insn, offset relative to the group's base)]
for f in s.funcs:
    for i in f[2]:
        if i[I_MEMKIND] != 2 or i[I_DISP] is None or i[I_BASE] in ("rsp", ""):
            continue
        rva = i[I_ADDR]
        cl = s.flow["memcls"].get(rva)
        e = s.entry_of(rva)
        if cl is None:
            groups[(e, i[I_BASE])].append((i, i[I_DISP]))
        elif cl[0] in ("this", "this8") and s.this_of(rva) is None:
            groups[(e, "this")].append((i, cl[1]))
        elif cl[0] == "arg":
            groups[(e, "arg%d" % cl[1][0])].append((i, cl[1][1]))

# registers that are loaded with __ImageBase somewhere in a function (flow-insensitive): such a register is
# never taken for an object pointer, even where the flow-sensitive tracking lost it
ib_regs = collections.defaultdict(set)
for f in s.funcs:
    e = s.func_of.get(f[0])
    for i in f[2]:
        if i[I_MNEM] == "lea" and i[I_MEMKIND] == 1 and i[I_TARGET] == 0:
            ib_regs[e].add(i[I_OPSTR].split(",")[0].strip())
# static objects that a register is loaded with somewhere in a function (lea reg, [rip + object]), flow-insensitive.
# Used as a fallback where the flow-sensitive tracking lost the register (e.g. reloaded after calls in a big loop).
lea_family = collections.defaultdict(set)
for f in s.funcs:
    e = s.func_of.get(f[0])
    for i in f[2]:
        if i[I_MNEM] == "lea" and i[I_MEMKIND] == 1 and i[I_TARGET] and s.dva <= i[I_TARGET] < DEND:
            lea_family[(e, i[I_OPSTR].split(",")[0].strip())].add(i[I_TARGET])
ginf = {}
gstat = collections.Counter()
for key, lst in groups.items():
    if key[1] in ib_regs.get(key[0], ()):
        if all(0x1000 <= o <= DEND for _, o in lst if o >= 0x40):
            ginf[key] = "abs"
            gstat["abs-ibreg"] += 1
        else:
            gstat["ibreg-mixed"] += 1
        continue
    offs = sorted(set(o for _, o in lst if o >= 0x40))
    if not offs:
        continue
    is_reg = key[1] != "this" and not key[1].startswith("arg")
    if is_reg and offs[-1] < 0x2000:
        gstat["small-offsets-only"] += 1
        continue
    strong = collections.Counter()
    contra = collections.Counter()
    weak = collections.Counter()
    abs_strong = abs_contra = 0
    nbig = 0
    for i, o in lst:
        if o < 0x40:
            continue
        nbig += 1
        r2 = pairs.get(i[I_ADDR])
        o2 = sc_off(r2) if r2 is not None else None
        for O in ALLOBJ:
            if o > maxoff[O] + 0x4000:
                continue
            if (O + o) in symset:
                weak[O] += 1
            if o2 is not None and OPART[O] is not None:
                p_ = partner(O + o)
                if p_ is not None:
                    if p_ - OPART[O] == o2:
                        strong[O] += 1
                    else:
                        contra[O] += 1
        if is_reg and o2 is not None and s.dva <= o <= DEND:
            p_ = partner(o)
            if p_ is not None:
                if p_ == o2:
                    abs_strong += 1
                else:
                    abs_contra += 1
    best = sorted(((strong[O] - 3 * contra[O], strong[O], O) for O in strong), reverse=True)
    pick = None
    if best and best[0][0] >= 2 and (len(best) == 1 or best[0][0] >= 2 * max(1, best[1][0])):
        pick = best[0][2]
    all_abs = is_reg and (len(offs) >= 2 or offs[0] >= 0x10000) and all(s.dva <= o <= DEND and o in symset for o in offs)
    in_data = is_reg and all(s.dva <= o <= DEND for o in offs)
    explained = [O for O in BIGOBJ if all((O + o) in symset for o in offs)]
    if all_abs and not explained and abs_contra <= abs_strong:
        # every offset is itself a known data address and no object explains them: register holds __ImageBase
        ginf[key] = "abs"
        gstat["abs"] += 1
        continue
    if in_data and abs_strong >= 2 and abs_contra == 0 and (pick is None or abs_strong > strong[pick]):
        ginf[key] = "abs"
        gstat["abs"] += 1
        continue
    if pick is None:
        full = [O for O in ALLOBJ if weak[O] == nbig and len(offs) >= 2]
        if len(full) == 1 and not all_abs:
            pick = full[0]

    if pick is not None:
        ginf[key] = pick
        gstat["object-with-growth" if pick in BIGOBJ else "object-no-growth"] += 1
    else:
        gstat["unknown"] += 1
print("pointer groups:", dict(gstat))

sites = []
unresolved = []
stat = collections.Counter()
OBJ_LIMIT = max(maxoff.values()) + 0x10000
for f in s.funcs:
    for i in f[2]:
        if not i[I_MEMKIND] or i[I_DISP] is None:
            continue
        rva = i[I_ADDR]
        d = i[I_DISP]
        if i[I_MEMKIND] == 1:
            A = i[I_TARGET]
            if cut <= A <= DEND:
                sites.append((rva, i[I_DISPOFF], i[I_DISPSZ], "rip", A, 0, 0, "rip"))
                stat["rip"] += 1
            continue
        if i[I_BASE] == "rsp":
            continue
        cl = s.flow["memcls"].get(rva)
        e = s.entry_of(rva)
        if cl and cl[0] in ("ib", "ibidx"):
            v = cl[1]
            if cut <= v <= DEND:
                sites.append((rva, i[I_DISPOFF], i[I_DISPSZ], "abs", v, 0, 0, "abs"))
                stat["abs"] += 1
            continue
        if i[I_DISPSZ] == 4 and OBJ_LIMIT <= d <= DEND and not (cl and cl[0] in ("obj", "obj8")):
            # larger than any object: can only be an RVA (base or index register holds __ImageBase)
            if d >= cut:
                sites.append((rva, i[I_DISPOFF], 4, "abs", d, 0, 0, "abs-large"))
                stat["abs-large"] += 1
            continue
        tag = None
        _pv = s.flow["origin"].get(rva)
        pv_walk = _pv is not None and _pv[-1] is None
        if cl and cl[0] in ("obj", "obj8"):
            pv = s.flow["origin"][rva]
            base, cc = pv[1], pv[2] or 0
            tag = "obj" if pv[2] is not None else "obj-walk"
        elif cl and cl[0] in ("this", "this8"):
            pv = s.flow["origin"][rva]
            O = s.this_of(rva)
            if O is None:
                O = ginf.get((e, "this"))
                tag = "this-inferred"
            else:
                tag = "this"
            if O is None or O == "abs":
                if cl[1] >= 0x1000:
                    unresolved.append((rva, cl[1], "this"))
                continue
            base, cc = O + pv[1], pv[2] or 0
        elif cl and cl[0] == "arg":
            pv = s.flow["origin"][rva]
            O = ginf.get((e, "arg%d" % pv[1]))
            if O is None or O == "abs":
                if cl[1][1] >= 0x1000:
                    unresolved.append((rva, cl[1][1], "arg"))
                continue
            base, cc = O + pv[2], pv[3] or 0
            tag = "arg-inferred"
        elif cl is None and i[I_BASE]:
            g = ginf.get((e, i[I_BASE]))
            fam_tag = None
            if g is None and i[I_DISPSZ] == 4 and d >= 0x1000:
                # the register is loaded with static objects in this function: take the one whose field this is
                fam = [O for O in lea_family.get((e, i[I_BASE]), ()) if (O + d) in symset]
                if len(fam) == 1:
                    g = fam[0]
                    fam_tag = "ptr-family"
                elif not fam and d >= 0x10000:
                    # a displacement this large is a field of one of the few big static objects: if exactly one
                    # of them has a known field there, that is the object
                    big = [O for O in ALLOBJ if d <= maxoff[O] + 0x1000 and (O + d) in symset]
                    if len(big) == 1:
                        g = big[0]
                        fam_tag = "ptr-disp"
            if g is None:
                if d >= 0x1000 and i[I_DISPSZ] == 4:
                    unresolved.append((rva, d, "ptr"))
                continue
            if g == "abs":
                if cut <= d <= DEND and i[I_DISPSZ] == 4:
                    sites.append((rva, i[I_DISPOFF], i[I_DISPSZ], "abs", d, 0, 0, "abs-inferred:%#x:%s" % (e or 0, i[I_BASE])))
                    stat["abs-inferred"] += 1
                continue
            if d < 0:
                continue
            base, cc = g, 0
            tag = fam_tag or "ptr-inferred"
        else:
            continue
        if pv_walk and i[I_DISPSZ] != 4:
            continue        # small offset from a walking pointer: stays inside the array it walks
        A = base + cc + d
        if A not in symset:
            # target is not a known symbol: if it sits just below the end of a growing array it belongs to that end
            # (last element / element before the next object), so express it relative to the growth point
            k_ = bisect.bisect_right(gends, A)
            if k_ < len(gends) and 0 < gends[k_] - A <= 64 and not (base < gends[k_] and gends[k_] - base <= 64):
                cc += gends[k_] - A
                A = gends[k_]
                stat["end-attached"] += 1
        if crosses(base, A) or crosses(base, base + cc):
            sites.append((rva, i[I_DISPOFF], i[I_DISPSZ], "rel", A, base, cc, "rel-%s:%#x" % (tag, e or 0)))
            stat["rel-" + tag + ("8!" if i[I_DISPSZ] != 4 else "")] += 1

# ---- catch-all: displacements that can only be image-relative addresses
# No object is larger than OBJ_LIMIT, so a larger displacement inside the data section must be an RVA whose
# base register holds __ImageBase (the register tracking lost it).
OBJ_LIMIT = max(maxoff.values()) + 0x10000
have = set(x[0] for x in sites)
for f in s.funcs:
    for i in f[2]:
        rva = i[I_ADDR]
        if rva in have or i[I_MEMKIND] != 2 or i[I_DISPSZ] != 4 or i[I_BASE] == "rsp":
            continue
        d = i[I_DISP]
        if d is None or not (cut <= d <= DEND):
            continue
        cl = s.flow["memcls"].get(rva)
        if cl is not None and cl[0] not in ("arg",):
            continue
        if d >= OBJ_LIMIT or (d in symset and not any((O + d) in symset for O in BIGOBJ if maxoff[O] + 0x1000 >= d)):
            sites.append((rva, i[I_DISPOFF], 4, "abs", d, 0, 0, "abs-large"))
            stat["abs-large"] += 1
# ---- pointer advances by a 32-bit immediate (add/sub reg, imm32)
for rva, (pv, k) in s.flow["advs"].items():
    i = s.ins[rva]
    e = s.entry_of(rva)
    if pv[0] == "OBJ":
        base, cc = pv[1], pv[2] or 0
    elif pv[0] == "THIS":
        O = s.this_of(rva)
        if O is None:
            O = ginf.get((e, "this"))
        if O is None or O == "abs":
            continue
        base, cc = O + pv[1], pv[2] or 0
    else:
        continue
    A = base + cc + k
    if crosses(base, A) or crosses(base, base + cc):
        sites.append((rva, i[I_IMMOFF], i[I_IMMSZ], "adv+" if i[I_MNEM] == "add" else "adv-", A, base, cc, "adv"))
        stat["adv"] += 1
# ---- scaled sites: an object offset hidden in an index register (see scaled.py)
#   seed:  add idx, K            use:  [obj + d + M*idx]      ->  K = (offset of the array in obj) / M
# new K = (F(ref + K*M) - F(ref)) / M  with ref = obj + d
import scaled


def ptr_of(i, breg):
    """Static address held by register breg at instruction i: ('ok', address) / ('abs', 0) / None."""
    rva = i[I_ADDR]
    e = s.entry_of(rva)
    inop = i[I_MEMKIND] == 2 and breg in (REG64.get(i[I_BASE], i[I_BASE]), REG64.get(i[I_INDEX], i[I_INDEX]))
    cl = s.flow["memcls"].get(rva) if inop else None
    if cl:
        pv = s.flow["origin"].get(rva)
        if cl[0] in ("ib", "ibidx"):
            return ("abs", 0)
        if cl[0] in ("obj", "obj8"):
            return ("ok", pv[1] + (pv[2] or 0))
        if cl[0] in ("this", "this8"):
            O = s.this_of(rva)
            if O is None:
                O = ginf.get((e, "this"))
            if O is None:
                return None
            if O == "abs":
                return ("abs", 0)
            return ("ok", O + pv[1] + (pv[2] or 0))
        if cl[0] == "arg":
            O = ginf.get((e, "arg%d" % pv[1]))
            if O is None:
                return None
            if O == "abs":
                return ("abs", 0)
            return ("ok", O + pv[2] + (pv[3] or 0))
        return None
    g = ginf.get((e, breg))
    if g is not None:
        return ("abs", 0) if g == "abs" else ("ok", g)
    return linear_value(rva, breg)


VOLATILE = ("rax", "rcx", "rdx", "r8", "r9", "r10", "r11")
by_entry = collections.defaultdict(list)
for f_ in s.funcs:
    by_entry[s.func_of.get(f_[0], f_[0])].append(f_)


def linear_value(rva, breg):
    """Value of a register that is only set once before rva (first argument or address of a static object),
    found by a straight walk through the function. Used where the operand itself is not a memory access."""
    e = s.entry_of(rva)
    if e is None:
        return None
    st = {"rcx": ("this", 0)}
    for f_ in sorted(by_entry[e]):
        for j in f_[2]:
            if j[I_ADDR] >= rva:
                v = st.get(breg)
                if v is None:
                    return None
                if v[0] == "ok":
                    return v
                O = s.this_of(rva)
                if O is None:
                    O = ginf.get((e, "this"))
                if O is None or O == "abs":
                    return None
                return ("ok", O + v[1])
            mn = j[I_MNEM]
            ops = [o.strip() for o in j[I_OPSTR].split(",")]
            if mn == "call":
                for r in VOLATILE:
                    st.pop(r, None)
                continue
            if mn == "mov" and len(ops) == 2 and ops[0] in REG64 and ops[1] in REG64 and len(ops[0]) >= 2 and REG64[ops[0]] == ops[0]:
                if REG64[ops[1]] == ops[1] and ops[1] in st:
                    st[ops[0]] = st[ops[1]]
                else:
                    st.pop(ops[0], None)
                continue
            if mn == "lea" and j[I_MEMKIND] == 1 and j[I_TARGET] is not None and ops[0] in REG64:
                if j[I_TARGET] == 0:
                    st.pop(ops[0], None)
                else:
                    st[ops[0]] = ("ok", j[I_TARGET])
                continue
            for r in j[I_WRITES]:
                st.pop(REG64.get(r, r), None)
    return None


import reach
REACH, _roots = reach.reachable(s.pe, {"funcs": s.funcs}, s.func_of)
chunk_starts = [f[0] for f in s.funcs]


def is_reachable(rva):
    k = bisect.bisect_right(chunk_starts, rva) - 1
    return k >= 0 and chunk_starts[k] in REACH


const_fields = set()
for (rva, kind), f_ in K["sites"].items():
    i = s.ins[rva]
    const_fields.add(rva + (i[I_IMMOFF] if kind == "imm" else i[I_DISPOFF]))
by_seed = collections.defaultdict(list)
for seed, off, sign, kk, M, use, breg, d, definite in scaled.find(s):
    by_seed[(seed, off, sign, kk)].append((M, use, breg, d, definite))
scl_unres = []
scl_sites = {}
for (seed, off, sign, kk), uses in sorted(by_seed.items()):
    if any(u[4] for u in uses):
        uses = [u for u in uses if u[4]]
    uses = [u[:4] for u in uses]
    res = set()
    unk = 0
    for M, use, breg, d in uses:
        r = ptr_of(s.ins[use], breg)
        if r is None:
            unk += 1
            continue
        ref = (0 if r[0] == "abs" else r[1]) + d
        res.add((ref, ref + kk * M, M))
    if len(res) > 1:
        print("   scaled seed %#x: uses disagree %s" % (seed, [(hex(a), hex(b), m) for a, b, m in res]))
        continue
    if not res:
        scl_unres.append((seed, kk, uses))
        continue
    ref, A, M = next(iter(res))
    if not (cut <= A <= DEND):
        continue
    if not crosses(ref, A):
        continue
    if (seed + off) in const_fields:
        print("   scaled seed %#x K=%#x M=%d ref %#x -> %#x is also a confirmed map constant: constant kept" % (seed, kk, M, ref, A))
        continue
    scl_sites[seed + off] = (seed, off, 4, "scl+" if sign > 0 else "scl-", A, ref, M, "scl:%#x" % (s.entry_of(seed) or 0))
if scl_sites:
    before = len(sites)
    sites = [x for x in sites if (x[0] + x[1]) not in scl_sites]
    print("scaled sites: %d (replacing %d other guesses), unresolved scaled candidates: %d" % (len(scl_sites), before - len(sites), len(scl_unres)))
    sites.extend(scl_sites.values())
    stat["scl"] = len(scl_sites)
scl_unres = [x for x in scl_unres if is_reachable(x[0])]
for seed, kk, uses in scl_unres:
    print("   unresolved scaled candidate %#x K=%#x: %s" % (seed, kk, ["%#x M=%d base %s %s" % (u, M, b, s.ins[u][I_OPSTR]) for M, u, b, d in uses]))
argx = 0
for crva, (tgt, val) in list(s.flow["callarg"].items()) + list(s.flow["tailcalls"].items()):
    if val and val[0] == "OBJ" and val[2] and crosses(val[1], val[1] + val[2]):
        argx += 1
print("address sites to patch:", dict(stat), "total", len(sites), "| pointer args with unpatched crossing offset:", argx)

# ---- risk report: unresolved operands whose displacement is large enough to reach past a growth point of some object
mincross = {}
for O in BIGOBJ:
    k = bisect.bisect_right(gpoints, O)
    mincross[O] = gpoints[k] - O
risk = collections.Counter()
riskf = collections.Counter()
dead = 0
for rva, d, why in unresolved:
    poss = [O for O in BIGOBJ if mincross[O] <= d <= maxoff[O] + 0x1000]
    if poss and not is_reachable(rva):
        dead += 1
        continue
    if poss:
        risk[d] += 1
        riskf[s.entry_of(rva)] += 1
print("unresolved operands that might cross a growth point: %d sites, %d distinct displacements, %d functions (plus %d in unreachable code)" % (
    sum(risk.values()), len(risk), len(riskf), dead))
with open(os.path.join(W, "sites.pkl"), "wb") as f:
    pickle.dump({"sites": sites, "ginf": ginf, "unresolved": unresolved, "riskf": dict(riskf),
                 "scl_unresolved": [(a, b) for a, b, _ in scl_unres]}, f)
if "-r" in sys.argv:
    print("   displacements:", [(hex(d), n) for d, n in risk.most_common(30)])
    print("   functions:", [("%#x" % (e or 0), n) for e, n in riskf.most_common(30)])

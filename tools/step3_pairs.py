"""Step 3: align instructions of matched functions and collect operand pairs.

Output: work/pairs.pkl with
  imm    : [(rva1, v1, rva2, v2, mnem)]            immediates (non-branch)
  addr   : [(rva1, kind, t1, rva2, t2)]            data/code addresses (kind 'rip' or 'ib')
  dconst : [(rva1, d1, rva2, d2, mnem)]            non-address displacements
  aligned1: set of S1 instruction RVAs that were aligned
  ibregs1: {func_index: set(regs)}                 registers holding __ImageBase in S1 functions
"""
import collections
import difflib
import os
import pickle
import time

import pelib
from pelib import *

s1, d1, sc, d2 = pelib.load_both()
F1 = d1["funcs"]
F2 = d2["funcs"]
with open(os.path.join(pelib.WORK, "match.pkl"), "rb") as f:
    match = pickle.load(f)

SKIP = ("int3", "nop", "(bad)")
REG64 = {}
for fam in (("rax", "eax", "ax", "al"), ("rbx", "ebx", "bx", "bl"), ("rcx", "ecx", "cx", "cl"),
            ("rdx", "edx", "dx", "dl"), ("rsi", "esi", "si", "sil"), ("rdi", "edi", "di", "dil"),
            ("rbp", "ebp", "bp", "bpl"), ("rsp", "esp", "sp", "spl")):
    for r in fam:
        REG64[r] = fam[0]
for n in range(8, 16):
    for suf in ("", "d", "w", "b"):
        REG64["r%d%s" % (n, suf)] = "r%d" % n


def ib_regs(ins_list):
    """Flow-insensitive set of 64-bit registers that are loaded with __ImageBase somewhere in the function."""
    regs = set()
    for i in ins_list:
        if i[I_MNEM] == "lea" and i[I_MEMKIND] == 1 and i[I_TARGET] == 0:
            regs.add(REG64.get(i[I_OPSTR].split(",")[0].strip(), ""))
    if not regs:
        return regs
    changed = True
    while changed:
        changed = False
        for i in ins_list:
            if i[I_MNEM] == "mov" and i[I_SIG].startswith("r:") and i[I_SIG].count("r:") == 2 and i[I_MEMKIND] == 0:
                dst, src = [x.strip() for x in i[I_OPSTR].split(",")]
                if REG64.get(src) in regs and dst in REG64 and REG64[dst] == dst and dst not in regs:
                    regs.add(dst)
                    changed = True
    regs.discard("")
    return regs


def is_ib(i, regs):
    if i[I_MEMKIND] != 2 or i[I_DISPSZ] != 4 or not regs:
        return False
    return i[I_BASE] in regs or (i[I_INDEX] in regs and i[I_SCALE] == 1)


def tok_exact(i):
    sig = i[I_SIG]
    d = i[I_DISP]
    if i[I_MEMKIND] == 2 and d is not None and -0x400 < d < 0x400:
        sig += "@%d" % d
    return i[I_MNEM] + " " + sig


def tok_loose(i):
    # mnemonic + operand kinds without register names
    return i[I_MNEM] + " " + ",".join(p[0] for p in i[I_SIG].split(";") if p)


def align(a_ins, b_ins):
    a = [tok_exact(i) for i in a_ins]
    b = [tok_exact(i) for i in b_ins]
    if a == b:
        return list(zip(a_ins, b_ins))
    out = []
    sm = difflib.SequenceMatcher(None, a, b, autojunk=False)
    for tag, i1, i2, j1, j2 in sm.get_opcodes():
        if tag == "equal":
            out.extend(zip(a_ins[i1:i2], b_ins[j1:j2]))
        elif tag == "replace":
            la = [tok_loose(i) for i in a_ins[i1:i2]]
            lb = [tok_loose(i) for i in b_ins[j1:j2]]
            if la == lb:
                out.extend(zip(a_ins[i1:i2], b_ins[j1:j2]))
            elif len(la) * len(lb) < 250000:
                sm2 = difflib.SequenceMatcher(None, la, lb, autojunk=False)
                for x, y, n in sm2.get_matching_blocks():
                    out.extend(zip(a_ins[i1 + x:i1 + x + n], b_ins[j1 + y:j1 + y + n]))
    return out


t0 = time.time()
imm = []
addr = []
dconst = []
aligned1 = set()
ibregs1 = {}
BR = ("call", "loop", "loope", "loopne", "jrcxz", "jecxz")
for k, (i1, (i2, r, how)) in enumerate(match.items()):
    a_ins = [i for i in F1[i1][2] if i[I_MNEM] not in SKIP]
    b_ins = [i for i in F2[i2][2] if i[I_MNEM] not in SKIP]
    r1 = ib_regs(a_ins)
    r2 = ib_regs(b_ins)
    ibregs1[i1] = r1
    for a, b in align(a_ins, b_ins):
        aligned1.add(a[I_ADDR])
        mn = a[I_MNEM]
        branch = mn.startswith("j") or mn in BR
        if a[I_IMM] is not None and b[I_IMM] is not None and not branch:
            imm.append((a[I_ADDR], a[I_IMM], b[I_ADDR], b[I_IMM], mn))
        if a[I_MEMKIND] and b[I_MEMKIND]:
            if a[I_MEMKIND] == 1 and b[I_MEMKIND] == 1:
                addr.append((a[I_ADDR], "rip", a[I_TARGET], b[I_ADDR], b[I_TARGET]))
            elif a[I_MEMKIND] == 2 and b[I_MEMKIND] == 2:
                ia, ib_ = is_ib(a, r1), is_ib(b, r2)
                if ia and ib_:
                    addr.append((a[I_ADDR], "ib", a[I_DISP], b[I_ADDR], b[I_DISP]))
                elif ia != ib_:
                    dconst.append((a[I_ADDR], a[I_DISP], b[I_ADDR], b[I_DISP], mn + "?ibmix"))
                elif a[I_DISP] != b[I_DISP]:
                    dconst.append((a[I_ADDR], a[I_DISP], b[I_ADDR], b[I_DISP], mn))
for i1, f in enumerate(F1):
    if i1 not in ibregs1:
        ibregs1[i1] = ib_regs(f[2])

with open(os.path.join(pelib.WORK, "pairs.pkl"), "wb") as f:
    pickle.dump({"imm": imm, "addr": addr, "dconst": dconst, "aligned1": aligned1, "ibregs1": ibregs1}, f)

tot = sum(1 for f in F1 for i in f[2] if i[I_MNEM] not in SKIP)
print("aligned %d of %d S1DE instructions (%.1f%%) in %.0fs" % (len(aligned1), tot, 100.0 * len(aligned1) / tot, time.time() - t0))
print("immediate pairs: %d, address pairs: %d, displacement-constant diffs: %d" % (len(imm), len(addr), len(dconst)))

c = collections.Counter((v1, v2) for _, v1, _, v2, _ in imm if v1 != v2)
print("\ndiffering immediate pairs: %d sites, %d distinct. Top 60:" % (sum(c.values()), len(c)))
for (v1, v2), n in c.most_common(60):
    print("   %10d -> %10d   x%d" % (v1, v2, n))
same = collections.Counter(v1 for _, v1, _, v2, _ in imm if v1 == v2 and v1 in (160, 199, 200, 201, 300, 398, 399, 400, 401, 800, 1600, 80400, 160000))
print("\nidentical in both games (not map-size):", dict(same))
c2 = collections.Counter((d1_, d2_) for _, d1_, _, d2_, m in dconst if not m.endswith("?ibmix"))
print("\ndiffering displacement constants: %d sites, %d distinct. Top 40:" % (sum(c2.values()), len(c2)))
for (v1, v2), n in c2.most_common(40):
    print("   %10d -> %10d   x%d" % (v1, v2, n))
print("ib-mix (suspicious):", sum(1 for x in dconst if x[4].endswith("?ibmix")))

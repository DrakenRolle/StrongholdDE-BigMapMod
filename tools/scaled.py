"""Scaled address sites: an object offset hidden in an index register.

The compiler turns  &obj->array[idx + C]  with element size E into
    add idx, K        ; K = offset_of_array / E  (+ C)
    lea p, [obj + idx*E]
(sometimes with the multiplication spread over several lea/shl/add steps). The immediate K is an address
in disguise: when the array moves inside the object, K has to change by shift / E.

find(side) returns a list of uses:
    (seed_rva, field_off, sign, K, M, use_rva, base_reg, disp, definite)
meaning: the 32-bit field at seed_rva+field_off holds sign*K, and at use_rva the value
    base_reg + disp + M*(idx + K)
is formed (as an address or as the address of a memory access). M >= 2.
"""
import pelib
from pelib import *

MIN_K = 0x100
WINDOW = 24


def _r(x):
    return REG64.get(x, x)


def _ops(i):
    return [o.strip() for o in i[I_OPSTR].split(",")]


def find(side):
    out = []
    memcls = side.flow["memcls"]
    for f in side.funcs:
        ins = f[2]
        for n, i in enumerate(ins):
            # seed: reg = something + K
            seed = None
            ops = _ops(i)
            if i[I_MNEM] in ("add", "sub") and i[I_IMM] is not None and i[I_MEMKIND] == 0 and i[I_IMMSZ] == 4 and ops[0] in REG64:
                k = i[I_IMM] if i[I_MNEM] == "add" else -i[I_IMM]
                seed = (_r(ops[0]), k, i[I_IMMOFF], 1 if i[I_MNEM] == "add" else -1)
            elif i[I_MNEM] == "lea" and i[I_MEMKIND] == 2 and i[I_DISP] and i[I_DISPSZ] == 4 and not i[I_INDEX] and i[I_BASE] \
                    and _r(i[I_BASE]) not in ("rsp", "rip") and memcls.get(i[I_ADDR]) is None:
                seed = (_r(ops[0]), i[I_DISP], i[I_DISPOFF], 1)
            if seed is None or seed[1] < MIN_K:
                continue
            reg0, K, off, sign = seed
            st = {reg0: 1}          # register -> multiplier of (idx + K) contained in it
            for j in ins[n + 1:n + 1 + WINDOW]:
                mn = j[I_MNEM]
                if mn in ("ret", "jmp", "call", "int3"):
                    break
                jo = _ops(j)
                dst = _r(jo[0]) if jo and jo[0] in REG64 else None
                if j[I_MEMKIND] == 2:
                    b = _r(j[I_BASE]) if j[I_BASE] else None
                    x = _r(j[I_INDEX]) if j[I_INDEX] else None
                    sc = j[I_SCALE] or 1
                    mb, mx = st.get(b, 0), st.get(x, 0) * sc
                    if mb and mx:
                        # multiplication step: lea r, [r + r*2] and the like
                        if mn == "lea" and dst:
                            st[dst] = mb + mx
                            continue
                    elif mx or mb:
                        tot = mx or mb
                        other = b if mx else (x if sc == 1 else None)
                        known = memcls.get(j[I_ADDR]) is not None
                        if other is not None and other != "rsp" and tot >= 2:
                            # definite when the register tracking knows that 'other' is a pointer here,
                            # tentative otherwise (it may just be another part of the index)
                            out.append((i[I_ADDR], off, sign, K, tot, j[I_ADDR], other, j[I_DISP] or 0, known))
                        if mn == "lea" and dst:
                            if known and other is not None:
                                st.pop(dst, None)   # now an address
                                if not st:
                                    break
                            else:
                                st[dst] = tot       # still index arithmetic
                            continue
                    if mn == "lea" and dst:
                        st.pop(dst, None)
                        if not st:
                            break
                        continue
                if mn in ("mov", "movsxd") and len(jo) == 2 and jo[0] in REG64 and jo[1] in REG64:
                    if _r(jo[1]) in st:
                        st[dst] = st[_r(jo[1])]
                    else:
                        st.pop(dst, None)
                elif mn == "add" and len(jo) == 2 and jo[0] in REG64 and jo[1] in REG64:
                    src = _r(jo[1])
                    if dst in st and src in st:
                        st[dst] += st[src]
                    elif dst in st:
                        if st[dst] >= 2:
                            out.append((i[I_ADDR], off, sign, K, st[dst], j[I_ADDR], src, 0, False))
                    elif src in st:
                        if st[src] >= 2:
                            out.append((i[I_ADDR], off, sign, K, st[src], j[I_ADDR], dst, 0, False))
                        st[dst] = st[src]
                elif mn in ("add", "sub") and len(jo) == 2 and jo[0] in REG64 and j[I_IMM] is not None and j[I_MEMKIND] == 0:
                    pass                      # constant adjustment of the index
                elif mn == "shl" and dst in st and j[I_IMM] is not None:
                    st[dst] <<= j[I_IMM]
                elif mn == "imul" and j[I_IMM] is not None and j[I_MEMKIND] == 0 and len(jo) >= 2:
                    src = _r(jo[1]) if len(jo) == 3 else dst
                    if src in st:
                        st[dst] = st[src] * j[I_IMM]
                    else:
                        st.pop(dst, None)
                elif mn in ("cmp", "test"):
                    pass
                else:
                    for r in j[I_WRITES]:
                        st.pop(_r(r), None)
                if not st:
                    break
    return out


if __name__ == "__main__":
    import os
    import pickle
    from ctx import Ctx
    K_ = pickle.load(open(os.path.join(pelib.WORK, "consts.pkl"), "rb"))
    c = Ctx(frozenset(r for (r, kind) in K_["sites"] if kind == "imm"))
    res = find(c.s1)
    for seed, off, sign, K, M, use, breg, d, known in res:
        print("seed %#x K=%#x M=%d -> %#x %s %s | base %s disp %#x cls=%s %s" % (
            seed, K, M, use, c.s1.ins[use][I_MNEM], c.s1.ins[use][I_OPSTR], breg, d, c.s1.flow["memcls"].get(use), "definite" if known else "tentative"))
    print("uses", len(res))

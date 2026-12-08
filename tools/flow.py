"""Register dataflow: which registers hold __ImageBase, a static address or the function's first argument.

Pointer values are tracked as  (kind, origin, c):  the value the *patched* program computes is
F(origin) + c, where F is the new-layout address of 'origin' and c is a constant that was added by
instructions the patcher does not touch (disp8 lea, add reg,imm).  A lea with a 32-bit displacement
is itself patched, so its result gets a fresh origin.

flow(pe, dis, mapconst) returns a dict:
  memcls : {insn_rva: (kind, value)} for non-rip memory operands
              'ib'/'ibidx' value = RVA (displacement is an RVA, base register holds __ImageBase)
              'obj'/'obj8' value = RVA of the static address accessed (32-bit / 8-bit displacement)
              'this'/'this8' value = offset relative to the function's first argument
              'arg'        value = (argno, offset)
  origin : {insn_rva: pointer value of the base register} for obj/this kinds
  callarg / tailcalls: {insn_rva: (target_rva, rcx_value)}
  callargs4: {call_rva: (target, rcx, rdx, r8, r9)}
  func_of: {chunk_start: function entry}
  leaobj : {insn_rva: rva} static addresses materialised by lea
"""
import bisect
import collections
import os
import pickle
import struct

from pelib import *

VOLATILE = ("rax", "rcx", "rdx", "r8", "r9", "r10", "r11")
UNCOND = ("jmp", "ret", "retf", "int3", "ud2")
PTR = ("OBJ", "THIS", "ARG")
CALLEE_SAVED = ("rbx", "rbp", "rsi", "rdi", "r12", "r13", "r14", "r15")
# Pointers spilled to the own stack frame are followed (slots below 0x20 are the callee's home space and
# die at every call). Static pointer variables are not followed: too easy to alias.
TRACK_SLOTS = True
TRACK_PTRVARS = False


def merge_chunks(funcs, pe):
    """Group pdata chunks into functions using chained unwind info. Returns list of lists of chunk indices."""
    starts = [f[0] for f in funcs]
    parent = list(range(len(funcs)))

    def find(x):
        while parent[x] != x:
            parent[x] = parent[parent[x]]
            x = parent[x]
        return x

    def chunk_at(rva):
        i = bisect.bisect_right(starts, rva) - 1
        if i >= 0 and funcs[i][0] <= rva < funcs[i][1]:
            return i
        return None

    start_idx = {f[0]: k for k, f in enumerate(funcs)}
    for beg, end, uw in pe.pdata():
        hdr = pe.read(uw, 4)
        flags = hdr[0] >> 3
        if flags & 4:
            ncodes = hdr[2]
            chain = uw + 4 + ((ncodes + 1) & ~1) * 2
            pbeg = struct.unpack("<I", pe.read(chain, 4))[0]
            ci = start_idx.get(beg)
            pj = chunk_at(pbeg)
            if ci is not None and pj is not None:
                parent[find(ci)] = find(pj)
    for ci, (b_, e_, ins, is_pd) in enumerate(funcs):
        for i in ins:
            m = i[I_MNEM]
            t = i[I_TARGET]
            if t is None or not m.startswith("j") or m == "jmp" or b_ <= t < e_:
                continue
            cj = chunk_at(t)
            if cj is not None and not funcs[cj][3]:
                parent[find(cj)] = find(ci)
    groups = collections.defaultdict(list)
    for ci in range(len(funcs)):
        groups[find(ci)].append(ci)
    out = []
    for root, g in groups.items():
        g = sorted(g)
        g.remove(root)
        out.append([root] + g)
    return out


def _advance(v, k, moved):
    """Pointer value v plus constant k. moved=True when the constant itself is patched consistently.
    The last tuple element is the unpatched constant part; None means 'walking' (unknown small offset
    inside the array the pointer started in, e.g. a loop cursor)."""
    c = v[-1]
    if v[0] == "ARG":
        if c is None:
            return ("ARG", v[1], v[2] + k, None) if moved else v
        return ("ARG", v[1], v[2] + c + k, 0) if moved else ("ARG", v[1], v[2], c + k)
    if c is None:
        return (v[0], v[1] + k, None) if moved else v
    return (v[0], v[1] + c + k, 0) if moved else (v[0], v[1], c + k)


def _nominal(v):
    c = v[-1] or 0
    return v[2] + c if v[0] == "ARG" else v[1] + c


def _meet(a, b):
    """Join of two register states."""
    out = {}
    for r, v in a.items():
        w = b.get(r)
        if w == v:
            out[r] = v
        elif isinstance(v, tuple) and isinstance(w, tuple) and v[0] in PTR and w[0] == v[0] and v[:-1] == w[:-1]:
            out[r] = v[:-1] + (None,)          # same origin, different progress: a walking pointer
    return out


def flow(pe, dis, mapconst=frozenset(), ptrvars=None):
    ptrvars = ptrvars or {}
    ptrstores = collections.defaultdict(set)
    funcs = dis["funcs"]
    _, dva, dvsz, _, _, _ = pe.sec[".data"]
    _, rva_, rvsz, _, _, _ = pe.sec[".rdata"]
    lo, hi = rva_, dva + dvsz
    memcls = {}
    origin = {}
    callarg = {}
    callargs4 = {}
    tailcalls = {}
    func_of = {}
    leaobj = {}
    advs = {}
    for group in merge_chunks(funcs, pe):
        entry = funcs[group[0]][0]
        ins = []
        for ci in group:
            func_of[funcs[ci][0]] = entry
            ins.extend(i for i in funcs[ci][2] if i[I_MNEM] not in ("int3", "(bad)"))
        if not ins:
            continue
        n = len(ins)
        idx = {i[I_ADDR]: k for k, i in enumerate(ins)}
        leaders = {0}
        for k, i in enumerate(ins):
            m = i[I_MNEM]
            if m.startswith("j") and i[I_TARGET] in idx:
                leaders.add(idx[i[I_TARGET]])
            if (m.startswith("j") or m in UNCOND) and k + 1 < n:
                leaders.add(k + 1)
            if k + 1 < n and ins[k + 1][I_ADDR] != i[I_ADDR] + i[I_SIZE]:
                leaders.add(k + 1)
        lead = sorted(leaders)
        blk_of = {}
        blocks = []
        for bi, s in enumerate(lead):
            e = lead[bi + 1] if bi + 1 < len(lead) else n
            blocks.append((s, e))
            blk_of[s] = bi
        succ = collections.defaultdict(list)
        for bi, (s, e) in enumerate(blocks):
            last = ins[e - 1]
            m = last[I_MNEM]
            if m.startswith("j") and last[I_TARGET] in idx:
                succ[bi].append(blk_of[idx[last[I_TARGET]]])
            if m not in UNCOND and e < n and ins[e][I_ADDR] == last[I_ADDR] + last[I_SIZE]:
                succ[bi].append(blk_of[e])
        entry_state = {"rcx": ("THIS", 0, 0), "rdx": ("ARG", 1, 0, 0), "r8": ("ARG", 2, 0, 0), "r9": ("ARG", 3, 0, 0), "#rsp": 0}
        instate = {0: entry_state}
        work = [0]

        def transfer(bi, st, record):
            s, e = blocks[bi]
            st = dict(st)
            for k in range(s, e):
                i = ins[k]
                m = i[I_MNEM]
                if record and i[I_MEMKIND] == 2 and i[I_DISP] is not None:
                    bv = st.get(i[I_BASE]) if i[I_BASE] else None
                    iv = st.get(i[I_INDEX]) if i[I_INDEX] else None
                    d = i[I_DISP]
                    pv = None
                    if bv and bv[0] in PTR:
                        pv = bv
                    elif iv and iv[0] in PTR and i[I_SCALE] == 1:
                        pv = iv
                    if i[I_DISPSZ] == 4:
                        if (bv and bv[0] == "IB") or (iv and iv[0] == "IB" and i[I_SCALE] == 1):
                            memcls[i[I_ADDR]] = ("ib", d)
                        elif pv and pv[0] == "OBJ":
                            memcls[i[I_ADDR]] = ("obj", _nominal(pv) + d)
                            origin[i[I_ADDR]] = pv
                        elif pv and pv[0] == "THIS":
                            memcls[i[I_ADDR]] = ("this", _nominal(pv) + d)
                            origin[i[I_ADDR]] = pv
                        elif pv and pv[0] == "ARG":
                            memcls[i[I_ADDR]] = ("arg", (pv[1], _nominal(pv) + d))
                            origin[i[I_ADDR]] = pv
                        elif not i[I_BASE] and i[I_INDEX] and lo <= d < hi:
                            memcls[i[I_ADDR]] = ("ibidx", d)
                    elif pv and pv[0] == "OBJ":
                        memcls[i[I_ADDR]] = ("obj8", _nominal(pv) + d)
                        origin[i[I_ADDR]] = pv
                    elif pv and pv[0] == "THIS":
                        memcls[i[I_ADDR]] = ("this8", _nominal(pv) + d)
                        origin[i[I_ADDR]] = pv
                if record and m == "jmp" and i[I_TARGET] is not None and i[I_TARGET] not in idx:
                    tailcalls[i[I_ADDR]] = (i[I_TARGET], st.get("rcx"))
                if record and m == "call":
                    callarg[i[I_ADDR]] = (i[I_TARGET], st.get("rcx"))
                    callargs4[i[I_ADDR]] = (i[I_TARGET], st.get("rcx"), st.get("rdx"), st.get("r8"), st.get("r9"))
                ops = [x.strip() for x in i[I_OPSTR].split(",")] if i[I_OPSTR] else []
                newv = None
                dst = None
                if m == "lea" and len(ops) == 2 and ops[0] in REG64 and REG64[ops[0]] == ops[0]:
                    dst = ops[0]
                    if i[I_MEMKIND] == 1:
                        t = i[I_TARGET]
                        if t == 0:
                            newv = ("IB",)
                        elif lo <= t <= hi:
                            newv = ("OBJ", t, 0)
                    elif i[I_MEMKIND] == 2:
                        bv = st.get(i[I_BASE]) if i[I_BASE] else None
                        d = i[I_DISP] or 0
                        if not i[I_INDEX] and bv:
                            if bv[0] in PTR:
                                newv = _advance(bv, d, i[I_DISPSZ] == 4)
                            elif bv[0] == "IB" and lo <= d <= hi:
                                newv = ("OBJ", d, 0)
                    if record and newv and newv[0] == "OBJ":
                        leaobj[i[I_ADDR]] = _nominal(newv)
                elif m == "mov" and len(ops) == 2 and ops[0] in REG64 and REG64[ops[0]] == ops[0] and ops[1] in REG64 and REG64[ops[1]] == ops[1]:
                    dst = ops[0]
                    newv = st.get(ops[1])
                elif TRACK_SLOTS and m == "mov" and len(ops) == 2 and i[I_MEMKIND] and i[I_IMM] is None and ops[1] in REG64 and REG64[ops[1]] == ops[1]                         and ops[0].startswith("qword ptr"):
                    # store of a 64-bit register: remember pointers spilled to the stack or kept in static variables
                    v = st.get(ops[1])
                    if i[I_MEMKIND] == 2 and i[I_BASE] == "rsp" and not i[I_INDEX] and "#rsp" in st:
                        key = ("slot", st["#rsp"] + (i[I_DISP] or 0))
                        if v and v[0] in PTR + ("IB",):
                            st[key] = v
                        else:
                            st.pop(key, None)
                    elif i[I_MEMKIND] == 1 and v and v[0] == "OBJ" and record:
                        ptrstores[i[I_TARGET]].add(_nominal(v))
                    elif i[I_MEMKIND] == 1 and record:
                        ptrstores[i[I_TARGET]].add(None)
                elif TRACK_SLOTS and m == "mov" and len(ops) == 2 and i[I_MEMKIND] and i[I_IMM] is None and ops[0] in REG64 and REG64[ops[0]] == ops[0]                         and ops[1].startswith("qword ptr"):
                    dst = ops[0]
                    if i[I_MEMKIND] == 2 and i[I_BASE] == "rsp" and not i[I_INDEX] and "#rsp" in st:
                        newv = st.get(("slot", st["#rsp"] + (i[I_DISP] or 0)))
                    elif i[I_MEMKIND] == 1 and i[I_TARGET] in ptrvars:
                        newv = ("OBJ", ptrvars[i[I_TARGET]], 0)
                elif m == "mov" and len(ops) == 2 and ops[0] in REG64 and i[I_IMM] is not None and i[I_MEMKIND] == 0:
                    dst = REG64[ops[0]]
                    newv = ("IMM", i[I_IMM])
                elif m == "xor" and len(ops) == 2 and ops[0] == ops[1] and ops[0] in REG64:
                    dst = REG64[ops[0]]
                    newv = ("IMM", 0)
                elif m in ("add", "sub") and len(ops) == 2 and ops[0] in REG64 and REG64[ops[0]] == ops[0] and i[I_IMM] is not None:
                    dst = ops[0]
                    v = st.get(dst)
                    if v and v[0] in PTR:
                        k2 = i[I_IMM] if m == "add" else -i[I_IMM]
                        wide = i[I_IMMSZ] == 4          # a 32-bit immediate can be patched: fresh origin
                        newv = _advance(v, k2, wide)
                        if record and wide:
                            advs[i[I_ADDR]] = (v, k2)
                if m in ("inc", "dec") and len(ops) == 1 and ops[0] in REG64 and REG64[ops[0]] == ops[0]:
                    v = st.get(ops[0])
                    if isinstance(v, tuple) and v[0] in PTR:
                        dst = ops[0]
                        newv = _advance(v, 1 if m == "inc" else -1, False)
                for w in i[I_WRITES]:
                    if w in st:
                        del st[w]
                if "rsp" in i[I_WRITES] and m not in ("call",) and "#rsp" in st:
                    # keep the offset of rsp relative to its value at function entry
                    if m == "push":
                        st["#rsp"] -= 8
                    elif m == "pop":
                        st["#rsp"] += 8
                    elif m in ("sub", "add") and ops and ops[0] == "rsp" and i[I_IMM] is not None:
                        st["#rsp"] += -i[I_IMM] if m == "sub" else i[I_IMM]
                    elif m in ("ret", "retf"):
                        pass
                    else:
                        del st["#rsp"]
                        for key in [k_ for k_ in st if isinstance(k_, tuple)]:
                            del st[key]
                if m == "call":
                    for w in VOLATILE:
                        st.pop(w, None)
                    if "#rsp" in st:
                        for key in [k_ for k_ in st if isinstance(k_, tuple) and k_[1] < st["#rsp"] + 0x20]:
                            del st[key]
                if dst and newv:
                    st[dst] = newv
            return st

        outstate = {}
        iters = 0
        while work and iters < 20000:
            iters += 1
            bi = work.pop()
            st = transfer(bi, instate.get(bi, {}), False)
            if outstate.get(bi) == st:
                continue
            outstate[bi] = st
            for sj in succ[bi]:
                if sj not in instate:
                    instate[sj] = dict(st)
                    work.append(sj)
                else:
                    cur = instate[sj]
                    new = _meet(cur, st)
                    if new != cur:
                        instate[sj] = new
                        work.append(sj)
        # blocks only reached through jump tables: seed them with the state at the indirect jumps and iterate again
        for _round in range(4):
            ind = None
            for bi, (s_, e_) in enumerate(blocks):
                last = ins[e_ - 1]
                if last[I_MNEM] == "jmp" and last[I_TARGET] is None and bi in outstate:
                    ind = dict(outstate[bi]) if ind is None else _meet(ind, outstate[bi])
            if not ind:
                break
            fresh = [bi for bi in range(len(blocks)) if bi not in instate]
            if not fresh:
                break
            for bi in fresh:
                instate[bi] = dict(ind)
            work = list(fresh)
            iters = 0
            while work and iters < 20000:
                iters += 1
                bi = work.pop()
                st = transfer(bi, instate.get(bi, {}), False)
                if outstate.get(bi) == st:
                    continue
                outstate[bi] = st
                for sj in succ[bi]:
                    if sj not in instate:
                        instate[sj] = dict(st)
                        work.append(sj)
                    else:
                        cur = instate[sj]
                        new = _meet(cur, st)
                        if new != cur:
                            instate[sj] = new
                            work.append(sj)
        # callee-saved registers that are assigned exactly once (in the entry block) keep that value everywhere
        wcount = collections.Counter()
        widx = {}
        for k, i in enumerate(ins):
            if i[I_MNEM] in ("pop", "push"):
                continue
            for w in i[I_WRITES]:
                if w in CALLEE_SAVED:
                    wcount[w] += 1
                    widx[w] = k
        inv = {}
        if blocks:
            s0, e0 = blocks[0]
            for reg, cnt in wcount.items():
                if cnt == 1 and s0 <= widx[reg] < e0:
                    # value right after the assignment: run the entry block up to that instruction
                    saved = blocks[0]
                    blocks[0] = (s0, widx[reg] + 1)
                    v = transfer(0, instate.get(0, {}), False).get(reg)
                    blocks[0] = saved
                    if v and v[0] in PTR + ("IB",):
                        inv[reg] = v
        for bi in range(len(blocks)):
            st0 = dict(instate.get(bi, {}))
            if bi != 0:
                for reg, v in inv.items():
                    st0.setdefault(reg, v)
            transfer(bi, st0, True)
    return {"memcls": memcls, "origin": origin, "callarg": callarg, "callargs4": callargs4,
            "tailcalls": tailcalls, "func_of": func_of, "leaobj": leaobj, "advs": advs,
            "ptrstores": {k: v for k, v in ptrstores.items()}}


def cached_flow(pe, dis, tag, mapconst=frozenset()):
    p = os.path.join(WORK, "flow13_%s_%d_%d.pkl" % (tag, pe.timestamp, len(mapconst)))
    if os.path.exists(p):
        with open(p, "rb") as f:
            return pickle.load(f)
    # pass 1 finds static variables that only ever receive one static object address; pass 2 uses them
    r = flow(pe, dis, mapconst)
    ptrvars = {k: next(iter(v)) for k, v in r["ptrstores"].items() if len(v) == 1 and None not in v} if TRACK_PTRVARS else {}
    if ptrvars:
        r = flow(pe, dis, mapconst, ptrvars)
    r["ptrvars"] = ptrvars
    with open(p, "wb") as f:
        pickle.dump(r, f, protocol=pickle.HIGHEST_PROTOCOL)
    return r


if __name__ == "__main__":
    import pelib
    s1, d1, sc, d2 = pelib.load_both()
    for tag, pe, dis in (("s1", s1, d1), ("sc", sc, d2)):
        r = cached_flow(pe, dis, tag)
        c = collections.Counter(k for k, v in r["memcls"].values())
        print(tag, dict(c), "tailcalls", len(r["tailcalls"]), "ptrvars", len(r["ptrvars"]))

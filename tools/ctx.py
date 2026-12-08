"""Shared analysis context: both DLLs, disassembly, function matching, instruction alignment,
register dataflow and resolved static addresses of memory operands. Everything is cached in work/.
"""
import collections
import difflib
import os
import pickle

import flow as flowmod
import pelib
from pelib import *

SKIP = ("int3", "nop", "(bad)")


def _tok_exact(i):
    sig = i[I_SIG]
    d = i[I_DISP]
    if i[I_MEMKIND] == 2 and d is not None and -0x400 < d < 0x400:
        sig += "@%d" % d
    return i[I_MNEM] + " " + sig


def _tok_loose(i):
    return i[I_MNEM] + " " + ",".join(p[0] for p in i[I_SIG].split(";") if p)


def _align(a_ins, b_ins):
    a = [_tok_exact(i) for i in a_ins]
    b = [_tok_exact(i) for i in b_ins]
    if a == b:
        return list(zip(a_ins, b_ins))
    out = []
    sm = difflib.SequenceMatcher(None, a, b, autojunk=False)
    for tag, i1, i2, j1, j2 in sm.get_opcodes():
        if tag == "equal":
            out.extend(zip(a_ins[i1:i2], b_ins[j1:j2]))
        elif tag == "replace":
            la = [_tok_loose(i) for i in a_ins[i1:i2]]
            lb = [_tok_loose(i) for i in b_ins[j1:j2]]
            if la == lb:
                out.extend(zip(a_ins[i1:i2], b_ins[j1:j2]))
            elif len(la) * len(lb) < 250000:
                sm2 = difflib.SequenceMatcher(None, la, lb, autojunk=False)
                for x, y, n in sm2.get_matching_blocks():
                    out.extend(zip(a_ins[i1 + x:i1 + x + n], b_ins[j1 + y:j1 + y + n]))
    return out


class Side:
    """One DLL with all derived per-instruction information."""

    def __init__(self, tag, pe, dis, mapconst=frozenset()):
        self.tag = tag
        self.pe = pe
        self.funcs = dis["funcs"]
        self.index = FuncIndex(dis)
        self.ins = {}
        for f in self.funcs:
            for i in f[2]:
                self.ins[i[I_ADDR]] = i
        self.flow = flowmod.cached_flow(pe, dis, tag, mapconst)
        self.func_of = self.flow["func_of"]
        _, self.dva, self.dvsz, _, self.drsz, _ = pe.sec[".data"]
        _, self.rva, self.rvsz, _, _, _ = pe.sec[".rdata"]
        _, self.tva, self.tvsz, _, _, _ = pe.sec[".text"]
        self._resolve_this()

    def entry_of(self, rva):
        fi = self.index.find(rva)
        if fi is None:
            return None
        return self.func_of.get(self.funcs[fi][0])

    def _resolve_this(self):
        """THIS(F) -> set of static object addresses passed as first argument by direct callers."""
        calls = collections.defaultdict(list)
        for crva, (tgt, val) in list(self.flow["callarg"].items()) + list(self.flow["tailcalls"].items()):
            if tgt is None:
                continue
            calls[tgt].append((self.entry_of(crva), val))
        this = {}
        changed = True
        rounds = 0
        while changed and rounds < 30:
            rounds += 1
            changed = False
            for callee, lst in calls.items():
                vals = set()
                ok = True
                for caller, val in lst:
                    if val is None:
                        ok = False
                        continue
                    if val[-1] is None and val[0] in ("OBJ", "THIS"):
                        ok = False                       # walking pointer passed as argument: not an object start
                    elif val[0] == "OBJ":
                        vals.add(val[1] + val[2])
                    elif val[0] == "THIS":
                        t = this.get(caller)
                        if t:
                            for x in t[0]:
                                vals.add(x + val[1] + val[2])
                            ok = ok and t[1]
                        else:
                            ok = False
                    else:
                        ok = False
                if vals:
                    new = (frozenset(vals), ok)
                    if this.get(callee) != new:
                        this[callee] = new
                        changed = True
        self.this = this   # entry -> (frozenset(addresses), all_callers_known)
        self.this_inferred = {}

    def this_of(self, rva):
        """Static object address of the first argument of the function containing rva, if unique."""
        e = self.entry_of(rva)
        t = self.this.get(e)
        if t and len(t[0]) == 1:
            return next(iter(t[0]))
        return self.this_inferred.get(e)

    def addr_of(self, i):
        """(rva, how) of the static address accessed by instruction i's memory operand, or None."""
        if i[I_MEMKIND] == 1:
            return i[I_TARGET], "rip"
        c = self.flow["memcls"].get(i[I_ADDR])
        if not c:
            return None
        kind, v = c
        if kind in ("obj8", "this8"):
            # a small offset from a walking pointer (loop cursor) is not a static address of its own:
            # the cursor has moved an unknown distance from where it started
            pv = self.flow["origin"].get(i[I_ADDR])
            if pv is not None and pv[-1] is None:
                return None
        if kind in ("ib", "ibidx"):
            return v, "ib"
        if kind in ("obj", "obj8"):
            return v, "obj"
        if kind in ("this", "this8"):
            o = self.this_of(i[I_ADDR])
            if o is not None:
                return o + v, "this1"
        return None


class Ctx:
    def __init__(self, mapconst=frozenset()):
        s1, d1, sc, d2 = pelib.load_both()
        self.s1 = Side("s1", s1, d1, mapconst)
        self.sc = Side("sc", sc, d2)
        with open(os.path.join(pelib.WORK, "match.pkl"), "rb") as f:
            self.match = pickle.load(f)
        self._pairs = None
        self._base = None

    def pairs(self, extra=True):
        """Aligned instruction pairs as list of (rva1, rva2): chunk-level alignment (step 2) plus,
        with extra=True, the function-level alignment of step 2b."""
        base = self._base_pairs()
        if not extra:
            return base
        if self._pairs is None:
            add = []
            p = os.path.join(pelib.WORK, "pairs_fn.pkl")
            if os.path.exists(p) and os.path.getmtime(p) >= os.path.getmtime(os.path.join(pelib.WORK, "match.pkl")):
                with open(p, "rb") as f:
                    add = pickle.load(f)["pairs"]
            self._pairs = base + add
        return self._pairs

    def _base_pairs(self):
        if self._base is not None:
            return self._base
        p = os.path.join(pelib.WORK, "aligned_%d_%d.pkl" % (self.s1.pe.timestamp, self.sc.pe.timestamp))
        if os.path.exists(p) and os.path.getmtime(p) > os.path.getmtime(os.path.join(pelib.WORK, "match.pkl")):
            with open(p, "rb") as f:
                self._base = pickle.load(f)
            return self._base
        out = []
        F1, F2 = self.s1.funcs, self.sc.funcs
        for i1, (i2, r, how) in self.match.items():
            a_ins = [i for i in F1[i1][2] if i[I_MNEM] not in SKIP]
            b_ins = [i for i in F2[i2][2] if i[I_MNEM] not in SKIP]
            for a, b in _align(a_ins, b_ins):
                out.append((a[I_ADDR], b[I_ADDR]))
        with open(p, "wb") as f:
            pickle.dump(out, f, protocol=pickle.HIGHEST_PROTOCOL)
        self._base = out
        return out

"""python who.py <addr_hex> [w]  - instructions whose memory operand resolves to a static address ('w' = writes only)"""
import os, pickle, sys, collections
import pelib
from pelib import *
from ctx import Ctx
K = pickle.load(open(os.path.join(pelib.WORK, "consts.pkl"), "rb"))
c = Ctx(frozenset(r for (r, kind) in K["sites"] if kind == "imm"))
s = c.s1
a = int(sys.argv[1], 16); wonly = len(sys.argv) > 2
byf = collections.defaultdict(list)
for f in s.funcs:
    for i in f[2]:
        if i[I_MEMKIND]:
            x = s.addr_of(i)
            if x and x[0] == a:
                dst_mem = i[I_OPSTR].split(",")[0].find("[") >= 0
                if not wonly or (dst_mem and i[I_MNEM] not in ("cmp", "test")):
                    byf[s.entry_of(i[I_ADDR])].append(i)
for e, lst in sorted(byf.items(), key=lambda kv: -len(kv[1])):
    print("func %#x: %d  e.g. %#x %s %s" % (e, len(lst), lst[0][I_ADDR], lst[0][I_MNEM], lst[0][I_OPSTR]))

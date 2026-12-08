"""python site.py <insn_rva_hex>...  - how an instruction's memory operand is classified and patched"""
import bisect, os, pickle, sys, json
import pelib
from pelib import *
from ctx import Ctx
W = pelib.WORK
K = pickle.load(open(os.path.join(W, "consts.pkl"), "rb"))
c = Ctx(frozenset(r for (r, kind) in K["sites"] if kind == "imm"))
s = c.s1
S = pickle.load(open(os.path.join(W, "sites.pkl"), "rb"))
L = pickle.load(open(os.path.join(W, "layout.pkl"), "rb"))
syms, grow = L["syms"], L["grow"]
bysite = {x[0]: x for x in S["sites"]}
def sym(a):
    i = bisect.bisect_right(syms, a) - 1
    return "%#x+%#x (len %d%s)" % (syms[i], a - syms[i], syms[i + 1] - syms[i], " GROW %s" % (grow[i],) if i in grow else "")
for arg in sys.argv[1:]:
    rva = int(arg, 16)
    i = s.ins[rva]
    e = s.entry_of(rva)
    print("%#x %s %s | func %#x this=%s inferred=%s" % (rva, i[I_MNEM], i[I_OPSTR], e, [hex(x) for x in s.this.get(e, ([], 0))[0]][:4], S["ginf"].get((e, "this"))))
    print("   memcls=%s origin=%s" % (s.flow["memcls"].get(rva), s.flow["origin"].get(rva)))
    x = bysite.get(rva)
    if x:
        print("   SITE kind=%s A=%#x [%s] base=%#x [%s] c=%#x" % (x[3], x[4], sym(x[4]), x[5], sym(x[5]) if x[5] else "", x[6]))
    else:
        print("   not a patch site")

"""python refs.py s1|sc <addr_hex> [n]  - instructions referencing a static address (rip-relative), with following compare"""
import sys
from pelib import *
which = sys.argv[1]
pe = PE(S1_DLL if which == "s1" else SC_DLL)
dis = disassemble(pe, which)
a = int(sys.argv[2], 16); mx = int(sys.argv[3]) if len(sys.argv) > 3 else 40
n = 0
for f in dis["funcs"]:
    lst = f[2]
    for k, i in enumerate(lst):
        if i[I_MEMKIND] == 1 and i[I_TARGET] == a:
            n += 1
            if n <= mx:
                ctx = "; ".join("%s %s" % (x[I_MNEM], x[I_OPSTR]) for x in lst[k + 1:k + 4])
                print("f%#x %#x  %-6s %-40s | %s" % (f[0], i[I_ADDR], i[I_MNEM], i[I_OPSTR], ctx[:90]))
print("total", n)

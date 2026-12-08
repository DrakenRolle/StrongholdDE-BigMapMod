"""python rng.py s1|sc <start_hex> <end_hex> [grep]  - disassembly of an address range across chunks"""
import sys
from pelib import *
which = sys.argv[1]
pe = PE(S1_DLL if which == "s1" else SC_DLL)
dis = disassemble(pe, which)
a, b = int(sys.argv[2], 16), int(sys.argv[3], 16)
pat = sys.argv[4] if len(sys.argv) > 4 else None
for f in dis["funcs"]:
    if f[1] <= a or f[0] >= b: continue
    for i in f[2]:
        if a <= i[I_ADDR] < b and i[I_MNEM] != "int3":
            line = "%#09x  %-8s %s" % (i[I_ADDR], i[I_MNEM], i[I_OPSTR]) + ("   ; -> %#x" % i[I_TARGET] if i[I_TARGET] is not None else "")
            if not pat or pat in line: print(line)

"""python pshow.py <rva_hex> [from_hex] [to_hex] - function disassembly annotated with what the patch table does to each instruction"""
import json, os, sys
import pelib
from pelib import *

pe = PE(S1_DLL)
dis = disassemble(pe, "s1")
X = FuncIndex(dis)
t = json.load(open(os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "patch", "patch_table.json")))
P = {}
for fo, size, kind, A, base, cc, nip, tag in t["addr"]:
    P[fo] = "ADDR k%d %#x%s [%s]" % (kind, A, (" base %#x c=%d" % (base, cc)) if kind >= 2 else "", tag)
for fo, size, a, b, g, m, c in t["const"]:
    P[fo] = "CONST %s" % " ".join("%s%s" % (v, n) for v, n in ((a, "T"), (b, "h"), (g, "S"), (m, "s"), (c, "")) if v)
for row in t["scale2"]:
    P[row[0]] = "SCALE2"
rva = int(sys.argv[1], 16)
b, e, ins, is_pd = dis["funcs"][X.find(rva)]
lo = int(sys.argv[2], 16) if len(sys.argv) > 2 else b
hi = int(sys.argv[3], 16) if len(sys.argv) > 3 else e
print("function %#x..%#x" % (b, e))
for i in ins:
    if not lo <= i[I_ADDR] < hi:
        continue
    fo = pe.off(i[I_ADDR])
    notes = [P[k] for k in range(fo, fo + i[I_SIZE]) if k in P]
    big = any(v is not None and abs(v) >= 0x60 for v in (i[I_IMM], i[I_DISP])) and i[I_MNEM] not in ("jmp", "call") and not i[I_MNEM].startswith("j")
    mark = "   " if notes else ("?? " if big else "   ")
    print("%s%#09x  %-8s %-46s %s" % (mark, i[I_ADDR], i[I_MNEM], i[I_OPSTR], (" <= " + "; ".join(notes)) if notes else ""))

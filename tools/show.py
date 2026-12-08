"""Inspection helper.

  python show.py s1|sc dis <rva_hex> [before] [after]   disassembly around an address
  python show.py s1|sc func <rva_hex> [max]             whole function containing the address
  python show.py s1|sc disp <value> [max]               instructions using a displacement value
  python show.py s1|sc imm <value> [max]                instructions using an immediate value
"""
import sys

import pelib
from pelib import *


def main():
    which, cmd, val = sys.argv[1], sys.argv[2], sys.argv[3]
    pe = PE(S1_DLL if which == "s1" else SC_DLL)
    dis = disassemble(pe, which)
    X = FuncIndex(dis)
    funcs = dis["funcs"]

    def fmt(i):
        return "%#09x  %-8s %s" % (i[I_ADDR], i[I_MNEM], i[I_OPSTR]) + ("   ; -> %#x" % i[I_TARGET] if i[I_TARGET] is not None else "")

    if cmd in ("dis", "func"):
        rva = int(val, 16)
        fi = X.find(rva)
        if fi is None:
            print("no function at", hex(rva))
            return
        b, e, ins, is_pd = funcs[fi]
        print("function %#x..%#x (%d insns, unwind=%s)" % (b, e, len(ins), is_pd))
        if cmd == "func":
            mx = int(sys.argv[4]) if len(sys.argv) > 4 else 400
            for i in ins[:mx]:
                print(fmt(i))
            return
        before = int(sys.argv[4]) if len(sys.argv) > 4 else 12
        after = int(sys.argv[5]) if len(sys.argv) > 5 else 8
        idx = max(k for k, i in enumerate(ins) if i[I_ADDR] <= rva)
        for i in ins[max(0, idx - before):idx + after + 1]:
            print(("=> " if i[I_ADDR] == ins[idx][I_ADDR] else "   ") + fmt(i))
    else:
        v = int(val, 0)
        mx = int(sys.argv[4]) if len(sys.argv) > 4 else 20
        col = I_DISP if cmd == "disp" else I_IMM
        n = 0
        tot = 0
        for b, e, ins, is_pd in funcs:
            for i in ins:
                if i[col] == v:
                    tot += 1
                    if n < mx:
                        print("f%#x  " % b + fmt(i))
                        n += 1
        print("total", tot)


main()

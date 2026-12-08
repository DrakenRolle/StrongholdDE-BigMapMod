"""Find divisions by constants that the compiler turned into multiply-high + shift, and decode the divisor."""
import collections, sys
from pelib import *

def scan(which):
    pe = PE(S1_DLL if which == "s1" else SC_DLL)
    dis = disassemble(pe, which)
    out = []
    for f in dis["funcs"]:
        lst = [i for i in f[2] if i[I_MNEM] not in ("int3", "nop")]
        for k, i in enumerate(lst):
            if i[I_MNEM] != "mov" or i[I_IMM] is None or i[I_MEMKIND] or i[I_IMMSZ] != 4:
                continue
            magic = i[I_IMM] & 0xFFFFFFFF
            if magic < 0x01000000:
                continue
            reg = i[I_OPSTR].split(",")[0].strip()
            # look ahead for a one-operand imul/mul and the shift of edx
            mul = None; add = False; sh = None; shrva = None; unsigned = False
            for j in range(k + 1, min(k + 10, len(lst))):
                x = lst[j]
                ops = [o.strip() for o in x[I_OPSTR].split(",")]
                if mul is None:
                    if x[I_MNEM] in ("imul", "mul") and len(ops) == 1:
                        mul = j; unsigned = x[I_MNEM] == "mul"
                    continue
                if x[I_MNEM] == "add" and ops[0] == "edx" and x[I_IMM] is None:
                    add = True
                elif x[I_MNEM] in ("sar", "shr") and ops[0] == "edx" and x[I_IMM] is not None:
                    sh = x[I_IMM]; shrva = x[I_ADDR]
                    break
                elif x[I_MNEM] in ("mov",) and ops[0] in ("eax", "ecx", "r8d", "r9d", "r10d", "r11d") and ops[-1] == "edx":
                    sh = 0 if sh is None else sh
                    break
            if mul is None or sh is None:
                continue
            M = magic
            d = round((1 << (32 + sh)) / M)
            out.append((i[I_ADDR], magic, add, sh, shrva, d, unsigned))
    return out

def compare():
    import collections, os, pickle
    from ctx import Ctx
    c = Ctx()
    a = {r[0]: r for r in scan("s1")}
    b = {r[0]: r for r in scan("sc")}
    pairs = dict(c.pairs())
    tab = collections.Counter()
    sites = []
    for rva, r in a.items():
        r2 = b.get(pairs.get(rva))
        d2 = r2[5] if r2 else None
        tab[(r[5], d2, r[2], r2[2] if r2 else None)] += 1
        sites.append((r, r2))
    print("S1 divisor -> Crusader divisor (add-form S1, add-form SC): count")
    for (d1, d2, a1, a2), n in sorted(tab.items(), key=lambda kv: (-(kv[0][0] != kv[0][1] and kv[0][1] is not None), -kv[1])):
        if d1 != d2:
            print("   %8d -> %-8s x%-3d add %s/%s" % (d1, d2, n, a1, a2))
    with open(os.path.join(WORK, "divs.pkl"), "wb") as f:
        pickle.dump(sites, f)


if __name__ == "__main__" and "cmp" in sys.argv:
    compare()
elif __name__ == "__main__":
    for which in sys.argv[1:] or ["s1"]:
        res = scan(which)
        c = collections.Counter((d, add, sh, hex(m), u) for _, m, add, sh, _, d, u in res)
        print(which, "magic divisions:", len(res))
        for (d, add, sh, m, u), n in sorted(c.items(), key=lambda kv: -kv[1])[:45]:
            print("   divisor %-8d x%-4d magic=%s add=%s shift=%d %s" % (d, n, m, add, sh, "unsigned" if u else ""))

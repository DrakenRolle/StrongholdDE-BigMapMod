"""python immscan.py: object member offsets that the code loads as an immediate (mov reg, imm32 ; add reg, this)
instead of using them as a displacement. Lists immediates whose value equals an object-relative offset that moves
in the big layout and that are not patched yet."""
import bisect, collections, json, os, sys
import pelib
from pelib import *
import build_patch as bp

t = json.load(open(os.path.join(bp.OUTDIR, "patch_table.json")))
pe = PE(S1_DLL)
dis = disassemble(pe, "s1")
N = 800
gp, cum, tot = bp.layout(t, N, 0x30ee000)
cut = t["cut"]


def F(a):
    if a < cut:
        return a
    k = bisect.bisect_right(gp, a)
    return 0x30ee000 + (a - cut) + (cum[k - 1] if k else 0)


moved = collections.defaultdict(set)        # field value -> {(base, A)}
for fo, size, kind, A, base, cc, nip, tag in t["addr"]:
    if kind == 2 and F(A) - F(base) != A - base:
        moved[A - base - cc].add((base, A, cc))
patched = set(x[0] for x in t["addr"]) | set(x[0] for x in t["const"])
print("object-relative offsets that move: %d distinct values" % len(moved))
hits = 0
for fn in dis["funcs"]:
    lst = fn[2]
    for k, i in enumerate(lst):
        v = i[I_IMM]
        if v is None or i[I_IMMSZ] != 4 or v not in moved or i[I_MNEM] in ("call", "jmp") or i[I_MNEM].startswith("j"):
            continue
        fo = pe.off(i[I_ADDR] + i[I_IMMOFF])
        st = "patched" if fo in patched else "NOT PATCHED"
        if "all" not in sys.argv and fo in patched:
            continue
        hits += 1
        nxt = " ; ".join("%s %s" % (x[I_MNEM], x[I_OPSTR]) for x in lst[k + 1:k + 4])
        bases = sorted(set(b for b, a, c in moved[v]))
        print("%#09x  %-6s %-28s %s | objects %s | then: %s" % (i[I_ADDR], i[I_MNEM], i[I_OPSTR][:28], st, [hex(b) for b in bases][:3], nxt[:90]))
print("candidates:", hits)

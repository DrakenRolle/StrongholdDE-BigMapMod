"""python lay.py <addr_hex> [n_before] [n_after]  - layout intervals around an address (min length filter 16)"""
import bisect, os, pickle, sys
import pelib
W = pelib.WORK
L = pickle.load(open(os.path.join(W, "layout.pkl"), "rb"))
S = pickle.load(open(os.path.join(W, "symbols.pkl"), "rb"))
syms, grow = L["syms"], L["grow"]
refs, idx = S["refs"], S["idxrefs"]
a = int(sys.argv[1], 16); nb = int(sys.argv[2]) if len(sys.argv) > 2 else 12; na = int(sys.argv[3]) if len(sys.argv) > 3 else 6
minlen = int(sys.argv[4]) if len(sys.argv) > 4 else 64
i = bisect.bisect_right(syms, a) - 1
sel = [k for k in range(max(0, i - 400), min(len(syms) - 1, i + 400)) if syms[k + 1] - syms[k] >= minlen or k == i]
pos = sel.index(i)
for k in sel[max(0, pos - nb):pos + na + 1]:
    l = syms[k + 1] - syms[k]
    print("%s %#09x len %8d = %2d*T%+6d  refs=%3d idx=%3d %s" % ("=>" if k == i else "  ", syms[k], l, l // 80400, l % 80400, refs.get(syms[k], 0), idx.get(syms[k], 0), "GROW %s" % (grow[k],) if k in grow else ""))

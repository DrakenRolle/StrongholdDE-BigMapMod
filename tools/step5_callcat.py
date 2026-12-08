"""Step 5: catalogue calls that pass a static address together with a constant size (memset/memcpy/save style)."""
import collections
import pickle, os
import pelib
from ctx import Ctx
from pelib import *

c = Ctx()
for side in (c.s1,):
    rows = []
    for rva, (tgt, *args) in side.flow["callargs4"].items():
        objs = [(k, a[1]) for k, a in enumerate(args) if a and a[0] == "OBJ"]
        imms = [(k, a[1]) for k, a in enumerate(args) if a and a[0] == "IMM" and a[1] >= 400]
        if objs and imms:
            rows.append((rva, tgt, objs, imms))
    print(side.tag, "calls with static address + constant >= 400:", len(rows))
    bt = collections.Counter(r[1] for r in rows)
    print("  top targets:", [("%#x" % (t or 0), n) for t, n in bt.most_common(12)])
    cat = {}
    for rva, tgt, objs, imms in rows:
        for k, v in imms:
            for q, name in ((80400, "T"), (160000, "S"), (1600, "G"), (400, "N")):
                if v % q == 0:
                    for ko, addr in objs:
                        cat.setdefault(addr, set()).add((v, name, v // q, tgt))
                    break
    print("  static addresses passed with a map-quantum sized constant:", len(cat))
    hist = collections.Counter()
    for addr, st in cat.items():
        for v, name, k, tgt in st:
            hist[name] += 1
    print("  by quantum:", dict(hist))
    with open(os.path.join(pelib.WORK, "callcat_%s.pkl" % side.tag), "wb") as f:
        pickle.dump({"rows": rows, "cat": cat}, f)
    for addr in sorted(cat)[:70]:
        print("   %#09x  %s" % (addr, sorted((v, "%d%s" % (k, name), "%#x" % (t or 0)) for v, name, k, t in cat[addr])))

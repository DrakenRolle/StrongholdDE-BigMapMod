"""List the serializer calls (helper 0x4fa0 & friends) per calling function: (size, pointer) in order."""
import collections, sys
from ctx import Ctx
from pelib import *
c = Ctx()
side = c.s1 if len(sys.argv) < 2 or sys.argv[1] == "s1" else c.sc
targets = collections.Counter(v[0] for v in side.flow["callargs4"].values())
def val(side, caller, a):
    if a is None: return "?"
    if a[0] == "IMM": return "%d" % a[1]
    if a[0] == "OBJ": return "@%#x" % a[1]
    if a[0] == "THIS":
        t = side.this.get(caller)
        if t and len(t[0]) == 1: return "@%#x" % (next(iter(t[0])) + a[1])
        return "this+%#x" % a[1]
    return a[0]
want = [int(x, 16) for x in sys.argv[2:]] or [0x4fa0]
by_caller = collections.defaultdict(list)
for rva, (tgt, *args) in sorted(side.flow["callargs4"].items()):
    if tgt in want:
        by_caller[side.entry_of(rva)].append((rva, args))
print("callers of", [hex(w) for w in want], ":", sorted(((len(v), hex(k or 0)) for k, v in by_caller.items()), reverse=True)[:12])
tot = collections.Counter()
for caller, lst in sorted(by_caller.items(), key=lambda kv: -len(kv[1]))[:3]:
    print("== caller %#x: %d calls" % (caller or 0, len(lst)))
    line = []
    for rva, args in lst:
        line.append("(%s,%s,%s,%s)" % tuple(val(side, caller, a) for a in args))
    print("  " + " ".join(line))

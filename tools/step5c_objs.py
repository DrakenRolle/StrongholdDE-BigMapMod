import collections
from ctx import Ctx
from pelib import *
c = Ctx()
s = c.s1
# 1) singleton this objects
cnt = collections.Counter(); mx = collections.defaultdict(int)
for rva, (kind, v) in s.flow["memcls"].items():
    if kind == "this":
        t = s.this.get(s.entry_of(rva))
        if t and len(t[0]) == 1:
            x = next(iter(t[0])); cnt[x] += 1; mx[x] = max(mx[x], v)
print("singleton objects by #accesses (addr, n, max offset):")
for x, n in cnt.most_common(14):
    print("   %#09x  n=%5d  maxoff=%#x" % (x, n, mx[x]))
unres = collections.Counter()
for rva, (kind, v) in s.flow["memcls"].items():
    if kind == "this" and abs(v) >= 0x1000:
        t = s.this.get(s.entry_of(rva))
        if not (t and len(t[0]) == 1):
            unres[s.entry_of(rva)] += 1
print("this-relative accesses with |off|>=0x1000 in functions with unresolved/multi this: %d in %d functions" % (sum(unres.values()), len(unres)))
print("   top:", [("%#x" % (f or 0), n, sorted("%#x" % a for a in s.this[f][0])[:3] if f in s.this else None) for f, n in unres.most_common(10)])
# 2) all static addresses referenced in S1 (any resolution), offsets relative to known arrays
refs = collections.Counter()
for f in s.funcs:
    for i in f[2]:
        if i[I_MEMKIND]:
            a = s.addr_of(i)
            if a and s.dva <= a[0] < s.dva + s.dvsz:
                refs[a[0]] += 1
print("distinct static .data addresses referenced:", len(refs))
import bisect
keys = sorted(refs)
for base, size in ((0x261ad20, 160800), (0x22a7080, 160800), (0x23b9d60, 321600), (0x25cc4e0, 80400), (0x3ac470, 640000), (0x24b9800, 160800)):
    lo = bisect.bisect_left(keys, base - 4000); hi = bisect.bisect_left(keys, base + size + 4000)
    offs = [(k - base, refs[k]) for k in keys[lo:hi]]
    print("array %#x size %d: %d distinct ref offsets:" % (base, size, len(offs)), offs[:40])

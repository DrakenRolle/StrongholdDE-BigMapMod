"""python tiles.py <dll> <size>  - histogram of the tile records an engine sends for a new editor map"""
import collections, os, sys
dll, size = sys.argv[1], int(sys.argv[2])
src = open(os.path.join(os.path.dirname(os.path.abspath(__file__)), "harness.py"), encoding="utf-8").read().replace("\nmain()\n", "\n")
ns = {}
sys.argv = [sys.argv[0], dll, "none"]
exec(compile(src, "harness.py", "exec"), ns)
e = ns["Engine"](os.path.abspath(dll))
print("new map ->", e.new_map(size)[:2])
tot = collections.Counter(); f15 = collections.Counter(); f16 = collections.Counter(); types = collections.Counter()
first = []
for t in range(6):
    n = e.tick(size // 2, size // 2)
    m = e.mem
    for k in range(min(n, 400000)):
        b = k * 21
        types[m[b]] += 1
        if m[b] == m[0] or True:
            f15[(m[b], m[b + 15])] += 1
            if len(first) < 5 and t == 0: first.append([m[b + q] for q in range(21)])
            if m[b + 15] != 0 or True: f16[(m[b], m[b + 3], m[b + 4])] += 1
    print("tick %d: %d records" % (t, n))
print("record types:", types.most_common(6))
print("first records:"); [print("  ", r) for r in first]
print("(type, field15) top:", f15.most_common(6))
print("(type, field3, field4) top:", f16.most_common(8))

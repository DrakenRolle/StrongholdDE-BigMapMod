"""python stale.py <patched_dll> <size> <ticks>
Runs the patched engine and reports writes into the OLD (abandoned) part of .data - every such write comes
from a reference the patcher missed."""
import ctypes, json, os, struct, sys
dll, size, ticks = sys.argv[1], int(sys.argv[2]), int(sys.argv[3])
src = open(os.path.join(os.path.dirname(__file__), "harness.py"), encoding="utf-8").read().replace("\nmain()\n", "\n")
ns = {}
sys.argv = [sys.argv[0], dll, "none"]
exec(compile(src, "harness.py", "exec"), ns)
t = json.load(open(os.path.join(os.path.dirname(__file__), "..", "patch", "patch_table.json")))
e = ns["Engine"](os.path.abspath(dll))
base = e.dll._handle
cut, end = t["cut"], t["data_end"]
print("new map ->", e.new_map(size)[:2], flush=True)
for k in range(ticks):
    e.tick((k * 37) % e.size, (k * 53) % e.size)
buf = ctypes.string_at(base + cut, end - cut)
import re
runs = [(m.start(), m.end()) for m in re.finditer(rb"[^\x00]+(?:\x00{1,15}[^\x00]+)*", buf)]
print("non-zero runs in abandoned data: %d, bytes %d" % (len(runs), sum(b - a for a, b in runs)))
for a, b in runs[:40]:
    print("   %#09x..%#09x (%d bytes) %s" % (cut + a, cut + b, b - a, buf[a:min(b, a + 12)].hex()))

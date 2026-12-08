"""python _prof.py <dll> <N> [ticks] [objects]: sampling profile of the engine tick (which functions the time goes to).
A worker thread runs the ticks; the main thread suspends it every ~0.3 ms and records the instruction pointer."""
import bisect, collections, ctypes, os, sys, threading, time
dll, N = sys.argv[1], int(sys.argv[2])
ticks = int(sys.argv[3]) if len(sys.argv) > 3 else 150
nobj = int(sys.argv[4]) if len(sys.argv) > 4 else 0
HERE = os.path.dirname(os.path.abspath(__file__))
src = open(os.path.join(HERE, "harness.py"), encoding="utf-8").read().replace("\nmain()\n", "\n")
ns = {}
sys.argv = [sys.argv[0], dll, "none"]
exec(compile(src, "harness.py", "exec"), ns)
import pelib
from pelib import *
c_int = ctypes.c_int
e = ns["Engine"](os.path.abspath(dll))
base = e.dll._handle
e.new_map(N)
c = N // 2
for t in range(5):
    e.tick(c, c)
if nobj:
    import random
    rnd = random.Random(1)
    for i in range(nobj):
        while True:
            fx, fy = rnd.random(), rnd.random()
            if abs(fx - .5) + abs(fy - .5) < .44:
                break
        x, y = int(fx * N), int(fy * N)
        item, brush, mice = ((41, 3, (1, 3)), (112, 0, (1,)), (270, 0, (3,)), (220, 0, (1, 3)), (12, 2, (1, 3)), (53, 0, (1,)))[i % 6]
        e.dll.DLL_StartMapAction(c_int(item))
        e.action(item, x, y, brush, 1, False, True, 0)
        for m in mice:
            e.action(item, x, y, brush, 1, False, False, m)
        e.action(0, x, y, 0, 1, False, False, 0)
        e.tick(x, y)
import subprocess, tempfile
k32 = ctypes.WinDLL("kernel32")
size = ns["_state"]["size"]
out = os.path.join(tempfile.gettempdir(), "bigmap_prof_%d.txt" % os.getpid())
sp = subprocess.Popen([sys.executable, os.path.join(HERE, "_sampler.py"), str(k32.GetCurrentThreadId()), str(base), str(size), out],
                      stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True)
sp.stdout.readline()
paint = [int(v) for v in os.environ["PAINT"].split(",")] if os.environ.get("PAINT") else None   # PAINT=mapper,brush
if paint:
    e.dll.DLL_StartMapAction(c_int(paint[0]))
    e.action(paint[0], c - 50, c - 20, paint[1], 1, False, False, 1)
a = time.perf_counter()
for t in range(ticks):
    if paint:
        e.action(paint[0], c - 50 + t % 100, c - 20 + (t // 2) % 40, paint[1], 1, False, False, 2)
        e.tick(c, c)
    else:
        e.tick(c + (t * 7) % 40 - 20, c + (t * 5) % 40 - 20)
dt = time.perf_counter() - a
sp.stdin.write("stop\n")
sp.stdin.flush()
sp.wait()
rips = collections.Counter()
outside = total = 0
for line in open(out):
    v = int(line)
    total += 1
    if v < 0:
        outside += 1
    else:
        rips[v] += 1
os.remove(out)
state = {"dt": dt}
callers = collections.Counter()
pe = PE(S1_DLL)
dis = disassemble(pe, "s1")
X = FuncIndex(dis)
byf = collections.Counter()
hot = collections.defaultdict(collections.Counter)
for rip, n in rips.items():
    k = X.find(rip)
    f = dis["funcs"][k][0] if k is not None else -1
    byf[f] += n
    hot[f][rip] += n
inimg = sum(rips.values())
print("%s N=%d: %d ticks in %.2f s = %.2f ms/tick; %d samples, %d in the engine, %d outside (python/ctypes/system)" % (os.path.basename(dll), N, ticks, state["dt"], state["dt"] * 1000 / ticks, total, inimg, outside))
for f, n in byf.most_common(14):
    top = ", ".join("%#x:%d" % (r, m) for r, m in hot[f].most_common(3))
    print("   %5.1f%%  chunk %#08x   hottest: %s" % (100.0 * n / max(inimg, 1), f, top))
print("   callers (first return addresses on the stack):")
for cs, n in callers.most_common(8):
    print("   %5.1f%%  %s" % (100.0 * n / max(inimg, 1), " <- ".join("%#x" % v for v in cs)))

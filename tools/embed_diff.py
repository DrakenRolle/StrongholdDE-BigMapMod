"""python embed_diff.py <orig.dll> <patched.dll> <N> [mapsize] [ticks]

Embedding check: a map of <mapsize> created in the original engine (stride 400) and in the patched engine
(stride N) must contain the same tiles; in the big engine the map just sits (N-400)/2 further in.
Every tile layer of the save/load descriptor table is compared tile by tile through the coordinate lookup."""
import bisect
import ctypes
import json
import os
import struct
import sys

import numpy as np

a_dll, b_dll, N = sys.argv[1], sys.argv[2], int(sys.argv[3])
size = int(sys.argv[4]) if len(sys.argv) > 4 else 400
ticks = int(sys.argv[5]) if len(sys.argv) > 5 else 0
HERE = os.path.dirname(os.path.abspath(__file__))
src = open(os.path.join(HERE, "harness.py"), encoding="utf-8").read().replace("\nmain()\n", "\n")
ns = {}
sys.argv = [sys.argv[0], a_dll, "none"]
exec(compile(src, "harness.py", "exec"), ns)
import build_patch as bp
import pelib

t = json.load(open(os.path.join(HERE, "..", "patch", "patch_table.json")))
gp, cum, tot = bp.layout(t, N, 0x30ee000)
raw = open(b_dll, "rb").read(4096)
pe_ = struct.unpack_from("<I", raw, 0x3C)[0]
nsec = struct.unpack_from("<H", raw, pe_ + 6)[0]
sec = pe_ + 24 + struct.unpack_from("<H", raw, pe_ + 20)[0]
new_rva = [struct.unpack_from("<I", raw, sec + k * 40 + 12)[0] for k in range(nsec) if raw[sec + k * 40:sec + k * 40 + 7] == b".bigmap"][0]


def F(a):
    if a < t["cut"]:
        return a
    k = bisect.bisect_right(gp, a)
    return new_rva + (a - t["cut"]) + (cum[k - 1] if k else 0)


pe = pelib.PE(pelib.S1_DLL)
layers = []
for k in range(60):
    ptr, flag, sz, ident, _ = struct.unpack("<QIIII", pe.read(0x38F210 + k * 24, 24))
    if not ptr:
        break
    if sz % 80400 == 0:
        layers.append((ptr - pe.imagebase, sz // 80400))
A = ns["Engine"](os.path.abspath(a_dll))
B = ns["Engine"](os.path.abspath(b_dll))
print("new map:", A.new_map(size)[:2], B.new_map(size)[:2])
for k in range(ticks):
    A.tick(200, 200)
    B.tick(N // 2, N // 2)
ba, bb = A.dll._handle, B.dll._handle
TA, TB = 80400, N * (N // 2 + 1)
lookA = np.frombuffer(ctypes.string_at(ba + 0x3AC470, 160000 * 4), dtype=np.int32).reshape(400, 400)
lookB = np.frombuffer(ctypes.string_at(bb + F(0x3AC470), N * N * 4), dtype=np.int32).reshape(N, N)
off = (N - 400) // 2
subB = lookB[off:off + 400, off:off + 400]
valid = (lookA != 0)
print("valid coordinates: original %d, patched (same window) %d, both %d" % (valid.sum(), (subB != 0).sum(), (valid & (subB != 0)).sum()))
# is the diamond itself embedded consistently? tile index order must be preserved
ia = lookA[valid]
ib = subB[valid]
print("lookup embedding monotone:", bool(np.all(np.diff(ib[np.argsort(ia)]) > 0)), " patched indices in range:", int(ib.min()), int(ib.max()), "of", TB)
bad = 0
for ptr, es in layers:
    dt = {1: np.uint8, 2: np.uint16, 4: np.uint32}.get(es)
    if dt is None:
        a = np.frombuffer(ctypes.string_at(ba + ptr, TA * es), dtype=np.uint8).reshape(TA, es)
        b = np.frombuffer(ctypes.string_at(bb + F(ptr), TB * es), dtype=np.uint8).reshape(TB, es)
        diff = np.any(a[ia] != b[ib], axis=1)
    else:
        a = np.frombuffer(ctypes.string_at(ba + ptr, TA * es), dtype=dt)
        b = np.frombuffer(ctypes.string_at(bb + F(ptr), TB * es), dtype=dt)
        diff = a[ia] != b[ib]
    n = int(diff.sum())
    if n:
        bad += 1
        k = int(np.argmax(diff))
        ys, xs = np.nonzero(valid)
        print("layer %#09x (%d bytes/tile): %6d of %d tiles differ; first at (x=%d,y=%d): original %s patched %s" % (
            ptr, es, n, len(ia), xs[k], ys[k], a[ia[k]], b[ib[k]]))
    else:
        print("layer %#09x (%d bytes/tile): identical" % (ptr, es))
print("layers that differ: %d of %d" % (bad, len(layers)))

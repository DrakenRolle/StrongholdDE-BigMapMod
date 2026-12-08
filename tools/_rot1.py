"""python _rot1.py <dll> <N> <rot>: one rotation per process (see _rot.py)."""
import ctypes, sys
import numpy as np
import _winhook as W
dll, N, rot = sys.argv[1], int(sys.argv[2]), int(sys.argv[3])
h = N // 2
c_int = ctypes.c_int


def unity_row(x, y):
    if rot == 2:
        X, Y = y - 1, N - x
    elif rot == 4:
        X, Y = N - x - 1, N - y - 1
    elif rot == 6:
        X, Y = N - y, x - 1
    else:
        X, Y = x, y
    return X + Y - h


e, win = W.load(dll)
e.new_map(N)
win[0], win[1] = 0, 0
e.tick(h, h)
if rot:
    print("SetMapRotation ->", e.dll.DLL_SetMapRotation(c_int(rot), c_int(h), c_int(h)))
for t in range(4):
    e.tick(h, h)
print("rotation %d:" % rot)
for a, b in ((h - 30, h - 20), (h + 100, h + 110), (40, 50)):
    win[0], win[1] = a, b
    rows = []
    for t in range(2):
        n = e.tick(h, h)
        r = W.records(e, n)
        r = r[r[:, 0] == 0]
        rows += [unity_row(int(x), int(y)) for x, y in zip(r[:, 1], r[:, 2])]
    rows = np.array(rows)
    if len(rows):
        print("   engine rows %d..%d -> %d tiles, game rows %d..%d (offset %d..%d)" % (
            a, b - 1, len(rows), rows.min(), rows.max(), rows.min() - a, rows.max() - (b - 1)))
    else:
        print("   engine rows %d..%d -> no tiles" % (a, b - 1))

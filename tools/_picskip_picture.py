"""Is the picture the game shows the same with pictures left out?

    python _picskip_picture.py <n> <all|move|open|rotate> <ticks> [fastB]

Two engines on test/out/user_prototyp.map (SH_1200.dll): A makes a picture on every tick (reference), B one every n
ticks with the plugin's rule (_picskip_common.Policy). Both get the same row window on every tick:
  all     all rows
  move    a 200-row window that scrolls down, rests, scrolls up, rests, then jumps between two places every tick
          (so the window changes on drawn and on picture-less ticks)
  open    a window that opens from 20 rows to the whole map and closes again
  rotate  all rows; the map is rotated (DLL_SetMapRotation, as GameMap.setMapRotation) every 50 ticks, the game
          side modelled like GameMap.processTestMap (the buffer with PlayState.rotateHappened clears every sprite
          and the tile picture); B follows the plugin's rule (no skipping from the request until 12 pictures later)
fastB: B also has the fast change hash (A never).

'Same' with fewer pictures: at every tick on which B makes a picture, everything B has received so far (tiles in the
rows of the current window without fields 8,9,10,19,20; objects in the fields the game reads; the radar) must equal
what A has received so far. Whitecaps (type 6) are counted apart: their animation advances per picture.
Tiles that were inside the window only on ticks B made no picture on are never sent to B (counted, not a failure:
the window only matters on ticks that make a picture).

Results (Dec 2026): n = 2, 3, 5, 8 x all/move/open, 300 ticks: 0 failed checks; fastB n = 1: 0 failed and also 0
whitecap differences.
"""
import struct, sys, time
import ctypes
import numpy as np
import _picskip_common as C

ROT_OFF = 1338                     # PlayStateReturnData.rotateHappened (short)


def window(scen, t):
    if scen in ("all", "rotate"):
        return 0, C.EVERY
    if scen == "move":
        p = t % 100
        c = (300 + 7 * p if p < 40 else 580 if p < 50 else 580 - 11 * (p - 50) if p < 75 else 305 if p < 90
             else 900 if p % 2 else 200)
        return c - 100, c + 100
    if scen == "open":
        p = t % 120
        h = 10 + 25 * p if p < 60 else 10 + 25 * (120 - p)
        return (0, C.EVERY) if h >= 700 else (600 - h, 600 + h)
    raise SystemExit("scenario: all, move, open or rotate")


def main():
    n, scen, T = int(sys.argv[1]), sys.argv[2], int(sys.argv[3])
    fastB = "fastB" in sys.argv[4:]
    A, B = C.Eng("ppa"), C.Eng("ppb", fast=fastB)
    for E in (A, B):
        assert E.e.load_save(C.USERMAP)[0] == 1
        E.pending = False
    pol = C.Policy(n)
    checks, bad, whitecaps = 0, [], 0
    times = [0.0, 0.0]
    for t in range(T):
        w = window(scen, t)
        A.window(*w)
        B.window(*w)
        if scen == "rotate" and t % 50 == 49:
            for E in (A, B):
                E.pending = True
                E.e.dll.DLL_SetMapRotation(ctypes.c_int((t // 50 + 1) % 4), ctypes.c_int(600), ctypes.c_int(600))
            pol.hold()
        skip = pol.skip()
        before = B.frame
        for i, (E, s) in enumerate(((A, False), (B, skip))):
            a = time.perf_counter()
            E.tick(skip=s, acc=False)
            times[i] += time.perf_counter() - a
            if E.pending and struct.unpack_from("<h", E.ret(ROT_OFF + 2), ROT_OFF)[0] > 0:
                E.pending = False
                E.pic.clear()
            E.pic.add(E.records())
        drawn = B.frame != before
        pol.done(drawn)
        if not drawn:
            continue
        rows = None if w[1] >= C.EVERY else w
        td, od = C.cmp_pics(A.pic, B.pic, rows=rows, skip_types=(6,))
        _, od6 = C.cmp_pics(A.pic, B.pic, rows=(0, 0))
        whitecaps += any(k[0] == 6 for k in od6)
        rd = int((A.radar() != B.radar()).sum())
        checks += 1
        if td or od or rd:
            bad.append((t, len(td), len(od), rd, C.obj_summary(A.pic, B.pic, od)))
    never = int((A.pic.tset & ~B.pic.tset).sum())
    print("n=%d %s%s T=%d: %d checks on B's pictures, %d failed; checks with whitecap differences %d; tiles never sent "
          "to B (in the window only on its picture-less ticks) %d; engine time A %.1f s B %.1f s; pictures A %d B %d"
          % (n, scen, " fastB" if fastB else "", T, checks, len(bad), whitecaps, never, times[0], times[1], A.frame, B.frame))
    for b in bad[:12]:
        print("   FAIL tick %d: tiles %d objects %d radar bytes %d %s" % b)


if __name__ == "__main__":
    main()

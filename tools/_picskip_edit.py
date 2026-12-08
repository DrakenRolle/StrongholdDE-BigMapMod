"""Editor painting with the fast-painting hook AND pictures left out: is the shown picture the same?

    python _picskip_edit.py <N> <K> <n> [nohook]

A editing session of tools/_edsess.py (strokes of many tools and three placements on a new N x N map) in two engines
with the paint hook (tools/_painthook.py), driven as the plugin does: after each release PaintHook.Flush (the two
pass flags + 'everything changed'). A makes a picture on every tick; B leaves out the K ticks right after every flush
and otherwise makes a picture every n ticks (n = 1: on all other ticks). K >= 3 makes the next stroke start before B's
next picture. nohook: the same without the paint hook (control: what picture skip alone does in the editor).

At every tick on which B makes a picture: everything B has received (all tiles without fields 8,9,10,19,20, objects
without whitecaps, radar) must equal what A has received, except one-shot editor marks: tile field 7 (floatColour,
brush outline / highlight tint) and fields 15,16 (placement ghost, which also replaces the image) are sent for one
picture and cleared by the draw (tiles+0xa0cc0 overlay), so B shows a mark A sent on one of B's picture-less ticks
in its next picture and drops it afterwards. Such tiles are counted apart, with the longest run of B pictures a
tile showed a different mark. Anything else is a failure.

Results (Dec 2026, N = 1200): K in 1,3,8 x n in 1,3,8: 0 failures; marks differ at most 1 picture (2 for n = 8,
also without the hook); the pass the flush asks for (0x43ad0) runs in the simulation part of the tick.
"""
import ctypes, sys
import numpy as np
import _picskip_common as C

MARK = [C.Picture.TKEEP.index(f) for f in (7, 15, 16)]


def main():
    N, K, n = int(sys.argv[1]), int(sys.argv[2]), int(sys.argv[3])
    hook = "nohook" not in sys.argv[4:]
    A, B = C.Eng("pea", paint=hook), C.Eng("peb", paint=hook)
    for E in (A, B):
        E.e.new_map(N)
    st = {"t": 0, "owe": 0, "since": 0, "checks": 0, "bad": [], "marks": 0, "mark_checks": 0, "mark_age": 0,
          "force": False}
    emits, age = {}, {}             # tile -> values A sent on B's picture-less ticks; tile -> pictures with a mark diff
    c = N // 2

    def tick():
        skip = False
        if st["t"] >= 12:
            if st["owe"] > 0:
                skip = True
                st["owe"] -= 1
            else:
                skip = st["since"] + 1 < n and not st["force"]
        A.tick(c, c)
        B.tick(c, c, skip=skip)
        st["t"] += 1
        if skip:
            st["since"] += 1
            ra = A.records()
            for r in ra[ra[:, 0] == 0][:, C.Picture.TKEEP].tolist():
                emits.setdefault((r[1], r[2]), set()).add(tuple(r))
            return
        st["since"] = 0
        td, od = C.cmp_pics(A.pic, B.pic, skip_types=(6,))
        rd = int((A.radar() != B.radar()).sum())
        st["checks"] += 1
        real, marks = [], []
        for q in td:
            a, b = A.pic.tv[q[1], q[0]], B.pic.tv[q[1], q[0]]
            other = [i for i in np.nonzero(a != b)[0].tolist() if i not in MARK]
            if tuple(b.tolist()) in emits.get(q, ()):
                other = []
            (real if other or A.pic.tset[q[1], q[0]] != B.pic.tset[q[1], q[0]] else marks).append(q)
        mset = set(marks)
        for q in marks:
            age[q] = age.get(q, 0) + 1
        for q in [q for q in age if q not in mset]:
            del age[q]
        st["marks"] += len(marks)
        st["mark_checks"] += bool(marks)
        st["mark_age"] = max([st["mark_age"]] + list(age.values()))
        if real or od or rd:
            st["bad"].append((st["t"] - 1, len(real), len(od), rd))
        emits.clear()

    def action(item, x, y, brush, preview, kind):
        for E in (A, B):
            E.e.action(item, x, y, brush, 1, False, preview, kind)

    def start(item):
        for E in (A, B):
            E.e.dll.DLL_StartMapAction(ctypes.c_int(item))

    def flush():
        if hook:
            A.ph.flush()
            B.ph.flush()
        st["owe"] = K

    def stroke(item, brush, x0, y0, dx, dy, steps=8):
        start(item)
        action(item, x0, y0, brush, False, 1)
        for s in range(1, steps + 1):
            tick()
            action(item, x0 + dx * s, y0 + dy * s, brush, False, 2)
        tick()
        action(item, x0 + dx * steps, y0 + dy * steps, brush, False, 3)
        flush()
        for t in range(3):
            tick()

    def place(item, x, y):
        start(item)
        action(item, x, y, 1, True, 0)
        action(item, x, y, 1, False, 1)
        action(item, x, y, 1, False, 0)
        action(0, x, y, 0, False, 0)
        flush()
        for t in range(2):
            tick()

    for t in range(14):
        tick()
    stroke(2, 4, c - 40, c - 20, 3, 1)             # raise
    stroke(36, 5, c - 30, c - 30, 2, 3)            # mountain
    stroke(14, 3, c - 45, c + 5, 4, -2)            # river
    stroke(4, 4, c + 10, c - 25, 1, 3)             # sea
    stroke(3, 4, c - 35, c - 18, 3, 1)             # lower
    stroke(37, 3, c + 20, c + 10, -3, 1)           # hill
    stroke(10, 3, c - 20, c + 20, 3, 0)            # rocky
    stroke(17, 3, c + 5, c + 25, 2, 1)             # marsh
    stroke(6, 3, c - 50, c - 40, 3, 0)             # forest
    stroke(23, 4, c - 30, c - 28, 3, 2)            # equalise
    stroke(5, 3, c + 12, c - 20, 1, 2)             # land into the sea
    place(206, c - 60, c)                          # big rock
    place(41, c - 62, c + 6)                       # oak
    place(220, c - 64, c + 10)                     # deer
    stroke(2, 6, c - 5, c + 40, 3, 1)
    st["owe"] = 0
    for t in range(2 * n):
        tick()
    st["force"] = True
    tick()
    td, od = C.cmp_pics(A.pic, B.pic, skip_types=(6,))
    print("%sN=%d K=%d n=%d: %d ticks, pictures A %d B %d; checks on B's pictures %d, failed %d %s; one-shot marks: %d "
          "tile differences on %d checks, at most %d pictures in a row; at the end (B drew last) tiles differ %d, "
          "objects %d" % ("" if hook else "NO PAINT HOOK ", N, K, n, st["t"], A.frame, B.frame, st["checks"],
                          len(st["bad"]), st["bad"][:5], st["marks"], st["mark_checks"], st["mark_age"], len(td), len(od)))


if __name__ == "__main__":
    main()

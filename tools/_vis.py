"""python _vis.py <dll> <map> <ticks> full|win [delay]: what would the game have on screen?
Emulates the game's tile and object tables from the engine's records while the view scrolls (and jumps) over the
map, and prints one digest per tick of everything in the rows the game shows.  With 'win' the engine gets the row
window the plugin would set (computed from the view <delay> ticks earlier, default 2).  Two runs must print the same."""
import hashlib, math, sys
import _winhook as W
dll, mp, ticks, mode = sys.argv[1], sys.argv[2], int(sys.argv[3]), sys.argv[4]
delay = int(sys.argv[5]) if len(sys.argv) > 5 else 2
e, win = W.load(dll)
e.load_map(mp)
N = e.size
h = N // 2
VIEW = 68                      # rows on a 1080p screen at normal zoom
tiles, objs = {}, {}           # (x, y) -> record ; (type, id) -> record
history = []
import os, pickle
DUMP = set(int(x) for x in os.environ.get('DUMP', '').split(',') if x)
dump = {}
TRACK = tuple(int(x) for x in os.environ.get('TRACK', '0:0').split(':'))
UNIT = int(os.environ.get('UNIT', '0'))
UBASE = int(os.environ.get('UBASE', '0x293f320'), 16)
T0, T1 = (int(x) for x in os.environ.get('TRACKT', '0:0').split(':'))


def view(t):
    """centre tile of the view: scrolling fast, with a jump every 150 ticks"""
    k = t // 150
    cx = int(h + (h - 60) * math.sin(k * 2.1 + (t % 150) / 40.0))
    cy = int(h + (h - 60) * math.cos(k * 1.3 + (t % 150) / 55.0))
    return cx, cy


OBJ = {1: 1, 2: 2, 3: 3, 4: 4, 8: 8, 9: 8}
# the record fields the game reads (GameMap.processTestMap); the others are leftovers in the buffer
FIELDS = {0: (3, 4, 5, 6, 7, 11, 12, 13, 14, 15, 16, 17, 18), 1: (3, 4, 5, 7, 11), 2: (3, 4, 5, 7, 8, 9, 11, 12, 13, 14, 16, 17, 18, 19, 20),
          3: (3, 4, 5, 7, 8, 9, 11, 12, 20), 4: (3, 4, 5, 7, 8, 9, 11, 12, 17, 18), 8: (3, 4, 5, 7, 8, 9, 11, 12)}
FIX = os.environ.get('FIX', '0') == '1'
import ctypes, struct
import numpy as np


def code_target(rva, opcode):
    b = ctypes.string_at(e.base + rva, len(opcode) + 4)
    assert b[:len(opcode)] == opcode, (hex(rva), b.hex())
    return struct.unpack_from("<i", b, len(opcode))[0]


UNITS = 0x1e34d + 7 + code_target(0x1e34d, bytes.fromhex("488d3d"))
OUT = 0x1e339 + 7 + code_target(0x1e339, bytes.fromhex("488d0d"))
FRAME = OUT + code_target(0x11ecda, bytes.fromhex("ff83"))
STAMPS = OUT + code_target(0x11d7de, bytes.fromhex("428984a3"))
print("units %#x output %#x frame counter %#x unit stamps %#x" % (UNITS, OUT, FRAME, STAMPS), file=sys.stderr)
NU = 3000
fade = np.ctypeslib.as_array((ctypes.c_int32 * (NU * 261)).from_address(e.base + UNITS)).reshape(NU, 261)[:, 0x300 // 4]
alive = np.ctypeslib.as_array((ctypes.c_int16 * (NU * 522)).from_address(e.base + UNITS)).reshape(NU, 522)[:, 0x324 // 2]
stamps = np.ctypeslib.as_array((ctypes.c_int32 * NU).from_address(e.base + STAMPS))
frame = ctypes.c_int32.from_address(e.base + FRAME)
fixed = [0, 0]


def fade_pass(apply):
    idx = np.nonzero((fade > 1) & (alive != 0) & (stamps != frame.value))[0]
    idx = idx[idx > 0]
    fixed[0] += len(idx)
    fixed[1] += int(((fade > 1) & (alive != 0)).sum())
    if apply:
        fade[idx] -= 1


for t in range(ticks):
    cx, cy = view(t)
    row = cx + cy - h + 1
    top, bottom = max(1, row - VIEW // 2 - 2), min(N, row + VIEW // 2 + 4)
    history.append((top, bottom))
    if mode == "win":
        a, b = history[max(0, t - delay)]
        margin = 32 + (b - a) // 4
        win[0], win[1] = a - margin, b + 53 + margin
    n = e.tick(cx, cy)
    fade_pass(FIX)
    if UNIT and T0 <= t <= T1:
        import ctypes, struct
        u = ctypes.string_at(e.base + UBASE + 0x414 * UNIT, 0x414)
        f = lambda o, c="h": struct.unpack_from("<" + c, u, o)[0]
        print("UNIT t%d: type %d alive %d vis(+300) %d x %d y %d anim(+29c) %d img(+2a4) %d +2a8 %d +2f2 %d scr(+2ae) %d  md5-without-2ae %s" % (
            t, f(0xda - 0x2c8 + 0x2c8) if False else f(0x2a4), f(0x324), f(0x300, "i"), f(0x35c), f(0x35e), f(0x29c, "i"), f(0x2a4), f(0x2a8, "i"), f(0x2f2), f(0x2ae),
            hashlib.md5(u[:0x2ae] + u[0x2b0:]).hexdigest()[:8]), file=sys.stderr)
    for r in W.records(e, n).tolist():
        ty = r[0]
        if ty == 0:
            tiles[(r[1], r[2])] = tuple(r[k] for k in FIELDS[0])
        elif ty in OBJ:
            key = (OBJ[ty], r[10] + (r[19] * 10000 if ty == 4 else 0))
            if key == TRACK and T0 <= t <= T1:
                print("TRACK t%d view rows %d..%d window %s: %s" % (t, top, bottom + 52, (win[0], win[1]) if mode == "win" else "-", r[:13]), file=sys.stderr)
            if r[3] == 0:
                objs.pop(key, None)
            else:
                objs[key] = (r[1], r[2]) + tuple(r[k] for k in FIELDS[OBJ[ty]]) + ((ty,) if ty in (8, 9) else ())
        elif ty == 7:
            key = (7, r[1] + r[2] * 4096)
            if r[3] == 0:
                objs.pop(key, None)
            else:
                objs[key] = (r[1], r[2], r[3], r[4], r[5], r[8])
        elif ty == 6:
            key = (6, r[1] + r[2] * 4096)
            if r[4] < 0:
                objs.pop(key, None)
            else:
                objs[key] = (r[1], r[2], r[4])
    lo, hi = top, bottom + 52
    vt = sorted((k, v) for k, v in tiles.items() if lo <= k[0] + k[1] - h + 1 <= hi)
    vo = sorted((k, v) for k, v in objs.items() if lo <= v[0] + v[1] - h + 1 <= hi)
    if t in DUMP:
        dump[t] = (vt, vo)
    print("%d %d %d %d %s %d %s %d" % (t, top, bottom, len(vt), hashlib.md5(repr(vt).encode()).hexdigest()[:12],
                                  len(vo), hashlib.md5(repr(vo).encode()).hexdigest()[:12], t % 150))

if dump:
    pickle.dump(dump, open(os.environ['DUMPFILE'], 'wb'))
print("fade pass: %d unit-ticks with a running countdown, %d of them not drawn%s" % (fixed[1], fixed[0], " (counted down by the pass)" if FIX else ""), file=sys.stderr)

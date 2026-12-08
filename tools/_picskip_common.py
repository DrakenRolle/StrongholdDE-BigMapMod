"""Shared helpers of the picture-skip checks (_picskip_sim.py, _picskip_picture.py, _picskip_edit.py).

Several engines run side by side in one process: each Eng loads its own copy of an engine DLL (copied to
%TEMP%/picskip_dll under a unique name), so their static data are independent (the engine links its C runtime
statically). Every Eng carries the row window hook (as tools/_winhook.py) and the FINAL picture hook of the mod
(tools/_pichook.py = mod/src/PictureHook.cs), optionally with the fast hash and the editor paint hook
(tools/_painthook.py).

    E = Eng("tag", dll="SH_1200.dll", fast=False, paint=False)
    E.e.load_map(path) / E.e.load_save(path) / E.e.new_map(N)      harness.py Engine
    E.window(r0, r1)                                                 rows drawn (EVERY = all)
    E.tick(cx, cy, skip=True)                                        one DLL_RunTick, picture left out if skip
    E.pic                                                            what the game holds after all returned buffers
"""
import bisect, ctypes, json, os, pickle, shutil, struct, sys
import numpy as np

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
TEST = os.path.join(ROOT, "test")
OUT = os.path.join(TEST, "out")
MAPS = os.path.join(os.path.dirname(ROOT), "Stronghold 1 Definitive Edition_Data", "StreamingAssets", "Maps")
USERMAP = os.path.join(OUT, "user_prototyp.map")
if HERE not in sys.path:
    sys.path.insert(0, HERE)
import _winhook, _painthook, _pichook   # noqa: E402

EVERY = 1 << 30
# fields GameMap.processTestMap reads per object record type (decomp/GameMap.cs ~889-1150)
USED = {1: {1, 2, 3, 4, 5, 7, 10, 11}, 2: {1, 2, 3, 4, 5, 7, 8, 9, 10, 11, 12, 13, 14, 16, 17, 18, 19, 20},
        3: {1, 2, 3, 4, 5, 7, 8, 9, 10, 11, 12, 20}, 4: {1, 2, 3, 4, 5, 7, 8, 9, 10, 11, 12, 17, 18, 19},
        6: {1, 2, 4}, 7: {1, 2, 3, 4, 5, 8}, 8: {1, 2, 3, 4, 5, 8, 9, 10}, 9: {1, 2, 3, 4, 5, 8, 9, 10}}

_k32 = ctypes.WinDLL("kernel32")
_k32.VirtualAlloc.restype = ctypes.c_void_p
_k32.VirtualAlloc.argtypes = [ctypes.c_void_p, ctypes.c_size_t, ctypes.c_uint32, ctypes.c_uint32]
_k32.VirtualProtect.argtypes = [ctypes.c_void_p, ctypes.c_size_t, ctypes.c_uint32, ctypes.POINTER(ctypes.c_uint32)]
_harness = None


def cave_near(base, image_size, size=0x1000):
    """Executable memory within rel32 reach, first above the image, then below (as RowWindow.Allocate). Windows
    sometimes loads a DLL copy near the top of the address space, where nothing is free above it."""
    a = (base + image_size + 0xFFFF) & ~0xFFFF
    for k in range(0x6000):
        p = _k32.VirtualAlloc(a + k * 0x10000, size, 0x3000, 0x40)
        if p:
            return p
    a = (base & ~0xFFFF) - 0x10000
    for k in range(0x6000):
        p = _k32.VirtualAlloc(a - k * 0x10000, size, 0x3000, 0x40)
        if p:
            return p
    raise RuntimeError("no free memory near the engine")


def _write(addr, raw):
    old = ctypes.c_uint32()
    _k32.VirtualProtect(addr, len(raw), 0x40, ctypes.byref(old))
    ctypes.memmove(addr, raw, len(raw))
    _k32.VirtualProtect(addr, len(raw), old.value, ctypes.byref(old))


def _pichook_with_cave(e, cave, fast):
    """_pichook.Hook searches for its cave only above the image; hand it the one found by cave_near instead
    (its code is not changed)."""
    class K32:
        def __getattr__(self, name):
            return getattr(_k32, name)

        @staticmethod
        def VirtualAlloc(*a):
            return cave

    class Ctypes:
        def __getattr__(self, name):
            return getattr(ctypes, name)

        @staticmethod
        def WinDLL(name):
            return K32()
    real = _pichook.ctypes
    _pichook.ctypes = Ctypes()
    try:
        return _pichook.Hook(e, fast_hash=fast)
    finally:
        _pichook.ctypes = real


def dll_copy(name, tag):
    d = os.path.join(os.environ.get("TEMP", OUT), "picskip_dll")
    os.makedirs(d, exist_ok=True)
    src = os.path.join(TEST, name)
    dst = os.path.join(d, "%s_%s.dll" % (os.path.splitext(name)[0], tag))
    if not os.path.exists(dst) or os.path.getsize(dst) != os.path.getsize(src):
        shutil.copyfile(src, dst)
    return dst


class Eng:
    def __init__(self, tag, dll="SH_1200.dll", fast=False, paint=False):
        global _harness
        if _harness is None:
            src = open(os.path.join(HERE, "harness.py"), encoding="utf-8").read().replace("\nmain()\n", "\n")
            _harness = {}
            exec(compile(src, "harness.py", "exec"), _harness)
        e = self.e = _harness["Engine"](os.path.abspath(dll_copy(dll, tag)))
        e.base, e.image_size = e.dll._handle, _harness["_state"]["size"]
        # row window hook (the code of tools/_winhook.py)
        assert ctypes.string_at(e.base + _winhook.HOOK, 4) == bytes.fromhex("85d20f8e")
        cave = cave_near(e.base, e.image_size)
        code = _winhook.build(cave, cave + 16, e.base)
        ctypes.memmove(cave + 16, code, len(code))
        self.win = (ctypes.c_int32 * 4).from_address(cave)
        self.win[0], self.win[1], self.win[2], self.win[3] = 0, EVERY, 0, 0
        _write(e.base + _winhook.HOOK, b"\xe9" + struct.pack("<i", cave + 16 - (e.base + _winhook.HOOK + 5)) + b"\x90" * 3)
        self.hook = _pichook_with_cave(e, cave_near(e.base, e.image_size), fast)
        self.ph = None
        if paint:
            self.ph = _painthook.Hook(e)
            self.ph.enabled.value = 1
        out = 0x1e339 + 7 + struct.unpack("<i", ctypes.string_at(e.base + 0x1e339 + 3, 4))[0]
        self.output_rva = out
        self.pic = Picture()
        self.mouse = (-1, -1)
        self.n = 0

    @property
    def frame(self):
        return self.hook.picture

    def window(self, r0, r1):
        self.win[0], self.win[1] = r0, r1

    def tick(self, cx=600, cy=600, skip=False, paused=False, fskip=False, acc=True):
        """One engine tick as EngineInterface.run makes it; acc: add the returned records to self.pic."""
        e = self.e
        self.hook.skip.value = 1 if skip else 0
        F, c_int = ctypes.c_bool(False), ctypes.c_int
        e.clock[0] += 17
        n = e.dll.DLL_RunTick(e.mem, e.radar, F, c_int(self.mouse[0]), c_int(self.mouse[1]), F, F, F, e.ret,
                              ctypes.c_bool(paused), F, F, F, F, F, F, F, c_int(0), c_int(0), c_int(e.view[0]),
                              c_int(e.view[1]), c_int(124), c_int(124), c_int(0), c_int(1), F, c_int(cx), c_int(cy),
                              e.chores, e.sel, ctypes.c_bool(fskip), c_int(0), c_int(0))
        self.n = n
        if acc:
            self.pic.add(self.records(n))
        return n

    def records(self, n=None):
        n = self.n if n is None else n
        if n <= 0:
            return np.zeros((0, 21), np.int16)
        return np.ctypeslib.as_array(self.e.mem)[:n * 21].reshape(n, 21).copy()

    def ret(self, size=0xA00):
        return ctypes.string_at(ctypes.addressof(self.e.ret), size)

    def radar(self):
        return np.ctypeslib.as_array(self.e.radar).copy()

    def sections(self):
        """writable sections of the image: [(rva, size)]"""
        b = self.e.base
        pe = struct.unpack_from("<I", ctypes.string_at(b + 0x3C, 4))[0]
        nsec = struct.unpack_from("<H", ctypes.string_at(b + pe + 6, 2))[0]
        opt = struct.unpack_from("<H", ctypes.string_at(b + pe + 20, 2))[0]
        r = []
        for i in range(nsec):
            hdr = ctypes.string_at(b + pe + 24 + opt + 40 * i, 40)
            vsz, va = struct.unpack_from("<II", hdr, 8)
            if struct.unpack_from("<I", hdr, 36)[0] & 0x80000000:
                r.append((va, vsz))
        return r

    def mem(self, va, size):
        return np.ctypeslib.as_array((ctypes.c_uint8 * size).from_address(self.e.base + va))


class Policy:
    """The plugin's rule (PicturePolicy.Schedule with a fixed n): no skipping for HOLD pictures after a map start
    and after hold() (rotation); otherwise a picture when n-1 ticks went by without one."""
    HOLD = 12

    def __init__(self, n):
        self.n, self.holding, self.since = n, self.HOLD, 0

    def hold(self):
        self.holding = self.HOLD

    def skip(self):
        return self.n > 1 and self.holding <= 0 and self.since + 1 < self.n

    def done(self, picture):
        if picture:
            self.since = 0
            self.holding = max(0, self.holding - 1)
        else:
            self.since += 1


class Picture:
    """What the game holds after applying every returned buffer: tiles (without fields 8,9,10,19,20, which the game
    does not read for tiles), objects in the fields GameMap.processTestMap reads (deleted ones removed), counts of
    the other record types."""
    TKEEP = [i for i in range(21) if i not in (8, 9, 10, 19, 20)]
    S = 1200

    def __init__(s):
        s.tv = np.zeros((s.S, s.S, len(s.TKEEP)), np.int16)
        s.tset = np.zeros((s.S, s.S), bool)
        s.objs, s.other = {}, {}

    def clear(s):
        """what GameMap.finishPendingRotate leaves (sprites gone; tiles are rewritten by the rotated picture)"""
        s.objs.clear()
        s.tset[:] = False

    def add(s, a):
        if not len(a):
            return
        t0 = a[a[:, 0] == 0]
        if len(t0):
            x, y = t0[:, 1].astype(int), t0[:, 2].astype(int)
            s.tv[y, x] = t0[:, s.TKEEP]
            s.tset[y, x] = True
        for r in a[a[:, 0] != 0].tolist():
            t = r[0]
            if t in USED:
                key = (t, r[1], r[2]) if t in (6, 7) else (4, r[10], r[19]) if t == 4 else (t, r[10])
                if (r[4] < 0) if t == 6 else (r[3] == 0):
                    s.objs.pop(key, None)
                else:
                    s.objs[key] = tuple(r[i] if i in USED[t] else 0 for i in range(21))
            else:
                s.other[t] = s.other.get(t, 0) + 1


_rows = None


def cmp_pics(A, B, rows=None, skip_types=()):
    """(differing tiles as (x, y), differing object keys). rows=(r0, r1): only tiles of these engine rows
    (rotation 0 on a 1200 map: engine row = x + y - 599, see tools/_rot1.py)."""
    global _rows
    if _rows is None:
        yy, xx = np.mgrid[0:Picture.S, 0:Picture.S]
        _rows = xx + yy - 599
    d = (A.tset != B.tset) | (A.tv != B.tv).any(axis=2)
    if rows is not None:
        d &= (_rows >= rows[0]) & (_rows < rows[1])
    ys, xs = np.nonzero(d)
    oa = {k: v for k, v in A.objs.items() if k[0] not in skip_types}
    ob = {k: v for k, v in B.objs.items() if k[0] not in skip_types}
    return list(zip(xs.tolist(), ys.tolist())), [k for k in set(oa) | set(ob) if oa.get(k) != ob.get(k)]


def obj_summary(A, B, od):
    c = {}
    for k in od:
        what = "onlyA" if k not in B.objs else "onlyB" if k not in A.objs else "diff"
        c[(k[0], what)] = c.get((k[0], what), 0) + 1
    return c


def diff_mask(A, B, va, size):
    """bytes of section (va, size) where engines A and B differ, not counting qwords that point into the respective
    images at the same offset (each copy has its own base)"""
    a, b = A.mem(va, size), B.mem(va, size)
    d = a != b
    n8 = size // 8
    qi = np.nonzero(d[:n8 * 8].reshape(n8, 8).any(axis=1))[0]
    if len(qi):
        qa = a[:n8 * 8].view(np.uint64)[qi].astype(np.int64) - np.int64(A.e.base)
        qb = b[:n8 * 8].view(np.uint64)[qi].astype(np.int64) - np.int64(B.e.base)
        same = (qa == qb) & (qa >= 0) & (qa < A.e.image_size)
        for k in qi[same].tolist():
            d[k * 8:k * 8 + 8] = False
    return d


class Names:
    """Names differing addresses of a patched engine after the ORIGINAL engine's variables (work/layout.pkl,
    patch/patch_table.json, as tools/build_patch.py lays them out): 'unit+0x2ae', 'var 0x3a7d2c', ..."""

    def __init__(self, N):
        import build_patch as bp, pelib
        self.table = json.load(open(os.path.join(bp.OUTDIR, "patch_table.json")))
        pe = pelib.PE(pelib.S1_DLL)
        salign = struct.unpack_from("<I", pe.data, pe.opt + 32)[0]
        self.new_rva = (pe.sizeofimage + salign - 1) // salign * salign
        self.size = pe.sizeofimage
        self.syms = pickle.load(open(os.path.join(pelib.WORK, "layout.pkl"), "rb"))["syms"]
        self.gp, self.cum, _ = bp.layout(self.table, N, self.new_rva)
        self.units = (self.fwd(0x293f320), self.fwd(0x293f320) + 3000 * 0x414)
        self.output = (self.fwd(0x597ca0), self.fwd(0xafbbac))

    def fwd(self, a):
        cut = self.table["cut"]
        if a < cut:
            return a
        k = bisect.bisect_right(self.gp, a)
        return self.new_rva + (a - cut) + (self.cum[k - 1] if k else 0)

    def inv(self, t):
        if t < self.table["cut"]:
            return t
        a, b = self.table["cut"], self.size
        while a < b:
            m = (a + b) // 2
            if self.fwd(m) <= t:
                a = m + 1
            else:
                b = m
        return a - 1

    def label(self, t):
        if self.units[0] <= t < self.units[1]:
            return "unit+%#x" % ((t - self.units[0]) % 0x414)
        o = self.inv(t)
        k = bisect.bisect_right(self.syms, o) - 1
        return "var %#x" % (self.syms[k] if k >= 0 else 0)

"""Stand-alone test harness: drives a StrongholdDE engine DLL directly (no game, no Unity).

    python harness.py <dll> new <size> <ticks> [save <file>]     new editor map, run ticks
    python harness.py <dll> map <file.map> <ticks>               load a map to play, run ticks
    python harness.py <dll> load <file> <ticks>                  load a save/map written by 'save'

Prints one line per stage and a digest of everything the engine returned, so two DLLs can be compared.
Each invocation is one process; a crash shows up as a non-zero exit code.
"""
import ctypes
import hashlib
import os
import sys

# The game folder (its StreamingAssets are read, nothing is written there). Set BIGMAP_GAME if yours is elsewhere.
GAME = os.environ.get("BIGMAP_GAME") or r"D:\Steam\steamapps\common\Stronghold Definitive Edition"
STREAMING = os.path.join(GAME, "Stronghold 1 Definitive Edition_Data", "StreamingAssets")
OUT = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "test", "out")
c_int, c_bool, c_void_p = ctypes.c_int, ctypes.c_bool, ctypes.c_void_p


def u16(s):
    b = s.encode("utf-16-le")
    return ctypes.create_string_buffer(b, len(b) + 2), len(b)


class _ExcRecord(ctypes.Structure):
    _fields_ = [("code", ctypes.c_uint32), ("flags", ctypes.c_uint32), ("rec", c_void_p), ("addr", c_void_p),
                ("nparams", ctypes.c_uint32), ("info", ctypes.c_uint64 * 15)]


class _ExcPointers(ctypes.Structure):
    _fields_ = [("rec", ctypes.POINTER(_ExcRecord)), ("ctx", c_void_p)]


_REGS = ["rax", "rcx", "rdx", "rbx", "rsp", "rbp", "rsi", "rdi", "r8", "r9", "r10", "r11", "r12", "r13", "r14", "r15", "rip"]
_state = {"base": 0, "size": 0, "seen": False}


@ctypes.WINFUNCTYPE(ctypes.c_long, ctypes.POINTER(_ExcPointers))
def _veh(ep):
    rec = ep.contents.rec.contents
    if rec.code == 0xC0000005 and not _state["seen"]:
        _state["seen"] = True
        base = _state["base"]
        regs = (ctypes.c_uint64 * 17).from_address(ep.contents.ctx + 0x78)

        def rel(v):
            return "img+%#x" % (v - base) if base <= v < base + _state["size"] else "%#x" % v
        print("CRASH access violation at %s, %s address %s" % (rel(rec.addr or 0), "write" if rec.info[0] else "read", rel(rec.info[1])), flush=True)
        print("   " + " ".join("%s=%s" % (n, rel(regs[k])) for k, n in enumerate(_REGS)), flush=True)
        rsp = regs[4]
        stack = (ctypes.c_uint64 * 400).from_address(rsp)
        rets = [v - base for v in stack if base + 0x1000 <= v < base + 0x186000]
        print("   return addresses on stack:", " ".join("%#x" % r for r in rets[:14]), flush=True)
    return 0


class Engine:
    def __init__(self, path):
        self.dll = ctypes.CDLL(path)
        _state["base"] = self.dll._handle
        import struct as _st
        raw = open(path, "rb").read(4096)
        pe = _st.unpack_from("<I", raw, 0x3C)[0]
        _state["size"] = _st.unpack_from("<I", raw, pe + 24 + 56)[0]
        k32 = ctypes.WinDLL("kernel32")
        k32.AddVectoredExceptionHandler.restype = c_void_p
        k32.AddVectoredExceptionHandler(1, _veh)
        self._hook_clock(path, k32)
        # same formula as Bridge.Configure for the largest supported size (1200): 21 * (tiles + 150000) shorts
        self.mem = (ctypes.c_short * (21 * (1200 * 601 + 150000)))()
        self.radar = (ctypes.c_ubyte * (1200 * 1200 * 4))()
        self.ret = (ctypes.c_ubyte * (4 << 20))()
        self.chores = (ctypes.c_ubyte * 1000000)()
        self.sel = (c_int * 3000)()
        self.lret = (c_int * 64)()
        self.h = hashlib.sha256()
        self.h2 = hashlib.sha256()
        self.size = 400
        self.view = (64, 48)    # screenTilesWide, screenTilesHigh as the game passes them (they grow when zooming out)
        os.makedirs(OUT, exist_ok=True)
        a, la = u16(STREAMING)
        b, lb = u16(os.path.join(OUT, "autosave"))
        c, lc = u16(OUT)
        self.dll.DLL_SetPath(a, la, b, lb, c, lc)

    def _hook_clock(self, path, k32):
        """Replace the engine's clock imports by a deterministic clock (advanced by the harness per tick)."""
        import struct as _st
        self.clock = [100000]
        raw = open(path, "rb").read()
        pe = _st.unpack_from("<I", raw, 0x3C)[0]
        nsec = _st.unpack_from("<H", raw, pe + 6)[0]
        opt = pe + 24
        sec = opt + _st.unpack_from("<H", raw, pe + 20)[0]
        secs = [_st.unpack_from("<IIII", raw, sec + k * 40 + 8) for k in range(nsec)]

        def off(rva):
            for vsz, va, rsz, rptr in secs:
                if va <= rva < va + max(vsz, rsz):
                    return rptr + rva - va
        imp = _st.unpack_from("<I", raw, opt + 120)[0]
        clock = self.clock

        @ctypes.WINFUNCTYPE(ctypes.c_uint32)
        def f_ms():
            return clock[0] & 0xFFFFFFFF

        @ctypes.WINFUNCTYPE(ctypes.c_int, ctypes.POINTER(ctypes.c_int64))
        def f_qpc(p):
            p[0] = clock[0] * 10000
            return 1

        @ctypes.WINFUNCTYPE(None, ctypes.POINTER(ctypes.c_int64))
        def f_ft(p):
            p[0] = 133500000000000000 + clock[0] * 10000
        self._keep = (f_ms, f_qpc, f_ft)
        repl = {"timeGetTime": f_ms, "GetTickCount": f_ms, "QueryPerformanceCounter": f_qpc, "GetSystemTimeAsFileTime": f_ft}
        k32.VirtualProtect.argtypes = [c_void_p, ctypes.c_size_t, ctypes.c_uint32, ctypes.POINTER(ctypes.c_uint32)]
        o = off(imp)
        base = self.dll._handle
        while True:
            ilt, _, _, nrva, iat = _st.unpack_from("<IIIII", raw, o)
            if not nrva:
                break
            p = off(ilt or iat)
            k = 0
            while True:
                ent = _st.unpack_from("<Q", raw, p + 8 * k)[0]
                if not ent:
                    break
                if not ent >> 63:
                    q = off(ent & 0x7FFFFFFF) + 2
                    name = raw[q:raw.index(b"\0", q)].decode()
                    if name in repl:
                        slot = base + iat + 8 * k
                        old = ctypes.c_uint32()
                        k32.VirtualProtect(slot, 8, 0x04, ctypes.byref(old))
                        ctypes.c_uint64.from_address(slot).value = ctypes.cast(repl[name], c_void_p).value
                        k32.VirtualProtect(slot, 8, old.value, ctypes.byref(old))
                k += 1
            o += 20

    def new_map(self, size, game_type=0):
        self.dll.DLL_SetMPRandSeed(c_int(12345))
        self.dll.DLL_PreInitMap_Editor(c_int(size), c_int(game_type), c_bool(False), c_bool(False), self.lret)
        self.dll.DLL_SetMPRandSeed(c_int(12345))
        self.size = self.lret[1]
        return list(self.lret[:14])

    def load_map(self, path):
        f, lf = u16(path)
        n, ln = u16(os.path.basename(path))
        self.dll.DLL_SetMPRandSeed(c_int(12345))
        r = self.dll.DLL_LoadMapToPlay(c_int(-1), f, lf, self.lret, c_bool(False), n, ln, c_bool(False), c_int(0), c_int(0))
        self.dll.DLL_SetMPRandSeed(c_int(12345))
        self.size = self.lret[1]
        return r, list(self.lret[:14])

    def load_save(self, path, editor=True):
        f, lf = u16(path)
        self.dll.DLL_SetMPRandSeed(c_int(12345))
        r = self.dll.DLL_LoadSaveGame(f, lf, self.lret, c_bool(editor))
        self.dll.DLL_SetMPRandSeed(c_int(12345))
        self.size = self.lret[1]
        return r, list(self.lret[:14])

    def save(self, path, map_save=True):
        f, lf = u16(path)
        c = self.size // 2
        return self.dll.DLL_SaveSaveGame(f, lf, c_int(c), c_int(c), c_int(c), c_int(c), c_bool(False), c_bool(False), c_bool(map_save))

    def action(self, action, x, y, brush=1, player=1, ingame=False, constructing=False, mouse=1):
        return self.dll.DLL_MapAction(c_int(action), c_int(x), c_int(y), c_int(brush), c_int(player), c_bool(ingame), c_bool(constructing), c_int(mouse))

    def tick(self, cx=None, cy=None, paused=False):
        c = self.size // 2
        cx = c if cx is None else cx
        cy = c if cy is None else cy
        F = c_bool(False)
        self.clock[0] += 17
        n = self.dll.DLL_RunTick(self.mem, self.radar, c_bool(getattr(self, "flat", False)), c_int(-1), c_int(-1), F, F, F, self.ret, c_bool(paused),
                                 F, F, F, F, F, F, F, c_int(0), c_int(0), c_int(self.view[0]), c_int(self.view[1]),
                                 c_int(124), c_int(124), c_int(0), c_int(1), F, c_int(cx), c_int(cy),
                                 self.chores, self.sel, F, c_int(0), c_int(0))
        self.h.update(n.to_bytes(4, "little", signed=True))
        if n > 0:
            self.h.update(bytes(memoryview(self.mem).cast("B")[:min(n, 871200) * 42]))
        self.h2.update(bytes(self.ret[:4096]))
        return n


def main():
    dll, cmd = sys.argv[1], sys.argv[2]
    e = Engine(os.path.abspath(dll))
    print("loaded", os.path.basename(dll), flush=True)
    if cmd == "new":
        size, ticks = int(sys.argv[3]), int(sys.argv[4])
        print("new map ->", e.new_map(size), flush=True)
    elif cmd == "map":
        ticks = int(sys.argv[4])
        print("load map ->", e.load_map(sys.argv[3]), flush=True)
    else:
        ticks = int(sys.argv[4])
        print("load save ->", e.load_save(sys.argv[3]), flush=True)
    counts = []
    step = max(1, e.size // 5)
    for t in range(ticks):
        # move the view around so that every part of the map gets rendered
        cx = (t * 37) % max(1, e.size)
        cy = (t * 53) % max(1, e.size)
        counts.append(e.tick(cx, cy))
        if t % max(1, ticks // 5) == 0:
            print("  tick %d -> %d" % (t, counts[-1]), flush=True)
    print("ticks done: min %d max %d" % (min(counts), max(counts)), flush=True)
    if "paint" in sys.argv:
        k = int(sys.argv[sys.argv.index("paint") + 1])
        r = []
        for q in range(0, e.size, max(1, e.size // 16)):
            r.append(e.action(k, q, q, 3))
            r.append(e.action(k, q, e.size - 1 - q, 3))
            e.tick(q, q)
        print("paint action %d ->" % k, r[:8], flush=True)
        for t in range(20):
            e.tick((t * 91) % e.size, (t * 17) % e.size)
    if "save" in sys.argv:
        p = os.path.join(OUT, sys.argv[sys.argv.index("save") + 1])
        r = e.save(p)
        print("save ->", r, os.path.getsize(p) if os.path.exists(p) else "no file", flush=True)
    print("digest tiles %s state %s" % (e.h.hexdigest()[:20], e.h2.hexdigest()[:12]), flush=True)


main()

"""python outwatch.py <dll> <size>  - which engine instructions write the tile records into the output buffer"""
import collections, ctypes, os, sys
dll, size = sys.argv[1], int(sys.argv[2])
src = open(os.path.join(os.path.dirname(os.path.abspath(__file__)), "harness.py"), encoding="utf-8").read().replace("\nmain()\n", "\n")
ns = {}; sys.argv = [sys.argv[0], dll, "none"]
exec(compile(src, "harness.py", "exec"), ns)
e = ns["Engine"](os.path.abspath(dll))
base = e.dll._handle
e.new_map(size)
buf = ctypes.addressof(e.mem)
plo = (buf + 0xFFF) & ~0xFFF; phi = plo + 0x2000
k32 = ctypes.WinDLL("kernel32")
k32.VirtualProtect.argtypes = [ctypes.c_void_p, ctypes.c_size_t, ctypes.c_uint32, ctypes.POINTER(ctypes.c_uint32)]
old = ctypes.c_uint32(); hits = collections.Counter(); stacks = {}
ExcP = ns["_ExcPointers"]; armed = [True]
@ctypes.WINFUNCTYPE(ctypes.c_long, ctypes.POINTER(ExcP))
def veh(ep):
    rec = ep.contents.rec.contents; ctx = ep.contents.ctx
    if rec.code == 0xC0000005 and plo <= rec.info[1] < phi:
        rip = (rec.addr or 0) - base
        hits[rip] += 1
        if rip not in stacks:
            rsp = ctypes.c_uint64.from_address(ctx + 0x98).value
            st = (ctypes.c_uint64 * 300).from_address(rsp)
            stacks[rip] = [v - base for v in st if base + 0x1000 <= v < base + 0x186000][:8]
        k32.VirtualProtect(plo, phi - plo, 0x04, ctypes.byref(old))
        ctypes.c_uint32.from_address(ctx + 0x44).value |= 0x100
        return -1
    if rec.code == 0x80000004 and armed[0]:
        k32.VirtualProtect(plo, phi - plo, 0x02, ctypes.byref(old)); return -1
    return 0
k32.AddVectoredExceptionHandler.restype = ctypes.c_void_p
k32.AddVectoredExceptionHandler(1, veh)
k32.VirtualProtect(plo, phi - plo, 0x02, ctypes.byref(old))
n = e.tick(size // 2, size // 2)
armed[0] = False; k32.VirtualProtect(plo, phi - plo, 0x04, ctypes.byref(old))
print("tick ->", n)
for rip, c in hits.most_common(6):
    print("  writer img+%#x x%d  stack: %s" % (rip, c, " ".join("%#x" % s for s in stacks[rip])))

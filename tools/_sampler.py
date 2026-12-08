"""Helper of _prof.py: python _sampler.py <thread_id> <base> <size> <out_file> - samples the instruction pointer of a
thread in another process until a line arrives on stdin, then writes 'rip_offset ret1 ret2' lines."""
import ctypes, sys, threading, time
tid, base, size, out = int(sys.argv[1]), int(sys.argv[2]), int(sys.argv[3]), sys.argv[4]
k32 = ctypes.WinDLL("kernel32")
k32.OpenThread.restype = ctypes.c_void_p
k32.OpenThread.argtypes = [ctypes.c_uint32, ctypes.c_int, ctypes.c_uint32]
k32.SuspendThread.argtypes = [ctypes.c_void_p]
k32.ResumeThread.argtypes = [ctypes.c_void_p]
k32.GetThreadContext.argtypes = [ctypes.c_void_p, ctypes.c_void_p]
k32.VirtualAlloc.restype = ctypes.c_void_p
k32.VirtualAlloc.argtypes = [ctypes.c_void_p, ctypes.c_size_t, ctypes.c_uint32, ctypes.c_uint32]
h = k32.OpenThread(0x1FFFFF, 0, tid)
ctxp = k32.VirtualAlloc(None, 4096, 0x3000, 0x04)
stop = []
threading.Thread(target=lambda: (sys.stdin.readline(), stop.append(1)), daemon=True).start()
print("ready", flush=True)
rows = []
while not stop:
    time.sleep(0.0002)
    if k32.SuspendThread(h) == 0xFFFFFFFF:
        break
    ctypes.c_uint32.from_address(ctxp + 0x30).value = 0x10000B
    if k32.GetThreadContext(h, ctxp):
        rows.append(ctypes.c_uint64.from_address(ctxp + 0xF8).value)
    k32.ResumeThread(h)
with open(out, "w") as f:
    for rip in rows:
        f.write("%d\n" % (rip - base if base <= rip < base + size else -1))

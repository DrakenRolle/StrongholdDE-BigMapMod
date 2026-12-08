"""python _sidecmp.py <a.mem> <b.mem> <c.mem> [skip_lo skip_hi]: memory positions where c differs from a although the
two reference runs a and b agree (a, b: full draw; c: row window).  Optional range to leave out (the output object)."""
import struct, sys
import numpy as np


def read(p):
    d, out, o = open(p, "rb").read(), {}, 0
    while o < len(d):
        name, va, vsz = struct.unpack_from("<8sII", d, o)
        out[name.rstrip(b"\0").decode()] = (va, np.frombuffer(d, dtype=np.uint8, count=vsz, offset=o + 16))
        o += 16 + vsz
    return out


A, B, C = (read(p) for p in sys.argv[1:4])
skip = (int(sys.argv[4], 16), int(sys.argv[5], 16)) if len(sys.argv) > 5 else None
for name in A:
    va, a = A[name]
    b, c = B[name][1], C[name][1]
    noise = a != b
    diff = (a != c) & ~noise
    idx = np.nonzero(diff)[0]
    if skip:
        idx = idx[(idx + va < skip[0]) | (idx + va >= skip[1])]
    print("%s (rva %#x, %d bytes): %d bytes differ between the two full runs, %d more with the window" % (
        name, va, len(a), int(noise.sum()), len(idx)))
    if len(idx):
        # group into ranges
        brk = np.nonzero(np.diff(idx) > 64)[0]
        starts = np.concatenate(([idx[0]], idx[brk + 1]))
        ends = np.concatenate((idx[brk], [idx[-1]]))
        for s, t in list(zip(starts, ends))[:60]:
            n = int(((idx >= s) & (idx <= t)).sum())
            print("   rva %#x..%#x  %d bytes  a=%s c=%s" % (va + s, va + t, n, bytes(a[s:s + 12]).hex(), bytes(c[s:s + 12]).hex()))
        if len(starts) > 60:
            print("   ... %d ranges in total" % len(starts))

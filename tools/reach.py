"""Reachability of code chunks from the DLL's exports, entry point and code pointers stored in data.
reachable(pe, dis) -> set of chunk start rvas (dis['funcs'][k][0])."""
import bisect
import struct
import pelib
from pelib import *


def reachable(pe, dis, func_of=None):
    """func_of: chunk start -> function entry (chunks of one function are reachable together)."""
    funcs = dis["funcs"]
    starts = [f[0] for f in funcs]
    _, tva, tvsz, _, _, _ = pe.sec[".text"]

    def chunk(rva):
        k = bisect.bisect_right(starts, rva) - 1
        if k >= 0 and funcs[k][0] <= rva < funcs[k][1]:
            return k
        return None

    roots = set(pe.exports().values())
    roots.add(struct.unpack_from("<I", pe.data, pe.opt + 16)[0])
    for r in pe.relocs():
        v = pe.u64(r) - pe.imagebase
        if tva <= v < tva + tvsz:
            roots.add(v)
    # RVA tables in .text (jump tables) are covered by the direct-jump propagation of their dispatch block
    seen = set()
    work = []
    for r in roots:
        k = chunk(r)
        if k is not None and k not in seen:
            seen.add(k)
            work.append(k)
    groups = {}
    if func_of:
        for k, f in enumerate(funcs):
            groups.setdefault(func_of.get(f[0], f[0]), []).append(k)
    while work:
        k = work.pop()
        if func_of:
            for k2 in groups.get(func_of.get(funcs[k][0], funcs[k][0]), ()):
                if k2 not in seen:
                    seen.add(k2)
                    work.append(k2)
        for i in funcs[k][2]:
            t = i[I_TARGET]
            if t is None or not (tva <= t < tva + tvsz):
                continue
            k2 = chunk(t)
            if k2 is not None and k2 not in seen:
                seen.add(k2)
                work.append(k2)
    return set(funcs[k][0] for k in seen), roots


if __name__ == "__main__":
    pe = PE(S1_DLL)
    dis = disassemble(pe, "s1")
    r, roots = reachable(pe, dis)
    tot = len(dis["funcs"])
    ni = sum(len(f[2]) for f in dis["funcs"])
    nr = sum(len(f[2]) for f in dis["funcs"] if f[0] in r)
    print("roots %d, chunks reachable %d of %d, instructions %d of %d" % (len(roots), len(r), tot, nr, ni))
    for a in (0x1c200, 0x1c262, 0x14fd0, 0x1c6d0, 0x21580, 0xa95b0, 0xaab70, 0xa0fd0, 0xa64b0, 0x83310, 0x11f9d0, 0xadb05, 0xaeda3, 0x84720, 0x8a790, 0xb82c0, 0x2c8c3, 0x334ec):
        k = bisect.bisect_right([f[0] for f in dis["funcs"]], a) - 1
        print("   %#x chunk %#x reachable=%s" % (a, dis["funcs"][k][0], dis["funcs"][k][0] in r))

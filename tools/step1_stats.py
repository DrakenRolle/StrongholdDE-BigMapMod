"""Step 1: disassemble both DLLs (cached) and print basic statistics."""
import collections
import time

import pelib
from pelib import *


def stats(name, pe, dis):
    funcs = dis["funcs"]
    npd = sum(1 for f in funcs if f[3])
    nins = sum(len(f[2]) for f in funcs)
    bad = sum(1 for f in funcs for i in f[2] if i[I_MNEM] == "(bad)")
    print("%s: %d function chunks (%d with unwind info, %d leaf/gap), %d instructions, %d undecodable bytes"
          % (name, len(funcs), npd, len(funcs) - npd, nins, bad))
    _, dva, dvsz, _, drsz, _ = pe.sec[".data"]
    _, rva, rvsz, _, _, _ = pe.sec[".rdata"]
    _, tva, tvsz, _, _, _ = pe.sec[".text"]
    rip_data = ib_cand = ib_lea = rip_text = 0
    ibfuncs = 0
    for b, e, ins, is_pd in funcs:
        has_ib = False
        for i in ins:
            if i[I_MEMKIND] == 1 and i[I_TARGET] is not None:
                if i[I_TARGET] == 0:
                    ib_lea += 1
                    has_ib = True
                elif dva <= i[I_TARGET] < dva + dvsz:
                    rip_data += 1
            elif i[I_MEMKIND] == 2 and i[I_DISP] is not None and i[I_DISPSZ] == 4:
                if rva <= i[I_DISP] < dva + dvsz or tva <= i[I_DISP] < tva + tvsz:
                    ib_cand += 1
        ibfuncs += has_ib
    print("   rip-relative refs into .data: %d | lea reg,[__ImageBase]: %d in %d functions | disp32 that look like RVAs: %d"
          % (rip_data, ib_lea, ibfuncs, ib_cand))


t = time.time()
s1, d1, sc, d2 = pelib.load_both()
print("loaded in %.1fs" % (time.time() - t))
stats("S1DE", s1, d1)
stats("SCDE", sc, d2)
print("relocs: S1DE %d, SCDE %d" % (len(s1.relocs()), len(sc.relocs())))

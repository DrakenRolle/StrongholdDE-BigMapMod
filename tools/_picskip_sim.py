"""Does leaving pictures out (or the fast change hash) change the game? Simulation memory and save files.

    python _picskip_sim.py <dll> <map> <ticks> <spec> [check_every]

  map:  'user' = test/out/user_prototyp.map, otherwise a file of the game's Maps folder; loaded as a playable game.
  spec: comma separated engines, e.g. 1,1,4,8,1f: number = one picture every n ticks with the plugin's rule
        (_picskip_common.Policy: the first 12 pictures are never left out), suffix f = with the fast hash.
        The first two must be plain '1': the reference and a second reference whose differences to the first are
        process noise (heap pointers, wall-clock stamps) and are not counted.

All engines get the same calls (all rows drawn; view centre and mouse tile wander over the map). At every check the
writable static memory of each engine is compared with the reference, noise removed. Differences inside the output
object (the picture protocol: hashes, stamps, lists) are counted apart; the rest is grouped by unit field / original
variable and labelled with what is known about it (KNOWN below, from the disassembly). An unknown label is a finding.
At the end (the last tick is picture-less for every skipping engine) every engine saves the game; each save is loaded
into a fresh engine and compared right after loading (= what the save files contain) and after 200 drawn ticks.
Saves are written to test/out/picskip_*.sav.

Results (Dec 2026, SH_1200 user map 2400 ticks, SH_400 'Castle on fire' / 'Castillo de Loarre Siege' / 'Fougeres
Castle Inv' 3000 ticks, n = 4, 8, fast hash n = 1): only KNOWN labels; the loaded saves differ in unit+0x2ae (and the
save writer's offset tables), which the first drawn tick after loading rewrites.
"""
import math, os, sys, time
import numpy as np
import _picskip_common as C

# what the remaining differences are (original addresses; see work/zoom/impl_verify/NOTES.md for the evidence)
KNOWN = {
    "unit+0x2ae": "draw-only: written by the draw 0x1e2c5 (and 0xbcce4), no reader in the engine; saved with the unit",
    "unit+0x2af": "high byte of the unit+0x2ae word",
    "unit+0x300": "fade counter: set by the simulation, read and counted down only by the draw (and RowHook's fade pass)",
    "var 0x3a7d2c": "ambient sound pass 0x1d00 (skipped call 0x2fd0) - own state", "var 0x3a7d30": "ambient 0x1d00",
    "var 0x3a7d34": "ambient 0x1d00", "var 0x3a7d38": "ambient 0x1d00", "var 0x3a7d3c": "ambient 0x19f0",
    "var 0x3a7d40": "ambient 0x19f0", "var 0x3a7d44": "ambient 0x19f0", "var 0x3a7cb8": "ambient 0x1d00",
    "var 0x3a7cc0": "ambient 0x1d00", "var 0x3a7ccc": "ambient 0x1d00", "var 0x3a7cd0": "ambient 0x1d00",
    "var 0x2d29c4": "ambient 0x1d00", "var 0x2d29cc": "ambient 0x19f0",
    "var 0x3ac434": "draw scratch (0x1c6d0, tile emitter)", "var 0x3ac438": "draw scratch (0x1c6d0, tile emitter)",
    "var 0x4843a0": "simulation's save/restore copy of the current unit (0x105880): holds its unit+0x2ae",
    "var 0x30da04c": "sound object 0x30d7170+0x2edc: volume set by the ambient pass (0xaab0)",
    "var 0x30da050": "sound object 0x30d7170+0x2ee0: volume set by the ambient pass (0xaab0)",
    "var 0x30d71a0": "sound object 0x30d7170+0x30",
    "var 0x1f82134": "save writer 0x1f81f50+0x1e4: section sizes of the last file written/read",
    "var 0x1f825e4": "save writer 0x1f81f50+0x694: section offsets of the last file written/read",
}
# C runtime (code 0x15xxxx-0x17xxxx) and heap state: differs between any two engines
NOISE_PREFIX = ("var 0x30db", "var 0x30dae18", "var 0x3a72f0", "var 0x3a6ef0")


def known(label, sample):
    if label in KNOWN:
        return "known"
    if label.startswith(NOISE_PREFIX):
        return "C runtime"
    # wall-clock stamps (timeGetTime) differ by a few ms between engines and slip through the noise filter
    if all(abs(a - b) == 1 for a, b in sample):
        return "stamp?"
    return "UNKNOWN"


def main():
    dll, mapname, T, spec = sys.argv[1], sys.argv[2], int(sys.argv[3]), sys.argv[4].split(",")
    check = int(sys.argv[5]) if len(sys.argv) > 5 else 500
    assert spec[0] == "1" and spec[1] == "1", "the first two engines must be plain references"
    path = C.USERMAP if mapname == "user" else os.path.join(C.MAPS, mapname)
    tag = "%x" % (abs(hash((dll, mapname))) % 0xFFFF)

    def make(name, s):
        E = C.Eng(name, dll=dll, fast=s.endswith("f"))
        E.spec, E.policy = s, C.Policy(int(s.rstrip("f")))
        return E
    Es = [make("ps%s_%d" % (tag, i), s) for i, s in enumerate(spec)]
    for E in Es:
        assert E.e.load_map(path)[0] == 1
    N = Es[0].e.size
    names = C.Names(N)
    secs = Es[0].sections()
    print("%s %s N=%d spec %s, %d ticks" % (dll, mapname, N, spec, T), flush=True)

    def compare(title, Es):
        ref, noise = Es[0], Es[1]
        nz = sum(int(C.diff_mask(ref, noise, va, size).sum()) for va, size in secs)
        print("%s: noise (reference vs reference) %d bytes" % (title, nz), flush=True)
        for E in Es[2:]:
            groups, out, tot = {}, 0, 0
            for va, size in secs:
                a, c = ref.mem(va, size), E.mem(va, size)
                d = np.nonzero(C.diff_mask(ref, E, va, size) & ~C.diff_mask(ref, noise, va, size))[0] + va
                inside = (d >= names.output[0]) & (d < names.output[1])
                out += int(inside.sum())
                d = d[~inside]
                tot += len(d)
                for t in d[:20000].tolist():
                    g = groups.setdefault(names.label(t), [0, []])
                    g[0] += 1
                    if len(g[1]) < 3:
                        g[1].append((int(a[t - va]), int(c[t - va])))
            kinds = {}
            for k, v in groups.items():
                kinds.setdefault(known(k, v[1]), []).append("%s %d %s" % (k, v[0], v[1]))
            print("   engine %-4s pictures %6d: output object %d bytes; elsewhere %d bytes" % (E.spec, E.frame, out, tot))
            for kind in ("UNKNOWN", "stamp?", "known", "C runtime"):
                if kind in kinds:
                    print("      %-9s %s" % (kind, ", ".join(sorted(kinds[kind]))), flush=True)

    t_start = time.time()
    for t in range(T):
        cx = int(N / 2 + (N / 2 - 40) * math.sin(t / 211.0))
        cy = int(N / 2 + (N / 2 - 40) * math.cos(t / 157.0))
        mouse = (cx + int(30 * math.sin(t / 7.0)), cy + int(30 * math.cos(t / 9.0)))
        last = t == T - 1
        for E in Es:
            E.mouse = mouse
            skip = E.policy.n > 1 and (E.policy.skip() or (last and E.policy.holding <= 0))
            before = E.frame
            E.tick(cx, cy, skip=skip, acc=False)
            E.policy.done(E.frame != before)
        if (t + 1) % check == 0 and not last:
            compare("tick %d (%.0f s)" % (t + 1, time.time() - t_start), Es)
    compare("end, tick %d (the skipping engines' last tick made no picture)" % T, Es)
    Ls = []
    for i, E in enumerate(Es):
        p = os.path.join(C.OUT, "picskip_%s_%d.sav" % (tag, i))
        assert E.e.save(p, map_save=False) == 1
        L = make("ps%s_L%d" % (tag, i), E.spec)
        assert L.e.load_save(p, editor=False)[0] == 1
        Ls.append(L)
    compare("saves loaded into fresh engines, 0 ticks", Ls)
    for t in range(200):
        for L in Ls:
            L.tick(N // 2, N // 2, acc=False)
    compare("saves loaded, 200 drawn ticks", Ls)


if __name__ == "__main__":
    main()

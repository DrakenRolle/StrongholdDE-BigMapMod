"""Build the patch table for StrongholdDE.dll and (optionally) write a patched DLL.

    python build_patch.py                 -> writes ../patch/patch_table.json
    python build_patch.py 800 out.dll     -> additionally writes a DLL patched for map size 800

Formulas (N = map size, must be a multiple of 80):
    T(N) = N*(N/2+1)
    const(N)  = a*T(N) + b*(N/2) + g*(N/10)^2 + m*(N/10) + c
    growth(N) = a*(T(N)-T(400)) + b*(N/2-200) + g*((N/10)^2-1600)

Address site kinds: 0 rip-relative, 1 image-relative, 2 object-relative, 3/4 pointer advance (add/sub),
5/6 scaled (add/sub): the field holds (F(A) - F(base)) / M, an object offset counted in elements of M bytes.
Where such an offset would not stay divisible by M, an alignment pad is inserted in front of the array
("align" entries: [address, base, M]).

Object limits (optional, tools/limits.json or the file named by BIGMAP_LIMITS_SPEC): the tables of plants, buildings,
units ... have a fixed number of entries that does not depend on the map size. The file names "families" of such
tables ({"base": entries in the game, "max_factor": largest factor}); an engine for map size N gets
    entries = base * min(max_factor, ceil((N/400)^2))        (N = 400: the game's own numbers)
and everything that has to follow is linear in E = entries - base of the families ("per": {family: bytes or count per
additional entry}):
    "growth": [{"at": address, "per": {...}}]                        room inserted in front of this address
    "sites":  [{"rva": instruction, "field": "imm" | "disp", "value": current value, "per": {...}}]
              ("field": {"off": o, "size": s} with "raw": true: bytes at rva + o, not looked up as an instruction;
               an amount may be a fraction "200/2000" where the additional entries always make it a whole number)
    "data":   [{"rva": address in initialised data, "size": s, "value": current value, "per": {...}}]
    "set":    [{"rva": ..., "size": s, "old": v, "new": v, "when": family}]   only where that family got more entries
    "reloc":  [{"rva": 64-bit pointer in data, "target": address, "when": family}]
    "save_buffer": {"per": {...}}                                    added to the buffer that holds a whole save file
A site may be one the table patches anyway (an address or a map constant): then the amount is added to that value.
BIGMAP_LIMIT_FACTORS="org=4,unit=1" overrides the factors (for tests). With BIGMAP_LIMITS_SPEC set the patch table is
not written to ../patch (a trial build must not change the table the mod is built from); BIGMAP_TABLE_OUT names
another folder to write it to.
"""
import bisect
import collections
import fractions
import hashlib
import json
import math
import os
import pickle
import struct
import sys

import pelib
from pelib import *

W = pelib.WORK
OUTDIR = os.path.join(os.path.dirname(W), "patch")


def T(N):
    return N * (N // 2 + 1)


def const_value(f, N):
    a, b, g, m, c = f
    return a * T(N) + b * (N // 2) + g * (N // 10) ** 2 + m * (N // 10) + c


def growth_value(f, N):
    a, b, g = f
    return a * (T(N) - T(400)) + b * (N // 2 - 200) + g * ((N // 10) ** 2 - 1600)


def limit_extras(table, N):
    """Additional entries of every object family (see the module text) in an engine for map size N."""
    lim = table.get("limits")
    if not lim:
        return []
    area = -(-N * N // 160000)
    over = dict(x.split("=") for x in os.environ.get("BIGMAP_LIMIT_FACTORS", "").split(",") if x)
    return [base * ((int(over[name]) if name in over else min(mx, area)) - 1) for name, base, mx in lim["families"]]


def dot(coefs, extras):
    return sum(c * e for c, e in zip(coefs, extras))


def layout(table, N, new_rva, extras=()):
    """Shift points of the new data layout: growth of the map arrays and of the object tables plus alignment pads.
    Returns (points, cumulative shift after each point, total)."""
    cut = table["cut"]
    ev = [(g, 0, growth_value((a, b, gg), N)) for g, a, b, gg in table["growth"]] + [(q, 1, (ref, M)) for q, ref, M in table.get("align", [])]
    if extras:
        ev += [(g, 0, dot(coefs, extras)) for g, coefs in table["limits"]["growth"]]
    ev.sort(key=lambda x: (x[0], x[1]))
    pts, cum = [], []
    tot = 0

    def shift_at(a):
        k = bisect.bisect_right(pts, a)
        return cum[k - 1] if k else 0

    for addr, kind, arg in ev:
        if kind == 0:
            d = arg
            if d < 0 or d % 16:
                raise SystemExit("growth at %#x is %d: not usable for N=%d" % (addr, d, N))
        else:
            ref, M = arg
            # (F(addr) - F(ref)) - (addr - ref) so far; the pad makes it a multiple of M
            D = tot - shift_at(ref) if ref >= cut else (new_rva - cut) + tot
            d = 0
            while (D + d) % M:
                d += 16
                if d > 16 * M:
                    raise SystemExit("no alignment pad for M=%d at %#x" % (M, addr))
        tot += d
        if pts and pts[-1] == addr:
            cum[-1] = tot
        else:
            pts.append(addr)
            cum.append(tot)
    return pts, cum, tot


def is_limit(f, kind):
    """Linear constants that are object-count limits (2000/3000 based), not map geometry."""
    a, b, g, m, c = f
    if a or g or m:
        return False
    if abs(b) in (160,) and kind == "disp":
        return False
    return (b * 200) % 1000 == 0


# Growth points that are left out although the Crusader comparison found the array in front of them twice as long.
# 0x1fcea58: end of a table with one 32 byte entry per object (2000 of them), followed by the table of the big
# rocks. The object limit is not raised, and the code reaches the rocks through the first table's index
# ("entries from 2000 on are rocks", e.g. at 0x32745, 0x35404, 0x3571d). A gap between the two tables breaks that:
# rocks were placed but never got their picture.
# 0x2d4b038: end of a table of 1500 entries of 0x2bc bytes (0x2c4aaa8). Its 1,050,000 bytes are close enough to
# 13 per tile + 18 per row (1,048,800) for the layout step to take it for a map array; no constant uses that
# formula, and with the growth the loops over the table ran over 13,400 entries on a 1200 map.
NO_GROWTH = {0x1fcea58, 0x2d4b038}

# section directory of the save/load code: 24-byte entries {u64 pointer, u32 z (1 = load only), u32 size,
# u16 compressed, i16 id, pad}, ended by a null pointer (97 entries in the game)
SECTION_DIR = 0x38f210
SECTION_DIR_MAX = 200


def load_limits(pe, ins, path, cut):
    """The object limit file in the form the patch table carries it (file offsets, one coefficient per family)."""
    spec = json.load(open(path, encoding="utf-8"))
    names = list(spec["families"])
    index = dict((n, k) for k, n in enumerate(names))

    def vec(per):
        v = [0] * len(names)
        for n, c in per.items():
            v[index[n]] = int(c)
        return v

    def amounts(fo, size, per):
        """[file offset, size, coefficients] for whole amounts, with a divisor in front of them for fractions"""
        if not any(isinstance(c, str) and "/" in c for c in per.values()):
            out["adj"].append([fo, size, vec(per)])
            return
        fr = dict((n, fractions.Fraction(str(c))) for n, c in per.items())
        den = 1
        for f in fr.values():
            den = den * f.denominator // math.gcd(den, f.denominator)
        out["frac"].append([fo, size, den, vec(dict((n, f * den) for n, f in fr.items()))])

    def field(fo, size, value, what):
        raw = pe.data[fo:fo + size]
        if value not in (int.from_bytes(raw, "little", signed=True), int.from_bytes(raw, "little", signed=False)):
            raise SystemExit("limits: %s holds %d, the file says %d" % (what, int.from_bytes(raw, "little", signed=True), value))

    out = {"families": [[n, int(spec["families"][n]["base"]), int(spec["families"][n]["max_factor"])] for n in names],
           "growth": [], "adj": [], "frac": [], "set": [], "reloc": [],
           "buffer": vec(spec.get("save_buffer", {}).get("per", {}))}
    for g in spec.get("growth", []):
        at = int(g["at"], 16)
        if at < cut:
            raise SystemExit("limits: growth at %#x lies in front of the data that moves (%#x)" % (at, cut))
        out["growth"].append([at, vec(g["per"])])
    for s_ in spec.get("sites", []):
        rva = int(s_["rva"], 16)
        if s_.get("raw"):
            off, size = int(s_["field"]["off"]), int(s_["field"]["size"])
        else:
            if rva not in ins:
                raise SystemExit("limits: no instruction at %#x" % rva)
            i = ins[rva]
            off, size = (i[I_IMMOFF], i[I_IMMSZ]) if s_["field"] == "imm" else (i[I_DISPOFF], i[I_DISPSZ])
        if size not in (1, 2, 4, 8):
            raise SystemExit("limits: the %s field at %#x cannot be patched" % (s_["field"], rva))
        fo = pe.off(rva + off)
        field(fo, size, int(s_["value"]), "the site at %#x" % rva)
        amounts(fo, size, s_["per"])
    for d in spec.get("data", []):
        rva, size = int(d["rva"], 16), int(d["size"])
        fo = pe.off(rva)
        field(fo, size, int(d["value"]), "the data at %#x" % rva)
        amounts(fo, size, d["per"])
    for d in spec.get("set", []):
        rva, size = int(d["rva"], 16), int(d["size"])
        fo = pe.off(rva)
        field(fo, size, int(d["old"]), "the data at %#x" % rva)
        out["set"].append([fo, size, int(d["new"]), index[d["when"]]])
    for d in spec.get("reloc", []):
        out["reloc"].append([pe.off(int(d["rva"], 16)), int(d["target"], 16), index[d["when"]]])
    seen = set()
    for x in out["adj"] + out["frac"] + out["set"]:
        if x[0] in seen:
            raise SystemExit("limits: the field at file offset %#x is listed twice" % x[0])
        seen.add(x[0])
    return out


def magic_signed(d):
    """Signed 32-bit division magic (multiplier, shift) for divisor d, or None if it needs an add step."""
    for s in range(0, 32):
        m = ((1 << (32 + s)) + d - 1) // d
        if m < (1 << 31) and (m * d - (1 << (32 + s))) * (1 << 31) < (1 << (32 + s)):
            return m, s
    return None


def build():
    pe = PE(S1_DLL)
    dis = disassemble(pe, "s1")
    with open(os.path.join(W, "layout.pkl"), "rb") as f:
        L = pickle.load(f)
    with open(os.path.join(W, "sites.pkl"), "rb") as f:
        S = pickle.load(f)
    with open(os.path.join(W, "consts.pkl"), "rb") as f:
        K = pickle.load(f)
    with open(os.path.join(W, "unaligned.pkl"), "rb") as f:
        U = pickle.load(f)
    ins = {}
    order = {}
    for fi, fn in enumerate(dis["funcs"]):
        for k, i in enumerate(fn[2]):
            ins[i[I_ADDR]] = i
            order[i[I_ADDR]] = (fi, k)
    syms, grow = L["syms"], L["grow"]
    growth = sorted((syms[i + 1], a, b, g) for i, (a, b, g) in grow.items() if syms[i + 1] not in NO_GROWTH)
    cut = min(syms[i] for i in grow)
    _, dva, dvsz, _, drsz, _ = pe.sec[".data"]
    assert cut >= dva + drsz, "first growing array must be in zero-initialised data"
    review = []

    # ---------------- constants
    consts = {}                       # (rva, kind) -> formula
    for (rva, kind), f in K["sites"].items():
        if is_limit(f, kind):
            continue
        consts[(rva, kind)] = f
    n_aligned = len(consts)
    accepted_rvas = set(r for r, k in consts)
    dom, mstat = U["dom"], U["mstat"]
    # step 6d: candidates decided by comparing the whole function with its Crusader counterpart
    shape = {}
    sp = os.path.join(W, "shape.pkl")
    if os.path.exists(sp) and os.path.getmtime(sp) >= os.path.getmtime(os.path.join(W, "unaligned.pkl")):
        with open(sp, "rb") as f:
            shape = pickle.load(f)
    pure_added = ctx_added = shape_added = shape_rejected = 0
    pending = []
    for (kind, v), rvas in U["un"].items():
        f, n, tot = dom[(kind, v)]
        if is_limit(f, kind):
            continue
        pure = n == tot or (tot - n) <= max(1, tot // 30)
        for rva in rvas:
            i = ins[rva]
            if pure:
                consts[(rva, kind)] = f
                pure_added += 1
                continue
            sd = shape.get((rva, kind))
            if sd is not None:
                if sd:
                    consts[(rva, kind)] = f
                    shape_added += 1
                else:
                    shape_rejected += 1
                continue
            ratio = None
            if kind == "imm":
                st = mstat.get((i[I_MNEM], v), {})
                mp, nt = st.get("map", 0), st.get("not", 0)
                if mp + nt >= 4:
                    ratio = mp / float(mp + nt)
            if ratio is not None and ratio >= 0.85:
                consts[(rva, kind)] = f
                pure_added += 1
            elif ratio is not None and ratio <= 0.1:
                continue
            else:
                pending.append((rva, kind, f, ratio))
    accepted_rvas = set(r for r, k in consts)
    by_func = collections.defaultdict(list)
    for r in accepted_rvas:
        by_func[order[r][0]].append(order[r][1])
    for rva, kind, f, ratio in pending:
        fi, k = order[rva]
        near = any(abs(k - k2) <= 20 for k2 in by_func.get(fi, ()))
        if near:
            consts[(rva, kind)] = f
            ctx_added += 1
        review.append("%s unaligned %s %d at %#x (%s %s) ratio=%s near-map-code=%s" % (
            "PATCH" if near else "skip ", kind, const_value(f, 400), rva, ins[rva][I_MNEM], ins[rva][I_OPSTR], ratio, near))

    # ---------------- decisions made by hand (tools/manual_consts.json): formula = map constant, null = not one
    # ("div": q -> the code holds formula / q, e.g. a loop over all tiles that handles 8 of them per round)
    manual_added = 0
    constq = {}
    mp = os.path.join(os.path.dirname(os.path.abspath(__file__)), "manual_consts.json")
    if os.path.exists(mp):
        for m in json.load(open(mp, encoding="utf-8")):
            rva, kind = int(m["rva"], 16), m["kind"]
            i = ins[rva]
            if m["formula"] is None:
                consts.pop((rva, kind), None)
                continue
            f = tuple(m["formula"])
            q = int(m.get("div", 1))
            cur = pelib.simm(i) if kind == "imm" else i[I_DISP]
            if cur * q != const_value(f, 400):
                raise SystemExit("manual constant at %#x: the code has %s, the formula gives %d" % (rva, cur, const_value(f, 400) // q))
            manual_added += (rva, kind) not in consts
            if q != 1:
                consts.pop((rva, kind), None)
                constq[(rva, kind)] = (f, q)
            else:
                consts[(rva, kind)] = f
    print("constants decided by hand: %d added" % manual_added)

    # ---------------- tile-count constants found by value (misaligned / unaligned code)
    tl_added = 0
    with open(os.path.join(W, "tlike.pkl"), "rb") as f:
        for rva, kind, f_, why in pickle.load(f):
            if (rva, kind) not in consts:
                consts[(rva, kind)] = tuple(f_)
                tl_added += 1
    print("tile-count constants added by value:", tl_added)
    print("unaligned candidates decided by function comparison: %d map constants, %d rejected" % (shape_added, shape_rejected))

    # ---------------- divisions by a map constant that were compiled to multiply-high + shift
    divs = []
    with open(os.path.join(W, "divs.pkl"), "rb") as f:
        for r1, r2 in pickle.load(f):
            rva, magic, add, sh, shrva, d1, unsigned = r1
            if r2 is None or shrva is None:
                continue
            d2 = r2[5]
            for form in ((1, 0, 0, 0, 0), (0, 2, 0, 0, 0), (0, 1, 0, 0, 0), (2, 0, 0, 0, 0)):
                if const_value(form, 400) == d1 and const_value(form, 800) == d2:
                    if not add or unsigned:
                        review.append("UNSUPPORTED division form at %#x (divisor %d)" % (rva, d1))
                    else:
                        divs.append((rva, shrva, form))

    table = {
        "dll_sha256": hashlib.sha256(pe.data).hexdigest(),
        "dll_timestamp": pe.timestamp,
        "dll_size": len(pe.data),
        "cut": cut,
        "data_end": dva + dvsz,
        "growth": growth,
        "addr": [],        # [file_off, size, kind, A, base, c, next_ip]
        "const": [],       # [file_off, size, a, b, g, m, c]
        "div": [],         # [file_off_magic, file_off_shift]
        "reloc": [],       # [file_off, target_rva]
    }
    kinds = {"rip": 0, "abs": 1, "rel": 2, "adv+": 3, "adv-": 4, "scl+": 5, "scl-": 6}
    # scaled sites whose offset does not stay divisible by the element size need an alignment pad in
    # front of their array. The array starts at the lowest indexed symbol within one element below the target.
    with open(os.path.join(W, "symbols.pkl"), "rb") as f:
        SY = pickle.load(f)
    idxrefs = SY["idxrefs"]
    trial = os.environ.get("BIGMAP_LIMITS_SPEC")
    lpath = trial or os.path.join(os.path.dirname(os.path.abspath(__file__)), "limits.json")
    if os.path.exists(lpath):
        table["limits"] = load_limits(pe, ins, lpath, cut)
        print("object limits: %d families, %d growth points, %d fields" % (
            len(table["limits"]["families"]), len(table["limits"]["growth"]),
            len(table["limits"]["adj"]) + len(table["limits"]["frac"]) + len(table["limits"]["set"])))
    elif trial:
        raise SystemExit("BIGMAP_LIMITS_SPEC: %s not found" % trial)
    lgrowth = table["limits"]["growth"] if "limits" in table else []
    lbase = [b for _, b, _ in table["limits"]["families"]] if "limits" in table else []
    align = {}
    for rva, off, size, kind, A, base, M, tag in S["sites"]:
        if not kind.startswith("scl"):
            continue
        inside = [(a, b, g) for gpt, a, b, g in growth if base < gpt <= A]
        # an object table grows by whole multiples of its base number of entries
        linside = [sum(c[k] for gpt, c in lgrowth if base < gpt <= A) * lbase[k] for k in range(len(lbase))]
        if base < cut or (all(sum(growth_value(x, N) for x in inside) % M == 0 for N in range(480, 1601, 80))
                          and all(x % M == 0 for x in linside)):
            continue
        cand = [x for x in syms if A - M < x <= A and idxrefs.get(x, 0) > 0 and not any(x < gpt <= A for gpt, _, _, _ in growth)
                and not any(x < gpt <= A for gpt, _ in lgrowth)]
        if not cand:
            raise SystemExit("scaled site at %#x (M=%d, target %#x): cannot find the start of its array" % (rva, M, A))
        q = min(cand)
        if (q, base) in align and align[(q, base)] != M:
            raise SystemExit("two element sizes for the array at %#x" % q)
        align[(q, base)] = M
    table["align"] = sorted([q, base, M] for (q, base), M in align.items())
    for q, base, M in table["align"]:
        print("alignment pad in front of the array at %#x (elements of %d bytes, object %#x)" % (q, M, base))
    addr_bytes = {}
    addr_tag = {}
    drop_addr = set()
    for rva, off, size, kind, A, base, cc, tag in S["sites"]:
        if size != 4:
            raise SystemExit("address site with non-32-bit field at %#x" % rva)
        i = ins[rva]
        fo = pe.off(rva + off)
        table["addr"].append([fo, size, kinds[kind], A, base, cc, rva + i[I_SIZE], tag])
        addr_bytes[rva + off] = (kind, A, base, cc)
        addr_tag[rva + off] = tag
    conflicts = 0
    for (rva, kind), f in sorted(consts.items()):
        i = ins[rva]
        if kind == "imm":
            off, size = i[I_IMMOFF], i[I_IMMSZ]
        else:
            off, size = i[I_DISPOFF], i[I_DISPSZ]
        if (rva + off) in addr_bytes:
            if "inferred" in addr_tag[rva + off]:
                # a Crusader-confirmed constant beats a guessed base object: drop the address site
                drop_addr.add(pe.off(rva + off))
            else:
                conflicts += 1    # same bytes are a resolved address site: layout value wins, checked in apply()
                table.setdefault("check", []).append([pe.off(rva + off), list(f)])
                continue
        if size not in (1, 2, 4, 8):
            review.append("SKIP const with odd field size %d at %#x" % (size, rva))
            continue
        table["const"].append([pe.off(rva + off), size] + list(f))
    table["constq"] = []       # [file_off, size, a, b, g, m, c, q]: the field holds const / q
    for (rva, kind), (f, q) in sorted(constq.items()):
        i = ins[rva]
        off, size = (i[I_IMMOFF], i[I_IMMSZ]) if kind == "imm" else (i[I_DISPOFF], i[I_DISPSZ])
        if (rva + off) in addr_bytes or size not in (1, 2, 4):
            raise SystemExit("divided constant at %#x cannot be patched" % rva)
        table["constq"].append([pe.off(rva + off), size] + list(f) + [q])
    # object member offsets the analysis did not resolve (tools/manual_sites.json): the field holds A - base.
    # An entry with "replaces": true corrects a site the finder resolved wrongly (it must be in the table already):
    # the finder's entry is removed and the field is relocated relative to "base" instead. With "unpatched": true as
    # well the field keeps the game's value (the register does not point into the moved data, or base and target
    # always lie in one segment).
    ms = os.path.join(os.path.dirname(os.path.abspath(__file__)), "manual_sites.json")
    n_manual = n_replaced = 0
    if os.path.exists(ms):
        have = set(x[0] for x in table["addr"])
        taken = set(x[0] for x in table["const"])
        for m in json.load(open(ms, encoding="utf-8")):
            rva, base = int(m["rva"], 16), int(m["base"], 16)
            i = ins[rva]
            if m["field"] == "imm":
                off, size, cur = i[I_IMMOFF], i[I_IMMSZ], pelib.simm(i)
            else:
                off, size, cur = i[I_DISPOFF], i[I_DISPSZ], i[I_DISP]
            fo = pe.off(rva + off)
            if size != 4 or cur is None or cur <= 0 or fo in taken:
                raise SystemExit("manual address site at %#x cannot be patched" % rva)
            if m.get("replaces"):
                if fo not in have:
                    raise SystemExit("manual site at %#x replaces a finder site, but the table has none there" % rva)
                table["addr"] = [x for x in table["addr"] if x[0] != fo]
                have.discard(fo)
                drop_addr.discard(fo)
                n_replaced += 1
                if m.get("unpatched"):
                    continue
            elif m.get("unpatched"):
                raise SystemExit("manual site at %#x: 'unpatched' needs 'replaces'" % rva)
            if fo in have:
                continue
            table["addr"].append([fo, 4, kinds["rel"], base + cur, base, 0, rva + i[I_SIZE], "manual-replaces" if m.get("replaces") else "manual"])
            have.add(fo)
            n_manual += 1
    print("object member offsets added by hand: %d (%d of them replace a site the finder attributed wrongly)" % (n_manual, n_replaced))
    if drop_addr:
        table["addr"] = [x for x in table["addr"] if x[0] not in drop_addr]
        print("guessed address sites replaced by confirmed constants:", len(drop_addr))
    for mrva, srva, form in divs:
        mi, si = ins[mrva], ins[srva]
        table["div"].append([pe.off(mrva + mi[I_IMMOFF]), pe.off(srva + si[I_IMMOFF])] + list(form))
    # heap buffer that holds a whole save/map file: 2.5 MB in Stronghold 1 DE, 9 MB in Crusader DE.
    # It is scaled with the map area: 2.5 MB * (N/400)^2.
    table["scale2"] = []
    for fn in dis["funcs"]:
        lst = fn[2]
        for k, i in enumerate(lst):
            if i[I_MNEM] == "mov" and i[I_IMM] == 2500000 and i[I_OPSTR].startswith("ecx,") and                     any(x[I_MNEM] == "call" for x in lst[k + 1:k + 5]):
                table["scale2"].append([pe.off(i[I_ADDR] + i[I_IMMOFF]), 4, 2500000])
    print("save buffer allocations scaled with the map area:", len(table["scale2"]))
    # tile-count multiples stored in initialised data (section descriptor table of the save/load code)
    ndata = 0
    for name, va, vsz, rptr, rsz, _ in pe.sections:
        if name not in (".rdata", ".data"):
            continue
        for o in range(0, rsz - 3, 4):
            v = struct.unpack_from("<I", pe.data, rptr + o)[0]
            if v and v % 80400 == 0 and v // 80400 <= 32:
                table["const"].append([rptr + o, 4, v // 80400, 0, 0, 0, 0])
                ndata += 1
    print("tile-count constants in data tables:", ndata)
    # saved sizes of the other map-sized arrays in the section directory of the save code. The writer (0x40d0) writes
    # every entry with z = 0 with the size stored in the entry; the loader (0x64a0) copies a section with the length
    # stored in the file and never compares it with the entry. An entry whose range [p, p + size) holds growth points
    # of the layout must grow by the same amount, or the end of its data is not saved: 1034 (0x1fde480, (N/10)^2
    # blocks of 160 bytes, the AI's block map), 1041 (0x26b80c0, 16-byte records, (N/10)^2 * 10 of them) and 1091
    # (0x1e103fc, holds the 8-bytes-per-row array 0x1e313b4..0x1e319e0 in its middle). Tile multiples are done above.
    # Load-only entries (z != 0) are left alone: the loader never uses their size (entry 37 is also changed by limits).
    nsec = 0
    taken = set(x[0] for x in table["const"])
    for k in range(SECTION_DIR_MAX):
        r = SECTION_DIR + 24 * k
        p, z, size, comp, sid = struct.unpack("<QIIHh", pe.read(r, 20))
        if k == 0 and (p - pe.imagebase, sid) != (0x22a7080, 1001):
            raise SystemExit("section directory not found at %#x" % SECTION_DIR)
        if not p:
            break
        p -= pe.imagebase
        fo = pe.off(r + 12)
        if z or p < cut or fo in taken:
            continue
        a = b = g = 0
        for gpt, ga, gb, gg in growth:
            if p < gpt <= p + size:
                a, b, g = a + ga, b + gb, g + gg
        if a or b or g:
            f = (a, b, g, 0, size - const_value((a, b, g, 0, 0), 400))
            table["const"].append([fo, 4] + list(f))
            nsec += 1
            print("saved size of section %d (%#x, %d bytes at N=400) grows with the map: %s, %d bytes at N=1200" % (
                sid, p, size, f, const_value(f, 1200)))
    else:
        raise SystemExit("section directory at %#x has no end" % SECTION_DIR)
    print("map-sized sections with other sizes:", nsec)
    for r in pe.relocs():
        v = pe.u64(r) - pe.imagebase
        if cut <= v <= dva + dvsz:
            fo = pe.off(r)
            if fo is None:
                raise SystemExit("relocation slot in uninitialised data at %#x" % r)
            table["reloc"].append([fo, v])
    outdir = os.environ.get("BIGMAP_TABLE_OUT") or (None if trial else OUTDIR)
    if outdir:
        os.makedirs(outdir, exist_ok=True)
        with open(os.path.join(outdir, "patch_table.json"), "w") as f:
            json.dump(table, f)
        with open(os.path.join(outdir, "review.txt"), "w") as f:
            f.write("\n".join(review))
    print("patch table: %d address sites, %d constant sites (%d aligned, %d unaligned by value, %d unaligned by context), "
          "%d divisions by N, %d relocations, %d growth points" % (
              len(table["addr"]), len(table["const"]), n_aligned, pure_added, ctx_added, len(table["div"]),
              len(table["reloc"]), len(growth)))
    print("constant/address overlaps (cross-checked on apply): %d ; review notes: %d (patch/review.txt)" % (conflicts, len(review)))
    return table


def apply(table, N, out_path):
    if N % 80:
        raise SystemExit("map size must be a multiple of 80")
    data = bytearray(open(S1_DLL, "rb").read())
    if hashlib.sha256(data).hexdigest() != table["dll_sha256"]:
        raise SystemExit("StrongholdDE.dll does not match the patch table (game was updated?)")
    pe = PE(S1_DLL)
    cut, data_end = table["cut"], table["data_end"]
    salign = struct.unpack_from("<I", data, pe.opt + 32)[0]
    falign = struct.unpack_from("<I", data, pe.opt + 36)[0]
    new_rva = (pe.sizeofimage + salign - 1) // salign * salign
    extras = limit_extras(table, N)
    if not any(extras):
        extras = []
    gp, cum, tot = layout(table, N, new_rva, extras)
    new_size = (data_end - cut) + tot

    def F(a):
        if a < cut:
            return a
        k = bisect.bisect_right(gp, a)
        return new_rva + (a - cut) + (cum[k - 1] if k else 0)

    def put(fo, size, val, signed=True):
        lo, hi = (-(1 << (8 * size - 1)), (1 << (8 * size - 1)) - 1) if signed else (0, (1 << (8 * size)) - 1)
        if not lo <= val <= hi:
            raise SystemExit("value %d does not fit %d bytes at file offset %#x" % (val, size, fo))
        data[fo:fo + size] = int(val).to_bytes(size, "little", signed=signed)

    changed = 0
    newvals = {}
    skip = os.environ.get("BIGMAP_SKIP", "")
    for fo, size, kind, A, base, cc, nip, tag in table["addr"]:
        if skip and any(tag.startswith(p_) for p_ in skip.split(",")):
            continue
        if kind == 0:
            v = F(A) - nip
        elif kind == 1:
            v = F(A)
        elif kind == 2:
            v = F(A) - F(base) - cc
        elif kind == 3:
            v = F(A) - F(base) - cc
        elif kind == 4:
            v = -(F(A) - F(base) - cc)
        else:
            v = F(A) - F(base)
            if v % cc:
                raise SystemExit("scaled offset %#x -> %#x is not a multiple of %d for N=%d" % (base, A, cc, N))
            v = v // cc if kind == 5 else -(v // cc)
        old = int.from_bytes(data[fo:fo + size], "little", signed=True)
        changed += old != v
        put(fo, size, v)
        newvals[fo] = v
    bad = 0
    for fo, f in table.get("check", []):
        if fo in newvals and abs(newvals[fo]) != abs(const_value(f, N)):
            bad += 1
    for fo, size, a, b, g, m, c in table["const"]:
        old = int.from_bytes(data[fo:fo + size], "little", signed=True)
        v = const_value((a, b, g, m, c), N)
        if old != const_value((a, b, g, m, c), 400):
            # field is stored unsigned (e.g. imm32 of a 64-bit op) - fall back to raw compare
            oldu = int.from_bytes(data[fo:fo + size], "little", signed=False)
            if oldu != const_value((a, b, g, m, c), 400):
                raise SystemExit("constant at file offset %#x is %d, expected %d" % (fo, old, const_value((a, b, g, m, c), 400)))
            put(fo, size, v, signed=False)
        else:
            put(fo, size, v)
    for fm, fs, a, b, g, m, c in table["div"]:
        # signed division in "add" form: q = (mulhi(magic, x) + x) >> s  with magic in [2^31, 2^32)
        d = const_value((a, b, g, m, c), N)
        s_ = d.bit_length() - 1
        magic = -((-(1 << (32 + s_))) // d)
        if not (1 << 31) <= magic < (1 << 32):
            raise SystemExit("no add-form division magic for divisor %d" % d)
        put(fm, 4, magic, signed=False)
        data[fs] = s_
    for fo, size, base_v in table.get("scale2", []):
        put(fo, size, base_v * N * N // 160000 + (dot(table["limits"]["buffer"], extras) if extras else 0), signed=False)
    for fo, size, a, b, g, m, c, q in table.get("constq", []):
        old = int.from_bytes(data[fo:fo + size], "little", signed=True)
        v = const_value((a, b, g, m, c), N)
        if old * q != const_value((a, b, g, m, c), 400) or v % q:
            raise SystemExit("divided constant at file offset %#x is %d: not usable for N=%d" % (fo, old, N))
        put(fo, size, v // q)
    for fo, v in table["reloc"]:
        put(fo, 8, pe.imagebase + F(v), signed=False)
    if extras:
        lim = table["limits"]
        for fo, size, coefs in lim["adj"]:
            d = dot(coefs, extras)
            if d:
                v = int.from_bytes(data[fo:fo + size], "little", signed=True) + d
                put(fo, size, v, signed=v < 1 << (8 * size - 1))
        for fo, size, den, coefs in lim["frac"]:
            d = dot(coefs, extras)
            if d % den:
                raise SystemExit("limits: the amount for the field at file offset %#x is not a whole number for N=%d" % (fo, N))
            if d:
                v = int.from_bytes(data[fo:fo + size], "little", signed=True) + d // den
                put(fo, size, v, signed=v < 1 << (8 * size - 1))
        for fo, size, new, fam in lim["set"]:
            if extras[fam]:
                put(fo, size, new, signed=new < 0)
        for fo, v, fam in lim["reloc"]:
            if extras[fam]:
                put(fo, 8, pe.imagebase + F(v), signed=False)
    # ---- new section header
    hdr_end = pe.sec_table + pe.nsec * 40
    first_raw = min(s[3] for s in pe.sections if s[3])
    if hdr_end + 40 > first_raw:
        raise SystemExit("no room for another section header")
    vsize = (new_size + salign - 1) // salign * salign
    sh = struct.pack("<8sIIIIIIHHI", b".bigmap", new_size, new_rva, 0, 0, 0, 0, 0, 0, 0xC0000080)
    data[hdr_end:hdr_end + 40] = sh
    struct.pack_into("<H", data, pe.pe + 6, pe.nsec + 1)
    struct.pack_into("<I", data, pe.opt + 56, new_rva + vsize)
    struct.pack_into("<I", data, pe.opt + 64, 0)          # checksum
    with open(out_path, "wb") as f:
        f.write(data)
    print("N=%d: wrote %s | new section at %#x, %.1f MB (growth %.1f MB) | %d of %d address fields changed | "
          "const/address cross-check mismatches: %d" % (N, out_path, new_rva, new_size / 1e6, tot / 1e6, changed, len(table["addr"]), bad))
    if extras:
        print("object limits: " + ", ".join("%s %d" % (n, b + e) for (n, b, _), e in zip(table["limits"]["families"], extras)))


if __name__ == "__main__":
    t = build()
    if len(sys.argv) >= 3:
        apply(t, int(sys.argv[1]), sys.argv[2])

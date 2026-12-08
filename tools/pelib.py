"""PE parsing and cached function-level disassembly for the Stronghold engine DLLs.

Used by the analysis scripts in this folder. Nothing here modifies the game files.
"""
import bisect
import os
import pickle
import struct

import capstone
from capstone import x86_const as X

# The two engine DLLs the analysis reads (never written). Set BIGMAP_S1_DLL / BIGMAP_SC_DLL if your Steam library is elsewhere.
S1_DLL = os.environ.get("BIGMAP_S1_DLL") or r"D:\Steam\steamapps\common\Stronghold Definitive Edition\Stronghold 1 Definitive Edition_Data\Plugins\x86_64\StrongholdDE.dll"
SC_DLL = os.environ.get("BIGMAP_SC_DLL") or r"D:\Steam\steamapps\common\Stronghold Crusader Definitive Edition\Stronghold Crusader Definitive Edition_Data\Plugins\x86_64\CrusaderDE.dll"
WORK = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "work")

# instruction tuple layout
(I_ADDR, I_SIZE, I_MNEM, I_SIG, I_IMM, I_IMMOFF, I_IMMSZ, I_DISP, I_DISPOFF,
 I_DISPSZ, I_MEMKIND, I_TARGET, I_BASE, I_INDEX, I_SCALE, I_OPSTR, I_WRITES, I_READS) = range(18)
# memkind: 0 none, 1 rip-relative, 2 other


class PE:
    def __init__(self, path):
        self.path = path
        self.data = open(path, "rb").read()
        d = self.data
        pe = struct.unpack_from("<I", d, 0x3C)[0]
        self.pe = pe
        self.nsec = struct.unpack_from("<H", d, pe + 6)[0]
        self.timestamp = struct.unpack_from("<I", d, pe + 8)[0]
        optsz = struct.unpack_from("<H", d, pe + 20)[0]
        self.opt = pe + 24
        self.imagebase = struct.unpack_from("<Q", d, self.opt + 24)[0]
        self.sizeofimage = struct.unpack_from("<I", d, self.opt + 56)[0]
        self.sec_table = self.opt + optsz
        self.sections = []
        for i in range(self.nsec):
            name, vsz, va, rsz, rptr = struct.unpack_from("<8sIIII", d, self.sec_table + i * 40)
            chars = struct.unpack_from("<I", d, self.sec_table + i * 40 + 36)[0]
            self.sections.append((name.rstrip(b"\0").decode(), va, vsz, rptr, rsz, chars))
        self.sec = {s[0]: s for s in self.sections}
        self.dirs = [struct.unpack_from("<II", d, self.opt + 112 + 8 * i) for i in range(16)]

    def off(self, rva):
        for name, va, vsz, rptr, rsz, _ in self.sections:
            if va <= rva < va + max(vsz, rsz):
                o = rva - va
                return rptr + o if o < rsz else None
        return None

    def read(self, rva, n):
        o = self.off(rva)
        if o is None:
            return b"\0" * n
        return self.data[o:o + n]

    def u32(self, rva):
        return struct.unpack("<I", self.read(rva, 4))[0]

    def u64(self, rva):
        return struct.unpack("<Q", self.read(rva, 8))[0]

    def section_of(self, rva):
        for name, va, vsz, rptr, rsz, _ in self.sections:
            if va <= rva < va + max(vsz, rsz):
                return name
        return None

    def exports(self):
        rva, _ = self.dirs[0]
        if not rva:
            return {}
        e = self.off(rva)
        d = self.data
        nnames = struct.unpack_from("<I", d, e + 24)[0]
        afun, anames, aord = struct.unpack_from("<III", d, e + 28)
        out = {}
        for i in range(nnames):
            nrva = struct.unpack_from("<I", d, self.off(anames) + 4 * i)[0]
            o = self.off(nrva)
            s = d[o:d.index(b"\0", o)].decode()
            ordi = struct.unpack_from("<H", d, self.off(aord) + 2 * i)[0]
            out[s] = struct.unpack_from("<I", d, self.off(afun) + 4 * ordi)[0]
        return out

    def pdata(self):
        rva, size = self.dirs[3]
        o = self.off(rva)
        out = []
        for i in range(size // 12):
            b, e, u = struct.unpack_from("<III", self.data, o + i * 12)
            if b:
                out.append((b, e, u))
        return out

    def relocs(self):
        """RVAs of all 64-bit absolute pointers that the loader rebases."""
        rva, size = self.dirs[5]
        o = self.off(rva)
        end = o + size
        out = []
        while o < end:
            page, bsz = struct.unpack_from("<II", self.data, o)
            if bsz == 0:
                break
            for j in range((bsz - 8) // 2):
                e = struct.unpack_from("<H", self.data, o + 8 + 2 * j)[0]
                if e >> 12 == 10:
                    out.append(page + (e & 0xFFF))
            o += bsz
        return out


REG64 = {}
for _fam in (("rax", "eax", "ax", "al", "ah"), ("rbx", "ebx", "bx", "bl", "bh"), ("rcx", "ecx", "cx", "cl", "ch"),
             ("rdx", "edx", "dx", "dl", "dh"), ("rsi", "esi", "si", "sil"), ("rdi", "edi", "di", "dil"),
             ("rbp", "ebp", "bp", "bpl"), ("rsp", "esp", "sp", "spl")):
    for _r in _fam:
        REG64[_r] = _fam[0]
for _n in range(8, 16):
    for _suf in ("", "d", "w", "b"):
        REG64["r%d%s" % (_n, _suf)] = "r%d" % _n


def _regname(md, r):
    return md.reg_name(r) if r else ""


def disassemble(pe, tag):
    """Return dict with functions: list of (start, end, [insn tuples]). Cached on disk."""
    os.makedirs(WORK, exist_ok=True)
    cache = os.path.join(WORK, "dis6_%s_%d.pkl" % (tag, pe.timestamp))
    if os.path.exists(cache):
        with open(cache, "rb") as f:
            return pickle.load(f)
    md = capstone.Cs(capstone.CS_ARCH_X86, capstone.CS_MODE_64)
    md.detail = True
    _, tva, tvsz, trptr, trsz, _ = pe.sec[".text"]
    text = pe.data[trptr:trptr + tvsz]
    pd = sorted(set((b, e) for b, e, _ in pe.pdata()))
    # merge pdata ranges into coverage, find gaps (leaf functions without unwind info)
    ranges = []
    cur = tva
    for b, e in pd:
        if b > cur:
            ranges.append((cur, b, False))
        ranges.append((b, e, True))
        cur = max(cur, e)
    if cur < tva + tvsz:
        ranges.append((cur, tva + tvsz, False))

    def dis_range(start, end):
        out = []
        code = text[start - tva:end - tva]
        pos = 0
        while pos < len(code):
            got = False
            for ins in md.disasm(code[pos:], start + pos):
                got = True
                pos = ins.address - start
                imm = None
                disp = None
                memkind = 0
                target = None
                base = index = ""
                scale = 0
                sig = []
                for op in ins.operands:
                    if op.type == X.X86_OP_REG:
                        sig.append("r:" + md.reg_name(op.reg))
                    elif op.type == X.X86_OP_IMM:
                        imm = op.imm
                        sig.append("i")
                    elif op.type == X.X86_OP_MEM:
                        m = op.mem
                        base = _regname(md, m.base)
                        index = _regname(md, m.index)
                        scale = m.scale
                        disp = m.disp
                        if base == "rip":
                            memkind = 1
                            target = ins.address + ins.size + disp
                            sig.append("m:rip")
                        else:
                            memkind = 2
                            sig.append("m:%s,%s,%d" % (base, index, scale))
                mn = ins.mnemonic
                if imm is not None and (mn.startswith("j") or mn in ("call", "loop", "loope", "loopne", "jrcxz", "jecxz")):
                    target = imm
                try:
                    rr, rw = ins.regs_access()
                    writes = tuple(sorted(set(REG64.get(md.reg_name(r), md.reg_name(r)) for r in rw)))
                    reads = tuple(sorted(set(REG64.get(md.reg_name(r), md.reg_name(r)) for r in rr)))
                except capstone.CsError:
                    writes = reads = ()
                # capstone reports a wrong disp_size for 0x66-prefixed instructions: derive it from ModRM
                dsz = 0
                doff = ins.disp_offset
                if doff:
                    mod = ins.modrm >> 6
                    dsz = 1 if mod == 1 else 4
                    raw = code[pos + doff:pos + doff + dsz]
                    val = int.from_bytes(raw, "little", signed=True)
                    if disp is None or val != disp:
                        # displacement bytes do not match the decoded operand (moffs or odd encodings)
                        dsz = ins.disp_size
                        raw = code[pos + doff:pos + doff + dsz]
                        if disp is None or int.from_bytes(raw, "little", signed=True) != disp:
                            dsz = -1
                out.append((ins.address, ins.size, mn, ";".join(sig), imm,
                            ins.imm_offset, ins.imm_size, disp, doff,
                            dsz, memkind, target, base, index, scale, ins.op_str, writes, reads))
                pos = ins.address + ins.size - start
            if not got or pos < len(code):
                # undecodable byte: skip one
                if pos < len(code):
                    out.append((start + pos, 1, "(bad)", "", None, 0, 0, None, 0, 0, 0, None, "", "", 0, "", (), ()))
                    pos += 1
        return out

    funcs = []
    for b, e, is_pd in ranges:
        if is_pd:
            funcs.append((b, e, dis_range(b, e), True))
        else:
            # split gap on int3 padding runs
            code = text[b - tva:e - tva]
            i = 0
            n = len(code)
            while i < n:
                while i < n and code[i] == 0xCC:
                    i += 1
                if i >= n:
                    break
                j = i
                # chunk ends at a run of >=1 int3 that is followed by a 16-byte aligned address, or gap end
                while j < n:
                    if code[j] == 0xCC:
                        k = j
                        while k < n and code[k] == 0xCC:
                            k += 1
                        if k >= n or ((b + k) & 0xF) == 0:
                            break
                        j = k
                    else:
                        j += 1
                funcs.append((b + i, b + j, None, False))
                i = j
    # disassemble gap chunks lazily (they may be jump tables; mark later)
    funcs2 = []
    for b, e, ins, is_pd in funcs:
        if ins is None:
            ins = dis_range(b, e)
        funcs2.append((b, e, ins, is_pd))
    # jump tables and other data that the compiler placed inside .text: they are addressed as
    # [ImageBase + index*scale + rva]; everything from such an rva up to the next real function is data
    pd_starts = sorted(b for b, e in pd)
    tables = set()
    for b, e, ins, is_pd in funcs2:
        for k, i in enumerate(ins):
            # jump table dispatch:  mov r32,[B + I*4 + rva] ; add r64,B ; jmp r64   (optionally preceded by a
            # byte-index lookup  movzx r32, byte ptr [I + B + rva2])
            if i[I_MNEM] != "jmp" or i[I_OPSTR] not in REG64 or REG64[i[I_OPSTR]] != i[I_OPSTR]:
                continue
            R = i[I_OPSTR]
            B = None
            for x in reversed(ins[max(0, k - 4):k]):
                ops = [o.strip() for o in x[I_OPSTR].split(",")]
                if x[I_MNEM] == "add" and len(ops) == 2 and ops[0] == R and ops[1] in REG64:
                    B = ops[1]
                elif B and x[I_MNEM] in ("mov", "movsxd") and x[I_MEMKIND] == 2 and x[I_DISPSZ] == 4                         and REG64.get(ops[0]) == R and B in (x[I_BASE], x[I_INDEX]) and tva <= (x[I_DISP] or 0) < tva + tvsz:
                    tables.add(x[I_DISP])
                    for y in ins[max(0, k - 8):k]:
                        if y[I_MNEM] == "movzx" and y[I_MEMKIND] == 2 and y[I_DISPSZ] == 4 and B in (y[I_BASE], y[I_INDEX])                                 and tva <= (y[I_DISP] or 0) < tva + tvsz:
                            tables.add(y[I_DISP])
                    break
    data_ranges = []
    tlist = sorted(tables)
    kept = []
    for b, e, ins, is_pd in funcs2:
        k = bisect.bisect_right(tlist, b - 1)
        # first table start inside this chunk: everything from there to the chunk end is data
        # (MSVC puts jump tables after the last instruction, still inside the function's unwind range)
        if k < len(tlist) and tlist[k] < e:
            cutpos = tlist[k]
            data_ranges.append((cutpos, e))
            if cutpos <= b:
                continue
            ins = [i for i in ins if i[I_ADDR] + i[I_SIZE] <= cutpos]
            e = cutpos
            if not ins:
                continue
        kept.append((b, e, ins, is_pd))
    funcs2 = kept
    res = {"funcs": funcs2, "timestamp": pe.timestamp, "data_in_text": data_ranges}
    with open(cache, "wb") as f:
        pickle.dump(res, f, protocol=pickle.HIGHEST_PROTOCOL)
    return res


def load_both():
    s1 = PE(S1_DLL)
    sc = PE(SC_DLL)
    return s1, disassemble(s1, "s1"), sc, disassemble(sc, "sc")


class FuncIndex:
    def __init__(self, dis):
        self.funcs = dis["funcs"]
        self.starts = [f[0] for f in self.funcs]

    def find(self, rva):
        i = bisect.bisect_right(self.starts, rva) - 1
        if i >= 0 and self.funcs[i][0] <= rva < self.funcs[i][1]:
            return i
        return None


def simm(i):
    """Immediate of an instruction as a signed value. The disassembler reports the imm32 of a 32-bit operation
    unsigned (cmp r10d, 0xfffffe72); for the map constants that is -398."""
    v = i[I_IMM]
    if v is not None and i[I_IMMSZ] == 4 and 0x80000000 <= v <= 0xFFFFFFFF:
        return v - 0x100000000
    return v

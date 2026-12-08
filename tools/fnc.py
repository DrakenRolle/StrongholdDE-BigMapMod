"""python fnc.py <func_rva_hex> - constants in a function (whole merged function) and whether they are patched"""
import json, os, pickle, sys
import pelib
from pelib import *
from ctx import Ctx
K = pickle.load(open(os.path.join(pelib.WORK, "consts.pkl"), "rb"))
c = Ctx(frozenset(r for (r, kind) in K["sites"] if kind == "imm"))
s = c.s1
t = json.load(open(os.path.join(os.path.dirname(pelib.WORK), "patch", "patch_table.json")))
const_off = {x[0]: x[2:] for x in t["const"]}
addr_off = {x[0] for x in t["addr"]}
aligned = dict(c.pairs())
e = s.entry_of(int(sys.argv[1], 16))
lo = int(sys.argv[2]) if len(sys.argv) > 2 else 150
for f in s.funcs:
    if s.func_of.get(f[0]) != e: continue
    for i in f[2]:
        for kind, v, off in (("imm", i[I_IMM], i[I_IMMOFF]), ("disp", i[I_DISP] if i[I_MEMKIND] == 2 else None, i[I_DISPOFF])):
            if v is None or abs(v) < lo or i[I_MNEM].startswith("j") or i[I_MNEM] == "call": continue
            fo = s.pe.off(i[I_ADDR] + off)
            if fo in addr_off: continue
            st = "PATCH %s" % (const_off[fo],) if fo in const_off else "-"
            sc = aligned.get(i[I_ADDR])
            scv = ""
            if sc:
                j = c.sc.ins[sc]
                scv = "SC:%s" % (j[I_IMM] if kind == "imm" else j[I_DISP])
            print("%#x %-5s %-34s %s=%d  %s  %s" % (i[I_ADDR], i[I_MNEM], i[I_OPSTR][:34], kind, v, st, scv or "unaligned"))

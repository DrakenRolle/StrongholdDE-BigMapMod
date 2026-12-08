"""Convert patch/patch_table.json into the compact binary table that the game plugin reads.

    python export_table.py                      -> writes ../patch/patch_table.bin
    python export_table.py <table.json> <out.bin>

Layout (little endian):
    "BMP3", sha256[32] of the original DLL, u32 dll_size, u32 cut, u32 data_end
    u32 n; n * (u32 growth_point_rva, i32 a, i32 b, i32 g)
    u32 n; n * (u32 array_rva, u32 base_rva, u32 M)                                alignment pads
    u32 n; n * (u32 file_off, u8 kind, u32 A, u32 base, i32 c, u32 next_ip)       address sites (4 bytes each)
                                                                                   (kinds 5/6: c is the element size M)
    u32 n; n * (u32 file_off, u8 size, i32 a, i32 b, i32 g, i32 m, i32 c)          constants
    u32 n; n * (u32 file_off_magic, u32 file_off_shift, i32 a, i32 b, i32 g, i32 m, i32 c)   divisions
    u32 n; n * (u32 file_off, u8 size, u32 base_value)                             values scaled by (N/400)^2
    u32 n; n * (u32 file_off, u32 target_rva)                                      64-bit pointers in data
    u32 n; n * (u32 file_off, u8 size, i32 a, i32 b, i32 g, i32 m, i32 c, i32 q)   constants stored as const / q

A table with object limits (build_patch.py, "limits") starts with "BMP4" and has one more header field after
data_end, u32 limits_offset (from the start of the file), where this block follows the ones above:
    u32 F; F * (u8 len, name[len], u32 base, u32 max_factor)                       families
    u32 n; n * (u32 growth_point_rva, F * i32 bytes per additional entry)
    u32 n; n * (u32 file_off, u8 size, F * i32 amount per additional entry)        fields that get an amount added
    u32 n; n * (u32 file_off, u8 size, i64 new_value, u8 family)                   fields set where a family grew
    u32 n; n * (u32 file_off, u32 target_rva, u8 family)                           64-bit pointers set where it grew
    F * i32                                                                        save buffer: bytes per additional entry
    u32 n; n * (u32 file_off, u8 size, u32 divisor, F * i32 amount)                fields that get sum(amount * entries) / divisor added
"""
import json
import os
import struct
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
PATCH = os.path.join(os.path.dirname(HERE), "patch")


def limits_block(lim):
    fam = lim["families"]
    out = bytearray(struct.pack("<I", len(fam)))
    for name, base, mx in fam:
        raw = name.encode("ascii")
        out += struct.pack("<B", len(raw)) + raw + struct.pack("<II", base, mx)

    def vec(coefs):
        assert len(coefs) == len(fam)
        return struct.pack("<%di" % len(fam), *coefs)

    out += struct.pack("<I", len(lim["growth"]))
    for g, coefs in lim["growth"]:
        out += struct.pack("<I", g) + vec(coefs)
    out += struct.pack("<I", len(lim["adj"]))
    for fo, size, coefs in lim["adj"]:
        out += struct.pack("<IB", fo, size) + vec(coefs)
    out += struct.pack("<I", len(lim["set"]))
    for fo, size, new, k in lim["set"]:
        out += struct.pack("<IBqB", fo, size, new, k)
    out += struct.pack("<I", len(lim["reloc"]))
    for fo, v, k in lim["reloc"]:
        out += struct.pack("<IIB", fo, v, k)
    out += vec(lim["buffer"])
    out += struct.pack("<I", len(lim.get("frac", [])))
    for fo, size, den, coefs in lim.get("frac", []):
        out += struct.pack("<IBI", fo, size, den) + vec(coefs)
    return out


def main():
    src = sys.argv[1] if len(sys.argv) > 1 else os.path.join(PATCH, "patch_table.json")
    p = sys.argv[2] if len(sys.argv) > 2 else os.path.join(PATCH, "patch_table.bin")
    t = json.load(open(src))
    lim = t.get("limits")
    out = bytearray(b"BMP4" if lim else b"BMP3")
    out += bytes.fromhex(t["dll_sha256"])
    out += struct.pack("<III", t["dll_size"], t["cut"], t["data_end"])
    if lim:
        at = len(out)
        out += struct.pack("<I", 0)
    out += struct.pack("<I", len(t["growth"]))
    for g, a, b, gg in t["growth"]:
        out += struct.pack("<Iiii", g, a, b, gg)
    al = t.get("align", [])
    out += struct.pack("<I", len(al))
    for q, ref, M in al:
        out += struct.pack("<III", q, ref, M)
    out += struct.pack("<I", len(t["addr"]))
    for fo, size, kind, A, base, cc, nip, tag in t["addr"]:
        assert size == 4 and 0 <= kind <= 6
        out += struct.pack("<IBIIiI", fo, kind, A, base, cc, nip)
    out += struct.pack("<I", len(t["const"]))
    for fo, size, a, b, g, m, c in t["const"]:
        out += struct.pack("<IBiiiii", fo, size, a, b, g, m, c)
    out += struct.pack("<I", len(t["div"]))
    for fm, fs, a, b, g, m, c in t["div"]:
        out += struct.pack("<IIiiiii", fm, fs, a, b, g, m, c)
    out += struct.pack("<I", len(t.get("scale2", [])))
    for fo, size, base in t.get("scale2", []):
        out += struct.pack("<IBI", fo, size, base)
    out += struct.pack("<I", len(t["reloc"]))
    for fo, v in t["reloc"]:
        out += struct.pack("<II", fo, v)
    out += struct.pack("<I", len(t.get("constq", [])))
    for fo, size, a, b, g, m, c, q in t.get("constq", []):
        out += struct.pack("<IBiiiiii", fo, size, a, b, g, m, c, q)
    if lim:
        struct.pack_into("<I", out, at, len(out))
        out += limits_block(lim)
    with open(p, "wb") as f:
        f.write(out)
    print("wrote %s (%d bytes): %d growth points, %d alignment pads, %d address sites, %d constants, %d divisions, %d scaled, %d pointers" % (
        p, len(out), len(t["growth"]), len(al), len(t["addr"]), len(t["const"]), len(t["div"]), len(t.get("scale2", [])), len(t["reloc"])))
    if lim:
        print("object limits: %s; %d growth points, %d fields" % (
            ", ".join("%s %d x%d" % (n, b, m) for n, b, m in lim["families"]), len(lim["growth"]), len(lim["adj"]) + len(lim.get("frac", [])) + len(lim["set"])))


main()

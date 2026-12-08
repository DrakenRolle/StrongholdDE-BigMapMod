"""Helper for the row-window experiments: loads an engine through harness.py and patches the 'draw only a window
of map rows' hook into the loaded image (same code the mod puts into the patched DLL).

    e, win = load(dll)      win[0], win[1] = first row, end row (exclusive) of the window; win[2], win[3] = second window
"""
import ctypes, os, struct, sys

HERE = os.path.dirname(os.path.abspath(__file__))
HOOK, CONT, EMPTY, TAIL = 0x1c9a8, 0x1c9b0, 0x1eb38, 0x1f69a


def load(dll, hook=True):
    src = open(os.path.join(HERE, "harness.py"), encoding="utf-8").read().replace("\nmain()\n", "\n")
    ns = {}
    exec(compile(src, "harness.py", "exec"), ns)
    e = ns["Engine"](os.path.abspath(dll))
    e.base, e.image_size = e.dll._handle, ns["_state"]["size"]
    if not hook:
        return e, None
    base = e.dll._handle
    size = ns["_state"]["size"]
    k32 = ctypes.WinDLL("kernel32")
    k32.VirtualAlloc.restype = ctypes.c_void_p
    k32.VirtualAlloc.argtypes = [ctypes.c_void_p, ctypes.c_size_t, ctypes.c_uint32, ctypes.c_uint32]
    k32.VirtualProtect.argtypes = [ctypes.c_void_p, ctypes.c_size_t, ctypes.c_uint32, ctypes.POINTER(ctypes.c_uint32)]
    assert ctypes.string_at(base + HOOK, 4) == bytes.fromhex("85d20f8e")
    cave = None
    a = (base + size + 0xFFFF) & ~0xFFFF
    for k in range(4000):
        cave = k32.VirtualAlloc(a + k * 0x10000, 0x1000, 0x3000, 0x40)
        if cave:
            break
    code = build(cave, cave + 16, base)
    ctypes.memmove(cave + 16, code, len(code))
    win = (ctypes.c_int32 * 4).from_address(cave)
    win[0], win[1], win[2], win[3] = 0, 1 << 30, 0, 0
    old = ctypes.c_uint32()
    k32.VirtualProtect(base + HOOK, 8, 0x40, ctypes.byref(old))
    jmp = b"\xe9" + struct.pack("<i", cave + 16 - (base + HOOK + 5)) + b"\x90\x90\x90"
    ctypes.memmove(base + HOOK, jmp, 8)
    k32.VirtualProtect(base + HOOK, 8, old.value, ctypes.byref(old))
    return e, win


def build(data, start, base):
    """Code of the hook. data: address of the four int32 (R0, R1, S0, S1); start: address the code is placed at;
    base: image base (the jump targets are image relative)."""
    code = bytearray()

    def rel(target, n):
        return struct.pack("<i", target - (start + len(code) + n))
    code += bytes.fromhex("8b84249c000000")                 # mov eax, [rsp+0x9c]     current row
    code += bytes.fromhex("3b05") + rel(data, 6)            # cmp eax, [R0]
    j1 = len(code); code += bytes.fromhex("7c00")           # jl second
    code += bytes.fromhex("3b05") + rel(data + 4, 6)        # cmp eax, [R1]
    j2 = len(code); code += bytes.fromhex("7c00")           # jl draw
    second = len(code)
    code[j1 + 1] = second - (j1 + 2)
    code += bytes.fromhex("3b05") + rel(data + 8, 6)        # cmp eax, [S0]
    j3 = len(code); code += bytes.fromhex("7c00")           # jl skip
    code += bytes.fromhex("3b05") + rel(data + 12, 6)       # cmp eax, [S1]
    j4 = len(code); code += bytes.fromhex("7d00")           # jge skip
    draw = len(code)
    code[j2 + 1] = draw - (j2 + 2)
    code += bytes.fromhex("85d2")                           # test edx, edx           (the two instructions the jump replaced)
    code += bytes.fromhex("0f8e") + rel(base + EMPTY, 6)    # jle row without columns
    code += bytes.fromhex("e9") + rel(base + CONT, 5)       # jmp back into the column loop
    skip = len(code)
    code[j3 + 1] = skip - (j3 + 2)
    code[j4 + 1] = skip - (j4 + 2)
    code += bytes.fromhex("33c0")                           # xor eax, eax
    code += bytes.fromhex("3b942498000000")                 # cmp edx, [rsp+0x98]
    code += bytes.fromhex("0f95c0")                         # setne al
    code += bytes.fromhex("038424b4000000")                 # add eax, [rsp+0xb4]
    code += bytes.fromhex("4898")                           # cdqe
    code += bytes.fromhex("48898424a0000000")               # mov [rsp+0xa0], rax     table advance of this row
    code += bytes.fromhex("8bfa")                           # mov edi, edx            width state for the next row
    code += bytes.fromhex("e9") + rel(base + TAIL, 5)       # jmp row tail
    return bytes(code)


def records(e, n):
    import numpy as np
    return np.array(e.mem[:max(n, 0) * 21], dtype=np.int32).reshape(max(n, 0), 21)


def place(e, item, x, y, mice=(1,), brush=0):
    c_int = ctypes.c_int
    e.dll.DLL_StartMapAction(c_int(item))
    e.action(item, x, y, brush, 1, False, True, 0)
    for m in mice:
        e.action(item, x, y, brush, 1, False, False, m)
    e.action(0, x, y, 0, 1, False, False, 0)

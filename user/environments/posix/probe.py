"""Native loader/ABI probe; test.sh runs it with cwd = OUT."""
import _ctypes, ctypes as C, os, random, re, subprocess
from elf_image import PAGE, base, maps, path, zero_fill

LIBC, VERSION = "libc.musl-x86_64.so.1", "RBT_POSIX_1.0"
assert not {"LD_PRELOAD", "LD_LIBRARY_PATH"} & set(os.environ), "LD_PRELOAD/LD_LIBRARY_PATH must be unset"
load = lambda name: C.CDLL(path(name), mode=os.RTLD_LOCAL | os.RTLD_NOW)
readelf = lambda *a: subprocess.check_output(["readelf", *a], text=True)

def gone(*names):
    left = {p for *_, p in maps()} & {path(n) for n in names}
    assert not left, f"still mapped: {left}"

def sym(lib, name):
    try:
        return _ctypes.dlsym(lib._handle, name)
    except OSError:
        return None

with open("exports.tsv") as f:
    exports = [line.rstrip("\n").split("\t") for line in f if line.strip()]
assert all(len(r) == 5 and r[3] == VERSION for r in exports)
owned = {}
for so, public, impl, *_ in exports:
    owned.setdefault(so, {})[public] = impl
assert LIBC in owned

ROOT = "librbt_posix.so.1"
host = C.CDLL(None)
root = load(ROOT)
root_base = base(ROOT)
facades = {so: load(so) for so in owned}
matrix = load("matrix.so")
images = [ROOT, *owned, "matrix.so"]
bases = {so: base(so) for so in images}
assert bases[ROOT] == root_base
print("ok single mapping:", *(f"{so}@{b:#x}" for so, b in bases.items()))

# Cold heap: whole anonymous pages of the root's largest writable zero-fill.
heap, heap_size = zero_fill(ROOT)
has_heap = heap_size >= 1 << 20
host.mincore.argtypes = [C.c_void_p, C.c_size_t, C.c_void_p]

# External heap: only the pure (0, 0) size query is made; this probe never binds.
assert "rbt_bind_heap" not in {r[1] for r in exports}, "rbt_bind_heap must stay canonical-only"
bind_heap, need = sym(root, "rbt_bind_heap"), 0
if bind_heap:
    need = C.CFUNCTYPE(C.c_int64, C.c_int64, C.c_int64)(bind_heap)(0, 0)
    assert need > 0 and need % PAGE == 0, f"rbt_bind_heap(0, 0) = {need}"
    assert not has_heap, f"external heap, yet the root has a {heap_size}-byte zero-fill"

def cold(when):
    if bind_heap:
        return print(f"ok heap {when}: external, unbound ({need} bytes required; residency not tested)")
    if not has_heap:
        return print(f"ok heap {when}: no heap (leaf-only root, no large zero-fill)")
    vec = (C.c_ubyte * (heap_size // PAGE))()
    assert host.mincore(heap, heap_size, vec) == 0, "mincore failed"
    resident = sum(v & 1 for v in vec)
    assert resident == 0, f"heap {when}: {resident}/{len(vec)} pages resident"
    print(f"ok heap {when}: 0/{len(vec)} pages resident")

cold("before calls")

# Names: facade-owned publics, canonical impls through DT_NEEDED, nothing leaked.
snapshot = maps()
owner = lambda a: next((p for l, h, _, p in snapshot if l <= a < h), None)
host.dlvsym.argtypes, host.dlvsym.restype = [C.c_void_p, C.c_char_p, C.c_char_p], C.c_void_p
every, impls = {r[1] for r in exports}, {r[2] for r in exports}
for so, names in owned.items():
    lib = facades[so]
    for public, impl in names.items():
        a, b = sym(lib, public), sym(root, impl)
        assert a and owner(a) == path(so), f"{so}:{public} not owned by its facade"
        assert host.dlvsym(lib._handle, public.encode(), VERSION.encode()) == a, public
        assert b and owner(b) == path(ROOT) and sym(lib, impl) == b, f"{so}:{impl}"
    leaked = [n for n in every - set(names) - impls if sym(lib, n)]
    assert not leaked, f"{so} exposes foreign names {leaked}"
for so in images:
    assert "rbtx_musl_" not in readelf("--dyn-syms", "-W", so), f"{so} exports rbtx_musl_*"
print("ok names:", *(f"{so}={len(n)}" for so, n in owned.items()))

def bind(lib):
    P, N = C.c_void_p, C.c_size_t
    for name, res, args in (("memcpy", P, [P, P, N]), ("memmove", P, [P, P, N]), ("strlen", N, [P]),
                            ("memset", P, [P, C.c_int, N]), ("memcmp", C.c_int, [P, P, N])):
        fn = getattr(lib, name)
        fn.restype, fn.argtypes = res, args
    return lib

rng = random.Random(1)
def copy(fn, dst, src, n):  # comparing the whole arena covers the canaries
    data = rng.randbytes(max(dst, src) + n + 64)
    buf = (C.c_ubyte * len(data)).from_buffer_copy(data)
    want = bytearray(data)
    want[dst:dst + n] = data[src:src + n]
    at = C.addressof(buf)
    assert fn(at + dst, at + src, n) == at + dst, "destination return"
    assert bytes(buf) == want, (fn.__name__, dst, src, n)

libc = bind(facades[LIBC])
for n in (0, 1, 3, 7, 16, 31, 32, 33, 65, 262147):
    for s, d in ((0, 0), (1, 0), (0, 3), (5, 11)):
        copy(libc.memcpy, 128 + n + d, 64 + s, n)
        copy(libc.memmove, 128 + n + d, 64 + s, n)  # disjoint
    for shift in (0, 1, 7, 16, 33):  # same pointer, then overlap both ways
        copy(libc.memmove, 65 + shift, 65, n)
        copy(libc.memmove, 65, 65 + shift, n)
    for value in (0x1234AB, -1, 0x100):
        data = rng.randbytes(n + 130)
        buf = (C.c_ubyte * len(data)).from_buffer_copy(data)
        at = C.addressof(buf) + 65
        assert libc.memset(at, value, n) == at
        assert bytes(buf) == data[:65] + bytes([value & 255]) * n + data[65 + n:], ("memset", n)
    text = rng.randbytes(n + 16).replace(b"\0", b"\xff")
    for off in range(16):
        buf = C.create_string_buffer(text[:off + n] + b"\0tail")
        assert libc.strlen(C.addressof(buf) + off) == n, ("strlen", off, n)
    x = C.create_string_buffer(b"p" + text[:n] + b"\xff")
    y = C.create_string_buffer(b"pqr" + text[:n] + b"\x01")
    a, b = C.addressof(x) + 1, C.addressof(y) + 3
    assert libc.memcmp(a, b, n) == 0, ("memcmp equal", n)
    assert libc.memcmp(a, b, n + 1) > 0 > libc.memcmp(b, a, n + 1), ("memcmp sign", n)
print("ok libc: memcpy memmove memset memcmp strlen")

# The SDK-linked image, with float canaries on both sides of the matrix.
Row = C.c_float * 4
def transform(fn, cells):
    raw = (C.c_float * 24)(*[99.0] * 4, *cells, *[99.0] * 4)
    fn.argtypes, fn.restype = [C.POINTER(Row)], None
    fn((Row * 4).from_buffer(raw, 16))
    assert list(raw[:4]) == list(raw[20:]) == [99.0] * 4, "matrix canary"
    return list(raw[4:20])

cells = [i * 1.5 - 7 for i in range(16)]
assert transform(matrix.mat4_identity, cells) == [float(i % 5 == 0) for i in range(16)]
assert transform(matrix.mat4_transpose, cells) == [cells[c * 4 + r] for r in range(4) for c in range(4)]
slots = re.findall(rf"^\s*([0-9a-f]+)\s+\S+\s+R_X86_64_JUMP_SLO\w*\s+\S+\s+memcpy@{re.escape(VERSION)}\b",
                   readelf("-rW", "matrix.so"), re.M)
assert len(slots) == 1, f"memcpy JUMP_SLOT entries: {slots}"
target = C.c_void_p.from_address(bases["matrix.so"] + int(slots[0], 16)).value
assert target == sym(facades[LIBC], "memcpy") and owner(target) == path(LIBC)
assert target != sym(host, "memcpy"), "memcpy bound to glibc"
print(f"ok SDK: identity, transpose; memcpy slot +0x{slots[0].lstrip('0')} -> {target:#x} in {LIBC}")
cold("after calls")

# Lifetime: the root outlives its clients, serves a reopened facade, then unmaps.
for lib in (matrix, *facades.values()):
    _ctypes.dlclose(lib._handle)
gone(*images[1:])
assert base(ROOT) == root_base
again = bind(load(LIBC))
copy(again.memmove, 66, 65, 33)
base(LIBC)
assert base(ROOT) == root_base
cold("after reopen")
_ctypes.dlclose(again._handle)
gone(LIBC)
_ctypes.dlclose(root._handle)
gone(*images)
print("ok lifetime: root survived alone at the same base; teardown left no mappings")
print("PASS")

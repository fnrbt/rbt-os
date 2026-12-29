"""Loader probe: python3 -B probe.py exports.tsv, with cwd holding the ELF images."""
import ctypes
import faulthandler
import itertools
import multiprocessing
import os
import struct
import sys
from pathlib import Path
from types import SimpleNamespace

import _ctypes

OUT = Path.cwd().resolve()
CANONICAL = "rbtx_posix"
KINDS = {"rbtx_mem": 1, "rbtx_surface": 2, "rbtx_graphics": 3}
PAGE = os.sysconf("SC_PAGE_SIZE")
TIMEOUT = 20
PT_LOAD, PF_W = 1, 2


def ensure(condition, message):
    if not condition:
        raise AssertionError(message)


def equal(label, actual, expected):
    ensure(actual == expected, f"{label}: got {actual!r}, expected {expected!r}")


class Image:
    """An ELF file and its current mapping in this process."""

    def __init__(self, stem):
        self.name = f"lib{stem}.so.1"
        self.path = (OUT / self.name).resolve(strict=True)
        data = self.path.read_bytes()
        equal(f"{self.name} ELF64 little-endian ident", data[:6], b"\x7fELF\x02\x01")
        self.file_bytes = len(data)
        phoff, = struct.unpack_from("<Q", data, 32)
        entry_size, count = struct.unpack_from("<HH", data, 54)
        headers = [struct.unpack_from("<IIQQQQQQ", data, phoff + i * entry_size) for i in range(count)]
        loads = [h for h in headers if h[0] == PT_LOAD]
        equal(f"{self.name} first PT_LOAD offset", loads[0][2], 0)
        self.first_vaddr = loads[0][3]
        self.end_vaddr = max(h[3] + h[6] for h in loads)
        self.zero_fill = []  # whole pages only: the partial first page is file-backed
        for _, flags, _, vaddr, _, filesz, memsz, _ in loads:
            start, end = -(-(vaddr + filesz) // PAGE) * PAGE, (vaddr + memsz) // PAGE * PAGE
            if flags & PF_W and end > start:
                self.zero_fill.append((start, end - start))
        self.zero_bytes = sum(size for _, size in self.zero_fill)

    def bias(self):
        """Load bias, or None when no part of the image is mapped."""
        with open("/proc/self/maps") as maps:
            rows = [line.rstrip("\n").split(maxsplit=5) for line in maps]
        rows = [row for row in rows if len(row) == 6 and row[5] == str(self.path)]
        if not rows:
            return None
        starts = [int(row[0].split("-")[0], 16) for row in rows if int(row[2], 16) == 0]
        equal(f"{self.name} offset-zero mappings", len(starts), 1)
        return starts[0] - self.first_vaddr

    def contains(self, address):
        return self.first_vaddr <= address - self.bias() < self.end_vaddr

    def resident(self):
        mincore = ctypes.CDLL(None, use_errno=True).mincore
        mincore.argtypes = ctypes.c_void_p, ctypes.c_size_t, ctypes.c_void_p
        total = 0
        for start, size in self.zero_fill:
            pages = (ctypes.c_ubyte * (size // PAGE))()
            if mincore(self.bias() + start, size, pages):
                raise OSError(ctypes.get_errno(), "mincore failed on zero-fill extent")
            total += PAGE * sum(page & 1 for page in pages)
        return total


class Veneer:
    """One dlopen reference; close() also drops the bound functions."""

    def __init__(self, stem, exports):
        self.lib = ctypes.CDLL(str(OUT / f"lib{stem}.so.1"), mode=os.RTLD_NOW | os.RTLD_LOCAL)
        self.handle = self.lib._handle
        self.api = SimpleNamespace()
        for public, (_, arity) in exports[stem].items():
            function = self.lib[public]
            function.argtypes, function.restype = [ctypes.c_int64] * arity, ctypes.c_int64
            setattr(self.api, public, function)

    def address(self, symbol):
        return ctypes.cast(self.lib[symbol], ctypes.c_void_p).value

    def close(self):
        handle, self.lib, self.api, self.handle = self.handle, None, None, None
        _ctypes.dlclose(handle)


def read_exports(path):
    exports = {}
    for line in Path(path).read_text().splitlines():
        stem, _pe, public, impl, arity = line.split("\t")
        ensure(public not in exports.setdefault(stem, {}), f"duplicate export {stem}:{public}")
        exports[stem][public] = impl, int(arity)
    equal("ELF stems in export map", set(exports), set(KINDS))
    return exports


def check_loaded(images, stems, rooted=False):
    expected = {*stems, CANONICAL} if stems or rooted else set()
    equal("mapped images", {stem for stem, image in images.items() if image.bias() is not None}, expected)


def check_symbols(images, veneers, exports):
    for stem, veneer in veneers.items():
        for public in set().union(*exports.values()):
            if public in exports[stem]:
                ensure(images[stem].contains(veneer.address(public)), f"{stem}:{public} is outside its own image")
            else:
                ensure(not hasattr(veneer.lib, public), f"{public} leaked into the {stem} handle")
    for impl in {impl for functions in exports.values() for impl, _ in functions.values()}:
        addresses = {veneer.address(impl) for veneer in veneers.values()}
        equal(f"distinct addresses of {impl}", len(addresses), 1)
        ensure(images[CANONICAL].contains(addresses.pop()), f"{impl} is outside the canonical image")


def check_pure(veneers):
    for stem, kind in KINDS.items():
        equal(f"{stem} rbtx_kind", veneers[stem].api.rbtx_kind(0), kind)
    left, right = (ctypes.create_string_buffer(data, 3) for data in (b"a\xffx", b"a\x01y"))
    a, b, compare = ctypes.addressof(left), ctypes.addressof(right), veneers["rbtx_mem"].api.rbtx_memcmp
    equal("memcmp results", [compare(a, b, 3), compare(b, a, 3), compare(a, b, 1), compare(a, a, 3)],
          [254, -254, 0, 0])
    top = (1 << 63) - 1
    for label, args, expected in (("negative count", (a, b, -1), -256), ("null left", (0, b, 1), -256),
                                  ("null right", (a, 0, 1), -256), ("left overflow", (top, b, 1), -256),
                                  ("right overflow", (a, top, 1), -256), ("nulls with zero count", (0, 0, 0), 0)):
        equal(f"memcmp {label}", compare(*args), expected)


def check_managed(surface, graphics):
    """Exercise shared state and return (live ids, painted id, its tint)."""
    ids = [surface.rbtx_create(3, 2, 100 + i) for i in range(16)]
    ensure(ids[0] == 1 and min(ids) > 0 and len(set(ids)) == 16, f"bad live ids: {ids}")
    equal("create with all slots live", surface.rbtx_create(3, 2, 1), 0)
    equal("tints of live ids", [surface.rbtx_tint(i) for i in ids], list(range(100, 116)))

    stale = ids.pop(5)
    equal("destroy, then destroy again", [surface.rbtx_destroy(stale), surface.rbtx_destroy(stale)], [1, 0])
    fresh = surface.rbtx_create(3, 2, 200)
    ensure(fresh > 0 and fresh != stale and fresh not in ids, f"slot reuse returned non-fresh id {fresh}")
    equal("stale id after slot reuse", [surface.rbtx_tint(stale), surface.rbtx_destroy(stale)], [-1, 0])

    size, tint, untouched = 3 * 2 * 4, 0x89ABCDEF, b"\xa5" * 32
    pixels = ctypes.create_string_buffer(untouched, len(untouched))
    address = ctypes.addressof(pixels)
    for label, args in {"null buffer": (fresh, tint, 0, size), "short buffer": (fresh, tint, address, size - 1),
                        "zero id": (0, tint, address, size), "stale id": (stale, tint, address, size),
                        "negative tint": (fresh, -1, address, size),
                        "33-bit tint": (fresh, 1 << 32, address, size)}.items():
        equal(f"paint with {label}", graphics.rbtx_paint(*args), -1)
        equal(f"pixels after {label}", pixels.raw, untouched)
        equal(f"tint after {label}", surface.rbtx_tint(fresh), 200)
    equal("paint's previous tint", graphics.rbtx_paint(fresh, tint, address, size), 200)
    equal("painted pixels and guard", pixels.raw, struct.pack("<I", tint) * 6 + untouched[size:])
    equal("tint shared across veneers", surface.rbtx_tint(fresh), tint)
    return ids + [fresh], fresh, tint


def check_lifetime(images, veneers, exports, live, painted, tint):
    canonical_bias = images[CANONICAL].bias()
    for stem in KINDS:
        again = Veneer(stem, exports)
        equal(f"repeated {stem} handle", again.handle, veneers[stem].handle)
        again.close()
        check_loaded(images, KINDS)
        equal(f"{stem} call after dropping one reference", veneers[stem].api.rbtx_kind(0), KINDS[stem])
    veneers["rbtx_surface"].close()
    check_loaded(images, KINDS.keys() - {"rbtx_surface"})
    veneers["rbtx_surface"] = Veneer("rbtx_surface", exports)
    check_loaded(images, KINDS)
    equal("canonical load bias after surface reload", images[CANONICAL].bias(), canonical_bias)
    surface = veneers["rbtx_surface"].api
    equal("tint after surface reload", surface.rbtx_tint(painted), tint)
    others = [i for i in live if i != painted]
    equal("destroy other live ids", [surface.rbtx_destroy(i) for i in others], [1] * len(others))

    # Allocate well over 16 MiB of managed Surface records while one stays live.
    create, destroy = surface.rbtx_create, surface.rbtx_destroy
    for _ in range(800_000):
        temporary = create(1, 1, 1)
        if temporary <= 0 or destroy(temporary) != 1:
            raise AssertionError(f"surface churn failed at id {temporary}")
    equal("tint after churn", surface.rbtx_tint(painted), tint)
    repaint, pixels = tint ^ 0xFFFFFFFF, (ctypes.c_uint32 * 6)()
    equal("repaint's previous tint", veneers["rbtx_graphics"].api.rbtx_paint(
        painted, repaint, ctypes.addressof(pixels), ctypes.sizeof(pixels)), tint)
    equal("repainted pixels", list(pixels), [repaint] * 6)
    equal("tint after repaint", surface.rbtx_tint(painted), repaint)
    print(f"canonical zero-fill resident bytes after 800000 surface churns: {images[CANONICAL].resident()}")
    equal("destroy painted id", destroy(painted), 1)


def close_all(images, veneers, order, rooted=False):
    for i, stem in enumerate(order, 1):
        veneers[stem].close()
        check_loaded(images, order[i:], rooted)


def check_rooted_environment(images, exports):
    """Normal lifetime: the app/loader roots the canonical image, so state outlives every veneer."""
    root = ctypes.CDLL(str(images[CANONICAL].path), mode=os.RTLD_NOW | os.RTLD_LOCAL)
    check_loaded(images, [], rooted=True)
    bias, order = images[CANONICAL].bias(), list(KINDS)

    def paint(veneers, surface_id, tint, previous):
        pixel = ctypes.c_uint32()
        equal("rooted paint's previous tint", veneers["rbtx_graphics"].api.rbtx_paint(
            surface_id, tint, ctypes.addressof(pixel), 4), previous)
        equal("rooted pixel and tint", (pixel.value, veneers["rbtx_surface"].api.rbtx_tint(surface_id)), (tint, tint))

    veneers = {stem: Veneer(stem, exports) for stem in order}
    painted = veneers["rbtx_surface"].api.rbtx_create(1, 1, 300)
    ensure(painted > 0, f"rooted create returned {painted}")
    paint(veneers, painted, 301, 300)
    close_all(images, veneers, order, rooted=True)
    equal("canonical load bias with no veneers", images[CANONICAL].bias(), bias)

    order.reverse()
    veneers = {stem: Veneer(stem, exports) for stem in order}
    check_loaded(images, KINDS, rooted=True)
    equal("canonical load bias after veneer reload", images[CANONICAL].bias(), bias)
    surface = veneers["rbtx_surface"].api
    equal("painted tint after veneer reload", surface.rbtx_tint(painted), 301)
    paint(veneers, painted, 302, 301)
    equal("rooted destroy", surface.rbtx_destroy(painted), 1)
    close_all(images, veneers, order, rooted=True)
    equal("canonical load bias before teardown", images[CANONICAL].bias(), bias)
    # Simulated app teardown, for test isolation only: a normal environment keeps its root.
    _ctypes.dlclose(root._handle)
    check_loaded(images, [])


def concurrent_process(order, tint, exports, barrier):
    faulthandler.dump_traceback_later(2 * TIMEOUT, exit=True)
    try:
        images = {stem: Image(stem) for stem in (CANONICAL, *KINDS)}
        veneers = {stem: Veneer(stem, exports) for stem in order}
        surface, graphics = veneers["rbtx_surface"].api, veneers["rbtx_graphics"].api
        equal("first id in process", surface.rbtx_create(1, 1, tint), 1)
        barrier.wait(TIMEOUT)  # both processes now hold a live id 1
        pixel = ctypes.c_uint32()
        equal("own tint", graphics.rbtx_paint(1, tint + 1, ctypes.addressof(pixel), 4), tint)
        barrier.wait(TIMEOUT)  # both processes have now changed their id 1
        equal("own painted tint", (surface.rbtx_tint(1), pixel.value), (tint + 1, tint + 1))
        equal("destroy", surface.rbtx_destroy(1), 1)
        close_all(images, veneers, order)
    except BaseException:
        barrier.abort()
        raise


def check_processes(exports):
    context = multiprocessing.get_context("spawn")
    barrier, order = context.Barrier(2), list(KINDS)
    workers = [context.Process(target=concurrent_process, args=(o, tint, exports, barrier))
               for o, tint in ((order, 1000), (order[::-1], 2000))]
    try:
        for worker in workers:
            worker.start()
        for worker in workers:
            worker.join(2 * TIMEOUT)
        equal("concurrent process exit codes", [worker.exitcode for worker in workers], [0, 0])
    finally:
        for worker in workers:
            if worker.is_alive():
                worker.kill()


def main():
    ensure(len(sys.argv) == 2, "usage: probe.py /absolute/path/to/exports.tsv")
    faulthandler.dump_traceback_later(6 * TIMEOUT, exit=True)
    exports = read_exports(sys.argv[1])
    images = {stem: Image(stem) for stem in (CANONICAL, *KINDS)}
    for stem, image in images.items():
        print(f"{image.name}: file {image.file_bytes} bytes, writable zero-fill {image.zero_bytes} bytes (whole pages)")
        if stem == CANONICAL:
            ensure(image.zero_bytes >= (32 << 20) - 2 * PAGE, "canonical image lacks the ~32 MiB heap window")
        else:
            ensure(image.zero_bytes < 64 << 10, f"{image.name} carries its own large zero-fill")

    # Rootless stress: only veneers hold the canonical image, so closing the last one unloads it.
    check_loaded(images, [])
    veneers = {stem: Veneer(stem, exports) for stem in KINDS}
    check_loaded(images, KINDS)
    check_symbols(images, veneers, exports)
    resident = [images[CANONICAL].resident()]
    check_pure(veneers)
    resident.append(images[CANONICAL].resident())
    state = check_managed(veneers["rbtx_surface"].api, veneers["rbtx_graphics"].api)
    resident.append(images[CANONICAL].resident())
    print("canonical zero-fill resident bytes (page-level heap proxy, not allocation size): "
          "loaded {}, after pure calls {}, after managed calls {}".format(*resident))
    ensure(resident[:2] == [0, 0] and resident[2] > 0, f"unexpected heap residency: {resident}")
    check_lifetime(images, veneers, exports, *state)
    close_all(images, veneers, list(KINDS))
    print("symbols, shared state, reference counts, surface reload and full unload: ok")

    for order in itertools.permutations(KINDS):
        veneers = {stem: Veneer(stem, exports) for stem in order}
        check_loaded(images, KINDS)
        equal(f"first id after full reload in order {order}", veneers["rbtx_surface"].api.rbtx_create(1, 1, 7), 1)
        close_all(images, veneers, order)
    print("fresh state after full reload in all 6 load orders: ok")
    check_rooted_environment(images, exports)
    print("normal rooted environment (checks above are rootless stress): state survives closing all veneers, "
          "unload only at simulated app teardown: ok")
    check_processes(exports)
    print("two concurrent processes with independent live id 1: ok")


if __name__ == "__main__":
    main()

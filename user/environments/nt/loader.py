"""Map trusted, privately built AMD64 DLLs into this process for integration tests.

    with loader.Image(Path(out), consumers=['sdk.dll']) as image:
        d3d = image.call('d3d9.dll', 'Direct3DCreate9', 32)
        print(image.report())

The production planner and linker place and bind the images. There is no TEB, loader
lock, entry point call or rbt_env_start here, and native faults kill the process.
"""
from contextlib import contextmanager
import ctypes
from ctypes import POINTER, byref, c_int, c_int64, c_long, c_size_t, c_uint, c_uint64, c_void_p
from dataclasses import dataclass
from functools import lru_cache
from itertools import groupby
import mmap
import operator
import os
from pathlib import Path
import platform
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / 'nt/modules'))
import closure
import compose

if sys.platform != 'linux' or platform.machine() != 'x86_64' or sys.maxsize < 1 << 32:
    raise ImportError('loader requires 64-bit Python on Linux x86_64')

PAGE = closure.PAGE
CANONICAL = 'rbt_nt.dll'
START = compose.BASE + compose.ENGINE_IMAGE_START
LIMIT = compose.BASE + compose.ENGINE_IMAGE_END

_ZERO = bytes(PAGE)
_MASK = (1 << 64) - 1
_PROT_NONE = 0
_RW = mmap.PROT_READ | mmap.PROT_WRITE
_ACCESS = {1: mmap.PROT_READ, 2: mmap.PROT_READ | mmap.PROT_EXEC, 3: _RW}  # compose page kinds
_MAP_FIXED_NOREPLACE = 0x100000
_MADV_NOHUGEPAGE = 15
_FFI_WIN64 = 3  # enum ffi_abi on non-Windows x86_64
_CLOSURE_BYTES = 128  # Exceeds sizeof(ffi_closure) in every libffi.so.8.


def _function(library, name, result, *arguments):
    function = getattr(library, name)
    function.restype, function.argtypes = result, arguments
    return function


_libc = ctypes.CDLL(None, use_errno=True)
_mmap = _function(_libc, 'mmap', c_void_p, c_void_p, c_size_t, c_int, c_int, c_int, c_long)
_munmap = _function(_libc, 'munmap', c_int, c_void_p, c_size_t)
_mprotect = _function(_libc, 'mprotect', c_int, c_void_p, c_size_t, c_int)
_madvise = _function(_libc, 'madvise', c_int, c_void_p, c_size_t, c_int)
_mincore = _function(_libc, 'mincore', c_int, c_void_p, c_size_t, c_void_p)

_Cif = c_uint64 * 8  # Opaque storage; ffi_cif itself is 32 bytes.
_Handler = ctypes.CFUNCTYPE(None, c_void_p, POINTER(c_uint64), POINTER(c_void_p), c_void_p)
_ffi = ctypes.CDLL('libffi.so.8')
_ffi_uint64 = ctypes.addressof(ctypes.c_byte.in_dll(_ffi, 'ffi_type_uint64'))
_prep_cif = _function(_ffi, 'ffi_prep_cif', c_int, c_void_p, c_int, c_uint, c_void_p, c_void_p)
_ffi_call = _function(_ffi, 'ffi_call', None, c_void_p, c_void_p, c_void_p, c_void_p)
_closure_alloc = _function(_ffi, 'ffi_closure_alloc', c_void_p, c_size_t, POINTER(c_void_p))
_closure_free = _function(_ffi, 'ffi_closure_free', None, c_void_p)
_prep_closure = _function(_ffi, 'ffi_prep_closure_loc', c_int,
                          c_void_p, c_void_p, _Handler, c_void_p, c_void_p)

_failures = []  # Callback exceptions waiting for native code to return to Python.


def _check(status, operation):
    if status:
        error = ctypes.get_errno()
        raise OSError(error, f'{operation}: {os.strerror(error)}')


@lru_cache(maxsize=None)
def _signature(arity):
    """Return a Win64 uint64(uint64...) cif and the type array it points into."""
    types = (c_void_p * arity)(*[_ffi_uint64] * arity)
    cif = _Cif()
    status = _prep_cif(cif, _FFI_WIN64, arity, _ffi_uint64, types)
    if status:
        raise RuntimeError(f'ffi_prep_cif failed for {arity} arguments: status {status}')
    return cif, types


def _raise_failure():
    # The first failure is the cause; later ones ran after a made-up zero result.
    if _failures:
        first = _failures[0]
        _failures.clear()
        raise first


def win64(address, *args):
    """Call a Win64 function with integer arguments and return its signed int64 result."""
    if not address:
        raise ValueError('call through a null function pointer')
    count = len(args)
    cif, _ = _signature(count)
    values = (c_uint64 * count)(*(operator.index(arg) & _MASK for arg in args))
    first = ctypes.addressof(values)
    pointers = (c_void_p * count)(*(first + 8 * i for i in range(count)))
    result = c_int64()
    _ffi_call(cif, address, byref(result), pointers)
    _raise_failure()
    return result.value


@contextmanager
def callback(arity, function):
    """Yield a Win64 pointer to function(*int64) -> int, valid only inside the block.

    An exception returns zero to native code, then propagates from the enclosing
    win64() call, or from this block if the callback ran outside one.
    """
    cif, _ = _signature(arity)

    def invoke(_, result, args, __):
        try:
            values = [c_int64.from_address(args[i]).value for i in range(arity)]
            result[0] = operator.index(function(*values)) & _MASK
        except BaseException as error:  # ctypes would print and discard it.
            result[0] = 0
            _failures.append(error)

    handler = _Handler(invoke)
    code = c_void_p()
    block = _closure_alloc(_CLOSURE_BYTES, byref(code))
    if not block:
        raise MemoryError('ffi_closure_alloc failed')
    try:
        status = _prep_closure(block, cif, handler, None, code)
        if status:
            raise RuntimeError(f'ffi_prep_closure_loc failed: status {status}')
        yield code.value
    except BaseException:
        _failures.clear()  # The block is already failing; do not leak into the next call.
        raise
    finally:
        _closure_free(block)
    _raise_failure()


@dataclass
class Stats:
    """Sizes in bytes, everything else in 4 KiB pages."""
    image_size: int
    file_size: int
    mapped: int
    zero: int
    resident_mapped: int = 0
    resident_used: int = 0


def _artifacts(out, consumers):
    names = [CANONICAL]
    manifest = out / 'exports.tsv'
    for number, line in enumerate(manifest.read_text('utf-8').splitlines(), 1):
        fields = line.split('\t')
        if len(fields) != 5 or not fields[0]:
            raise ValueError(f'{manifest}:{number}: expected five tab-separated fields')
        names.append(fields[0])
    return list(dict.fromkeys([*names, *consumers]))


class Image:
    """One closure of rbt_nt.dll, its facades and consumers; one can be open at a time."""

    def __init__(self, out, consumers=()):
        artifacts = _artifacts(Path(out).resolve(), consumers)
        self._load(out, artifacts, [name.lower() for name in artifacts], START, LIMIT, True)

    @classmethod
    def from_files(cls, root, grants, consumer, base=START, limit=LIMIT):
        """Load what one consumer reaches of the granted files, whose paths are relative to root.

        As in production, only forwarders that are reached are resolved and delay imports stay
        unbound. Granting a file does not load it.
        """
        image = cls.__new__(cls)
        image._load(root, grants, [consumer], base, limit, False)
        return image

    def _load(self, root, grants, roots, base, limit, eager):
        self.out = Path(root).resolve()
        self.stats = {}
        self._mapped = False
        self._code = set()
        self._base, self._limit, self._eager = base, limit, eager
        # Keep the planner: plan_closure() returns no way to resolve further exports.
        # The last two arguments are eager_forwarders and bind_delay.
        self._planner = closure._Planner(self.out, grants, {}, eager, eager)
        self.plan = self._planner.finish(roots, base, limit, {}, [])
        self._loaded = frozenset(self.plan['images'])
        problems = [str(blocker) for blocker in self.plan['blockers']]
        for name, record in self.plan['images'].items():
            if record['entry_rva']:
                problems.append(f"{name}: entry point {record['entry_rva']:#x} needs initialization")
            if record['tls_rva']:
                problems.append(f"{name}: TLS directory {record['tls_rva']:#x} is unsupported")
        if problems:
            raise ValueError(f'cannot load {self.out}:\n  ' + '\n  '.join(problems))

    def __enter__(self):
        if self._mapped:
            raise RuntimeError('image is already mapped')
        pages = {}
        compose.link(self.out, self.plan, pages, origin=compose.BASE, bind_delay=self._eager)
        try:
            self._map(pages)
        except BaseException:
            self._unmap()
            raise
        return self

    def __exit__(self, *_):
        try:
            self.measure()
        finally:
            self._unmap()

    def _map(self, pages):
        base, size = self._base, self._limit - self._base
        flags = mmap.MAP_PRIVATE | mmap.MAP_ANONYMOUS | _MAP_FIXED_NOREPLACE
        address = _mmap(base, size, _PROT_NONE, flags, -1, 0)
        if address != base:
            _check(address == _MASK, f'reserve {base:#x}-{self._limit:#x} (is another Image open?)')
            _munmap(address, size)  # Kernels before 4.17 treat the address as a hint.
            raise OSError(f'kernel did not honor MAP_FIXED_NOREPLACE at {base:#x}')
        self._mapped = True
        # Huge pages would populate untouched BSS. Failure means the kernel has none.
        _madvise(base, size, _MADV_NOHUGEPAGE)

        zero = {offset for offset, (_, data) in pages.items() if data == _ZERO}
        # Consecutive pages with the same access share one key, hence one mprotect.
        ordered = enumerate(sorted(pages.items()))
        for (kind, _), group in groupby(ordered, lambda item: (item[1][1][0],
                                                               item[1][0] - item[0] * PAGE)):
            run = [(offset, data) for _, (offset, (_, data)) in group]
            start, length = compose.BASE + run[0][0], len(run) * PAGE
            _check(_mprotect(start, length, _RW), f'make {start:#x} writable')
            for offset, data in run:
                if offset not in zero:
                    ctypes.memmove(compose.BASE + offset, bytes(data), PAGE)
            if _ACCESS[kind] != _RW:
                _check(_mprotect(start, length, _ACCESS[kind]), f'protect {start:#x}')
            if kind == 2:
                self._code.update(range(start, start + length, PAGE))

        for name, record in self.plan['images'].items():
            start = record['base'] - compose.BASE
            mapped = pages.keys() & set(range(start, start + record['size'], PAGE))
            resident = self._resident(record)
            self.stats[name] = Stats(record['size'], (self.out / record['path']).stat().st_size,
                                     len(mapped), len(mapped & zero), resident, resident)

    def _unmap(self):
        if self._mapped:
            _check(_munmap(self._base, self._limit - self._base), 'release images')
            self._mapped = False
            self._code.clear()

    @staticmethod
    def _resident(record):
        vector = (ctypes.c_ubyte * (record['size'] // PAGE))()
        _check(_mincore(record['base'], record['size'], vector), 'mincore')
        return sum(flags & 1 for flags in vector)

    def address(self, module, symbol):
        """Return the VA of an export, given by name or ordinal, following forwarders."""
        if not self._mapped:
            raise RuntimeError('image is not mapped')
        if module not in self._planner.images:
            raise LookupError(f'{module!r} is not loaded; have {", ".join(self.plan["images"])}')
        if not self._eager:
            # The planner has no target for a forwarder that nothing in the closure reached.
            export = self._planner.images[module].exports.get(symbol)
            if export is not None:
                ordinal, _, forwarder = export
                if forwarder is not None and (module, ordinal) not in self._planner.forward_to:
                    raise LookupError(f'{module}!{symbol} forwards to {forwarder}, which the plan did not reach')
        target = self._planner.resolve(module, symbol)
        if isinstance(target, int):
            raise LookupError(f'{module}!{symbol}: {self._planner.blockers[target]}')
        if target['module'] not in self._loaded:  # A forwarder that the plan did not reach.
            raise LookupError(f'{module}!{symbol} leads to {target["module"]}, which is not mapped')
        return target['va']

    def call(self, module, symbol, *args):
        address = self.address(module, symbol)
        if address & -PAGE not in self._code:
            raise TypeError(f'{module}!{symbol} at {address:#x} is not code')
        return win64(address, *args)

    def measure(self):
        """Refresh and return per-module Stats; the last values survive unmapping."""
        if self._mapped:
            for name, stats in self.stats.items():
                stats.resident_used = self._resident(self.plan['images'][name])
        return self.stats

    def report(self):
        """Format the measurements, canonical image first."""
        lines = [f'{"module":<24}{"SizeOfImage":>12}{"file bytes":>12}{"mapped":>8}{"zero":>8}'
                 f'{"res@map":>9}{"res@use":>9}  (last four in 4 KiB pages)']
        for name, stats in sorted(self.measure().items(), key=lambda item: item[0] != CANONICAL):
            lines.append(f'{name:<24}{stats.image_size:>12}{stats.file_size:>12}{stats.mapped:>8}'
                         f'{stats.zero:>8}{stats.resident_mapped:>9}{stats.resident_used:>9}')
        return '\n'.join(lines)

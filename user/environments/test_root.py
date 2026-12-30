"""Bootstrap the published POSIX root as its loader would, then check per-thread errno and EGL errors.

Also check that the managed heap, external or in the image, stays untouched until the first EGL call.

Usage: python3 -B test_root.py OUT
"""
import _ctypes
import ctypes
import os
import signal
import sys
import threading
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager

import host

# Python's built-in posix module hides the sibling posix package, so import from its directory.
sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), "posix"))
from elf_image import zero_fill

PR_SET_DUMPABLE = 4
PR_SET_THP_DISABLE = 41
MIN_EMBEDDED_HEAP = (32 << 20) - host.PAGE  # its first page may be partly file-backed

native = ctypes.CDLL(None, use_errno=True)
native.mincore.argtypes = [ctypes.c_void_p, ctypes.c_size_t, ctypes.c_void_p]
native.prctl.argtypes = [ctypes.c_int] + [ctypes.c_ulong] * 4

EGL_SUCCESS = 0x3000
EGL_BAD_PARAMETER = 0x300C
EGL_OPENGL_ES_API = 0x30A0

BindApi = ctypes.CFUNCTYPE(ctypes.c_uint32, ctypes.c_uint32)
GetError = ctypes.CFUNCTYPE(ctypes.c_int32)
ErrnoLocation = ctypes.CFUNCTYPE(ctypes.c_void_p)
ThreadCallback = ctypes.CFUNCTYPE(ctypes.c_void_p, ctypes.c_void_p)
Backend = ctypes.c_void_p * 24  # rbt_pal_backend_t


class PalTls(ctypes.Structure):  # rbt_pal_tls_t
    _fields_ = [
        ("self", ctypes.c_void_p),
        ("errno", ctypes.c_int32),
        ("reserved", ctypes.c_uint32),
        ("user_data", ctypes.c_uint64),
        ("slots", ctypes.c_void_p * 32),
        ("slot_gen", ctypes.c_uint32 * 32),
    ]


class ThreadBlock(threading.local):
    """Runs __init__ on each thread's first access and keeps its block until that thread exits."""

    def __init__(self):
        self.tls = PalTls()
        self.address = ctypes.addressof(self.tls)
        self.tls.self = self.address


thread_block = ThreadBlock()


# The loader owns errno: this returns its cell directly. It is not the legacy
# RBT_PAL_USE_LIBC_ERRNO path, which would recurse through the facade's __errno_location.
@ThreadCallback
def get_errno(_user):
    return thread_block.address + PalTls.errno.offset


@ThreadCallback
def current_tls(_user):
    return thread_block.address


# The root borrows the callbacks, so all three stay referenced for the life of the process.
backend = Backend()
backend[1] = ctypes.cast(get_errno, ctypes.c_void_p).value
backend[2] = ctypes.cast(current_tls, ctypes.c_void_p).value


def expect(what, actual, expected):
    if actual != expected:
        raise SystemExit(f"test_root.py: {what}: got {actual:#x}, expected {expected:#x}")


@contextmanager
def open_library(path):
    handle = _ctypes.dlopen(path, os.RTLD_NOW | os.RTLD_LOCAL)
    try:
        yield handle
    finally:
        _ctypes.dlclose(handle)


# Bindings are resolved per call, so none can outlive the handle.
def bind_api(egl, api):
    return BindApi(_ctypes.dlsym(egl, "eglBindAPI"))(api)


def get_error(egl):
    return GetError(_ctypes.dlsym(egl, "eglGetError"))()


def errno_location(libc):
    return ErrnoLocation(_ctypes.dlsym(libc, "__errno_location"))() or 0


def check_errno_cell(who, libc, value):
    """Check that the facade returns this thread's zeroed native cell, then write value through it."""
    location = errno_location(libc)
    expect(f"{who}'s errno location", location, thread_block.address + 8)
    cell = ctypes.c_int32.from_address(location)
    expect(f"{who}'s initial errno", cell.value, 0)
    cell.value = value
    expect(f"{who}'s native errno", thread_block.tls.errno, value)
    return location


def check_other_errno(libc, main_location):
    location = check_errno_cell("other thread", libc, 22)
    expect("other thread shares main's errno cell", location == main_location, False)


def check_errno(path):
    with open_library(path) as libc, ThreadPoolExecutor(max_workers=1) as pool:
        location = check_errno_cell("main thread", libc, 11)
        pool.submit(check_other_errno, libc, location).result()
        expect("main thread's later errno location", errno_location(libc), location)
        expect("main thread's preserved errno", ctypes.c_int32.from_address(location).value, 11)


def check_other_thread(egl):
    expect("other thread's initial error", get_error(egl), EGL_SUCCESS)
    expect("other thread's eglBindAPI(ES)", bind_api(egl, EGL_OPENGL_ES_API), 1)


def set_process_option(option, value):
    if native.prctl(option, value, 0, 0, 0) != 0:
        raise OSError(ctypes.get_errno(), f"prctl({option}, {value})")


def env_start(root):
    start = root.rbt_env_start
    start.argtypes = [ctypes.c_void_p, ctypes.c_int64]
    start.restype = ctypes.c_int64
    return start


def check_unbound(root, egl_path):
    """Check in a child that entering managed code without a heap dies on the compiler's UD2."""
    child = os.fork()
    if child == 0:
        status = 1
        try:
            set_process_option(PR_SET_DUMPABLE, 0)  # unlike RLIMIT_CORE, also stops piped core dumps
            signal.alarm(10)
            if env_start(root)(backend, 0) == 0:
                with open_library(egl_path) as egl:
                    bind_api(egl, 0)
                    status = 2
        finally:
            os._exit(status)
    result = os.waitstatus_to_exitcode(os.waitpid(child, 0)[1])
    if result != -signal.SIGILL:
        outcome = {1: "setup failed", 2: "eglBindAPI returned"}.get(result, f"exit code {result}")
        raise SystemExit(f"test_root.py: EGL without a bound heap: {outcome}, expected death by SIGILL")


def bind_heap(root, egl_path):
    """Bind an external heap through host.py, checking the refusals around it."""
    bind = host.heap_binder(root)
    if bind is None:
        return host.bind_heap(root)
    check_unbound(root, egl_path)

    size = host.required_bytes(bind)
    with host.map_private(size + host.PAGE) as scratch:
        address = host.address_of(scratch)
        expect("unaligned heap", bind(address + 1, size), -1)
        expect("undersized heap", bind(address, size - host.PAGE), -1)
        region = host.bind_heap(root)
        expect("second heap", bind(address, size), -2)
    expect("required heap size after binding", bind(0, 0), size)
    return region


def locate_heap(root_path, region):
    """Return the heap's label, address, size and count of pages to ignore at each end."""
    if region is not None:
        return "external heap", host.address_of(region), len(region), 0
    address, size = zero_fill(root_path)
    if size < MIN_EMBEDDED_HEAP:
        raise SystemExit(f"test_root.py: largest zero-fill is {size} bytes, too small to hold the heap")
    # The zero-fill also holds native cells, which may touch its first and last pages.
    return "embedded heap (zero-fill proxy)", address, size, 1


def check_heap(heap, stage, active):
    """Check with mincore, which touches no pages, whether the heap has been used."""
    label, address, size, edge = heap
    start = address & -host.PAGE
    count = (address + size - start + host.PAGE - 1) // host.PAGE
    vector = (ctypes.c_ubyte * count)()
    if native.mincore(start, count * host.PAGE, vector) != 0:
        raise OSError(ctypes.get_errno(), f"mincore of {label} at {start:#x}, {count} pages")
    pages = [page & 1 for page in vector]
    used = sum(pages[edge : count - edge])
    ignored = f", plus {sum(pages) - used} at its ends" if edge else ""
    summary = f"{label} {stage}: {used} of {count} pages resident{ignored}"
    if (used > 0) != active:
        raise SystemExit(f"test_root.py: {summary}, expected {'some' if active else 'none'}")
    print(f"root: {summary}")


def check_start(root):
    start = env_start(root)
    expect("null backend", start(None, 0), -1)
    expect("empty backend", start(Backend(), 0), -1)
    without_errno = Backend(*backend)
    without_errno[1] = None
    expect("TLS backend without get_errno", start(without_errno, 0), -1)
    expect("VFS capability without VFS operations", start(backend, 1), -1)
    expect("TLS-only backend", start(backend, 0), 0)
    expect("replacement backend", start(backend, 0), -1)


def check_egl(path):
    with open_library(path) as egl:
        expect("eglBindAPI(0)", bind_api(egl, 0), 0)

    # The pending error lives in the root, so it survives closing the facade.
    with open_library(path) as egl, ThreadPoolExecutor(max_workers=1) as pool:
        pool.submit(check_other_thread, egl).result()
        expect("main thread's pending error", get_error(egl), EGL_BAD_PARAMETER)
        expect("main thread's cleared error", get_error(egl), EGL_SUCCESS)


if len(sys.argv) != 2 or not os.path.isabs(sys.argv[1]):
    raise SystemExit("usage: test_root.py OUT (absolute path)")
out = sys.argv[1]
root_path = os.path.join(out, "librbt_posix.so.1")
egl_path = os.path.join(out, "libEGL.so.1")
set_process_option(PR_SET_THP_DISABLE, 1)  # one touch must make only one page resident
root = ctypes.CDLL(root_path)  # never closed
region = bind_heap(root, egl_path)  # stays mapped as long as root is loaded
heap = locate_heap(root_path, region)
check_heap(heap, "at startup", active=False)
check_start(root)
check_errno(os.path.join(out, "libc.musl-x86_64.so.1"))
check_heap(heap, "after errno", active=False)
check_egl(egl_path)
check_heap(heap, "after EGL", active=True)
print("root: ok")

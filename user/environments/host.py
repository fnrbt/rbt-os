"""Acceptance-test host support for a canonical POSIX root built with rbtc --external-heap."""
import ctypes
import mmap
import os

PAGE = os.sysconf("SC_PAGE_SIZE")


def heap_binder(root):
    """Return the root's rbt_bind_heap, or None if its heap is in the image."""
    if not hasattr(root, "rbt_bind_heap"):
        return None
    bind = root.rbt_bind_heap
    bind.argtypes = [ctypes.c_int64, ctypes.c_int64]
    bind.restype = ctypes.c_int64
    return bind


def required_bytes(bind):
    size = bind(0, 0)
    if size <= 0 or size % PAGE:
        raise SystemExit(f"host.py: rbt_bind_heap: invalid required size {size}")
    return size


def map_private(size):
    """Map demand-zero memory without touching it."""
    return mmap.mmap(
        -1, size, flags=mmap.MAP_PRIVATE | mmap.MAP_ANONYMOUS, prot=mmap.PROT_READ | mmap.PROT_WRITE
    )


def address_of(region):
    return ctypes.addressof(ctypes.c_char.from_buffer(region))


def bind_heap(root):
    """Bind the root's external heap before any managed export runs.

    Return the mapping, which the caller must keep for the life of the process, or None if the
    heap is in the image.
    """
    bind = heap_binder(root)
    if bind is None:
        return None
    size = required_bytes(bind)
    region = map_private(size)
    status = bind(address_of(region), size)
    if status != 0:
        region.close()
        raise SystemExit(f"host.py: rbt_bind_heap: binding {size} bytes returned {status}")
    return region

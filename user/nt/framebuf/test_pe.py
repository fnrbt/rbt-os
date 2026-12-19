"""Call the real display driver's DDI with its upstream PE import closure."""
import ctypes as c
import mmap
import os
from pathlib import Path
import resource
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'modules'))
from closure import WIN32K_ARTIFACTS, plan_closure
from compose import BASE, PAGE, link

FRAMEBUF = 'win32ss/drivers/displays/framebuf/framebuf.dll'
TEST = 'framebuf-test.exe'
TEST_BASE = BASE + 0x4000000
LIMIT = TEST_BASE + 0x10000


def checked(result):
    if result in (-1, c.c_void_p(-1).value):
        error = c.get_errno()
        raise OSError(error, os.strerror(error))
    return result


def entry(plan, name):
    image = plan['images'][name]
    return image['base'] + image['entry_rva']


def invoke(work, test, enable):
    thunk = c.CDLL(str(work / 'entry.so'))
    thunk.invoke.argtypes = [c.c_void_p] * 5
    thunk.invoke.restype = c.c_int
    fd = os.memfd_create('display-grant', os.MFD_CLOEXEC)
    try:
        os.ftruncate(fd, PAGE)
        with (mmap.mmap(fd, PAGE) as producer, mmap.mmap(fd, PAGE) as compositor,
              mmap.mmap(-1, PAGE) as private):
            buffers = [c.addressof(c.c_char.from_buffer(b)) for b in (producer, compositor, private)]
            rc = thunk.invoke(test, enable, *buffers)
            if rc:
                raise SystemExit(f'framebuf-test failed at test.c:{rc}')
    finally:
        os.close(fd)


def run(upstream, work):
    engine = plan_closure(upstream, ['framebuf.dll'], (FRAMEBUF, *WIN32K_ARTIFACTS),
                          base=BASE, limit=TEST_BASE)
    if any(p['target'] is None or p['target']['module'] != 'win32k.sys'
           for p in engine['images']['framebuf.dll']['imports']):
        raise SystemExit('framebuf.dll imports did not resolve to the upstream engine')
    probe = plan_closure(work, [TEST], (TEST,), base=TEST_BASE, limit=LIMIT,
                         placements={TEST: TEST_BASE})
    pages = {}
    link(upstream, engine, pages)
    link(work, probe, pages)
    enable_address, test_address = entry(engine, 'framebuf.dll'), entry(probe, TEST)
    if any(pages.get((n - BASE) & -PAGE, (0,))[0] != 2 for n in (enable_address, test_address)):
        raise SystemExit('entrypoint is not executable')

    libc = c.CDLL(None, use_errno=True)
    libc.mmap.argtypes = [c.c_void_p, c.c_size_t, c.c_int, c.c_int, c.c_int, c.c_long]
    libc.mmap.restype = c.c_void_p
    libc.mprotect.argtypes = [c.c_void_p, c.c_size_t, c.c_int]
    libc.munmap.argtypes = [c.c_void_p, c.c_size_t]
    address = checked(libc.mmap(BASE, LIMIT - BASE, 0,
                                mmap.MAP_PRIVATE | mmap.MAP_ANONYMOUS | 0x100000, -1, 0))
    try:
        if address != BASE:
            raise ValueError('could not reserve the native image address')
        protections = (0, mmap.PROT_READ, mmap.PROT_READ | mmap.PROT_EXEC,
                       mmap.PROT_READ | mmap.PROT_WRITE)
        for offset, (kind, data) in pages.items():
            at = BASE + offset
            checked(libc.mprotect(at, PAGE, mmap.PROT_READ | mmap.PROT_WRITE))
            c.memmove(at, bytes(data), PAGE)
            checked(libc.mprotect(at, PAGE, protections[kind]))
        resource.setrlimit(resource.RLIMIT_CORE, (0, 0))
        invoke(work, test_address, enable_address)
    finally:
        checked(libc.munmap(address, LIMIT - BASE))
    print('PASS: upstream framebuf.dll DDI (no active engine device); bounded private video aperture and shared presentation alias')


if __name__ == '__main__':
    if len(sys.argv) != 3:
        raise SystemExit(f'usage: {sys.argv[0]} REACTOS_OUT WORK_DIR')
    run(*(Path(arg).resolve(strict=True) for arg in sys.argv[1:]))

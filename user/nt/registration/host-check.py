#!/usr/bin/env python3
"""Execute the actual fixed-address registration PE pair on AMD64 Linux."""
import ctypes as c
import mmap
import os
from pathlib import Path
import resource
import subprocess
import sys

sys.path.insert(0, str(Path(__file__).resolve().parent.parent / 'modules'))
from compose import BASE, PAGE, link, plan_closure

LIMIT = 0x2000000
DLL = BASE + 0x1300000
ARTIFACTS = ('registration.exe', 'registration.dll')


def checked(result):
    if result == -1 or result == c.c_void_p(-1).value:
        error = c.get_errno()
        raise OSError(error, os.strerror(error))
    return result


def run(directory):
    plan = plan_closure(directory, [ARTIFACTS[0]], ARTIFACTS, base=BASE,
                        limit=BASE + LIMIT, placements=dict(zip(ARTIFACTS, (BASE, DLL))))
    pages = {}
    link(directory, plan, pages)
    if any(0x20000 <= offset < 0xe00000 for offset in pages):
        raise ValueError('image overlaps the native bridge or reserved memory')

    thunk = directory / 'host-entry.so'
    subprocess.run([os.environ.get('CC', 'cc'), '-shared', '-fPIC', '-O2', '-x', 'c',
                    '-o', str(thunk), '-'], check=True, env={**os.environ, 'TMPDIR': str(directory)},
                   input=b'int invoke(void *entry, unsigned identity) {\n'
                         b'    return ((int (__attribute__((ms_abi)) *)(unsigned))entry)(identity);\n'
                         b'}\n')
    invoke = c.CDLL(str(thunk)).invoke
    invoke.argtypes = [c.c_void_p, c.c_uint]
    invoke.restype = c.c_int

    libc = c.CDLL(None, use_errno=True)
    libc.mmap.argtypes = [c.c_void_p, c.c_size_t, c.c_int, c.c_int, c.c_int, c.c_long]
    libc.mmap.restype = c.c_void_p
    for name in ('mprotect', 'munmap'):
        getattr(libc, name).argtypes = [c.c_void_p, c.c_size_t] + ([c.c_int] if name == 'mprotect' else [])
    address = checked(libc.mmap(BASE, LIMIT, 0, mmap.MAP_PRIVATE | mmap.MAP_ANONYMOUS | 0x100000, -1, 0))
    try:
        if address != BASE:
            raise ValueError('could not reserve the native image address')
        for offset, (kind, data) in pages.items():
            at = BASE + offset
            checked(libc.mprotect(at, PAGE, mmap.PROT_READ | mmap.PROT_WRITE))
            c.memmove(at, bytes(data), PAGE)
            checked(libc.mprotect(at, PAGE, (0, mmap.PROT_READ, mmap.PROT_READ | mmap.PROT_EXEC,
                                            mmap.PROT_READ | mmap.PROT_WRITE)[kind]))
        entry = BASE + plan['images'][ARTIFACTS[0]]['entry_rva']
        children = {}
        for identity in (1, 2):
            pid = os.fork()
            if pid == 0:
                resource.setrlimit(resource.RLIMIT_CORE, (0, 0))
                os._exit(invoke(entry, identity))
            children[identity] = pid
        failures = []
        for identity, pid in children.items():
            _, status = os.waitpid(pid, 0)
            result = os.waitstatus_to_exitcode(status)
            if result:
                failures.append(f'identity {identity}: {result}')
        if failures:
            raise SystemExit('registration PE failed (' + ', '.join(failures) + ')')
    finally:
        checked(libc.munmap(address, LIMIT))
    print('PASS: AMD64 registration PE lifecycle in two private Linux processes')


if __name__ == '__main__':
    if len(sys.argv) != 2:
        raise SystemExit(f'usage: {sys.argv[0]} OUTPUT_DIR')
    run(Path(sys.argv[1]).resolve(strict=True))

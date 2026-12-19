"""Run the fixed Win64 storage regression against the pinned native PE providers."""
import ctypes as c
import mmap
import os
from pathlib import Path
import resource
import shutil
import subprocess
import sys

import pefile
from compose import BASE, DLL, PAGE, KERNEL32_ARTIFACTS, plan_closure, link


THUNK = b'''
int call_storage(void *entry) {
    return ((int (__attribute__((ms_abi)) *)(void))entry)();
}
void init_nls(void *entry, void *a, void *o, void *u, void *info) {
    ((void (__attribute__((ms_abi)) *)(void *, void *, void *, void *))entry)(a, o, u, info);
}
void reset_nls(void *entry, void *info) {
    ((void (__attribute__((ms_abi)) *)(void *))entry)(info);
}
'''


def main(cache, work):
    exe = 'storage-test.exe'
    artifacts = tuple('reactos-out/' + path for path in KERNEL32_ARTIFACTS)
    for path, artifact in zip(KERNEL32_ARTIFACTS, artifacts):
        target = work / artifact
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(cache / 'out' / path, target)
    limit = 0x2000000
    plan = plan_closure(work, [exe], (exe, *artifacts), base=BASE, limit=BASE + limit,
                        placements={exe: BASE, 'ntdll.dll': DLL, 'ntdll_vista.dll': BASE + 0x1400000,
                                    'kernel32.dll': BASE + 0x1500000})
    pages = {}
    link(work, plan, pages)

    thunk_path = work / 'storage-entry.so'
    subprocess.run([os.environ.get('CC', 'cc'), '-shared', '-fPIC', '-O2', '-x', 'c',
                    '-o', str(thunk_path), '-'], input=THUNK, check=True)
    thunk = c.CDLL(str(thunk_path))
    thunk.init_nls.argtypes = [c.c_void_p] * 5
    thunk.init_nls.restype = None
    thunk.reset_nls.argtypes = [c.c_void_p] * 2
    thunk.reset_nls.restype = None
    thunk.call_storage.argtypes = [c.c_void_p]
    thunk.call_storage.restype = c.c_int

    libc = c.CDLL(None, use_errno=True)
    libc.mmap.argtypes = [c.c_void_p, c.c_size_t, c.c_int, c.c_int, c.c_int, c.c_long]
    libc.mmap.restype = c.c_void_p
    libc.mprotect.argtypes = [c.c_void_p, c.c_size_t, c.c_int]
    libc.syscall.argtypes = [c.c_long, c.c_long, c.c_void_p]
    libc.syscall.restype = c.c_long
    if libc.mmap(BASE, limit, 0, mmap.MAP_PRIVATE | mmap.MAP_ANONYMOUS | 0x100000, -1, 0) != BASE:
        raise OSError(c.get_errno(), 'reserving native image range')
    for offset, (kind, data) in pages.items():
        at = BASE + offset
        if libc.mprotect(at, PAGE, mmap.PROT_READ | mmap.PROT_WRITE):
            raise OSError(c.get_errno(), 'mapping native image page')
        c.memmove(at, bytes(data), PAGE)
        if libc.mprotect(at, PAGE, (0, mmap.PROT_READ, mmap.PROT_READ | mmap.PROT_EXEC,
                                    mmap.PROT_READ | mmap.PROT_WRITE)[kind]):
            raise OSError(c.get_errno(), 'protecting native image page')

    # Provide the TEB for SetLastError and initialize NLS exactly through NTDLL.
    teb = c.create_string_buffer(0x2000)
    c.c_void_p.from_buffer(teb, 0x30).value = c.addressof(teb)
    resource.setrlimit(resource.RLIMIT_CORE, (0, 0))
    if libc.syscall(158, 0x1001, c.addressof(teb)):  # arch_prctl(ARCH_SET_GS)
        raise OSError(c.get_errno(), 'setting Win64 TEB')
    with pefile.PE(str(work / plan['images']['ntdll.dll']['path'])) as ntdll:
        exports = {s.name: DLL + s.address for s in ntdll.DIRECTORY_ENTRY_EXPORT.symbols if s.name}
    nls = [c.create_string_buffer((cache / path).read_bytes()) for path in
           ('out/media/nls/c_1252.nls', 'out/media/nls/c_437.nls', 'src/media/nls/l_intl.nls')]
    info = c.create_string_buffer(256)
    thunk.init_nls(exports[b'RtlInitNlsTables'], *nls, info)
    thunk.reset_nls(exports[b'RtlResetRtlTranslations'], info)

    result = thunk.call_storage(BASE + plan['images'][exe]['entry_rva'])
    if result:
        raise SystemExit(f'StorageTest failed at source line {result}')
    print('PASS: Win64 private registry and file projection with ReactOS CMLIB and NTDLL')


if __name__ == '__main__':
    main(*(Path(arg) for arg in sys.argv[1:]))

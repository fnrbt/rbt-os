"""Bind an unchanged GUI executable to explicitly supplied native and projected PEs."""
from pathlib import Path
import os
import struct
import sys
import pefile
from closure import plan_closure, KERNEL32_ARTIFACTS, bind_iat
from compose import compose, layout, emit, BASE, DLL, NLS_INPUTS, PAGE

APP = BASE + 0x1920000
STORE = BASE + 0x1ff0000
NLS_RANGES = tuple((BASE + start, BASE + start + ((size + PAGE - 1) & -PAGE))
                   for start, _, size in NLS_INPUTS if BASE + start >= DLL)
NATIVE = {'ntdll.dll': DLL, 'ntdll_vista.dll': BASE + 0x1400000,
          'kernel32.dll': BASE + 0x1500000}
# Only the entry executable sees these interpositions. Native DLL-to-DLL
# imports (and the adapter's own Kernel32 imports) retain their real targets.
KERNEL_ADAPTER = set('ExitProcess GetTickCount GetLocalTime GetLastError SetLastError '
                     'CreateFileA CreateFileW ReadFile WriteFile SetFilePointer SetFilePointerEx '
                     'CreateFileMappingW MapViewOfFile UnmapViewOfFile GetFullPathNameW '
                     'GetFileAttributesW GetFileSize SetEndOfFile FreeLibrary '
                     'CloseHandle GetProfileIntW WriteProfileStringW LoadLibraryW'.split())


def package(root, exe, rights, template, entry):
    with pefile.PE(exe) as app:
        if app.FILE_HEADER.Characteristics & 0x2000 or app.OPTIONAL_HEADER.Subsystem != 2:
            raise ValueError('expected GUI executable')
        bindings = {}
        for desc in app.DIRECTORY_ENTRY_IMPORT:
            name = desc.dll.decode('ascii').lower()
            for symbol in desc.imports:
                key = symbol.name.decode('ascii') if symbol.name else symbol.ordinal
                if name in ('advapi32.dll', 'gdi32.dll', 'msvcrt.dll', 'shell32.dll',
                            'comctl32.dll', 'comdlg32.dll', 'getuname.dll') or (
                        name == 'kernel32.dll' and key in KERNEL_ADAPTER):
                    bindings[exe, name, key] = 'user32.dll'
    plan = plan_closure(root, [exe, 'kernel32.dll', 'user32.dll'], (exe, 'user32.dll', *NATIVE),
                        base=DLL, limit=STORE, bindings=bindings,
                        placements={exe: APP, **NATIVE}, reserved=NLS_RANGES)
    if plan['blockers']:
        raise ValueError((exe, plan['blockers']))
    pages = template.copy()
    for name in (exe, 'user32.dll'):
        record = plan['images'][name]
        with pefile.PE(name) as pe:
            image = layout(pe, record['base'], record['size'], pages)
            bind_iat(image, record)
            if name == 'user32.dll':
                init = record['base'] + next(s.address for s in pe.DIRECTORY_ENTRY_EXPORT.symbols
                                             if s.name == b'AppStorageInit')
    target = APP + plan['images'][exe]['entry_rva']
    if pages.get((target - BASE) & -PAGE, (0,))[0] != 2:
        raise ValueError('non-executable entry')
    startup = bytearray(pages[0xe01000][1])
    # A file and a writable CMLIB hive are different launch grants.
    if rights not in (0, 1, 2, 3, 4, 8, 12):
        raise ValueError('unsupported storage grant')
    size = 8 * PAGE if rights & 12 else PAGE if rights else 0
    if rights:
        pages[STORE - BASE] = (3, struct.pack('<I', rights).ljust(PAGE, b'\0'))
        for offset in range(PAGE, size, PAGE):
            pages[STORE - BASE + offset] = (3, bytes(PAGE))
    struct.pack_into('<5Q', startup, 56, APP, target, init, STORE if rights else 0, size)
    pages[0xe01000] = (1, startup)
    emit(Path(exe).with_suffix('.pages'), pages, entry)


def main(cache, grants):
    work = Path.cwd()
    os.chdir(cache)
    with pefile.PE(str(work / 'launch.exe')) as launcher, pefile.PE('out/' + KERNEL32_ARTIFACTS[1]) as dll:
        pages, entry = compose(launcher, dll, desktop=True)
    os.chdir(work)
    for grant in grants:
        exe, rights = grant.split(':')
        if Path(exe).name != exe or not exe.endswith('.exe') or int(rights) not in range(16):
            raise ValueError('invalid executable grant')
        package(work, exe, int(rights), pages, entry)


if __name__ == '__main__':
    main(sys.argv[1], sys.argv[2:])

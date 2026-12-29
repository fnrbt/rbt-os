"""Check desktop packing of independently linked PEs: runtime_pack.py CACHE RUNTIME_BIN

RUNTIME_BIN holds runtime.exe and workpool++.dll from runtime.sh. CACHE needs the
stock images and a prebuilt engine-amd64/out. Both are only read. This selects
the images with RBT_NT_APP and RBT_NT_DLLS, then runs native.py's real desktop
packer. It also checks app.py's package manifests, and the test-only pair of
packages that RBT_NT_DOMAIN_PROOF selects. It does not pack the executive or
compose a bootable image.
"""

import argparse
from contextlib import chdir, contextmanager, redirect_stdout
import io
import json
import os
from pathlib import Path
from shutil import copyfile
import struct
import subprocess
import sys
from tempfile import TemporaryDirectory
from unittest import mock

import pefile

# native.py selects its image set from the first two when it is imported, and
# app.py rejects these in some modes. Drop a caller's stale settings before that.
for setting in ('NT_CAPDLLS', 'NT_PUZZLES', 'RBT_NT_PACKAGE', 'RBT_NT_DATA', 'RBT_NT_ARGS', 'RBT_NT_CWD',
                'RBT_NT_NONINTERACTIVE', 'RBT_NT_DOMAIN_PROOF', 'RBT_NT_SHELL', 'RBT_NT_XAUDIO2_7'):
    os.environ.pop(setting, None)

import app
from app import (LAUNCH_FILE, PEER_FILE, SPOOLER_DLL, External, external_images, external_selection,
                 external_selections, launch_record, package_manifest)
from compose import layout
import native
from native import BASE, PAGE
import pack
from pack import FAST
import veneers

EXE, DLL = 'runtime.exe', 'workpool++.dll'
SMSS = 'base/system/smss/smss.exe'
SYSTEM = 'C:\\ReactOS\\System32'
RX, RO = 2, 1
# The first initialized TLS word of each image, from runtime.c and runtime_dll.c.
TLS_WORD = {EXE: 0xA5A55A5AC3C33C3C, DLL: 0x1122334455667788}


def check(condition, message):
    if not condition:
        raise SystemExit(f'runtime_pack: FAIL: {message}')


def rejects(action, text, message):
    try:
        action()
    except ValueError as error:
        check(text in str(error).casefold(), f'{message}: unexpected error: {error}')
    else:
        check(False, f'{message}: accepted')


def snapshot(paths):
    """Identify file versions without reading them. Any write changes ctime."""
    stats = {path: path.stat() for path in paths}
    return {path: (stat.st_ino, stat.st_size, stat.st_mtime_ns, stat.st_ctime_ns) for path, stat in stats.items()}


def read(pages, address, size):
    """Read mapped bytes by virtual address."""
    start = address - BASE
    first = start & -PAGE
    for at in range(first, start + size, PAGE):
        check(at in pages, f'{BASE + at:#x} is not mapped')
    data = b''.join(bytes(pages[at][1]) for at in range(first, start + size, PAGE))
    return data[start - first:start - first + size]


def directory(pe, kind):
    entry = pe.OPTIONAL_HEADER.DATA_DIRECTORY[pefile.DIRECTORY_ENTRY[f'IMAGE_DIRECTORY_ENTRY_{kind}']]
    return entry.VirtualAddress, entry.Size


def expected_file(name, raw, record, external):
    """Relocate a file independently of native.py. Return it and its DIR64 slots."""
    base = record['base']
    output = bytearray(raw)
    with pefile.PE(data=raw) as pe:
        opt = pe.OPTIONAL_HEADER
        check(opt.ImageBase == record['preferred_base'], f'{name}: wrong preferred base in the plan')
        slots = [reloc.rva for block in getattr(pe, 'DIRECTORY_ENTRY_BASERELOC', ())
                 for reloc in block.entries if reloc.type == pefile.RELOCATION_TYPE['IMAGE_REL_BASED_DIR64']]
        check(len(slots) == record['dir64_count'], f'{name}: wrong DIR64 count')
        check(not external or slots and opt.ImageBase != base, f'{name}: image was not relocated')
        for rva in slots:
            at = pe.get_offset_from_rva(rva)
            value, = struct.unpack_from('<Q', raw, at)
            check(not external or opt.ImageBase <= value < opt.ImageBase + opt.SizeOfImage,
                  f'{name}: DIR64 slot {rva:#x} does not point into the image')
            struct.pack_into('<Q', output, at, value - opt.ImageBase + base)
        struct.pack_into('<Q', output, opt.get_field_absolute_offset('ImageBase'), base)
        if external:  # CSRSS keeps its stale checksum.
            struct.pack_into('<I', output, opt.get_field_absolute_offset('CheckSum'), 0)
    return output, slots


def expected_launch(tail='', directory=SYSTEM, flags=0, name=EXE):
    """Build the record logon.c must accept for name, independently of app.py.

    Bit 0 of flags marks a package, and bit 1 a noninteractive launch.
    """
    application = f'{SYSTEM}\\{name}'
    strings = [text.encode('utf-16le') + b'\0\0' for text in (application, f'"{application}"{tail}', directory)]
    body = b''.join(strings)
    return struct.pack('<4s6I', b'RBTL', 2, 28 + len(body), flags, *(len(text) // 2 for text in strings)) + body


def check_placement(external, records):
    for name in external:
        base, size = records[name]['base'], records[name]['size']
        check(base % native.IMAGE_ALIGNMENT == 0, f'{name}: unaligned base {base:#x}')
        check(native.EXTERNAL_BASE <= base and base + size <= native.EXTERNAL_LIMIT,
              f'{name}: {base:#x} is outside the external window')
        for other, record in records.items():
            check(other == name or base + size <= record['base'] or record['base'] + record['size'] <= base,
                  f'{name}: overlaps {other}')


def check_image(name, rebased, slots, records, pages):
    """Check one external image's mapped pages against its rebased file."""
    record = records[name]
    base, size = record['base'], record['size']
    with pefile.PE(data=bytes(rebased)) as pe:
        for rva in slots:
            check(read(pages, base + rva, 8) == pe.get_data(rva, 8), f'{name}: mapped DIR64 slot {rva:#x} differs')

        entry = pe.OPTIONAL_HEADER.AddressOfEntryPoint
        check(entry and entry == record['entry_rva'], f'{name}: wrong entry')
        check(native._page_kind(pages, base + entry) == RX, f'{name}: entry is not executable')

        rva, length = directory(pe, 'IAT')
        check(rva and length, f'{name}: missing IAT')
        for at in range(rva & -PAGE, rva + length, PAGE):
            check(native._page_kind(pages, base + at) == RO, f'{name}: IAT page {at:#x} is not read-only data')
        check(not pe.get_section_by_rva(rva).Characteristics & 0x20000000, f'{name}: IAT section is executable')

        providers = {desc.dll.decode('ascii').casefold() for desc in pe.DIRECTORY_ENTRY_IMPORT}
        required = {'kernel32.dll', 'ntdll.dll', DLL} if name == EXE else {'kernel32.dll'}
        check(required <= providers, f'{name}: unexpected imports {providers}')
        count = 0
        for desc in pe.DIRECTORY_ENTRY_IMPORT:
            check(desc.struct.OriginalFirstThunk, f'{name}: missing import lookup table')
            length = 8 * (len(desc.imports) + 1)
            thunks = read(pages, base + desc.struct.FirstThunk, length)
            check(thunks == read(pages, base + desc.struct.OriginalFirstThunk, length)
                  and any(thunks) and not any(thunks[-8:]), f'{name}: IAT is already snapped')
            count += len(desc.imports)
        check(count == len(record['imports']), f'{name}: the plan misses imports')
        for patch in record['imports']:
            target = patch['target']
            provider = records[target['module']]
            check(provider['base'] <= target['va'] < provider['base'] + provider['size'],
                  f"{name}: {patch['symbol']} resolves outside {target['module']}")
            check(native._page_kind(pages, target['va']),
                  f"{name}: {patch['symbol']} resolves to an unmapped page")
            if patch['provider'] == DLL:
                check(target['module'] == DLL and native._page_kind(pages, target['va']) == RX,
                      f"{name}: {patch['symbol']} is not {DLL} code")

        rva, length = directory(pe, 'TLS')
        check(rva and length >= 40, f'{name}: missing TLS directory')
        start, end, index, callbacks = struct.unpack('<4Q', read(pages, base + rva, 32))
        check(base <= start < end <= base + size and base <= index < base + size, f'{name}: TLS was not rebased')
        check(struct.pack('<Q', TLS_WORD[name]) in read(pages, start, end - start), f'{name}: wrong TLS template')
        if name == EXE:
            check(base <= callbacks < base + size, f'{name}: missing TLS callback array')
            callback, terminator = struct.unpack('<2Q', read(pages, callbacks, 16))
            check(native._page_kind(pages, callback) == RX and not terminator, f'{name}: invalid TLS callback')
        else:
            check(not callbacks, f'{name}: unexpected TLS callbacks')

        # .pdata holds RVAs, so its functions must resolve against the new base.
        rva, length = directory(pe, 'EXCEPTION')
        check(rva and length and length % 12 == 0, f'{name}: missing .pdata')
        functions = list(struct.iter_unpack('<3I', read(pages, base + rva, length)))
        check(any(begin == entry for begin, _, _ in functions), f'{name}: entry has no unwind data')
        for begin, end, unwind in functions:
            check(begin < end <= size and unwind < size and native._page_kind(pages, base + begin) == RX
                  and native._page_kind(pages, base + unwind), f'{name}: .pdata does not resolve at {base:#x}')


def check_veneers(stage, records, pages):
    """Every mapped GUI service stub must enter the shared trampoline page."""
    for name in (*veneers._GUI_EXPORTS, 'ntdll_vista.dll'):
        base = records[name]['base']
        with pefile.PE(str(stage / name), fast_load=True) as pe:
            stubs = [(section.VirtualAddress + match.start(), match[0]) for section in pe.sections
                     if section.Characteristics & 0x20000000 for match in veneers._STUB.finditer(section.get_data())]
        check(stubs, f'{name}: no service stubs')
        for rva, stub in stubs:
            jump = struct.pack('<BiB', 0xe9, BASE + FAST - (base + rva + 10), 0xcc)
            check(read(pages, base + rva, len(stub)) == stub[:5] + jump,
                  f'{name}: service stub {rva:#x} does not enter the trampoline')


def check_grants(media, paths, external, restamped, records, pages):
    """Compare every raw boot file with its source. Return the external files and slots."""
    count, reserved = struct.unpack_from('<II', media)
    check(native.MEDIA_FILE_MAX == 109 and 8 + 112 * native.MEDIA_FILE_MAX <= 3 * PAGE, 'wrong boot file limit')
    check(count - len(external) == native.MEDIA_FILE_MAX - native.desktop_external_capacity(),
          'desktop_external_capacity disagrees with the packed files')
    check(count == len(paths) <= native.MEDIA_FILE_MAX and not reserved and len(media) == 8 + 112 * count,
          'wrong boot file count')
    check(len({name.casefold() for name in paths}) == count, 'boot file names collide')
    remaining, images = dict(paths), {}
    cursor = native.ENGINE_FILES
    for offset, size, image_rva, reserved, encoded in struct.iter_unpack('<IIII96s', memoryview(media)[8:]):
        name = encoded.decode('utf-16le').rstrip('\0')
        path = remaining.pop(name, None)
        check(path is not None, f'wrong or repeated boot file name {name!r}')
        raw = path.read_bytes()
        check(offset % PAGE == 0 and cursor <= offset and offset + size <= native.ENGINE_FILES_END,
              f'{name}: invalid boot file extent')
        rva = records[name]['base'] - BASE if name in records else 0
        check((size, image_rva, reserved) == (len(raw), rva, 0), f'{name}: invalid boot file record')
        if name in external:
            images[name] = raw, _ = expected_file(name, raw, records[name], True)
        elif name == 'csrss.exe':
            raw, _ = expected_file(name, raw, records[name], False)
        elif name in restamped:
            # GNU objcopy may write the current time and a new checksum, so
            # these two fields can differ between two staged copies.
            raw = bytearray(raw)
            header, = struct.unpack_from('<I', raw, 0x3c)
            for at in (header + 8, header + 88):
                raw[at:at + 4] = read(pages, BASE + offset + at, 4)
        view = memoryview(raw)
        for start in range(0, size, PAGE):
            kind, data = pages.get(offset + start, (0, b''))
            check(kind == RO, f'{name}: boot file is not mapped read-only')
            chunk = view[start:start + PAGE]
            check(data[:len(chunk)] == chunk and not any(data[len(chunk):]),
                  f'{name}: boot file bytes differ in the page at {start:#x}')
        cursor = offset + size
    return images


def pack_desktop(cache, out, desktop_out, pages):
    return native._pack_gui(cache, out, pages, gui_entry=BASE + FAST, session_image=desktop_out / SMSS,
                            desktop_out=desktop_out)


def ntdll_pages(cache):
    """Map NTDLL as pack.py does first, below the two trampoline pages."""
    pages = {}
    with pefile.PE(str(native.ntdll_path(cache)), fast_load=True) as pe:
        layout(pe, native.NTDLL_BASE, BASE + FAST - PAGE - native.NTDLL_BASE, pages)
    return pages


def check_pack(cache, out, desktop_out, stage):
    """Pack the selected desktop and check it. Return the image records."""
    # _pack_gui removes its stage. Run the same planner for the records and files.
    sources = external_images()
    files, external, records = native._stage_gui(out, stage, desktop_out / SMSS, desktop_out, sources)
    check(external == (EXE, DLL), f'unexpected external images {external}')
    for source, name in zip(sources, external):
        check((stage / name).read_bytes() == source.read_bytes(),
              f'{name}: the staged copy differs from the linker output')
    check_placement(external, records)

    pages = ntdll_pages(cache)
    media = pack_desktop(cache, out, desktop_out, pages)

    paths = {name: stage / name for name in (*files, 'csrss.exe', 'rbtlogon.exe', *external)}
    paths.update((Path(path).name, cache / path) for _, path, _ in native.NLS_INPUTS)
    paths.update((font, cache / 'src/media/fonts' / font) for font in native.FONTS)
    # The packer generates this file, so it has no source to compare with.
    paths[LAUNCH_FILE] = stage / LAUNCH_FILE
    paths[LAUNCH_FILE].write_bytes(expected_launch())
    restamped = {source.name for source, _ in native._desktop_extras(out, desktop_out)}
    images = check_grants(media, paths, external, restamped, records, pages)
    for name, (rebased, slots) in images.items():
        check_image(name, rebased, slots, records, pages)
    check_veneers(stage, records, pages)
    # SMSS is mapped, but it is not a boot file.
    smss = records['smss.exe']
    check(native._page_kind(pages, smss['base'] + smss['entry_rva']) == RX, 'smss.exe: entry is not executable')
    return records


def check_tls_zero_fill(source, record):
    """Check SizeOfZeroFill staging and projection, using modified copies of the real EXE."""
    original = source.read_bytes()
    fill = 32
    with pefile.PE(data=original, fast_load=True) as pe:
        rva, length = directory(pe, 'TLS')
        check(rva and length >= 40, f'{EXE}: missing TLS directory')
        tls = pe.get_offset_from_rva(rva)
        start, end = struct.unpack_from('<2Q', original, tls)
        template = start - pe.OPTIONAL_HEADER.ImageBase
        section = pe.get_section_by_rva(template)
        check(section is not None and section.Name.rstrip(b'\0') == b'.tls', f'{EXE}: unexpected .tls section')
        tail_rva = end - pe.OPTIONAL_HEADER.ImageBase
        tail = section.PointerToRawData + tail_rva - section.VirtualAddress
        raw_end = section.PointerToRawData + section.SizeOfRawData
        extent = max(section.Misc_VirtualSize, section.SizeOfRawData)
        mapped_end = section.VirtualAddress + ((extent + PAGE - 1) & -PAGE)
    # The probes need file-backed zeros after the template. The byte at the
    # end address is the linker's _tls_end sentinel.
    check(start < end and tail + fill <= raw_end and not any(original[tail:tail + fill]),
          f'{EXE}: fixture lacks {fill} zero bytes after its TLS template')
    check(struct.unpack_from('<I', original, tls + 32) == (0,), f'{EXE}: fixture already has TLS zero fill')

    def project(size, collision=None):
        raw = bytearray(original)
        struct.pack_into('<I', raw, tls + 32, size)
        if collision is not None:
            raw[tail + collision] = 0xa5
        # Staging folds the zero fill into the template before projection.
        with TemporaryDirectory(prefix='runtime-pack-tls-') as folder:
            copy, stage = Path(folder) / EXE, Path(folder) / 'stage'
            copy.write_bytes(raw)
            stage.mkdir()
            check(native._stage_external((copy,), stage, ()) == (EXE,), f'{EXE}: wrong staged name')
            staged = (stage / EXE).read_bytes()
        pages = {}
        return native._project_external(EXE, staged, record, pages, dll=False), pages

    projected, pages = project(fill)
    relocated, _ = expected_file(EXE, original, record, True)
    expected = bytearray(relocated[tls:tls + 40])
    relocated_end, = struct.unpack_from('<Q', expected, 8)
    struct.pack_into('<Q', expected, 8, relocated_end + fill)
    for place, data in (('file', projected[tls:tls + 40]),
                        ('mapped', read(pages, record['base'] + rva, 40))):
        check(data == expected, f'{EXE}: wrong {place} TLS directory after zero-fill projection')
    check(projected[tail:tail + fill] == bytes(fill), f'{EXE}: TLS zero fill is not zero in the file')
    check(read(pages, relocated_end, fill) == bytes(fill), f'{EXE}: TLS zero fill is not zero when mapped')

    # Collide just past the sentinel and in the last byte of the tail.
    for collision in (1, fill - 1):
        rejects(lambda: project(fill, collision), 'nonzero bytes follow the template',
                f'TLS zero fill over nonzero data at +{collision}')
    # The smallest tail that leaves the section's last mapped page.
    rejects(lambda: project(mapped_end - tail_rva + 1), 'mapped bytes follow the template',
            'TLS zero fill beyond its mapped section')


def check_names(source, system, scratch):
    """Check supplied names, using copies of a real image."""
    def stage(case, *names):
        target = scratch / case / 'stage'
        target.mkdir(parents=True)
        copies = []
        for i, name in enumerate(names):
            folder = scratch / case / str(i)
            folder.mkdir()
            copyfile(source, folder / name)
            copies.append(folder / name)
        return native._stage_external(copies, target, system)

    longest = 'a' * (native.MEDIA_NAME_MAX - 4) + '.exe'
    check(stage('longest', longest) == (longest,), 'the longest valid name was changed')
    check(stage('case', 'RunTime.EXE') == (EXE,), 'a mixed-case name was not folded')
    for case, names, text in (
            ('system', ('KERNEL32.dll',), 'collides'),
            ('session', ('smss.exe',), 'collides'),
            ('font', ('Tahoma.TTF',), 'collides'),
            ('launch', ('RbtLaunch.BIN',), 'collides'),
            ('duplicate', (EXE, 'RUNTIME.exe'), 'collides'),
            ('long', ('a' + longest,), 'name must be'),
            ('unicode', ('runtim\u00e9.exe',), 'name must be'),
            ('dot', ('runtime.exe.',), 'name must be'),
            ('space', ('runtime.exe ',), 'name must be')):
        rejects(lambda: stage(case, *names), text, f'invalid names {names}')

    # The closure planner has its own, stricter module names.
    def plan(root, artifact):
        return native.plan_closure(scratch / 'plus/stage', (root,), (artifact,),
                                   base=native.NTDLL_BASE, limit=native.EXTERNAL_LIMIT)

    plus = 'libstdc++-6.dll'
    check(stage('plus', plus) == (plus,), f'{plus}: the name was changed')
    # Its imports are not granted here, so only the image itself is planned.
    check(plan(plus, plus)['images'].keys() == {plus}, f'{plus}: the planner did not read the image')
    for name in ('../workpool++.dll', '..\\workpool++.dll', 'C:\\bad.dll', 'dir/bad.dll', 'dir\\bad.dll',
                 '/bad.dll', 'workpool++.dll:stream', '+bad.dll', '..', ''):
        rejects(lambda: plan(name, plus), 'invalid module name', f'closure root {name!r}')
    for name in ('../workpool++.dll', '/workpool++.dll', '..\\workpool++.dll', 'C:\\bad.dll',
                 'workpool++.dll:stream'):
        rejects(lambda: plan(plus, name), 'invalid', f'closure artifact {name!r}')


def check_spooler_names(dll, scratch):
    """Check that app.py admits winspool.drv in RBT_NT_DLLS and no other driver name."""
    def copy(folder, name, source=dll):
        path = scratch / folder / name
        path.parent.mkdir(exist_ok=True)
        copyfile(source, path)
        return path

    def select(*values):
        os.environ['RBT_NT_DLLS'] = ':'.join(map(str, values))
        return external_images()[1:]

    lower, upper = copy('lower', SPOOLER_DLL), copy('upper', 'WinSpool.DRV')
    for path in (lower, upper):
        check(select(dll, path) == (dll, path.resolve()), f'{path.name}: not selected')
    rejects(lambda: select(lower, upper), 'duplicate image name', f'{SPOOLER_DLL} twice')

    for name in ('other.drv', 'winspool2.drv', 'xwinspool.drv', 'winspool.drv.drv', '.drv', 'winspool.sys',
                 'winspool.drv.sys', 'other.sys', 'winspool.exe', 'winspool', 'winspool.drv ', 'winspool.drv.',
                 'dir\\winspool.drv'):
        path = copy('denied', name)
        rejects(lambda: select(path), 'need an ascii windows .dll name', f'DLL name {name!r}')

    links = scratch / 'links'
    links.mkdir()
    (links / SPOOLER_DLL).symlink_to(copy('denied', 'other.sys'))
    folder = scratch / 'folder' / SPOOLER_DLL
    folder.mkdir(parents=True)
    for value, text in ((SPOOLER_DLL, 'not an absolute path'),
                        (f'../lower/{SPOOLER_DLL}', 'not an absolute path'),
                        (f'{lower}:stream', 'not an absolute path'),
                        (f'{lower}/..', 'need an ascii windows .dll name'),
                        (links / SPOOLER_DLL, 'symlink renames'),
                        (folder, 'not a regular file')):
        rejects(lambda: select(value), text, f'unsafe DLL path {str(value)!r}')

    # The exception is for RBT_NT_DLLS alone.
    select(dll)
    app = os.environ['RBT_NT_APP']
    os.environ['RBT_NT_APP'] = str(lower)
    rejects(external_images, 'need an ascii windows .exe name', f'{SPOOLER_DLL} as the program')
    os.environ['RBT_NT_APP'] = app
    os.environ['RBT_NT_DATA'] = str(lower)
    rejects(external_images, 'executable file type', f'{SPOOLER_DLL} as data')
    reserved = copy('data', 'RbtLaunch.BIN')
    os.environ['RBT_NT_DATA'] = str(reserved)
    rejects(external_images, 'reserved file name', f'{LAUNCH_FILE} as data')
    rejects(lambda: native._check_data((reserved,), ()), 'collides', f'{LAUNCH_FILE} packed as data')
    del os.environ['RBT_NT_DATA']
    return lower


def check_spooler_images(exe, dll, record, scratch):
    """Check that native.py admits only an AMD64 user-mode DLL as winspool.drv."""
    def stage(case, raw, name=SPOOLER_DLL):
        folder = scratch / case
        (folder / 'stage').mkdir(parents=True)
        (folder / name).write_bytes(raw)
        return native._stage_external((folder / name,), folder / 'stage', ())

    def project(name, raw):
        return native._project_external(name, bytes(raw), record, {}, dll=True)

    original = dll.read_bytes()
    with pefile.PE(data=original, fast_load=True) as pe:
        machine = pe.FILE_HEADER.get_field_absolute_offset('Machine')
        subsystem = pe.OPTIONAL_HEADER.get_field_absolute_offset('Subsystem')

    def patched(at, value):
        raw = bytearray(original)
        struct.pack_into('<H', raw, at, value)
        return raw

    for kind, name in ((2, 'gui'), (3, 'cui')):
        raw = patched(subsystem, kind)
        check(stage(name, raw) == (SPOOLER_DLL,), f'{SPOOLER_DLL}: wrong staged name')
        check((scratch / name / 'stage' / SPOOLER_DLL).read_bytes() == raw, f'{SPOOLER_DLL}: staged copy differs')
        project(SPOOLER_DLL, raw)

    rejects(lambda: stage('exe', exe.read_bytes()), 'expected a dll', f'an EXE staged as {SPOOLER_DLL}')
    rejects(lambda: project(SPOOLER_DLL, exe.read_bytes()), 'invalid native pe headers',
            f'an EXE projected as {SPOOLER_DLL}')
    rejects(lambda: stage('i386', patched(machine, 0x14c)), 'expected amd64', f'an i386 {SPOOLER_DLL}')
    # Native, then an EFI boot service driver. Renaming one must not help.
    for kind in (1, 11):
        raw = patched(subsystem, kind)
        rejects(lambda: stage(f'subsystem{kind}', raw), 'expected a gui or cui image',
                f'{SPOOLER_DLL} staged with subsystem {kind}')
        for name in (SPOOLER_DLL, DLL):
            rejects(lambda: project(name, raw), 'expected a gui or cui image',
                    f'{name} projected with subsystem {kind}')
    for i, name in enumerate(('other.drv', 'winspool.sys', 'OTHER.SYS')):
        rejects(lambda: stage(f'name{i}', original, name), 'driver file type', f'staged name {name}')


def check_spooler_pack(cache, out, desktop_out, dll, spooler, record):
    """Pack the real DLL again as winspool.drv, beside the other two images."""
    os.environ['RBT_NT_DLLS'] = f'{dll}:{spooler}'
    pages = ntdll_pages(cache)
    media = pack_desktop(cache, out, desktop_out, pages)
    found = [(offset, size, rva) for offset, size, rva, _, name in struct.iter_unpack('<IIII96s', memoryview(media)[8:])
             if name.decode('utf-16le').rstrip('\0') == SPOOLER_DLL]
    check(len(found) == 1, f'{SPOOLER_DLL}: expected one boot file')
    offset, size, rva = found[0]
    base = BASE + rva
    check(native.EXTERNAL_BASE <= base and base + record['size'] <= native.EXTERNAL_LIMIT,
          f'{SPOOLER_DLL}: {base:#x} is outside the external window')
    expected, _ = expected_file(SPOOLER_DLL, spooler.read_bytes(), {**record, 'base': base}, True)
    check(read(pages, BASE + offset, size) == expected, f'{SPOOLER_DLL}: boot file bytes differ')
    check(native._page_kind(pages, base + record['entry_rva']) == RX, f'{SPOOLER_DLL}: entry is not executable')


def check_package(exe, dll, scratch):
    """Check package manifests, and one selected in place of RBT_NT_APP."""
    root = scratch.resolve() / 'app'
    root.mkdir()
    copyfile(exe, root / EXE)
    copyfile(dll, root / DLL)
    for name in ('data.txt', LAUNCH_FILE):
        (root / name).write_bytes(b'data')
    copyfile(exe, scratch / 'outside.exe')
    (root / 'outside.exe').symlink_to(scratch / 'outside.exe')
    path = root / 'app.json'

    def load(**changes):
        path.write_text(json.dumps({'id': 'org.example.app', 'label': 'App', 'exe': EXE, **changes}))
        return package_manifest(path)

    def load_text(text):
        path.write_text(text)
        return package_manifest(path)

    check(load() == {'id': 'org.example.app', 'label': 'App', 'exe': root / EXE, 'dlls': (), 'data': (),
                     'args': '', 'cwd': SYSTEM, 'noninteractive': False, 'dialogs': 'explorer'},
          'wrong package defaults')
    for value in ('explorer', 'private'):
        check(load(dialogs=value)['dialogs'] == value, f'wrong package dialogs {value}')
    for value in (False, True):
        check(load(noninteractive=value)['noninteractive'] is value, f'wrong package noninteractive {value}')
    for changes, text in (
            ({'id': 'Org.example'}, 'id must match'),
            ({'id': 'a' * 64}, 'id must match'),
            ({'id': 'app\n'}, 'id must match'),
            ({'label': ''}, 'label must be'),
            ({'label': 'a' * 64}, 'label must be'),
            ({'label': 'caf\u00e9'}, 'label must be'),
            ({'extra': ''}, 'unknown keys'),
            ({'args': 1}, 'must be a string'),
            *(({'noninteractive': value}, 'noninteractive must be true or false')
              for value in (0, 1, 'true', '1', '', None, [], {})),
            *(({'dialogs': value}, 'dialogs must be') for value in ('', 'Private', 'private ', 'stock', None, True, [])),
            ({'dlls': DLL}, 'must be a list'),
            ({'data': [1]}, 'must be a list'),
            ({'exe': str(root / EXE)}, 'not a package-local path'),
            ({'exe': '../outside.exe'}, 'not a package-local path'),
            ({'exe': 'outside.exe'}, 'symlink leaves the package'),
            ({'dlls': [DLL, DLL]}, 'duplicate image name'),
            ({'data': [DLL]}, 'executable file type'),
            ({'data': [LAUNCH_FILE]}, 'reserved file name'),
            ({'args': 'a\0b'}, 'embedded nul'),
            ({'args': '\ud800'}, 'not valid unicode'),
            ({'args': 'a' * 32767}, 'limit 32767'),
            ({'cwd': ''}, 'not a fully qualified'),
            ({'cwd': 'Bin64'}, 'not a fully qualified')):
        rejects(lambda: load(**changes), text, f'package with {str(changes)[:80]}')
    for source, text in (('{"id": "a", "id": "b"}', 'duplicate key'),
                         ('{"id": "a", "label": "b"}', "missing keys ['exe']"),
                         ('[]', 'need a json object')):
        rejects(lambda: load_text(source), text, f'package {source}')
    rejects(lambda: package_manifest('app.json'), 'not an absolute path', 'a relative package path')

    load(data=['data.txt'], args='-a "b c"', cwd='D:\\Work', dialogs='private')
    del os.environ['RBT_NT_APP']
    os.environ.update(RBT_NT_PACKAGE=str(path), RBT_NT_DLLS=str(dll))
    selected = external_selection()
    check(selected.images == (root / EXE, dll.resolve()) and selected.data == (root / 'data.txt',),
          'wrong package files')
    check(selected.package is True, 'RBT_NT_PACKAGE was not selected as a package')
    check(selected.dialogs == 'private', 'the package lost its dialogs')
    check(launch_record(selected) == expected_launch(' -a "b c"', 'D:\\Work', flags=1),
          'wrong package launch record')
    for flag in (0, 1, 2, None):
        rejects(lambda: launch_record(selected._replace(package=flag)), 'package flag must be a bool',
                f'package flag {flag!r}')
        rejects(lambda: launch_record(selected._replace(noninteractive=flag)), 'noninteractive flag must be a bool',
                f'noninteractive flag {flag!r}')
    for name in ('RBT_NT_APP', 'RBT_NT_DATA', 'RBT_NT_ARGS', 'RBT_NT_CWD', 'RBT_NT_NONINTERACTIVE'):
        os.environ[name] = str(exe)
        rejects(external_selection, f'conflicts with {name}'.casefold(), f'a package with {name}')
        del os.environ[name]
    del os.environ['RBT_NT_PACKAGE']
    os.environ['RBT_NT_APP'] = str(exe)
    selected = external_selection()
    check(selected.package is False and selected.dialogs == 'explorer'
          and launch_record(selected) == expected_launch(),
          'RBT_NT_APP was selected as a package')


@contextmanager
def environment(**values):
    """Set environment variables, or unset those given as None, for one block."""
    saved = {name: os.environ.get(name) for name in values}

    def apply(settings):
        for name, value in settings.items():
            if value is None:
                os.environ.pop(name, None)
            else:
                os.environ[name] = str(value)

    apply(values)
    try:
        yield
    finally:
        apply(saved)


def tiny_image(status, dll=False):
    """Build a position-independent PE that only calls kernel32!ExitProcess(status)."""
    # .text: sub rsp, 40; mov ecx, status; call [rip + IAT]; int3
    text = (bytes.fromhex('4883ec28') + b'\xb9' + struct.pack('<I', status)
            + b'\xff\x15' + struct.pack('<i', 0x2000 - 0x100f) + b'\xcc')
    # .rdata at 0x2000: IAT, lookup table, descriptor and terminator, two names.
    rdata = (struct.pack('<4Q', 0x2048, 0, 0x2048, 0) + struct.pack('<5I', 0x2010, 0, 0, 0x2058, 0x2000)
             + bytes(20) + b'\0\0ExitProcess\0'.ljust(16, b'\0') + b'kernel32.dll\0')
    directories = [(0, 0)] * 16
    directories[1], directories[12] = (0x2020, 40), (0x2000, 16)
    header = b'MZ'.ljust(60, b'\0') + struct.pack('<I', 64) + b'PE\0\0'
    header += struct.pack('<HHIIIHH', 0x8664, 2, 0, 0, 0, 240, 0x2022 if dll else 0x22)
    header += struct.pack('<HBBIIIIIQIIHHHHHHIIIIHHQQQQII', 0x20b, 14, 0, 0x200, 0x200, 0, 0x1000, 0x1000,
                          0x140000000, PAGE, 0x200, 6, 0, 0, 0, 6, 0, 0, 0x3000, 0x200, 0, 2, 0,
                          0x100000, 0x1000, 0x100000, 0x1000, 0, 16)
    header += b''.join(struct.pack('<II', *entry) for entry in directories)
    for name, data, rva, offset, flags in ((b'.text', text, 0x1000, 0x200, 0x60000020),
                                           (b'.rdata', rdata, 0x2000, 0x400, 0x40000040)):
        header += struct.pack('<8sIIIIIIHHI', name, len(data), rva, 0x200, offset, 0, 0, 0, 0, flags)
    return b''.join(part.ljust(0x200, b'\0') for part in (header, text, rdata))


def check_noninteractive(cache, out, desktop_out, scratch):
    """Check that only an explicit request for a console program sets the launch bit."""
    scratch = scratch.resolve()
    manifest, gui, cui = (scratch / name for name in ('app.json', 'gui.exe', 'cui.exe'))
    with pefile.PE(data=tiny_image(7), fast_load=True) as pe:
        subsystem, base_at, checksum = (pe.OPTIONAL_HEADER.get_field_absolute_offset(field)
                                        for field in ('Subsystem', 'ImageBase', 'CheckSum'))

    def image(kind):
        raw = bytearray(tiny_image(7))
        struct.pack_into('<H', raw, subsystem, kind)
        return bytes(raw)

    gui.write_bytes(image(2))
    cui.write_bytes(image(3))
    unset = dict.fromkeys(('RBT_NT_APP', 'RBT_NT_PACKAGE', 'RBT_NT_DLLS', 'RBT_NT_DATA', 'RBT_NT_ARGS', 'RBT_NT_CWD',
                           'RBT_NT_NONINTERACTIVE', 'RBT_NT_DOMAIN_PROOF'))

    def settings(**values):
        return environment(**{**unset, **values})

    def package(exe, value):
        manifest.write_text(json.dumps({'id': 'org.example.app', 'label': 'App', 'exe': exe.name,
                                        'noninteractive': value}))
        return {'RBT_NT_PACKAGE': manifest}

    for value, expected in ((None, False), ('', False), ('0', False), ('1', True)):
        with settings(RBT_NT_APP=cui, RBT_NT_NONINTERACTIVE=value):
            selected = external_selection()
        check(selected.noninteractive is expected and selected.package is False
              and launch_record(selected) == expected_launch(flags=2 * expected, name=cui.name),
              f'wrong selection with RBT_NT_NONINTERACTIVE {value!r}')
    for value in ('2', '01', '00', ' 1', '1 ', 'true', 'yes', '-1', '\u0661'):
        for program in (cui, None):
            with settings(RBT_NT_APP=program, RBT_NT_NONINTERACTIVE=value):
                rejects(external_selections, 'must be 0 or 1', f'RBT_NT_NONINTERACTIVE={value!r} with {program}')
    with settings(RBT_NT_NONINTERACTIVE='1'):
        rejects(external_selections, '=1 requires rbt_nt_app', 'a noninteractive launch of nothing')
    with settings(RBT_NT_NONINTERACTIVE='0'):
        check(external_selections() == (), 'RBT_NT_NONINTERACTIVE=0 selected a program')
    # The environment neither overrides nor repeats what a manifest says.
    for requested in (False, True):
        for value in ('0', '1'):
            with settings(**package(cui, requested), RBT_NT_NONINTERACTIVE=value):
                rejects(external_selections, 'conflicts with rbt_nt_noninteractive',
                        f'a package with noninteractive {requested} and RBT_NT_NONINTERACTIVE={value}')

    def packed(**values):
        pages = ntdll_pages(cache)
        with settings(**values):
            media = pack_desktop(cache, out, desktop_out, pages)
        return {name.decode('utf-16le').rstrip('\0'): (read(pages, BASE + offset, size), rva)
                for offset, size, rva, _, name in struct.iter_unpack('<IIII96s', memoryview(media)[8:])}

    # A console program alone never opts in, and opting in never changes it.
    for values, flags in (({'RBT_NT_APP': cui}, 0),
                          ({'RBT_NT_APP': cui, 'RBT_NT_NONINTERACTIVE': '1'}, 2),
                          (package(cui, True), 3)):
        files = packed(**values)
        check(files[LAUNCH_FILE] == (expected_launch(flags=flags, name=cui.name), 0),
              f'wrong packed launch record for flags {flags}')
        raw, rva = files[cui.name]
        expected = bytearray(image(3))
        if BASE + rva != struct.unpack_from('<Q', expected, base_at)[0]:
            struct.pack_into('<Q', expected, base_at, BASE + rva)
            struct.pack_into('<I', expected, checksum, 0)
        check(raw == expected and cui.read_bytes() == image(3), f'the program was changed for flags {flags}')
    for kind, make in (('RBT_NT_APP', lambda: {'RBT_NT_APP': gui, 'RBT_NT_NONINTERACTIVE': '1'}),
                       ('a package', lambda: package(gui, True))):
        rejects(lambda: packed(**make()), 'requires a cui program', f'a noninteractive GUI program from {kind}')

    native._check_noninteractive(cui.name, image(3))
    rejects(lambda: native._check_noninteractive(gui.name, image(2)), 'requires a cui program',
            'a noninteractive GUI image')
    for kind in (0, 1, 11):
        rejects(lambda: native._check_noninteractive(cui.name, image(kind)), 'expected a gui or cui image',
                f'a noninteractive image with subsystem {kind}')


def check_domain_selection(first, second, scratch):
    """Check which pairs app.py accepts. Return the accepted environment."""
    a, b = scratch / 'a', scratch / 'b'
    manifest_a, manifest_b = a / 'app.json', b / 'app.json'
    (a / first).write_bytes(tiny_image(1))
    (b / second).write_bytes(tiny_image(2))
    copyfile(b / second, b / first.upper())
    os.link(a / first, b / 'linked.exe')
    for folder in (a, b):
        (folder / 'private.dll').write_bytes(tiny_image(3, dll=True))
        (folder / 'data.txt').write_bytes(b'data')

    def write(path, **manifest):
        path.write_text(json.dumps(manifest))

    def reset():
        write(manifest_a, id='org.example.a', label='A', exe=first, args='-a', cwd='D:\\A')
        write(manifest_b, id='org.example.b', label='B', exe=second, args='-b "c d"')

    reset()
    # Undo the settings of the earlier checks as well.
    base = dict.fromkeys(('RBT_NT_APP', 'RBT_NT_DLLS', 'RBT_NT_DATA', 'RBT_NT_ARGS', 'RBT_NT_CWD', 'NT_CAPDLLS',
                          'NT_PUZZLES', 'RBT_NT_SHELL', 'RBT_NT_XAUDIO2_7', 'RBT_NT_NONINTERACTIVE'))
    base.update(RBT_NT_PACKAGE=manifest_a, RBT_NT_DOMAIN_PROOF=manifest_b, RBT_NT_SPLIT='1')

    def command(option):
        return subprocess.run([sys.executable, '-B', app.__file__, option], text=True, capture_output=True)

    def denied(text, message, **changes):
        with environment(**{**base, **changes}):
            rejects(external_selections, text, f'domain proof with {message}')

    with environment(**base):
        pair = external_selections()
        check(pair == (External((a / first,), (), '-a', 'D:\\A', True),
                       External((b / second,), (), '-b "c d"', SYSTEM, True)), 'wrong domain proof selection')
        rejects(external_selection, 'selects two programs', 'a domain proof as one selection')
        for option, answer in (('--enabled', 'ON'), ('--tcp', 'OFF'), ('--dialogs', 'explorer')):
            result = command(option)
            check(result.returncode == 0 and result.stdout.strip() == answer,
                  f'app.py {option}: wrong answer for a domain proof: {result.stdout}{result.stderr}')
        manifest_b.write_text('{')
        for option in ('--enabled', '--tcp', '--dialogs'):
            check(command(option).returncode != 0, f'app.py {option}: accepted a malformed second package')
        reset()
    # Without the setting, or with an empty one, the same package is alone.
    for value in (None, ''):
        with environment(**{**base, 'RBT_NT_DOMAIN_PROOF': value}):
            check(external_selections() == (external_selection(),) == pair[:1], 'a lone package was not alone')

    denied('requires rbt_nt_package', 'no first package', RBT_NT_PACKAGE=None)
    for value in (None, '0'):
        denied('requires rbt_nt_split=1', f'RBT_NT_SPLIT {value}', RBT_NT_SPLIT=value)
    for name in ('RBT_NT_APP', 'RBT_NT_DLLS', 'RBT_NT_DATA', 'RBT_NT_ARGS', 'RBT_NT_CWD', 'NT_CAPDLLS',
                 'NT_PUZZLES', 'RBT_NT_SHELL', 'RBT_NT_XAUDIO2_7', 'RBT_NT_NONINTERACTIVE'):
        denied(f'conflicts with {name}'.casefold(), name, **{name: '1'})
    denied('rbt_nt_domain_proof: not an absolute path', 'a relative path', RBT_NT_DOMAIN_PROOF='app.json')

    (b / 'symlink.json').symlink_to(manifest_a)
    os.link(manifest_a, a / 'linked.json')
    (scratch / 'alias').symlink_to(a)
    denied('manifest is a symlink', 'a symlink to the first manifest', RBT_NT_DOMAIN_PROOF=b / 'symlink.json')
    for path in (manifest_a, a / 'linked.json', scratch / 'alias/app.json'):
        denied('same manifest', f'the first manifest as {path.name}', RBT_NT_DOMAIN_PROOF=path)

    valid = {'id': 'org.example.b', 'label': 'B', 'exe': second}
    for changes, text in (({'id': 'org.example.a'}, 'duplicate package id'),
                          ({'exe': first.upper()}, 'duplicate image name'),
                          ({'exe': 'linked.exe'}, 'same executable file'),
                          ({'exe': 'private.dll'}, 'need an ascii windows .exe name'),
                          ({'exe': f'../a/{first}'}, 'not a package-local path'),
                          ({'dlls': ['private.dll']}, 'allows no private dlls'),
                          ({'data': ['data.txt']}, 'allows no private data'),
                          ({'noninteractive': True}, 'allows no noninteractive launch'),
                          ({'dialogs': 'private'}, 'must use the same dialogs'),
                          ({'peer': ''}, 'unknown keys')):
        write(manifest_b, **{**valid, **changes})
        denied(text, f'a second package with {changes}')
    manifest_b.write_text('{')
    denied('invalid json', 'a malformed second package')
    reset()
    for changes, text in (({'dlls': ['private.dll']}, 'allows no private dlls'),
                          ({'data': ['data.txt']}, 'allows no private data'),
                          ({'noninteractive': True}, 'allows no noninteractive launch')):
        write(manifest_a, id='org.example.a', label='A', exe=first, **changes)
        denied(text, f'a first package with {changes}')
    reset()
    return base


def check_launch_units(media, pages, units):
    """Check that only two placed executables, in directory order, make launch units."""
    size = 112
    records = [bytes(media[at:at + size]) for at in range(8, len(media), size)]
    at_a, at_b = (i for i, record in enumerate(records)
                  if struct.unpack_from('<I', record, 8)[0] >= native.EXTERNAL_BASE - BASE)
    a, b = records[at_a], records[at_b]

    def derive(first=a, second=b, extra=(), mapped=pages):
        changed = list(records)
        changed[at_a], changed[at_b] = first, second
        changed = [record for record in (*changed, *extra) if record]
        return pack.launch_units(struct.pack('<II', len(changed), 0) + b''.join(changed), mapped)

    def patched(record, field, value):
        record = bytearray(record)
        struct.pack_into('<I', record, 4 * field, value)
        return bytes(record)

    check(derive() == units, 'wrong launch units')
    check(derive(b, a) == units[2:] + units[:2], 'launch units do not follow directory order')
    # Names neither select nor authorize a program.
    renamed = (a[:16] + 'ntdll.dll'.encode('utf-16le').ljust(96, b'\0'), b[:16] + bytes(96))
    check(derive(*renamed) == units, 'launch units depend on names')

    offset, length, rva = struct.unpack_from('<3I', b)
    page = bytearray(pages[offset][1])
    with pefile.PE(data=bytes(page[:length]), fast_load=True) as pe:
        flags = pe.FILE_HEADER.get_field_absolute_offset('Characteristics')
    struct.pack_into('<H', page, flags, 0x2022)
    for message, text, arguments in (
            ('one program', 'need two external programs', {'second': None}),
            ('a third program', 'need two external programs', {'extra': (b,)}),
            ('one program twice', 'overlap', {'second': a}),
            ('an unaligned image', 'invalid external image record', {'second': patched(b, 2, rva + PAGE)}),
            ('an image past the window', 'invalid external image record',
             {'second': patched(b, 2, native.EXTERNAL_LIMIT - BASE)}),
            ('a file outside the aperture', 'invalid external image record', {'second': patched(b, 0, 0)}),
            ('an empty file', 'invalid external image record', {'second': patched(b, 1, 0)}),
            ('a reserved field', 'invalid external image record', {'second': patched(b, 3, 1)}),
            ("the other program's file", 'does not hold its boot file', {'second': a[:8] + b[8:]}),
            ('a DLL', 'does not hold its boot file', {'mapped': {**pages, offset: (RO, bytes(page))}}),
            ('a writable file', 'not mapped read-only', {'mapped': {**pages, offset: (3, bytes(page))}}),
            ('a file that is no PE', 'is not a pe', {'mapped': {**pages, offset: (RO, bytes(PAGE))}})):
        rejects(lambda: derive(**arguments), text, f'launch units with {message}')
    for malformed in (b'', media[:-1], struct.pack('<II', len(records), 1) + b''.join(records)):
        rejects(lambda: pack.launch_units(malformed, pages), 'malformed volume directory', 'a malformed directory')


def check_domain_pack(cache, out, desktop_out, settings, first, second):
    """Pack both programs in one plan and check their images and launch records."""
    pages = ntdll_pages(cache)
    with environment(**settings):
        media = pack_desktop(cache, out, desktop_out, pages)
    count, = struct.unpack_from('<I', media)
    names, files = [], {}
    for offset, size, rva, _, encoded in struct.iter_unpack('<IIII96s', memoryview(media)[8:]):
        name = encoded.decode('utf-16le').rstrip('\0')
        names.append(name)
        files[name.casefold()] = read(pages, BASE + offset, size), rva
    check(count == len(names) == len(files) <= native.MEDIA_FILE_MAX, 'wrong domain proof boot file count')

    ranges, rvas = [], []
    for name in (first, second):
        raw, rva = files[name.casefold()]
        base = BASE + rva
        with pefile.PE(data=raw) as pe:
            check(pe.is_exe() and not pe.is_dll(), f'{name}: not packed as an executable')
            opt = pe.OPTIONAL_HEADER
            check(opt.ImageBase == base, f'{name}: the boot file is not linked where it is mapped')
            check(native.EXTERNAL_BASE <= base and base + opt.SizeOfImage <= native.EXTERNAL_LIMIT,
                  f'{name}: {base:#x} is outside the external window')
            check(native._page_kind(pages, base + opt.AddressOfEntryPoint) == RX, f'{name}: entry is not executable')
            check(read(pages, base + PAGE, 0x200) == raw[0x200:0x400], f'{name}: wrong mapped code')
        ranges.append((base, base + opt.SizeOfImage))
        rvas.append(rva)
    (start_a, end_a), (start_b, end_b) = ranges
    check(end_a <= start_b or end_b <= start_a, 'the two programs overlap')
    at = names.index(first.casefold())
    check(names[at + 1] == second.casefold(), 'the two programs are out of order')
    check([rva for _, rva in files.values() if rva >= native.EXTERNAL_BASE - BASE] == rvas,
          'the external window holds another image')

    # A zero image RVA makes the volume refuse execute access.
    check(files[LAUNCH_FILE] == (expected_launch(' -a', 'D:\\A', 1, first), 0), 'wrong first launch record')
    check(files[PEER_FILE] == (expected_launch(' -b "c d"', SYSTEM, 1, second), 0), 'wrong second launch record')
    check(names.index(PEER_FILE) == names.index(LAUNCH_FILE) + 1, 'the launch records are out of order')
    units = struct.pack('<HH', *(rva >> 16 for rva in rvas))
    check(pack.launch_units(media, pages) == units, 'launch units differ from the packed programs')
    check_launch_units(media, pages, units)


def check_domain_proof(cache, out, desktop_out, scratch):
    """Check the test-only mode which packs two independent packages."""
    for name in ('a', 'b', 'stage', 'work'):
        (scratch / name).mkdir()
    scratch = scratch.resolve()
    # The planner places images by name, so the first program is not the lower one.
    first, second = 'zeta.exe', 'Beta.exe'
    settings = check_domain_selection(first, second, scratch)
    check_domain_pack(cache, out, desktop_out, settings, first, second)

    rejects(lambda: native._project_external(second, tiny_image(2, dll=True),
                                             {'base': native.EXTERNAL_BASE, 'size': 0x3000}, {}, dll=False),
            'invalid native pe headers', 'a DLL packed as the second program')
    for field in ('imports', 'delay_imports'):
        linked = {'a.exe': {'imports': [], 'delay_imports': []}, 'b.exe': {'imports': [], 'delay_imports': []}}
        native._check_independent(('a.exe', 'b.exe'), linked)
        linked['b.exe'][field].append({'provider': 'a.exe', 'symbol': 'Export'})
        rejects(lambda: native._check_independent(('a.exe', 'b.exe'), linked), 'imports from the external program',
                f'a program with {field} from the other')

    # Only a proof reserves the second record's name.
    peer = scratch / 'RbtPeer.BIN'
    peer.write_bytes(tiny_image(4))
    rejects(lambda: native._stage_external((peer,), scratch / 'stage', (), (PEER_FILE,)), 'collides',
            f'{PEER_FILE} as a program in a domain proof')
    native._check_data((peer,), ())

    # A pack that fails must still drop the file an earlier proof left behind.
    unset = dict.fromkeys(('RBT_NT_PACKAGE', 'RBT_NT_DOMAIN_PROOF', 'RBT_NT_SPLIT', 'RBT_NT_DESKTOP_SPLIT'))
    work = scratch / 'work'
    (work / pack.LAUNCHES).write_bytes(b'old!')
    with environment(**{**settings, **unset}):
        with mock.patch.multiple(pack, ARTIFACTS=(), MODULES=()):
            rejects(lambda: pack.pack(cache, desktop_out, work, None), 'no closure roots', 'a pack without modules')
        check(not list(work.iterdir()), 'a failed pack left files behind')
        os.environ['RBT_NT_DOMAIN_PROOF'] = settings['RBT_NT_DOMAIN_PROOF'].as_posix()
        rejects(lambda: pack.pack(cache, desktop_out, work, None), 'rbt_nt_domain_proof requires',
                'a domain proof without a desktop split')


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('cache', type=Path, metavar='CACHE')
    parser.add_argument('runtime_bin', type=Path, metavar='RUNTIME_BIN')
    args = parser.parse_args()
    check(not native.CAPDLLS and 'fifteen.exe' not in native.APPLICATIONS,
          'native.py was loaded with NT_CAPDLLS=1 or NT_PUZZLES=1')
    cache = args.cache.resolve()
    out, desktop_out = cache / 'out', cache / 'engine-amd64/out'
    exe, dll = (args.runtime_bin.resolve() / name for name in (EXE, DLL))
    client = native.client_out(cache)
    inputs = [exe, dll, *(client / path for path in (native.NTDLL, native.CSRSS, *native.GUI_ARTIFACTS)),
              native.client_out(cache, desktop_out) / native.KBDUS_ARTIFACT,
              *(desktop_out / path for path in (SMSS, 'rbtlogon.exe')),
              *(source for source, _ in native._desktop_extras(out, desktop_out)),
              *(cache / path for _, path, _ in native.NLS_INPUTS),
              *(cache / 'src/media/fonts' / font for font in native.FONTS)]
    missing = [str(path) for path in inputs if not path.is_file()]
    check(not missing, f"missing inputs: {', '.join(missing)}")
    before = snapshot(inputs)

    os.environ.update(RBT_NT_APP=str(exe), RBT_NT_DLLS=str(dll))
    with TemporaryDirectory(prefix='runtime-pack-') as directory:
        scratch = Path(directory)
        for name in ('stage', 'names', 'spooler', 'spooler-images', 'package', 'noninteractive', 'domain'):
            (scratch / name).mkdir()
        # _pack_gui stages in the current directory, and native.py prints an
        # inventory line for each external image.
        with chdir(scratch), redirect_stdout(io.StringIO()):
            records = check_pack(cache, out, desktop_out, scratch / 'stage')
            check_tls_zero_fill(exe, records[EXE])
            check_names(exe, records.keys() - {EXE, DLL}, scratch / 'names')
            spooler = check_spooler_names(dll, scratch / 'spooler')
            check_spooler_images(exe, dll, records[DLL], scratch / 'spooler-images')
            check_spooler_pack(cache, out, desktop_out, dll, spooler, records[DLL])
            check_package(exe, dll, scratch / 'package')
            check_noninteractive(cache, out, desktop_out, scratch / 'noninteractive')
            check_domain_proof(cache, out, desktop_out, scratch / 'domain')
            os.environ['RBT_NT_DLLS'] = ''
            rejects(lambda: pack_desktop(cache, out, desktop_out, {}), DLL, f'{EXE} without {DLL}')

    check(snapshot(inputs) == before, 'packing changed an input file')
    places = ', '.join(f"{name} at {records[name]['base']:#x}" for name in (EXE, DLL))
    print(f'runtime_pack: PASS ({places})')


if __name__ == '__main__':
    main()

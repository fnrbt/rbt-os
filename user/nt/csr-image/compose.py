"""Package the pinned AMD64 CSR process; do not run its loader or servers."""

from contextlib import chdir
import csv
from hashlib import file_digest
import json
from os import environ
from pathlib import Path
from shutil import copyfile
from struct import pack_into, unpack_from
from subprocess import run
import sys
from tempfile import TemporaryDirectory

import pefile
from closure import PAGE, bind_iat, plan_closure
from compose import BASE, NLS_INPUTS, emit, launch_inputs, layout
from desktop import ARTIFACTS

PIN = '57f246028d7c0d0c4d31742f81d1becc991ff727'
ROOTS = ('csrss.exe', 'csrsrv.dll', 'basesrv.dll', 'winsrv.dll')
DISPATCH = (
    'LdrInitializeThunk', 'KiUserApcDispatcher', 'KiUserExceptionDispatcher',
    'KiUserCallbackDispatcher', 'KiRaiseUserExceptionDispatcher',
    'ExpInterlockedPopEntrySListEnd', 'ExpInterlockedPopEntrySListFault',
    'ExpInterlockedPopEntrySListResume',
)
SERVER_DLLS = ('basesrv,1', 'winsrv:UserServerDllInitialization,3',
               'winsrv:ConServerDllInitialization,2')
PAGE_LIMIT = BASE + 0x2000000
BRIDGE_RVA = 0x20000
# No DLL can occupy the EXE/bridge region or the hosted environment, arena,
# shared-data and other launch-input windows before the DLL region.
STACK = BASE + 0x1951000
STACK_SIZE = 96 * PAGE
PEB = BASE + 0x19c0000
TEB = PEB + PAGE
RESERVED = ((BASE, BASE + 0x10000), (BASE + BRIDGE_RVA, BASE + NLS_INPUTS[0][0]),
            (STACK - PAGE, PEB + 5 * PAGE)) + tuple(
    (BASE + offset, BASE + offset + ((size + PAGE - 1) & -PAGE))
    for offset, _, size in NLS_INPUTS
)
BOOTSTRAP_PLACEMENTS = {'csrss.exe': BASE + 0x10000, 'ntdll.dll': BASE + 0x1f00000,
                        'csrsrv.dll': BASE + 0x1800000, 'basesrv.dll': BASE + 0x1820000}
# Keep the five bootstrap/WinSrv mirrors first, followed by dependency slot order.
PLACEMENTS = {
    **BOOTSTRAP_PLACEMENTS, 'winsrv.dll': BASE + 0x14a0000,
    'advapi32.dll': BASE + 0xf30000, 'advapi32_vista.dll': BASE + 0xfa0000,
    'gdi32.dll': BASE + 0xfb0000, 'kernel32.dll': BASE + 0x1000000,
    'kernel32_vista.dll': BASE + 0x1230000, 'msvcrt.dll': BASE + 0x1270000,
    'ntdll_vista.dll': BASE + 0x1300000, 'rpcrt4.dll': BASE + 0x1320000,
    'user32.dll': BASE + 0x13a0000, 'ws2_32.dll': BASE + 0x1500000,
    'ws2help.dll': BASE + 0x1520000,
}
NATIVE_IAT = PLACEMENTS.keys() - {'ntdll.dll'}
TWO_PAGE_IAT = {'kernel32.dll', 'user32.dll'}


def checked_plan(directory, roots, artifacts, *, limit=BASE + 0x20000000, **options):
    plan = plan_closure(directory, roots, artifacts, base=BASE, limit=limit,
                        eager_forwarders=False, **options)
    if plan['blockers']:
        raise ValueError(f"unresolved CSR closure: {json.dumps(plan['blockers'])}")
    return plan


def stock_command_line(cache):
    hive = cache / 'src/boot/bootdata/hivesys.inf'
    key = r'HKLM,"SYSTEM\CurrentControlSet\Control\Session Manager\SubSystems","Windows",'
    with hive.open(encoding='utf-8-sig') as source:
        for line in source:
            if line.startswith(key):
                command = next(csv.reader([line]))[-1]
                specs = tuple(word.removeprefix('ServerDll=') for word in command.split()
                              if word.startswith('ServerDll='))
                if specs == SERVER_DLLS:
                    return command
                break
    raise ValueError('unexpected stock CSR server sequence in hivesys.inf')


def page_kind(pages, va):
    return pages.get((va - BASE) & -PAGE, (0,))[0]


def loader_thunks(name, pe, image, record, pages):
    iat = pe.OPTIONAL_HEADER.DATA_DIRECTORY[12]
    rva, size = iat.VirtualAddress, iat.Size
    base = record['base']
    # LdrpSnapIAT protects this precise directory. Only the two pinned
    # directories that straddle a page boundary need a second RO/NX page.
    span = range(rva & -PAGE, rva + size, PAGE)
    if not (rva and rva % 8 == size % 8 == 0 and size
            and rva + size <= len(image)
            and len(span) == (2 if name in TWO_PAGE_IAT else 1)
            and all(page_kind(pages, base + at) == 1 for at in span)):
        raise ValueError(f'{name}: invalid native loader IAT extent')
    pe.parse_data_directories(directories=[1])
    lookup = {symbol.address - pe.OPTIONAL_HEADER.ImageBase: symbol.struct_table.AddressOfData
              for desc in pe.DIRECTORY_ENTRY_IMPORT for symbol in desc.imports}
    slots = []
    for imp in record['imports']:
        slot = imp['iat_rva']
        target = imp['target']
        initial, = unpack_from('<Q', image, slot)
        if not (rva <= slot <= rva + size - 8 and initial == lookup[slot]):
            raise ValueError(f"{name}: invalid native loader thunk for {imp['symbol']}")
        if (name in BOOTSTRAP_PLACEMENTS
                and (imp['provider'] not in BOOTSTRAP_PLACEMENTS
                     or target['module'] not in BOOTSTRAP_PLACEMENTS)):
            raise ValueError(f"{name}: unavailable bootstrap provider for {imp['symbol']}")
        slots.append(dict(provider=imp['provider'], symbol=imp['symbol'], iat_va=base + slot,
                          initial=initial, target_module=target['module'], target_va=target['va']))
    return dict(protect_va=base + rva, protect_size=size, slots=slots)


def map_startup(directory, records):
    pages = {}
    exports = {}
    loader_iat = {}
    names = {'ntdll.dll': DISPATCH, 'csrsrv.dll': ('CsrServerInitialization',),
             'basesrv.dll': ('ServerDllInitialization',),
             'winsrv.dll': ('UserServerDllInitialization', 'ConServerDllInitialization')}
    for name, record in records.items():
        with pefile.PE(str(directory / name), fast_load=True) as pe:
            opt = pe.OPTIONAL_HEADER
            is_dll = bool(pe.FILE_HEADER.Characteristics & 0x2000)
            if name == 'csrss.exe' and (opt.Subsystem != 1 or is_dll):
                raise ValueError('CSRSS is not the native process image')
            if name in PLACEMENTS and name != 'csrss.exe' and not is_dll:
                raise ValueError(f'{name}: expected a startup DLL')
            image = layout(pe, record['base'], record['size'], pages)
            # The bytes are already relocated. Publish the mapped base in the
            # in-memory PE header so LdrpInitializeProcess does not attempt
            # the pinned AMD64 loader's unsupported relocated-EXE CONTEXT path.
            pack_into('<Q', image, opt.get_field_absolute_offset('ImageBase'), record['base'])
            if name in NATIVE_IAT:
                loader_iat[name] = loader_thunks(name, pe, image, record, pages)
            else:
                bind_iat(image, record)
            wanted = names.get(name)
            if wanted:
                pe.parse_data_directories(directories=[0])
                genuine = {s.name: s.address for s in pe.DIRECTORY_ENTRY_EXPORT.symbols
                           if not s.forwarder}
                exports[name] = {symbol: record['base'] + genuine[symbol.encode('ascii')]
                                 for symbol in wanted}

    for name, record in records.items():
        entry_rva = record['entry_rva']
        if entry_rva and page_kind(pages, record['base'] + entry_rva) != 2:
            raise ValueError(f'{name}: entry is not executable')
        for address in exports.get(name, {}).values():
            if page_kind(pages, address) != 2:
                raise ValueError(f'{name}: export is not executable')
        for imp in record['imports']:
            slot = imp['iat_rva']
            target = imp['target']
            provider = records[target['module']]
            if not (0 <= slot <= record['size'] - 8
                    and page_kind(pages, record['base'] + slot)
                    and 0 < target['rva'] < provider['size']
                    and target['va'] == provider['base'] + target['rva']
                    and page_kind(pages, target['va'])):
                raise ValueError(f'{name}: IAT binding reaches outside a mapped image')
    init_slots = [slot for slot in loader_iat['csrss.exe']['slots']
                  if slot['provider'] == 'csrsrv.dll' and slot['symbol'] == 'CsrServerInitialization']
    if (len(init_slots) != 1
            or init_slots[0]['target_va'] != exports['csrsrv.dll']['CsrServerInitialization']):
        raise ValueError('CSRSS does not import the composed CsrServerInitialization export')
    for rva in pages:
        if not (rva < BRIDGE_RVA or 0xe00000 <= rva < PAGE_LIMIT - BASE):
            raise ValueError(f'page outside the hosted image windows: {rva:#x}')
    return pages, exports, loader_iat


def digest(path):
    with path.open('rb') as stream:
        return file_digest(stream, 'sha256').hexdigest()


def compose(cache, stage, *, mirror=None):
    command = stock_command_line(cache)
    out = cache / 'out'
    full = checked_plan(out, ROOTS, ARTIFACTS, bind_delay=True)['images']
    resident = checked_plan(out, ROOTS, ARTIFACTS)['images']
    startup_dir = stage / 'startup'
    demand_dir = stage / 'demand'
    startup_dir.mkdir()
    demand_dir.mkdir()
    objcopy = cache / 'tools/usr/bin/x86_64-w64-mingw32-objcopy'
    tool_env = dict(environ, TMPDIR=str(stage))
    # The GNU build's trailing discardable DWARF sections inflate SizeOfImage
    # past the RBP window even though layout() would not emit their pages.
    # Strip debug only: do not relink, change library identity, or strip fixups.
    for name, record in full.items():
        source = out / record['path']
        if name in resident:
            run([objcopy, '--preserve-dates', '--strip-debug', source, startup_dir / name],
                check=True, env=tool_env)
        else:
            copyfile(source, demand_dir / name)

    def mapped_plan(roots):
        return checked_plan(startup_dir, roots, resident, limit=PAGE_LIMIT,
                            placements=PLACEMENTS, reserved=RESERVED)

    startup = mapped_plan(ROOTS)
    early = mapped_plan(('csrss.exe',))
    base = mapped_plan(('csrss.exe', 'basesrv.dll'))
    records = startup['images']
    if records.keys() != PLACEMENTS.keys():
        raise ValueError('unexpected pinned CSR startup image set')
    pages, exports, loader_iat = map_startup(startup_dir, records)
    launch_inputs(cache, pages, exports['ntdll.dll']['LdrInitializeThunk'])
    if mirror is not None:
        # Supply the parser's original file bytes separately from resident
        # relocated pages. No executable access crosses into the kernel root.
        for name, address in PLACEMENTS.items():
            offset = address - BASE
            size = records[name]['size']
            raw = (startup_dir / name).read_bytes()
            mirror(name, raw, offset, size, pages)
    entry = records['csrss.exe']['entry_rva']
    entry_offset = PLACEMENTS['csrss.exe'] - BASE + entry
    if not 0 < entry < records['csrss.exe']['size'] or entry_offset >= BRIDGE_RVA:
        raise ValueError('missing RBP CSRSS entry')
    copyfile(cache / 'bridge.bin', stage / 'bridge.bin')
    with chdir(stage):
        emit('csrss.pages', pages, entry_offset)

    catalog = {}
    for name, stock in full.items():
        record = records.get(name)
        artifact = Path('startup' if record else 'demand') / name
        catalog[name] = dict(
            artifact=artifact.as_posix(), artifact_bytes=(stage / artifact).stat().st_size,
            sha256=digest(stage / artifact), source=stock['path'],
            base=record['base'] if record else None,
            preferred_base=stock['preferred_base'], size=(record or stock)['size'],
            entry_rva=stock['entry_rva'], tls_rva=stock['tls_rva'],
            imports=sorted({patch['provider'] for patch in stock['imports']}),
            delay_imports=sorted({patch['provider'] for patch in stock['delay_imports']}),
        )
    first, second = early['images'].keys(), base['images'].keys()
    image_path = stage / 'csrss.pages'
    page_count = len(pages) + 1
    report = dict(
        version=1, reactos_pin=PIN, stock_command_line=command, image='csrss.pages',
        image_sha256=digest(image_path), image_bytes=image_path.stat().st_size,
        mapped_pages=page_count, format='RBP2' if page_count <= (PAGE - 8) // 2 else 'RBP3',
        image_base=PLACEMENTS['csrss.exe'], entry_rva=entry, entry_va=BASE + entry_offset,
        stack_limit=STACK, stack_top=STACK + STACK_SIZE, peb=PEB, teb=TEB,
        parameters=PEB + 3 * PAGE, environment=PEB + 4 * PAGE,
        legacy_bridge_va=BASE + BRIDGE_RVA + 64, launch='native-init-apc',
        ntdll_dispatch=exports['ntdll.dll'], server_exports={name: values for name, values in exports.items()
                                                             if name != 'ntdll.dll'},
        resident_images=sorted(records), demand_images=sorted(full.keys() - records.keys()),
        eager_iat_slots=sum(len(record['imports']) for record in records.values()),
        loader_iat=loader_iat,
        resolved_delay_slots=sum(len(record['delay_imports']) for record in full.values()),
        delay_iat='stock-thunks', forwarder_scope='referenced-by-imports',
        images=catalog,
        # Groups describe import SCCs only, never a replacement DLL attach order.
        eager_load_groups=startup['load_groups'],
        phases=[
            dict(phase='ntdll-process-init', activate=sorted(first)),
            dict(phase='SharedSection', server_id=0, module='csrsrv.dll',
                 routine='CsrServerDllInitialization', activate=[]),
            dict(phase='ServerDll', server_id=1, module='basesrv.dll',
                 routine='ServerDllInitialization', activate=sorted(second - first)),
            dict(phase='ServerDll', server_id=3, module='winsrv.dll',
                 routine='UserServerDllInitialization', activate=sorted(records.keys() - second)),
            dict(phase='ServerDll', server_id=2, module='winsrv.dll',
                 routine='ConServerDllInitialization', activate=[]),
        ],
    )
    (stage / 'startup.json').write_text(json.dumps(report, indent=2) + '\n', encoding='utf-8')
    return catalog


def main():
    args = [Path(arg) for arg in sys.argv[1:]]
    if len(args) != 2 or not all(path.is_absolute() for path in args):
        raise SystemExit('usage: compose.py ABSOLUTE_REACTOS_CACHE ABSOLUTE_SCRATCH (via build.sh)')
    cache, scratch = (path.resolve() for path in args)
    if scratch.is_relative_to(cache) or cache.is_relative_to(scratch):
        raise SystemExit('cache and scratch must be separate trees')
    scratch.mkdir(parents=True, exist_ok=True)
    for kind in ('startup', 'demand'):
        destination = scratch / kind
        if destination.is_symlink():
            raise SystemExit(f'not a scratch subdirectory: {destination}')
        destination.mkdir(exist_ok=True)
    with TemporaryDirectory(prefix='.csr-', dir=scratch) as work:
        stage = Path(work)
        catalog = compose(cache, stage)
        for image in catalog.values():
            artifact = image['artifact']
            (stage / artifact).replace(scratch / artifact)
        for name in ('csrss.pages', 'startup.json'):
            (stage / name).replace(scratch / name)


if __name__ == '__main__':
    main()

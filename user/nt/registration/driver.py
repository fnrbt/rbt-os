"""Build a stock registration probe or a private hosted Win32k engine."""
from pathlib import Path
import subprocess
import sys
import runpy
from tempfile import TemporaryDirectory

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'modules'))
from closure import IMAGE_ALIGNMENT, WIN32K_ARTIFACTS, plan_closure
from compose import BASE, PAGE, NLS_INPUTS, RAW_FILE_START, RAW_FILE_LIMIT, emit, link

KERNEL = 'ntoskrnl.exe'
DRIVER = 'win32k.sys'
ENTRY = 'observe.exe'
DXG = 'dxg.sys'
FRAMEBUF = 'win32ss/drivers/displays/framebuf/framebuf.dll'
DXG_ARTIFACTS = (f'win32ss/reactx/dxg/{DXG}', 'win32ss/reactx/dxgthk/dxgthk.sys')
WIN_DEPENDENCIES = (
    'advapi32.dll', 'advapi32_vista.dll', 'gdi32.dll', 'kernel32.dll',
    'kernel32_vista.dll', 'msvcrt.dll', 'ntdll_vista.dll', 'rpcrt4.dll',
    'user32.dll', 'ws2_32.dll', 'ws2help.dll',
)
SYMBOLS = {
    KERNEL: ('KiInitSystem', 'ExpResourceInitialization', 'ExpSystemResourcesList',
             'KiInitialProcess', 'KiInitialThread', 'KeInitThread', 'KeInitializeProcess',
             'KeServiceDescriptorTable', 'MainSSDT', 'MainSSPT', 'KiServiceLimit',
             'KeReadStateSemaphore', 'KeReadStateTimer', 'KiSwapEvent', 'KeReadStateEvent',
             'PsLoadedModuleList', 'KeServiceDescriptorTableShadow', 'PspW32ProcessCallout',
             'PspW32ThreadCallout', 'ExpWindowStationObjectParse', 'ExpDesktopObjectDelete',
             'KeGdiFlushUserBatch', 'PopEventCallout'),
    DRIVER: ('DriverEntry', 'DriverUnload', 'hModuleWin', 'Win32kSSDT', 'Win32kSSPT',
             'Win32kNumberOfSysCalls', 'Win32kProcessCallback', 'Win32kThreadCallback',
             'IntWinStaObjectParse', 'IntDesktopObjectDelete', 'NtGdiFlushUserBatch',
             'IntHandlePowerEvent', 'GlobalUserHeapSection'),
}


def prepare(out, artifacts, roots, reserved):
    # Drop DWARF, not INIT or relocations. Get private RVAs from the same link,
    # never from a version-specific address table.
    for path in artifacts:
        subprocess.run(['llvm-objcopy', '--strip-debug',
                        out / path, Path(path).name], check=True)
    modules = tuple(Path(path).name for path in artifacts)
    start = BASE + 0xf00000
    plan = plan_closure('.', roots, modules, base=start, limit=BASE + 0x2000000,
                        reserved=[(lo, hi) for lo, hi in reserved if lo >= start])
    if plan['blockers']:
        raise ValueError(plan['blockers'])
    with open('images.h', 'w') as images, open('addresses.h', 'w') as header:
        print('static const struct image images[] = {', file=images)
        for name in modules:
            record = plan['images'][name]
            base = record['base']
            print(f'    {{(void*){base:#x}ULL, {record["size"]}, (void*){base + record["entry_rva"]:#x}ULL}},', file=images)
            if name == DXG:
                print(f'#define VA_DxgImage ((void*){base:#x}ULL)', file=header)
                print(f'#define SIZE_DxgImage {record["size"]}', file=header)
            if name not in SYMBOLS:
                continue
            text = subprocess.check_output(['llvm-nm', '--defined-only', name], text=True)
            symbols = {parts[2]: int(parts[0], 16) for line in text.splitlines()
                       if len(parts := line.split()) == 3 and parts[2] in SYMBOLS[name]}
            for symbol in SYMBOLS[name]:
                rva = symbols[symbol] - record['preferred_base']
                if not 0 < rva < record['size']:
                    raise ValueError(symbol)
                if symbol == 'DriverEntry' and rva != record['entry_rva']:
                    raise ValueError('unexpected Win32k entry point')
                print(f'#define VA_{symbol} ((void*){base + rva:#x}ULL)', file=header)
        print('};', file=images)
    return {name: record['base'] for name, record in plan['images'].items()}


def client_inputs(cache, pages, header):
    reserved = []

    def reserve(name, offset, size, *, guard=0, high_raw=False):
        first = offset - guard
        last = offset + ((size + PAGE - 1) & -PAGE)
        start, end = BASE + first, BASE + last
        if high_raw:
            in_window = RAW_FILE_START <= first < last <= RAW_FILE_LIMIT
        else:
            in_window = (0x10000 <= first < last <= 0x20000 or
                         0xe00000 <= first < last <= 0x2000000)
        if (size <= 0 or offset % PAGE or not in_window
                or any(start < hi and lo < end for lo, hi in reserved)
                or any(at in pages for at in range(first, last, PAGE))):
            raise ValueError(f'{name}: invalid or overlapping client grant')
        # High raw pages are outside the executable planner's address window.
        if not high_raw:
            reserved.append((start, end))
        print(f'#define VA_{name} ((void*){BASE + offset:#x}ULL)', file=header)
        print(f'#define SIZE_{name} {size}', file=header)
        return range(offset, last, PAGE)

    def put(name, offset, data, kind, *, guard=0, high_raw=False):
        view = memoryview(data)
        for at in reserve(name, offset, len(view), guard=guard, high_raw=high_raw):
            i = at - offset
            page = view[i:i+PAGE]
            pages[at] = (kind, page if len(page) == PAGE else bytes(page).ljust(PAGE, b'\0'))

    csr = runpy.run_path(str(Path(__file__).resolve().parents[1] / 'csr-image/compose.py'))
    put('WaitStack', 0x1831000, bytes(6 * PAGE), 3, guard=PAGE)
    put('ClientStack', 0x1841000, bytes(6 * PAGE), 3, guard=PAGE)
    for name, stack, teb in (('Api', 0x1851000, 0x19c5000), ('Sb', 0x1861000, 0x19c7000)):
        put(name + 'KernelStack', stack, bytes(6 * PAGE), 3, guard=PAGE)
        put(name + 'Teb', teb, bytes(2 * PAGE), 3)
    put('InitialStack', csr['STACK'] - BASE, bytes(csr['STACK_SIZE']), 3)
    put('Environment', csr['PEB'] - BASE, bytes(5 * PAGE), 3)
    put('Hive', 0x19d0000, Path('default.hiv').read_bytes(), 3)
    for name, (offset, path, size) in zip(('Ansi', 'Oem', 'CaseMap'), NLS_INPUTS):
        data = (cache / path).read_bytes()
        if len(data) != size:
            raise ValueError('incorrect NLS grant')
        put(name, offset, data, 1)
    print(f'#define VA_NlsEnd ((void*){BASE + offset + ((size + PAGE - 1) & -PAGE):#x}ULL)',
          file=header)

    legacy = {'csrss.exe': ('Csr', 0x1540000), 'ntdll.dll': ('Dll', 0x1600000),
              'csrsrv.dll': ('Server', 0x1550000), 'basesrv.dll': ('Base', 0x1560000),
              'winsrv.dll': ('Win', 0x1570000)}
    dependency = 0
    raw_cursor = RAW_FILE_START

    def mirror(module, raw, offset, size, peer):
        nonlocal dependency, raw_cursor
        high_raw = module not in legacy
        if high_raw:
            if dependency >= len(WIN_DEPENDENCIES) or module != WIN_DEPENDENCIES[dependency]:
                raise ValueError(f'{module}: unexpected WinSrv dependency grant order')
            name, file_offset = f'Dep{dependency}', raw_cursor
            dependency += 1
            raw_cursor += (len(raw) + IMAGE_ALIGNMENT - 1) & -IMAGE_ALIGNMENT
        else:
            name, file_offset = legacy[module]
        if (offset | file_offset) % IMAGE_ALIGNMENT or size % PAGE:
            raise ValueError(f'{module}: invalid native image grant alignment')
        put(name + 'File', file_offset, raw, 1, high_raw=high_raw)
        view = reserve(name + 'View', offset, size)
        # The host loans dependency views from the immutable client template.
        if not high_raw:
            for at in view:
                if at in peer:
                    pages[at] = (1, peer[at][1])

    with TemporaryDirectory(dir=Path.cwd()) as scratch:
        stage = Path(scratch)
        csr['compose'](cache, stage, mirror=mirror)
        if dependency != len(WIN_DEPENDENCIES):
            raise ValueError('missing WinSrv dependency grants')
        for name in ('csrss.pages', 'startup.json'):
            (stage / name).replace(name)
    return reserved


def build(cache, out, cc, flags):
    pages = {0xe00000: (1, bytes(PAGE))}
    split = flags.index('--kernel')
    units = [('driver', flags[:split]), ('executive', flags[split+1:])]
    artifacts = WIN32K_ARTIFACTS
    roots = [DRIVER]
    grants = {}
    reserved = ()
    boundary = 'MmCreateSection'
    exports, bindings = [], {}
    if '-DRBT_HOSTED' in flags:
        SYMBOLS[KERNEL] += ('KiInitializeHandBuiltThread', 'KiP0BootStack', 'KiProcessorBlock',
                            'ExInitSystem', 'KeSetEvent', 'KeGetCurrentThread',
                            'KeWaitForSingleObject', 'KeInitializeSemaphore', 'KeReleaseSemaphore',
                            'HvInitialize', 'CmpFindSubKeyByName', 'CmpFindValueByName', 'CmpGetValueData',
                            'RtlInitNlsTables', 'RtlResetRtlTranslations')
        units.append(('hive', flags[split+1:]))
        units.append(('objects', flags[split+1:]))
        units.append(('present', flags[:split]))
        units.append(('usercheck', flags[:split]))
        units.append(('views', flags[:split]))
        SYMBOLS[KERNEL] += ('IoGetCurrentProcess', 'RbtClient', 'RbtSync', 'RbtNls',
                            'RbtInitIo', 'MmUserProbeAddress')
        exports.append('/export:MmMapViewOfSection=ViewBoundary')
        bindings[DRIVER, KERNEL, 'MmMapViewOfSection'] = ENTRY
        pages[0xe01000] = (3, bytes(PAGE))
        # Win32k loads Dxg at runtime; its imports pull in the thunk image.
        artifacts += (FRAMEBUF, *DXG_ARTIFACTS)
        roots.extend(('framebuf.dll', DXG))
        SYMBOLS['framebuf.dll'] = ('DrvEnableDriver',)
        SYMBOLS[KERNEL] += ('RbtVideoDevice', 'fb_device_frame', 'KeNumberProcessors',
                            'RbtNamespace', 'ExpWin32kInit', 'RbtMount',
                            'GlobalAtomTable', 'RtlLookupAtomInAtomTable',
                            'ExWindowStationObjectType', 'ExDesktopObjectType')
        SYMBOLS[DRIVER] += ('RbtEnableSurface', 'gHandleTable', 'gAtomTable', 'ControlsList',
                            'AtomWndObj', 'pgMessageLookasideList', 'pgSendMsgLookasideList',
                            'usmList', 'WindowLessTimersBitMap', 'MasterTimer', 'TimerLock',
                            'TimersListHead', 'gspv', 'gbSpiInitialized', 'gpDesktopThreadStartedEvent')
        # Ordinary NT thread stack; the preceding page remains unmapped.
        for offset in range(0xe04000, 0xe0a000, PAGE):
            pages[offset] = (3, bytes(PAGE))
        boundary = 'MmMapViewInSessionSpace'
        SYMBOLS[KERNEL] += ('RbtBindPoolPages', 'KiInitSpinLocks', 'ExInitPoolLookasidePointers',
                            'InitializePool', 'ExpInitializeHandleTables', 'HandleTableListHead',
                            'ExCreateHandleTable', 'ExDestroyHandleTable', 'ObInitSystem',
                            'ObpInitializationPhase', 'ObpKernelHandleTable', 'ObpObjectTypes',
                            'ObpTypeObjectType', 'ObpDirectoryObjectType', 'ObpSymbolicLinkObjectType',
                            'PspDefaultQuotaBlock', 'RtlEqualUnicodeString', 'MmHighestUserAddress',
                            'MmInitSectionImplementation', 'MmSectionObjectType')
        SYMBOLS[DRIVER] += ('GlobalUserHeap', 'gpsi', 'gpentHmgr', 'GdiHandleTable',
                            'gpaulRefCount', 'gpaLookasideList', 'gpvGdiHdlTblSection',
                            'gulFirstUnused', 'NtGdiGetStockObject', 'gppalDefault',
                            'ghsemPDEV', 'ghsemLDEVList', 'gleLdevListHead',
                            'ghsemGraphicsDeviceList', 'gpldevWin32k',
                            'psurfDefaultBitmap', 'pbrDefaultBrush')
        grants = dict(NonPaged=4<<20, Paged=4<<20, UserHeap=1<<20, Gdi=2<<20,
                      Refs=256<<10, Headless=640*480*4)
        # Immutable NLS tables can be shared. CMLIB mutates its flat hive header.
        with open('grants.h', 'w') as header:
            reserved = client_inputs(cache, pages, header)
            print(f'#define VA_Clock ((void*){BASE + 0xe01000:#x}ULL)', file=header)
            print(f'#define VA_SystemStack ((void*){BASE + 0xe0a000:#x}ULL)', file=header)
            address = BASE + 0x4000000
            for name, size in grants.items():
                print(f'#define VA_{name} ((void*){address:#x}ULL)', file=header)
                print(f'#define SIZE_{name} {size}', file=header)
                address += 2 * size
    placements = prepare(out, artifacts, roots, reserved)
    for unit, includes in units:
        source = Path(__file__).with_name(unit + '.c')
        subprocess.run([cc, *includes, '-I.', '-c', source, '-o', unit + '.full.obj'], check=True)
        subprocess.run(['llvm-objcopy', '--remove-section=.text', '--remove-section=.pdata',
                        '--remove-section=.xdata', unit + '.full.obj', unit + '.obj'], check=True)
    subprocess.run(['lld-link', '/machine:x64', '/subsystem:native', '/nodefaultlib', '/opt:ref',
                    '/fixed', '/nxcompat', '/timestamp:0', f'/base:{BASE:#x}', '/entry:Observe',
                    f'/export:{boundary}=SectionBoundary', *exports, f'/out:{ENTRY}',
                    *(name + '.obj' for name, _ in units), out / 'sdk/lib/crt/liblibcntpr.a'], check=True)
    plan = plan_closure('.', roots, (*placements, ENTRY), base=BASE, limit=BASE + 0x2000000,
                        placements={**placements, ENTRY: BASE},
                        bindings={**bindings, (DRIVER, KERNEL, boundary): ENTRY}, reserved=reserved)
    link('.', plan, pages, keep_init=True)
    if any(0x20000 <= offset < 0xe00000 for offset in pages):
        raise ValueError('overlapping host or stack mapping')
    emit('driver.pages', pages, plan['images'][ENTRY]['entry_rva'], grants=tuple(grants.values()))


if __name__ == '__main__':
    build(Path(sys.argv[1]), Path(sys.argv[2]), sys.argv[3], sys.argv[4:])

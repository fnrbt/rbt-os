"""Pack the native producer, hosted kernel and initial-APC client for firmware."""

from dataclasses import dataclass
from hashlib import sha256
import json
from os import fstat
from pathlib import Path
from struct import iter_unpack, pack_into, unpack_from
import sys


PAGE = 4096
BASE = 0x8000000000
LIMIT = 0x2000000
RAW_START, RAW_LIMIT = 0x3000000, 0x3800000
MAX_IMAGE_PAGES = 4094
MAX_BUNDLE_PAGES = 8192
BRIDGE = 0x20000
SHARED = 0xe00000
STARTUP = SHARED + PAGE
RO, RX, RW = 1, 2, 3
FIRST_PHASE = {'csrss.exe', 'ntdll.dll', 'csrsrv.dll'}
BOOTSTRAP = FIRST_PHASE | {'basesrv.dll'}
# (Image view RVA, original stripped file RVA) in the hosted kernel.
MIRRORS = {'csrss.exe': (0x10000, 0x1540000), 'ntdll.dll': (0x1f00000, 0x1600000),
           'csrsrv.dll': (0x1800000, 0x1550000), 'basesrv.dll': (0x1820000, 0x1560000),
           'winsrv.dll': (0x14a0000, 0x1570000)}
# These views are loaned from the client template at runtime, not in RBP4.
# Their raw files are packed at 64 KiB boundaries in dependency slot order.
DEPENDENCIES = {
    'advapi32.dll': 0xf30000, 'advapi32_vista.dll': 0xfa0000,
    'gdi32.dll': 0xfb0000, 'kernel32.dll': 0x1000000,
    'kernel32_vista.dll': 0x1230000, 'msvcrt.dll': 0x1270000,
    'ntdll_vista.dll': 0x1300000, 'rpcrt4.dll': 0x1320000,
    'user32.dll': 0x13a0000, 'ws2_32.dll': 0x1500000, 'ws2help.dll': 0x1520000,
}
RESIDENT = MIRRORS.keys() | DEPENDENCIES.keys()
TWO_PAGE_IAT = {'kernel32.dll', 'user32.dll'}
DISPATCH = (
    'KiUserApcDispatcher', 'LdrInitializeThunk', 'KiUserExceptionDispatcher',
    'KiUserCallbackDispatcher', 'KiRaiseUserExceptionDispatcher',
    'ExpInterlockedPopEntrySListEnd', 'ExpInterlockedPopEntrySListFault',
    'ExpInterlockedPopEntrySListResume',
)
# Page-rounded extents of modules/compose.py's NLS_INPUTS grants.
NLS = ((0xe10000, 17), (0xe30000, 17), (0xe50000, 2), (0xe60000, 195),
       (0x1a00000, 830), (0x1e00000, 15), (0x1e10000, 17))


def require(ok, message):
    if not ok:
        raise ValueError(message)


def image_window(start, end):
    return 0 <= start < end <= BRIDGE + PAGE or SHARED <= start < end <= LIMIT


@dataclass
class Image:
    data: memoryview
    magic: bytes
    entry: int
    pages: dict[int, tuple[int, memoryview]]


def read_image(path, *, kernel=False):
    with path.open('rb') as stream:
        size = fstat(stream.fileno()).st_size
        require(0 < size <= MAX_IMAGE_PAGES * PAGE and size % PAGE == 0,
                f'{path.name}: invalid file size')
        data = memoryview(stream.read(size))
    require(len(data) == size, f'{path.name}: truncated file')
    magic, entry = unpack_from('<4sI', data)
    require(magic == b'RBP4' if kernel else magic in (b'RBP2', b'RBP3'),
            f'{path.name}: invalid RBP format')
    header_bytes = PAGE if magic == b'RBP2' else 2 * PAGE
    tag_start = 8
    if kernel:
        count, = unpack_from('<H', data, 8)
        require(0 < count <= 16, f'{path.name}: invalid grant count')
        grants = unpack_from(f'<{count}H', data, 10)
        require(all(0 < size <= 0x1400000 // PAGE for size in grants)
                and 2 * sum(grants) <= 0x4000000 // PAGE,
                f'{path.name}: invalid private grant sizes')
        tag_start = 10 + 2 * count
    count = (len(data) - header_bytes) // PAGE
    tag_end = tag_start + count * 2
    require(count > 0 and tag_end <= header_bytes and not any(data[tag_end:header_bytes]),
            f'{path.name}: invalid tag count or header padding')

    pages = {}
    last = -1
    for at, (tag,) in enumerate(iter_unpack('<H', data[tag_start:tag_end]), header_bytes // PAGE):
        rva, kind = (tag >> 2) * PAGE, tag & 3
        require(last < rva and kind in (RO, RX, RW)
                and (image_window(rva, rva + PAGE)
                     or (kernel and kind == RO and RAW_START <= rva < RAW_LIMIT)),
                f'{path.name}: invalid or overlapping page at {rva:#x}')
        pages[rva] = kind, data[at * PAGE:(at + 1) * PAGE]
        last = rva
    require(page_kind(pages, BRIDGE) == RX, f'{path.name}: missing executable bridge')
    require(entry < BRIDGE and page_kind(pages, entry) == RX,
            f'{path.name}: missing executable entry')
    return Image(data, magic, entry, pages)


def page_kind(pages, rva):
    record = pages.get(rva & -PAGE)
    return record[0] if record is not None else 0


def module_extents(report, reserved):
    require(report['resident_images'] == sorted(RESIDENT),
            'startup.json: unexpected resident image set')
    initial, shared, base, user, console = report['phases']
    require(initial['phase'] == 'ntdll-process-init' and set(initial['activate']) == FIRST_PHASE,
            'startup.json: unexpected first activation phase')
    require((shared['phase'], shared['server_id'], shared['module'], shared['routine']) ==
            ('SharedSection', 0, 'csrsrv.dll', 'CsrServerDllInitialization')
            and not shared['activate']
            and (base['phase'], base['server_id'], base['module'], base['routine']) ==
            ('ServerDll', 1, 'basesrv.dll', 'ServerDllInitialization')
            and base['activate'] == ['basesrv.dll'],
            'startup.json: expected BaseSrv activation immediately after SharedSection')
    require((user['phase'], user['server_id'], user['module'], user['routine']) ==
            ('ServerDll', 3, 'winsrv.dll', 'UserServerDllInitialization')
            and user['activate'] == sorted(RESIDENT - BOOTSTRAP)
            and (console['phase'], console['server_id'], console['module'], console['routine']) ==
            ('ServerDll', 2, 'winsrv.dll', 'ConServerDllInitialization')
            and not console['activate'],
            'startup.json: expected WinSrv user then console phases after BaseSrv')
    extents = {}
    occupied = [(span.start, span.stop, name) for name, span in reserved.items()]
    for name in report['resident_images']:
        image = report['images'][name]
        start, size = image['base'] - BASE, image['size']
        end = start + size
        require(start % 0x10000 == size % PAGE == 0 and image_window(start, end),
                f'startup.json: invalid {name} bounds')
        extents[name] = range(start, end, PAGE)
        occupied.append((start, end, name))
    occupied.sort()
    for (_, end, left), (start, _, right) in zip(occupied, occupied[1:]):
        require(end <= start, f'startup.json: {left} overlaps {right}')
    return extents


def verify_raw_file(name, image, start, kernel):
    size = image['artifact_bytes']
    end = start + size
    require(image_window(start, end) or RAW_START <= start < end <= RAW_LIMIT,
            f'{name}: invalid raw file size')
    digest = sha256()
    for rva in range(start, end, PAGE):
        page = kernel.pages.get(rva)
        require(page is not None and page[0] == RO, f'{name}: missing RO/NX file page at {rva:#x}')
        data = page[1]
        used = min(PAGE, end - rva)
        digest.update(data[:used])
        require(not any(data[used:]), f'{name}: invalid raw file padding')
    require(digest.hexdigest() == image['sha256'], f'{name}: raw file grant does not match startup artifact')


def verify_loader_iat(report, client, extents):
    native_iat = report['loader_iat']
    require(native_iat.keys() == RESIDENT - {'ntdll.dll'},
            'startup.json: unexpected native IAT modules')
    for name, iat in native_iat.items():
        extent = extents[name]
        # Later phases can use the whole resident closure; bootstrap cannot.
        providers = BOOTSTRAP if name in BOOTSTRAP else extents
        start, size = iat['protect_va'] - BASE, iat['protect_size']
        end = start + size
        span = range(start & -PAGE, end, PAGE)
        require(start % 8 == size % 8 == 0
                and extent.start <= start < end <= extent.stop
                and len(span) == (2 if name in TWO_PAGE_IAT else 1)
                and all(page_kind(client.pages, at) == RO for at in span),
                f'{name}: invalid native IAT extent')
        seen = set()
        require(iat['slots'], f'{name}: missing native IAT slots')
        for slot in iat['slots']:
            rva = slot['iat_va'] - BASE
            require(rva % 8 == 0 and start <= rva <= end - 8 and rva not in seen
                    and unpack_from('<Q', client.pages[rva & -PAGE][1], rva % PAGE)[0] == slot['initial'],
                    f'{name}: invalid or prematurely snapped IAT at {rva:#x}')
            seen.add(rva)
            target = slot['target_va'] - BASE
            module = slot['target_module']
            require(slot['provider'] in providers and module in providers,
                    f'{name}: unavailable native IAT provider at {rva:#x}')
            provider = extents[module]
            require(provider.start < target < provider.stop and page_kind(client.pages, target),
                    f'{name}: IAT target outside resident image {module} at {target:#x}')


def compact_client(report, client, producer, kernel):
    require(report['version'] == 1 and report['image'] == 'csrss.pages'
            and report['format'] == client.magic.decode('ascii')
            and report['image_bytes'] == len(client.data)
            and report['mapped_pages'] == len(client.pages)
            and report['image_sha256'] == sha256(client.data).hexdigest(),
            'startup.json: does not describe csrss.pages')
    nls = {f'NLS {start:#x}': range(start, start + count * PAGE, PAGE) for start, count in NLS}
    extents = module_extents(report, {**nls, 'bridge': range(BRIDGE, BRIDGE + PAGE, PAGE),
                                     'shared data': range(SHARED, STARTUP + PAGE, PAGE)})
    require(extents['basesrv.dll'].stop - extents['basesrv.dll'].start == 0xf000,
            'BaseSrv: incorrect mirror size')
    require(extents['winsrv.dll'].stop - extents['winsrv.dll'].start == 0x52000,
            'WinSrv: incorrect mirror size')
    require(client.pages[BRIDGE] == kernel.pages[BRIDGE] == producer.pages[BRIDGE]
            and report['legacy_bridge_va'] == BASE + BRIDGE + 64,
            'CSRSS: bridge disagrees with producer or kernel')
    for name, (start, raw_start) in MIRRORS.items():
        require(extents[name].start == start, f'{name}: incorrect mirror base')
        verify_raw_file(name, report['images'][name], raw_start, kernel)
        for rva in extents[name]:
            page = client.pages.get(rva)
            expected = (RO, page[1]) if page is not None else None
            require(kernel.pages.get(rva) == expected, f'{name}: invalid RO/NX mirror at {rva:#x}')
    raw_start, raw_pages = RAW_START, 0
    for name, start in DEPENDENCIES.items():
        extent = extents[name]
        require(extent.start == start, f'{name}: incorrect view base')
        for rva in extent:
            require(rva not in kernel.pages, f'{name}: unexpected kernel view page at {rva:#x}')
        image = report['images'][name]
        verify_raw_file(name, image, raw_start, kernel)
        size = image['artifact_bytes']
        raw_pages += (size + PAGE - 1) // PAGE
        raw_start += (size + 0xffff) & -0x10000
    require(sum(RAW_START <= rva < RAW_LIMIT for rva in kernel.pages) == raw_pages,
            'kernel: unexpected pages in the high raw file window')
    for span in nls.values():
        for rva in span:
            page = client.pages.get(rva)
            require(page is not None and page[0] == RO and producer.pages.get(rva) == page,
                    f'NLS donation differs in data or permissions at {rva:#x}')
    for name, extent in extents.items():
        require(page_kind(client.pages, extent.start) == RO, f'{name}: missing read-only image header')
        entry = report['images'][name]['entry_rva']
        if name != 'ntdll.dll':
            require(0 < entry < extent.stop - extent.start
                    and page_kind(client.pages, extent.start + entry) == RX,
                    f'{name}: missing executable module entry')
    verify_loader_iat(report, client, extents)
    entry = BASE + client.entry
    require(report['image_base'] == BASE + extents['csrss.exe'].start
            and client.entry == extents['csrss.exe'].start + report['images']['csrss.exe']['entry_rva']
            and entry == report['entry_va'] == report['image_base'] + report['entry_rva'],
            'CSRSS entry disagrees with startup metadata')
    ntdll = extents['ntdll.dll']
    dispatch = report['ntdll_dispatch']
    for name in DISPATCH:
        rva = dispatch[name] - BASE
        require(ntdll.start <= rva < ntdll.stop and page_kind(client.pages, rva) == RX,
                f'NTDLL: missing executable {name}')
    apc, thunk = (dispatch[name] for name in DISPATCH[:2])
    require(apc != thunk and page_kind(client.pages, SHARED) == page_kind(client.pages, STARTUP) == RO
            and unpack_from('<Q', client.pages[STARTUP][1])[0] == thunk,
            'CSRSS: invalid shared data or loader thunk')

    keep = {BRIDGE, SHARED, STARTUP}
    for extent in extents.values():
        keep.update(extent)
    pages = [(rva, kind, data) for rva, (kind, data) in client.pages.items() if rva in keep]
    require(len(pages) + sum(map(len, nls.values())) == len(client.pages),
            'CSRSS: page outside the client template and NLS donation')
    require(len(pages) <= (PAGE - 8) // 2, 'compact client does not fit RBP2')
    header = bytearray(PAGE)
    pack_into('<4sI', header, 0, b'RBP2', client.entry)
    for i, (rva, kind, _) in enumerate(pages):
        pack_into('<H', header, 8 + 2 * i, (rva >> 10) | kind)
    return header, pages, apc, thunk, entry


def bundle(cache, registration, output):
    producer_path = cache / 'native.pages'
    kernel_path = registration / 'driver.pages'
    client_path = registration / 'csrss.pages'
    report_path = registration / 'startup.json'
    if output.exists():
        require(not any(output.samefile(path) for path in
                        (producer_path, kernel_path, client_path, report_path)),
                'output aliases an input file')
    producer = read_image(producer_path)
    kernel = read_image(kernel_path, kernel=True)
    client = read_image(client_path)
    report = json.loads(report_path.read_text(encoding='utf-8'))
    client_header, pages, apc, thunk, entry = compact_client(report, client, producer, kernel)
    counts = len(producer.data) // PAGE, len(kernel.data) // PAGE, 1 + len(pages)
    total = 1 + sum(counts)
    require(total <= MAX_BUNDLE_PAGES,
            f'firmware payload needs {total} pages (limit {MAX_BUNDLE_PAGES})')
    header = bytearray(PAGE)
    pack_into('<4sIIIQQQ', header, 0, b'RCS1', *counts, apc, thunk, entry)
    with output.open('wb') as stream:
        stream.write(header)
        stream.write(producer.data)
        stream.write(kernel.data)
        stream.write(client_header)
        for _, _, data in pages:
            stream.write(data)
    print(f'{output}: {total} pages (producer {counts[0]}, kernel {counts[1]}, client {counts[2]})')


def main():
    args = [Path(arg) for arg in sys.argv[1:]]
    if len(args) != 3 or not all(path.is_absolute() for path in args):
        raise SystemExit('usage: bundle.py ABS_CACHE ABS_HOSTED_REGISTRATION ABS_OUTPUT_FILE')
    try:
        bundle(*(path.resolve() for path in args))
    except (OSError, ValueError, KeyError, TypeError, IndexError) as error:
        raise SystemExit(f'bundle.py: {error}') from None


if __name__ == '__main__':
    main()

"""Build-time PE32+ loader with a private DLL set for each native image."""

from dataclasses import dataclass
import re
from struct import pack, pack_into, unpack_from

PAGE = 0x1000
LIMIT = 0x10000
BASE = 0x8000000000
DLL = 0x10000
BRIDGE = 0x20000
_STARTUP = BRIDGE + PAGE
# Leave the exchange and NT environment windows clear; the NT arena starts at 1 MiB.
_EXTRA_DLL = 0x60000
_EXTRA_END = 0x100000
# The compact RBP2 decoder admits additional image pages from 14 MiB on.
# Each private D3D DLL owns one fixed slot. The exclusive size limit applies to
# both its file and its mapped image; every other PE keeps LIMIT.
D3D_LIMIT = 0x80000
_D3D = 0xe00000  # d3d9.dll or d3d11.dll, never both
_DXGI = _D3D + D3D_LIMIT
_KERNEL32 = _DXGI + D3D_LIMIT
IMPORTS = frozenset((
    'NtCreateEvent', 'NtOpenEvent', 'NtSetEvent', 'NtResetEvent', 'NtClearEvent',
    'NtDuplicateObject', 'NtQueryObject', 'NtCreateMutant', 'NtReleaseMutant',
    'NtCreateSemaphore', 'NtReleaseSemaphore', 'NtWaitForSingleObject',
    'NtWaitForMultipleObjects', 'NtDelayExecution', 'NtCreateSection',
    'NtMapViewOfSection', 'NtUnmapViewOfSection', 'NtClose',
    'NtAllocateVirtualMemory', 'NtFreeVirtualMemory', 'NtProtectVirtualMemory',
    'NtQueryInformationProcess', 'NtTerminateProcess',
    'RtlInitUnicodeString', 'RtlCompareUnicodeString', 'RtlZeroMemory',
    'RtlInitializeBitMap', 'RtlClearAllBits', 'RtlSetAllBits',
    'RtlClearBits', 'RtlSetBits', 'RtlFindSetBits',
    'RtlUpcaseUnicodeChar',
))
_USER32 = frozenset((
    'BeginPaint', 'CreateWindowExW', 'DefWindowProcW', 'DestroyWindow',
    'DispatchMessageW', 'EndPaint', 'FillRect', 'GetMessageW',
    'InvalidateRect', 'PostQuitMessage', 'RegisterClassW',
))

_D3D_CLIENT = _USER32 - {'FillRect'}
_D3D_PRESENT = frozenset(('IsWindow', 'RbtSubmitGpu'))
# USER32 names imported by the pinned Direct3D 9 SDK sample, and those among
# them that only its profile exports.
_SAMPLE_EXTRA = frozenset((
    'PeekMessageW', 'RegisterClassExW', 'ShowWindow', 'TranslateMessage',
    'UnregisterClassW', 'UpdateWindow',
))
_SAMPLE_CLIENT = _SAMPLE_EXTRA | {
    'CreateWindowExW', 'DefWindowProcW', 'DispatchMessageW', 'PostQuitMessage',
}


@dataclass(frozen=True)
class _Runtime:
    offset: int
    exports: frozenset          # Importable by the EXE.
    imports: dict               # Exactly what the runtime itself imports.
    private: frozenset = frozenset()  # Exported, but only for another runtime.
    limit: int = D3D_LIMIT


_RUNTIMES = {
    'd3d9.dll': _Runtime(_D3D, frozenset(('Direct3DCreate9',)), {'user32.dll': _D3D_PRESENT}),
    'd3d11.dll': _Runtime(_D3D, frozenset(('D3D11CreateDevice', 'D3D11CreateDeviceAndSwapChain')),
                          {'user32.dll': _D3D_PRESENT},
                          private=frozenset(('RbtD3D11CreateSwapChain', 'RbtD3D11CreateSwapChainHwnd',
                                             'RbtD3D11RegisterDxgi'))),
    'dxgi.dll': _Runtime(_DXGI, frozenset(('CreateDXGIFactory', 'CreateDXGIFactory1', 'CreateDXGIFactory2')),
                         {'d3d11.dll': frozenset(('RbtD3D11CreateSwapChain', 'RbtD3D11CreateSwapChainHwnd',
                                                  'RbtD3D11RegisterDxgi'))}),
    'kernel32.dll': _Runtime(_KERNEL32, frozenset(('GetModuleHandleW',)), {}, limit=LIMIT),
}
_NATIVE, _WINDOWS_GUI = 1, 2
_EXPORT, _IMPORT, _RELOC, _TLS, _IAT = 0, 1, 5, 9, 12


@dataclass(frozen=True)
class _Section:
    rva: int
    size: int
    raw: int
    initialized: int
    kind: str

    @property
    def end(self):
        return _align(self.rva + self.size, PAGE)


def _align(n, alignment):
    return (n + alignment - 1) & -alignment


def _available(ranges, rva, size):
    return all(rva + size <= lo or hi <= rva for lo, hi in ranges)


def _claim(ranges, rva, size):
    if not _available(ranges, rva, size):
        raise ValueError('overlapping PE metadata')
    ranges.append((rva, rva + size))


def _dll_name(name):
    if not re.fullmatch(r'[a-zA-Z0-9_][a-zA-Z0-9_.-]{0,122}\.[dD][lL][lL]', name):
        raise ValueError(f'invalid PE import DLL name: {name!r}')
    return name.lower()


class _Image:
    def __init__(self, data: bytes, *, dll: bool, expected_subsystem: int, allow_attach=False, limit=LIMIT):
        self.data = data
        self.limit = limit
        if not 64 <= len(data) < limit or data[:2] != b'MZ':
            raise ValueError('invalid PE file size or DOS header')
        pe, = unpack_from('<I', data, 0x3c)
        if not 64 <= pe <= len(data) - 24 or not data.startswith(b'PE\0\0', pe):
            raise ValueError('invalid PE signature')
        machine, count, _, symbols, nsymbols, opt_size, flags = unpack_from('<HHIIIHH', data, pe + 4)
        expected = 0x22 | (0x2000 if dll else 0)  # Executable image, large address aware.
        if (machine != 0x8664 or not 1 <= count < LIMIT // PAGE or symbols or nsymbols
                or flags & ~1 != expected):
            raise ValueError('unsupported PE machine, role or COFF header')
        opt = pe + 24
        table = opt + opt_size
        if opt_size != 112 + 16 * 8 or table + count * 40 > len(data):
            raise ValueError('invalid PE optional or section headers')
        magic, = unpack_from('<H', data, opt)
        self.entry, _, self.preferred, section_align, file_align = unpack_from('<IIQII', data, opt + 16)
        image_size, headers = unpack_from('<II', data, opt + 56)
        subsystem, dll_flags = unpack_from('<HH', data, opt + 68)
        ndirs, = unpack_from('<I', data, opt + 108)
        if (magic != 0x20b or subsystem != expected_subsystem or ndirs != 16
                or not dll_flags & 0x100 or dll_flags & ~0x8160 or (not dll and not self.entry)):
            kind = 'native' if expected_subsystem == _NATIVE else 'Windows GUI'
            raise ValueError(f'expected {kind} PE32+ with NX and an EXE entry point')
        if dll and self.entry and not allow_attach:
            raise ValueError('expected no DLL entry point for the fixed runtime DLL')
        if (section_align != PAGE or not 512 <= file_align <= PAGE or file_align & (file_align - 1)
                or not PAGE < image_size < limit or image_size % PAGE
                or not table + count * 40 <= headers <= len(data) or headers % file_align
                or not LIMIT <= self.preferred <= (1 << 47) - image_size or self.preferred % LIMIT):
            raise ValueError('invalid PE image, base or header bounds')

        self.sections = []
        raw_ranges = []
        for offset in range(table, table + count * 40, 40):
            size, rva, raw_size, raw, relocs, lines, nrelocs, nlines, attrs = unpack_from(
                '<IIIIIIHHI', data, offset + 8)
            rights = attrs & 0xe0000000
            if (rights not in (0x60000000, 0x40000000, 0xc0000000) or attrs & ~0xe20000e0
                    or (attrs & 0x02000000 and rights != 0x40000000)
                    or relocs or lines or nrelocs or nlines):
                raise ValueError('unsupported PE section flags or metadata')
            kind = 'Code' if rights == 0x60000000 else 'PrivateData' if rights == 0xc0000000 else 'Constant'
            section = _Section(rva, size, raw, min(size, raw_size), kind)
            if (not size or rva < _align(headers, PAGE) or rva % PAGE or section.end > image_size
                    or any(rva < s.end and s.rva < section.end for s in self.sections)):
                raise ValueError('invalid or overlapping PE section RVA range')
            if raw_size:
                if (raw < headers or raw % file_align or raw_size % file_align
                        or raw + raw_size > len(data) or raw_size > _align(size, file_align)
                        or not _available(raw_ranges, raw, raw_size)):
                    raise ValueError('invalid or overlapping PE section file range')
                raw_ranges.append((raw, raw + raw_size))
            elif raw:
                raise ValueError('invalid file offset for a zero-fill PE section')
            self.sections.append(section)
        if image_size != max(s.end for s in self.sections):
            raise ValueError('incorrect PE image extent')

        self.dirs = {}
        self.metadata = []
        for index in range(ndirs):
            rva, size = unpack_from('<II', data, opt + 112 + index * 8)
            if rva == size == 0:
                continue
            if index == _TLS:
                raise ValueError('unsupported PE TLS directory')
            if not rva or not size or index not in (_EXPORT, _IMPORT, _RELOC, _IAT):
                raise ValueError('missing or unsupported PE data directory')
            self._metadata(rva, size)
            self.dirs[index] = (rva, size)
        if (_EXPORT in self.dirs) != dll or (_IMPORT in self.dirs) != (_IAT in self.dirs):
            raise ValueError('missing or unsupported PE data directory')
        if flags & 1 and _RELOC in self.dirs:
            raise ValueError('PE relocations marked stripped but present')
        if self.entry:
            self._code(self.entry)

    def _section(self, rva, size, *, initialized):
        for s in self.sections:
            limit = s.initialized if initialized else s.size
            if s.rva <= rva and rva + size <= s.rva + limit:
                return s
        raise ValueError('PE RVA range is not backed by the required section data')

    def file_offset(self, rva, size):
        s = self._section(rva, size, initialized=True)
        return s.raw + rva - s.rva

    def _metadata(self, rva, size):
        s = self._section(rva, size, initialized=True)
        if s.kind == 'Code':
            raise ValueError('PE metadata is in executable code')
        _claim(self.metadata, rva, size)
        return s.raw + rva - s.rva

    def _code(self, rva):
        if self._section(rva, 1, initialized=True).kind != 'Code':
            raise ValueError('PE entry or export is not executable code')

    def _name(self, start, end):
        stop = self.data.find(b'\0', start, min(end, start + 128))
        if stop <= start:
            raise ValueError('empty or unterminated PE name')
        try:
            return self.data[start:stop].decode('ascii'), stop - start + 1
        except UnicodeDecodeError:
            raise ValueError('non-ASCII PE name') from None

    def exports(self, target, library, symbols=None):
        rva, size = self.dirs[_EXPORT]
        if size < 40:
            raise ValueError('truncated PE export directory')
        start = self.file_offset(rva, size)
        flags, _, _, _, dll, base, nf, nn, funcs, names, ords = unpack_from('<IIHHIIIIIII', self.data, start)
        if flags or not 0 < nn <= nf or (symbols is not None and (base != 1 or nf != nn or nn != len(symbols))):
            raise ValueError('unexpected PE export table shape')
        ranges = [(rva, rva + 40)]

        def table(address, length):
            if not rva <= address or address + length > rva + size:
                raise ValueError('PE export metadata outside its directory')
            _claim(ranges, address, length)
            return start + address - rva

        def name(address):
            if not rva + 40 <= address < rva + size:
                raise ValueError('PE export name outside its directory payload')
            value, length = self._name(start + address - rva, start + size)
            _claim(ranges, address, length)
            return value

        funcs = table(funcs, 4 * nf)
        names = table(names, 4 * nn)
        ords = table(ords, 2 * nn)
        if name(dll).lower() != library:
            raise ValueError('unexpected PE export DLL')
        result = {}
        ordinals = set()
        for i in range(nn):
            named, = unpack_from('<I', self.data, names + 4 * i)
            ordinal, = unpack_from('<H', self.data, ords + 2 * i)
            symbol = name(named)
            if ordinal >= nf or symbol in result or (symbols is not None and
                                                     (ordinal in ordinals or symbol not in symbols)):
                raise ValueError('unexpected or duplicate PE export name or ordinal')
            if symbols is not None:
                ordinals.add(ordinal)
            code, = unpack_from('<I', self.data, funcs + 4 * ordinal)
            if rva <= code < rva + size:
                raise ValueError('unsupported forwarded PE export')
            self._code(code)
            result[symbol] = target + code
        return result

    def imports(self):
        if _IMPORT not in self.dirs:
            return {}
        rva, size = self.dirs[_IMPORT]
        if size < 40 or size % 20:
            raise ValueError('invalid PE import descriptor extent')
        start = self.file_offset(rva, size)
        descriptors = []
        for pos in range(start, start + size - 20, 20):
            lookup, stamp, chain, name, slots = unpack_from('<IIIII', self.data, pos)
            if stamp or chain or not name or lookup % 8 or not slots or slots % 8:
                raise ValueError('unsupported PE import descriptor')
            descriptors.append((slots, lookup, name))
        if any(self.data[start + size - 20:start + size]):
            raise ValueError('unterminated PE import descriptor table')

        # Each IAT subtable ends just before the next one. Check them against
        # the independent directory extent before parsing any thunk.
        descriptors.sort()
        iat, length = self.dirs[_IAT]
        if descriptors[0][0] != iat or length % 8:
            raise ValueError('invalid PE import descriptor or IAT extent')
        result = {}
        names = {}

        def import_name(rva, hint):
            key = (rva, hint)
            if key not in names:
                names[key] = self._import_name(rva, hint)
            return names[key]

        for i, (slots, lookup, name) in enumerate(descriptors):
            end = descriptors[i + 1][0] if i + 1 < len(descriptors) else iat + length
            if not slots + 16 <= end <= iat + length:
                raise ValueError('invalid PE import descriptor or IAT extent')
            length_iat = end - slots
            array = self.file_offset(slots, length_iat)
            lookup = self._metadata(lookup, length_iat) if lookup else array
            library = _dll_name(import_name(name, 0))
            if library in result:
                raise ValueError(f'duplicate PE import DLL: {library}')
            imports = {}
            for offset in range(0, length_iat, 8):
                named, = unpack_from('<Q', self.data, lookup + offset)
                if lookup != array and named != unpack_from('<Q', self.data, array + offset)[0]:
                    raise ValueError('PE IAT is not an unbound copy of the lookup table')
                if offset == length_iat - 8:
                    if named:
                        raise ValueError('unterminated PE import table (invalid IAT extent)')
                    break
                if not 0 < named < self.limit:
                    raise ValueError('unsupported ordinal or invalid PE import')
                symbol = import_name(named, 2)  # Skip the hint.
                if symbol in imports:
                    raise ValueError(f'duplicate PE import name: {library}!{symbol}')
                imports[symbol] = slots + offset
            result[library] = imports
        return result

    def _import_name(self, rva, hint):
        s = self._section(rva, hint + 1, initialized=True)
        offset = s.raw + rva - s.rva
        name, size = self._name(offset + hint, s.raw + s.initialized)
        self._metadata(rva, hint + size)
        return name

    def relocate(self, target):
        if _RELOC not in self.dirs:
            if target != self.preferred:
                raise ValueError('PE preferred base differs and relocation directory is absent')
            return []
        rva, size = self.dirs[_RELOC]
        pos = self.file_offset(rva, size)
        end = pos + size
        patches = []
        previous = -PAGE
        while pos < end:
            if end - pos < 8:
                raise ValueError('truncated PE relocation block')
            page, block = unpack_from('<II', self.data, pos)
            if (page % PAGE or not previous < page < self.limit or block < 12 or block % 4
                    or block > end - pos):
                raise ValueError('invalid PE relocation block')
            previous = page
            count = len(patches)
            for at in range(pos + 8, pos + block, 2):
                item, = unpack_from('<H', self.data, at)
                kind, offset = item >> 12, item & (PAGE - 1)
                if kind == 0:  # IMAGE_REL_BASED_ABSOLUTE padding.
                    continue
                slot = page + offset
                if kind != 10 or offset > PAGE - 8 or not _available(self.metadata, slot, 8):
                    raise ValueError('unsupported PE relocation type or target span')
                old, = unpack_from('<Q', self.data, self.file_offset(slot, 8))
                relative = old - self.preferred
                self._section(relative, 1, initialized=False)  # Only local mapped addresses.
                patches.append((slot, target + relative))
            if len(patches) == count:
                raise ValueError('PE relocation block has no DIR64 entries')
            pos += block
        patches.sort()
        end = 0
        for slot, _ in patches:
            if slot < end:
                raise ValueError('overlapping PE relocation targets')
            end = slot + 8
        return patches if target != self.preferred else []

    def pages(self, offset, patches):
        edits = {}
        for rva, value in patches:
            edits.setdefault(rva & -PAGE, []).append((rva % PAGE, value))
        source = memoryview(self.data)
        for s in self.sections:
            for rva in range(s.rva, s.end, PAGE):
                within = rva - s.rva
                length = min(PAGE, s.initialized - within)
                start = s.raw + within
                page = source[start:start + length] if length > 0 else b''
                if rva in edits:
                    page = bytearray(page)
                    for at, value in edits[rva]:
                        pack_into('<Q', page, at, value)
                yield offset + rva, s.kind, page


def _bind(imports, exports):
    patches = []
    for library, symbols in imports.items():
        targets = exports[library]
        for symbol, slot in symbols.items():
            if symbol not in targets:
                raise ValueError(f'unknown PE import name: {library}!{symbol}')
            patches.append((slot, targets[symbol]))
    return patches


def _initialization_order(roots, modules):
    # Tarjan emits dependency components before their importers. No total
    # dependency order exists within a cycle, so attach there by DLL name.
    indices, low, stack, active, order = {}, {}, [], set(), []

    def visit(name):
        index = indices[name] = low[name] = len(indices)
        stack.append(name)
        active.add(name)
        for dependency in sorted(modules[name][1]):
            if dependency not in indices:
                visit(dependency)
                low[name] = min(low[name], low[dependency])
            elif dependency in active:
                low[name] = min(low[name], indices[dependency])
        if low[name] == index:
            component = []
            while True:
                member = stack.pop()
                active.remove(member)
                component.append(member)
                if member == name:
                    break
            order.extend(sorted(component))

    for name in sorted(roots):
        if name not in indices:
            visit(name)
    return order


def _startup(entry, initializers):
    # Called by the existing bridge with the EXE's argument in ECX. Leave
    # 32 bytes of Win64 shadow space; save the argument just above them.
    code = bytearray(b'\x48\x83\xec\x28\x89\x4c\x24\x20')
    failed = []

    def relative(opcode, target):
        code.extend(opcode)
        code.extend(pack('<i', target - (_STARTUP + len(code) + 4)))

    for module, attach in initializers:
        relative(b'\x48\x8d\x0d', module)         # RCX = DLL image base
        code.extend(b'\xba\x01\x00\x00\x00')      # EDX = DLL_PROCESS_ATTACH
        code.extend(b'\x45\x31\xc0')              # R8 = NULL (no loader context)
        relative(b'\xe8', attach)
        code.extend(b'\x85\xc0\x0f\x84')          # If DllMain returns FALSE, abort.
        failed.append(len(code))
        code.extend(b'\0' * 4)

    code.extend(b'\x8b\x4c\x24\x20\x48\x83\xc4\x28')  # Restore argument and stack.
    relative(b'\xe9', entry)
    for at in failed:
        pack_into('<i', code, at, len(code) - at - 4)
    code.extend(b'\xb8\x42\x01\x00\xc0\x48\x83\xc4\x28\xc3')  # STATUS_DLL_INIT_FAILED
    return code


def _bridge_page(bridge):
    if not 64 < len(bridge) <= PAGE:
        raise ValueError('invalid Win64 bridge size')
    return BRIDGE, 'Code', bridge


def load(exe: bytes, dll: bytes, bridge: bytes, *, dependencies=()):
    """Map the native EXE and its reachable, explicitly supplied DLLs.

    dependencies supplies (DLL basename, PE bytes) pairs private to this load.
    The returned relative entry runs any DLL process attaches before the EXE.
    """
    pages = [_bridge_page(bridge)]
    grants = {'ntdll.dll': dll}
    for name, data in dependencies:
        name = _dll_name(name)
        if name in grants:
            raise ValueError(f'duplicate PE DLL input: {name}')
        if len(grants) > (_EXTRA_END - _EXTRA_DLL) // LIMIT:
            raise ValueError('too many private PE DLL inputs')
        grants[name] = data

    client = _Image(exe, dll=False, expected_subsystem=_NATIVE)
    roots = client.imports()
    modules = {}

    def discover(importer, imports):
        for name in sorted(imports):
            if name in modules:
                continue
            if name not in grants:
                raise ValueError(f'{importer}: unknown PE import DLL: {name} (not explicitly supplied)')
            try:
                image = _Image(grants[name], dll=True, expected_subsystem=_NATIVE, allow_attach=name != 'ntdll.dll')
                imports_of_dll = image.imports()
            except ValueError as error:
                raise ValueError(f'{name}: {error}') from None
            # Publish the parsed module before following any edge back to it.
            modules[name] = image, imports_of_dll
            discover(name, imports_of_dll)

    discover('EXE', roots)
    offsets = {name: _EXTRA_DLL + i * LIMIT for i, name in enumerate(sorted(modules.keys() - {'ntdll.dll'}))}
    if 'ntdll.dll' in modules:
        offsets['ntdll.dll'] = DLL

    # All modules now have stable addresses, even when their imports form a
    # cycle. Build the complete export index before writing a single IAT.
    exports = {}
    for name, (image, _) in modules.items():
        try:
            exports[name] = image.exports(BASE + offsets[name], name, IMPORTS if name == 'ntdll.dll' else None)
        except ValueError as error:
            raise ValueError(f'{name}: {error}') from None

    pages.extend(client.pages(0, _bind(roots, exports) + client.relocate(BASE)))
    for name, (image, imports) in modules.items():
        offset = offsets[name]
        try:
            pages.extend(image.pages(offset, _bind(imports, exports) + image.relocate(BASE + offset)))
        except ValueError as error:
            raise ValueError(f'{name}: {error}') from None

    initializers = [(offsets[name], offsets[name] + modules[name][0].entry)
                    for name in _initialization_order(roots, modules) if modules[name][0].entry]
    entry = client.entry
    if initializers:
        pages.append((_STARTUP, 'Code', _startup(entry, initializers)))
        entry = _STARTUP
    pages.sort()
    return entry, pages


def _win_pages(image, offset, allowed, exports, *, exact=True):
    imports = image.imports()
    if not imports.keys() <= allowed.keys() or (exact and len(imports) != len(allowed)):
        raise ValueError('unknown PE import DLL')
    if any(not symbols.keys() <= allowed[name] or (exact and len(symbols) != len(allowed[name]))
           for name, symbols in imports.items()):
        raise ValueError('unexpected PE import name set')
    patches = _bind(imports, exports) + image.relocate(BASE + offset)
    return image.pages(offset, patches)


def load_win(exe: bytes, dll: bytes, bridge: bytes, *, d3d9=None, d3d11=None, dxgi=None, kernel32=None):
    """Bind the compact GUI client, optionally granting one private D3D runtime.

    The runtime is either d3d9, or d3d11 with an optional dxgi. A D3D client may
    import any subset of its grants, but never an entry private to the runtimes.
    Adding kernel32 to d3d9 selects the pinned SDK sample, whose imports are exact.
    """
    if d3d9 is not None and d3d11 is not None:
        raise ValueError('D3D9 and D3D11 runtimes are mutually exclusive')
    if dxgi is not None and d3d11 is None:
        raise ValueError('a DXGI runtime requires D3D11')
    if kernel32 is not None and d3d9 is None:
        raise ValueError('the KERNEL32 projection requires D3D9')
    supplied = {'d3d9.dll': d3d9, 'd3d11.dll': d3d11, 'dxgi.dll': dxgi, 'kernel32.dll': kernel32}
    runtimes = {name: _Image(data, dll=True, expected_subsystem=_WINDOWS_GUI, limit=_RUNTIMES[name].limit)
                for name, data in supplied.items() if data is not None}
    if kernel32 is not None:
        user_client, user_names = _SAMPLE_CLIENT, _D3D_CLIENT | _D3D_PRESENT | _SAMPLE_EXTRA
    elif runtimes:
        user_client, user_names = _D3D_CLIENT, _D3D_CLIENT | _D3D_PRESENT
    else:
        user_client = user_names = _USER32

    pages = [_bridge_page(bridge)]
    client = _Image(exe, dll=False, expected_subsystem=_WINDOWS_GUI)
    user = _Image(dll, dll=True, expected_subsystem=_WINDOWS_GUI)
    exports = {'user32.dll': user.exports(BASE + DLL, 'user32.dll', user_names)}
    allowed = {'user32.dll': user_client}
    for name, image in runtimes.items():
        runtime = _RUNTIMES[name]
        exports[name] = image.exports(BASE + runtime.offset, name, runtime.exports | runtime.private)
        allowed[name] = runtime.exports

    pages.extend(_win_pages(user, DLL, {}, exports))
    for name, image in runtimes.items():
        runtime = _RUNTIMES[name]
        pages.extend(_win_pages(image, runtime.offset, runtime.imports, exports))
    pages.extend(_win_pages(client, 0, allowed, exports, exact=not runtimes or kernel32 is not None))
    pages.sort()
    return client.entry, pages

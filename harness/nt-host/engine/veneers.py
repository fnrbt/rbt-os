"""Bind the stock AMD64 media DLLs' service stubs to the local NT dispatcher."""

import re
import struct


_GUI_EXPORTS = {
    'winsrv.dll': 'win32ss/user/winsrv/winsrv.def',
    'user32.dll': 'win32ss/user/user32/user32.def',
    'imm32.dll': 'win32ss/user/imm32/imm32.def',
    'gdi32.dll': 'win32ss/gdi/gdi32/gdi32.def',
}
_NT6_EXPORTS = 'dll/ntdll/nt_0600/ntdll_vista.def'
# STUBCODE_U from sdk/include/asm/syscalls.inc: mov eax, id; mov r10, rcx;
# syscall; ret. The pinned assembler emits densely packed 11-byte functions.
_STUB = re.compile(rb'\xb8(....)\x49\x89\xca\x0f\x05\xc3', re.DOTALL)
_STUB_SIZE = 11
_SERVICE = re.compile(rb'^\s*SVC_\((\w+),\s*\d+\)', re.MULTILINE)
_COFF_SYMBOL = struct.Struct('<8sIhHBB')
_EXPORT = re.compile(rb'^[ \t]+(\w+)(?:=([\w.]+))?[ \t]+@(\d+)([^\r\n]*)', re.MULTILINE)


def _services(cache, name):
    source = cache / 'src'
    if name == 'ntdll_vista.dll':
        table = (source / 'ntoskrnl/include/sysfuncs.h').read_bytes()
        # ntdll_nt6.S advances SyscallId once per NT5 entry, then emits NT6.
        nt5, nt6 = table.split(b'#ifndef SYSFUNCS_NT5_ONLY\n')
        return len(_SERVICE.findall(nt5)), _SERVICE.findall(nt6), _NT6_EXPORTS
    table = (source / 'win32ss/w32ksvc64.h').read_bytes()
    # win32ss/sys-stubs.S starts at shadow table selector 0x1000.
    return 0x1000, _SERVICE.findall(table), _GUI_EXPORTS[name]


def _validate_coff(pe, name, expected):
    # --strip-debug preserves these symbols. Check both the Nt procedure and
    # the Zw label, including services that have no public PE export.
    header = pe.FILE_HEADER
    if not header.NumberOfSymbols:
        return
    data = pe.__data__  # COFF symbols live at file offsets outside the mapped image.
    at = header.PointerToSymbolTable
    strings = at + header.NumberOfSymbols * _COFF_SYMBOL.size
    if not at or strings + 4 > len(data):
        raise ValueError(f'{name}: truncated COFF symbol table')
    strings_end = strings + struct.unpack_from('<I', data, strings)[0]
    if not strings + 4 <= strings_end <= len(data):
        raise ValueError(f'{name}: invalid COFF string table')

    seen = set()
    while at < strings:
        symbol, value, section, _, storage, aux = _COFF_SYMBOL.unpack_from(data, at)
        at += (1 + aux) * _COFF_SYMBOL.size
        if storage != 2 or not 0 < section <= len(pe.sections):
            continue
        if symbol.startswith(b'\0\0\0\0'):
            start = strings + int.from_bytes(symbol[4:], 'little')
            end = data.find(b'\0', start, strings_end)
            if start < strings + 4 or end < 0:
                raise ValueError(f'{name}: invalid COFF symbol name')
            symbol = bytes(data[start:end])
        else:
            symbol = symbol.rstrip(b'\0')
        if symbol in expected:
            rva = pe.sections[section - 1].VirtualAddress + value
            if symbol in seen or rva != expected[symbol]:
                raise ValueError(f'{name}: service number mismatch for COFF symbol {symbol!r}')
            seen.add(symbol)
    if at != strings or seen != expected.keys():
        raise ValueError(f'{name}: incomplete COFF service inventory')


def _validate_exports(cache, name, pe, definition, services):
    # The generated .def gives the pinned build's selected public aliases;
    # e.g. USER32 BeginPaint exports the NtUserBeginPaint stub directly.
    expected = {}
    for match in _EXPORT.finditer((cache / 'out' / definition).read_bytes()):
        public, target, ordinal, flags = match.groups()
        rva = services.get(target or public)
        if rva is not None:
            expected[None if b'NONAME' in flags.split() else public, int(ordinal)] = rva
    if not hasattr(pe, 'DIRECTORY_ENTRY_EXPORT'):
        pe.parse_data_directories(directories=[0])
    exports = getattr(pe, 'DIRECTORY_ENTRY_EXPORT', None)
    stubs = set(services.values())
    actual = {(entry.name, entry.ordinal): entry.address
              for entry in getattr(exports, 'symbols', ())
              if not entry.forwarder and entry.address in stubs}
    if actual != expected:
        raise ValueError(f'{name}: PE exports do not match the pinned service aliases')


def bind_services(cache, name, pe, image, base, gui_entry):
    """Rewrite only the mapped service veneers; leave the on-disk PE unchanged."""
    name = name.lower()
    entries = [(match.start(), int.from_bytes(match[1], 'little'))
               for section in pe.sections if section.Characteristics & 0x20000000
               for match in _STUB.finditer(image, section.VirtualAddress,
                                           section.VirtualAddress + section.SizeOfRawData)]
    if name not in _GUI_EXPORTS and name != 'ntdll_vista.dll':
        if entries:
            raise ValueError(f'{name}: unexpected AMD64 service veneers')
        return

    start, names, definition = _services(cache, name)
    if not entries or len(entries) != len(names):
        raise ValueError(f'{name}: incomplete AMD64 service veneer inventory')
    first = entries[0][0]
    for index, (rva, service) in enumerate(entries):
        if rva != first + index * _STUB_SIZE or service != start + index:
            raise ValueError(f'{name}: invalid service sequence at RVA {rva:#x}')
    symbols = {prefix + symbol: rva for symbol, (rva, _) in zip(names, entries)
               for prefix in (b'Nt', b'Zw')}
    _validate_coff(pe, name, symbols)
    _validate_exports(cache, name, pe, definition, symbols)

    # Keep mov eax, service and the caller's Win64 stack frame intact. The
    # local KiSystemCallEntry64 supplies r10 and the synthetic return frame.
    # In a desktop split gui_entry is the shared trampoline page instead, which
    # jumps there in a trusted root and issues the syscall in an isolated one.
    displacement = gui_entry - (base + first + 10)
    last = displacement - (entries[-1][0] - first)
    if displacement >= 1 << 31 or last < -(1 << 31):
        raise ValueError(f'{name}: service entry is out of rel32 range')
    for rva, _ in entries:
        struct.pack_into('<BiB', image, rva + 5, 0xe9, displacement - (rva - first), 0xcc)

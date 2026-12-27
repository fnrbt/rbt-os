"""Symbolicate a Logs crash export using its original osimg EFI and map."""

import argparse
import hashlib
from pathlib import Path
import re
import struct


def build_id(efi, symbols):
    # osimg stamps SHA256(PE with empty stub ID + zero checksum || SHA256(map))
    # before firmware applies relocations. Check the entire digest, not merely
    # the 128 bits (two little-endian words) displayed in the panic report.
    if len(efi) < 220 or efi[:2] != b'MZ' or efi[128:132] != b'PE\0\0':
        raise ValueError('not an osimg PE image')
    stamp = efi[64:96]
    digest = hashlib.sha256()
    view = memoryview(efi)
    digest.update(view[:64])
    digest.update(bytes(32))
    digest.update(view[96:216])
    digest.update(bytes(4))
    digest.update(view[220:])
    digest.update(hashlib.sha256(symbols).digest())
    if digest.digest() != stamp:
        raise ValueError('image.map and EFI do not match or image lacks a build ID')
    return '%016x%016x' % struct.unpack_from('<QQ', stamp)


def frames(report, expected):
    # The report may carry LogReader's timestamp, severity and source prefix.
    # Ignore ordinary log text even if it happens to mention a register.
    snapshot = report.partition('--- log tail ---')[0]
    headers = re.findall(r'\bRBT-CRASH build=([0-9a-f]{32}) base=([0-9a-f]{16})\b', snapshot)
    if len(headers) != 1:
        raise ValueError('expected exactly one RBT-CRASH header')
    actual, base = headers[0]
    if actual != expected:
        raise ValueError(f'wrong EFI: crash build={actual}, supplied build={expected}')
    pcs = re.findall(r'\b(RIP|return)=([0-9a-f]{16})\b', snapshot)
    if not pcs or pcs[0][0] != 'RIP' or any(kind != 'return' for kind, _ in pcs[1:]):
        raise ValueError('missing or ambiguous faulting RIP')
    software = re.search(r'\bvector=00000000000000ff\b', snapshot) is not None
    return int(base, 16), [int(pc, 16) for _, pc in pcs], software


def resolve(symbols, base, pcs, software):
    # Use the faulting PC verbatim. Return PCs (including software panic's
    # hook RIP) identify the instruction *after* a call, potentially the next
    # function. Don't guess through gaps or dynamically installed stubs.
    rvas = [pc - base - (software or i != 0) for i, pc in enumerate(pcs)]
    names = ['<unknown>'] * len(pcs)
    for line in symbols.decode('utf-8-sig').splitlines():
        if not line or line.startswith('#'):
            continue
        rva, size, section, module, name = line.split(maxsplit=4)
        if section != '.text':
            continue
        start = int(rva, 16)
        end = start + int(size, 16)
        for i, address in enumerate(rvas):
            if start <= address < end:
                names[i] = f'{module}!{name}+0x{address - start:x}'
    return names


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('crash', type=Path, help='exported crash.txt')
    parser.add_argument('efi', type=Path, help='original BOOTX64.EFI')
    parser.add_argument('map', type=Path, nargs='?', help='default: image.map beside the EFI')
    args = parser.parse_args()
    try:
        symbols = (args.map or args.efi.with_name('image.map')).read_bytes()
        expected = build_id(args.efi.read_bytes(), symbols)
        base, pcs, software = frames(args.crash.read_text(errors='replace'), expected)
        names = resolve(symbols, base, pcs, software)
    except (OSError, ValueError) as exc:
        parser.error(str(exc))
    print(f'build={expected} base=0x{base:016x}')
    for i, (pc, name) in enumerate(zip(pcs, names)):
        print(f'#{i:<2} 0x{pc:016x} {name}')


if __name__ == '__main__':
    main()

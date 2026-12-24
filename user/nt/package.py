"""Emit the bounded NT process image as an RBP2 binary page bundle."""

from argparse import ArgumentParser, ArgumentTypeError
from pathlib import Path
import struct

from pe import LIMIT, PAGE, load

_RBP2_MAGIC = 0x32504252
_MODE = {'Constant': 1, 'Code': 2, 'PrivateData': 3}


def _read(path, limit):
    with path.open('rb') as file:
        return file.read(limit)


def encode_rbp2(entry, pages):
    """Encode (entry, pages) into the RBP2 format read by os/usermode.fs ntDecodePages."""
    if len(pages) > (PAGE - 8) // 2:
        raise ValueError(f'too many pages for RBP2 header: {len(pages)}')
    header = bytearray(PAGE)
    struct.pack_into('<II', header, 0, _RBP2_MAGIC, entry)
    frames = bytearray()
    for i, (rva, kind, data) in enumerate(sorted(pages, key=lambda p: p[0])):
        if rva % PAGE != 0:
            raise ValueError(f'unaligned page RVA: {rva:#x}')
        mode = _MODE[kind]
        tag = ((rva // PAGE) << 2) | mode
        if tag > 0xFFFF:
            raise ValueError(f'RVA out of RBP2 tag range: {rva:#x}')
        struct.pack_into('<H', header, 8 + i * 2, tag)
        page_bytes = bytearray(data)
        if len(page_bytes) > PAGE:
            raise ValueError(f'page data exceeds {PAGE} bytes at {rva:#x}')
        frames += page_bytes.ljust(PAGE, b'\0')
    return bytes(header) + bytes(frames)


def main(exe, dll, bridge, output, dependencies=()):
    entry, pages = load(_read(exe, LIMIT), _read(dll, LIMIT), _read(bridge, PAGE + 1),
                        dependencies=((name, _read(path, LIMIT)) for name, path in dependencies))
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_bytes(encode_rbp2(entry, pages))


def _dependency(argument):
    name, sep, path = argument.partition('=')
    if not sep or not name or not path:
        raise ArgumentTypeError('expected DLL_NAME=PATH')
    return name, Path(path)


if __name__ == '__main__':
    parser = ArgumentParser(description=__doc__)
    parser.add_argument('exe', type=Path)
    parser.add_argument('ntdll', type=Path)
    parser.add_argument('bridge', type=Path)
    parser.add_argument('output', type=Path, help='output RBP2 binary path (e.g. .cache/nt-images/nt-client.rbp2)')
    parser.add_argument('--dll', type=_dependency, action='append', default=[], metavar='DLL_NAME=PATH',
                        help='grant one private DLL input (repeatable; no directory search)')
    args = parser.parse_args()
    try:
        main(args.exe, args.ntdll, args.bridge, args.output, args.dll)
    except (OSError, ValueError) as error:
        parser.exit(1, f'NT image: {error}\n')

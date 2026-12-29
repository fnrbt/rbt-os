"""Emit the build-time Win32 process image as an RBP2 binary page bundle."""

from argparse import ArgumentParser
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'nt'))
from package import encode_rbp2
from pe import D3D_LIMIT, LIMIT, PAGE, load_win


def _read(path, limit):
    with path.open('rb') as file:
        return file.read(limit)


def main(exe, dll, bridge, output, d3d9=None, d3d11=None, dxgi=None, kernel32=None):
    supplied = {'d3d9': (d3d9, D3D_LIMIT), 'd3d11': (d3d11, D3D_LIMIT), 'dxgi': (dxgi, D3D_LIMIT),
                'kernel32': (kernel32, LIMIT)}
    runtimes = {name: _read(path, limit) for name, (path, limit) in supplied.items() if path}
    entry, pages = load_win(_read(exe, LIMIT), _read(dll, LIMIT), _read(bridge, PAGE + 1), **runtimes)
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_bytes(encode_rbp2(entry, pages))


if __name__ == '__main__':
    parser = ArgumentParser(description=__doc__)
    parser.add_argument('exe', type=Path)
    parser.add_argument('dll', type=Path, metavar='user32.dll')
    parser.add_argument('bridge', type=Path)
    parser.add_argument('d3d9', type=Path, nargs='?', metavar='d3d9.dll')
    parser.add_argument('output', type=Path)
    parser.add_argument('--d3d11', type=Path, metavar='d3d11.dll')
    parser.add_argument('--dxgi', type=Path, metavar='dxgi.dll')
    parser.add_argument('--kernel32', type=Path, metavar='kernel32.dll')
    args = parser.parse_args()
    try:
        main(args.exe, args.dll, args.bridge, args.output, args.d3d9, args.d3d11, args.dxgi, args.kernel32)
    except (OSError, ValueError) as error:
        sys.exit(f'Win32 image: {error}')

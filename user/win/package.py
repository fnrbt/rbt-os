"""Emit the build-time Win32 process image as an RBP2 binary page bundle."""

from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'nt'))
from package import encode_rbp2
from pe import LIMIT, PAGE, load_win


def _read(path, limit):
    with path.open('rb') as file:
        return file.read(limit)


def main(exe, dll, bridge, output):
    entry, pages = load_win(_read(exe, LIMIT), _read(dll, LIMIT), _read(bridge, PAGE + 1))
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_bytes(encode_rbp2(entry, pages))


if __name__ == '__main__':
    if len(sys.argv) != 5:
        sys.exit('usage: package.py <client.exe> <user32.dll> <WIN64.bin> <output.rbp2>')
    try:
        main(*map(Path, sys.argv[1:]))
    except (OSError, ValueError) as error:
        sys.exit(f'Win32 image: {error}')

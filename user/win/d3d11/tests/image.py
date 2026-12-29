"""Bind one consumer to the real DLLs with user/nt/pe.py: image.py EXE DLL_DIR OUT [RUNTIME...].

USER32 is always supplied. The runtimes default to d3d11 dxgi; the SDK sample uses d3d9 kernel32.
"""

from pathlib import Path
from struct import pack
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[3] / 'nt'))
from pe import BASE, BRIDGE, PAGE, load_win

PROTECTION = {'Constant': 1, 'PrivateData': 3, 'Code': 5}  # PROT_READ, |PROT_WRITE, |PROT_EXEC


def main(exe, dlls, out, *names):
    user32, *runtimes = ((Path(dlls) / f'{name}.dll').read_bytes() for name in ('user32', *names))
    try:
        # The loader requires a guest bridge page. Consumers are entered directly, so it is not mapped.
        entry, pages = load_win(Path(exe).read_bytes(), user32, b'\xcc' * PAGE, **dict(zip(names, runtimes)))
    except ValueError as error:
        sys.exit(f'{Path(exe).name}: PE loader rejected the image set: {error}')
    pages = [page for page in pages if page[0] != BRIDGE]
    with open(out, 'wb') as file:
        file.write(pack('<QQ', BASE + entry, len(pages)))
        for offset, kind, data in pages:
            file.write(pack('<QQ', BASE + offset, PROTECTION[kind]))
            file.write(bytes(data).ljust(PAGE, b'\0'))


if __name__ == '__main__':
    if len(sys.argv) < 4:
        sys.exit(__doc__)
    main(*sys.argv[1:4], *(sys.argv[4:] or ('d3d11', 'dxgi')))

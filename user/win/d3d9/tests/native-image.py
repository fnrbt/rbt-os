"""Bind the native test's two DLLs to each other: native-image.py HOST_DLL D3D9_DLL OUT.

user/nt/pe.py validates both. OUT has the format that d3d11/tests/image.py writes.
"""

from pathlib import Path
from struct import pack, pack_into, unpack_from
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[3] / 'nt'))
from pe import PAGE, _WINDOWS_GUI, _Image, _bind

LIMIT = 64 << 20  # The host's image includes its 32 MiB arena.
PROTECTION = {'Constant': 1, 'PrivateData': 3, 'Code': 5}  # PROT_READ, |PROT_WRITE, |PROT_EXEC


def parse(path):
    data = bytearray(Path(path).read_bytes())
    # pe.py admits no exception directory, which the engine's F# object has. Nothing
    # unwinds here, so drop only the header's reference; the tables stay mapped.
    pe, = unpack_from('<I', data, 0x3c)
    pack_into('<II', data, pe + 24 + 112 + 3 * 8, 0, 0)
    return _Image(bytes(data), dll=True, expected_subsystem=_WINDOWS_GUI, limit=LIMIT)


def main(host, d3d9, out):
    images = {'host.dll': parse(host), 'd3d9.dll': parse(d3d9)}
    exports = {name: image.exports(image.preferred, name) for name, image in images.items()}
    pages = []
    for name, image in images.items():
        imports = image.imports()
        if not imports.keys() <= images.keys():
            raise ValueError(f'{name}: unexpected imports from {sorted(imports.keys() - images.keys())}')
        patches = _bind(imports, exports) + image.relocate(image.preferred)
        pages.extend(image.pages(image.preferred, patches))
    with open(out, 'wb') as file:
        file.write(pack('<QQ', exports['host.dll']['PipelineMain'], len(pages)))
        for address, kind, data in pages:
            file.write(pack('<QQ', address, PROTECTION[kind]))
            file.write(bytes(data).ljust(PAGE, b'\0'))


if __name__ == '__main__':
    if len(sys.argv) != 4:
        sys.exit(__doc__)
    try:
        main(*sys.argv[1:])
    except ValueError as error:
        sys.exit(f'native-image.py: {error}')

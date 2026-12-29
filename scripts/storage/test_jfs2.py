"""Check the pure F# JFS2 against the independent Python encoder and ownership walk.

Run with python3 -IB scripts/storage/test_jfs2.py. Takes no arguments: every
image is a small bare JFS2 volume (no partition table) in a temporary directory.
test_jfs2.fsx reads NAME.img, which it must not modify, and writes NAME.out.img.
"""
import io
from pathlib import Path
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(Path(__file__).resolve().parent))
from jfs2 import Builder, Geometry, SECTOR, Volume, require, seal, u64
from jfs_recovery import AFTER, attribute, seed

GEO = Geometry(1024)
FREE = {'full': 5, 'nearfull': 19}


def pattern(length, salt):
    return bytes((i * 31 + salt * 17 + (i >> 11)) & 255 for i in range(length))


RADIX = pattern(33 * SECTOR + 123, 1)   # 34 sectors: crosses a 32-sector leaf
PATCH_AT, PATCH = 16380, pattern(1000, 2)  # unaligned, crosses the leaf, extends
OLD, NEW = {'crash.dat': pattern(1000, 3)}, {'crash.dat': pattern(3000, 4)}


def fixtures():
    images = {}
    for name, files in {'standard': {'radix.dat': RADIX, 'empty.dat': b''}, 'crash': OLD}.items():
        disk = io.BytesIO(bytes(GEO.total * SECTOR))
        builder = Builder(GEO)
        for filename, data in files.items():
            builder.add(filename.encode(), data)
        builder.write(disk, 0)
        images[name] = disk.getvalue()
    for name in ('recovery', 'invalid', 'full', 'nearfull'):
        disk = io.BytesIO(bytes(GEO.total * SECTOR))
        seed(disk, 0, GEO, name)
        images[name] = disk.getvalue()
    return images


def volume(raw, clean=True):
    """Open an image; for a crashed one, view it through its published redo."""
    require(len(raw) == GEO.total * SECTOR, 'image size changed')
    result = Volume(io.BytesIO(raw), 0)
    require(result.geo == GEO, 'geometry changed')
    if clean:
        require(result.count == 0, 'journal not clean')
        return result
    return Volume(io.BytesIO(raw), 0, result.redo())


def check_crashes(folder, mode):
    crashed = sorted(folder.glob(f'crash-{mode}-*.img'))
    # Inode, index and map: at least 6 journal, 3 checkpoint and 2 header sectors.
    require(len(crashed) >= 12, f'{mode}: too few crash points')
    committed = []
    for i, path in enumerate(crashed):
        require(path.name == f'crash-{mode}-{i:03d}.img', f'{mode}: missing crash point {i}')
        before = volume(path.read_bytes(), clean=False).snapshot()
        after = volume((folder / f'recovered-{mode}-{i:03d}.img').read_bytes()).snapshot()
        require(before in (OLD, NEW), f'{path.name}: torn transaction')
        require(after == before, f'{path.name}: F# recovery disagrees with the redo log')
        committed.append(after == NEW)
    require(not committed[0] and committed[-1] and committed == sorted(committed),
            f'{mode}: commit is not a single transition from old to new')
    return len(crashed)


def main():
    with tempfile.TemporaryDirectory(prefix='jfs2-') as directory:
        folder = Path(directory)
        images = fixtures()
        for name, raw in images.items():
            (folder / f'{name}.img').write_bytes(raw)
        subprocess.run(['dotnet', 'fsi', '--exec', 'scripts/storage/test_jfs2.fsx', directory],
                       cwd=ROOT, check=True)
        for name, raw in images.items():
            require((folder / f'{name}.img').read_bytes() == raw, f'{name}: input fixture modified')

        def output(name):
            return (folder / f'{name}.out.img').read_bytes()

        patched = RADIX[:PATCH_AT] + PATCH
        require(volume(output('standard')).snapshot() ==
                {'radix.dat': patched, 'empty.dat': b'', 'new.dat': pattern(20000, 5)},
                'standard: wrong files')

        recovered = volume(output('recovery'))
        obj = u64(recovered.meta(1), 80)
        require(recovered.seq == 351 and recovered.snapshot() == {}, 'recovery: wrong sequence or files')
        require(recovered.meta(obj) == seal(GEO.physical(obj), attribute(AFTER)),
                'recovery: published attribute not replayed')

        require(output('invalid') == images['invalid'], 'invalid: rejected mount modified the volume')

        for name, length in (('full', 0), ('nearfull', 6000)):
            raw = output(name)
            reserved = GEO.total - GEO.pool - FREE[name]
            require(volume(raw).snapshot(reserved) == {'nvme.dat': pattern(length, 7)}, f'{name}: wrong files')
            span = slice(GEO.physical(2) * SECTOR, GEO.physical(reserved + 1) * SECTOR)
            require(raw[span] == images[name][span], f'{name}: write into reserved space')

        points = sum(check_crashes(folder, mode) for mode in ('prefix', 'last'))
    print(f'PASS: F# JFS2 writes, recovery, rejection, exhaustion and {points} crash points')


if __name__ == '__main__':
    main()

"""Interrupt a real desktop document copy; recover without repeating the action.

Run via ROOT_RESOURCE=... bash scripts/storage/test_root_recovery.sh SEED EFI.
The installer receives an actual compiler bundle. The editor receives a DOC1
source file spanning multiple double-indirect leaves, not generated test bytes.
"""
from contextlib import ExitStack, chdir
from pathlib import Path
import os
import shutil
import signal
import struct
import subprocess
import sys
import time

sys.path.insert(0, str(Path(__file__).resolve().parent))
import qemu_session as vm
from jfs_recovery import COMMIT_MAGIC, DESC_MAGIC, u32, xor_words
from root_disk import (BASE, BLOCK_BITMAP, DATA_START, DIRECT, INDIRECT, INODE_BITMAP,
                       INODE_TABLE, JOURNAL_SECTORS, LOG_MAGIC, MAX_FILE, SECTOR, provision)
from root_recovery import clean, journal, require, sector


def snapshot(disk, overlay=None):
    """Walk every owner from the root. Check both bitmaps, including leaks."""
    def read(lba):
        return overlay[lba] if overlay and lba in overlay else sector(disk, lba)

    sb = read(0)
    capacity = u32(sb, 36)
    used = set()
    inodes = {0}

    def block(number):
        require(number < capacity and number not in used, f'bad or aliased block {number}')
        used.add(number)
        return read(DATA_START + number)

    def table(number, count):
        pointers = struct.unpack('<128I', block(number))
        require(not any(pointers[count:]), 'stale indirect pointer')
        return pointers[:count]

    def contents(ino, kind):
        require(0 < ino < 4096 and ino not in inodes, f'bad or aliased inode {ino}')
        inodes.add(ino)
        raw = read(INODE_TABLE + ino // 4)
        node = raw[(ino % 4) * 128:][:128]
        typ, _, links, size, count = struct.unpack_from('<HHIII', node)
        require(typ == kind and links == 1 and size <= MAX_FILE, f'bad inode {ino}')
        if kind == 1:
            require(count == (size + SECTOR - 1) // SECTOR, f'bad size for inode {ino}')
        else:
            require(0 < count <= DIRECT + INDIRECT and not u32(node, 32), 'bad root')
        direct = struct.unpack_from('<12I', node, 32)
        single, double = struct.unpack_from('<II', node, 80)
        require(not any(direct[count:]) and bool(single) == (count > DIRECT) and
                bool(double) == (count > DIRECT + INDIRECT), 'bad inode pointers')
        refs = list(direct[:count])
        if single:
            refs.extend(table(single, min(INDIRECT, count - DIRECT)))
        if double:
            for leaf in table(double, (count - len(refs) + INDIRECT - 1) // INDIRECT):
                refs.extend(table(leaf, min(INDIRECT, count - len(refs))))
        data = b''.join(block(b) for b in refs)
        if kind == 2:
            return data
        require(not any(data[size:]), f'nonzero padding on inode {ino}')
        return data[:size]

    files = {}
    for ino, typ, n, key in struct.iter_unpack('<IHH56s', contents(1, 2)):
        if ino == 0 or ino == 1 and key[:n] in (b'.', b'..'):
            continue
        name = key[:n].decode('ascii')
        require(typ == 1 and 0 < n <= 56 and name.isprintable() and '/' not in name and
                name not in ('.', '..') and name not in files, f'bad root entry {name!r}')
        files[name] = contents(ino, 1)
    for start, end, limit, owners, offset in [(INODE_BITMAP, BLOCK_BITMAP, 4096, inodes, 52),
                                               (BLOCK_BITMAP, INODE_TABLE, capacity, used, 56)]:
        actual = b''.join(read(i) for i in range(start, end))
        expected = bytearray(len(actual))
        for i in owners:
            expected[i // 8] |= 1 << (i % 8)
        require(actual == expected and u32(sb, offset) == limit - len(owners),
                f'ownership map or free count mismatch at {start}')
    return files


def key(stream, *keys):
    vm.qmp(stream, 'send-key', keys=[{'type': 'qcode', 'data': k} for k in keys], **{'hold-time': 30})
    time.sleep(.08)


def launch(stream, text):
    key(stream, 'meta_l', 'e')
    for c in text:
        key(stream, 'spc' if c == ' ' else c)
    key(stream, 'ret')


def boot(label, image, *, install=False, cut=None, replay=False, edit=False):
    print(f'{label}: {image}, cut={cut}', flush=True)
    Path(label).mkdir()
    with ExitStack() as stack:
        stack.enter_context(chdir(label))
        shutil.copyfile(os.environ['OVMF_VARS'], 'vars.fd')
        Path('serial.raw').touch()
        media = f'../{image}'
        args = sys.argv[2:] + ['-fw_cfg', 'name=opt/fsc/home,string=1',
                               '-qmp', 'unix:qmp.sock,server=on,wait=off']
        if install:
            args += ['-fw_cfg', 'name=opt/fsc/root-resource,string=1']
        if cut is not None:
            Path('cut.conf').write_text('[inject-error]\nevent = "write_aio"\n'
                                        f'sector = "{BASE // SECTOR + cut}"\nerrno = "5"\nonce = "on"\n')
            media = f'blkdebug:cut.conf:{media}'
        args += ['-drive', f'if=none,id=rootdisk,format=raw,file={media},werror=stop',
                 '-device', 'ide-hd,drive=rootdisk,bus=ide.5']
        output = stack.enter_context(open('qemu.out', 'wb'))
        deadline = time.monotonic() + int(sys.argv[1])
        proc = subprocess.Popen(args, stdout=output, stderr=subprocess.STDOUT)
        stack.callback(vm.stop_process, proc)
        stream = vm.qmp_session(proc, stack, deadline)

        def until(*tokens):
            vm.supervise(proc, deadline, tokens, None, None, None, None)

        if not replay:
            until(b'[HOME] ready 1024 768', b'[JFS] mount OK', b'[ENV] document granted')
        if cut is not None:
            if not replay:
                launch(stream, 'copy saved')
            while vm.qmp(stream, 'query-status')['status'] != 'io-error':
                require(time.monotonic() < deadline, 'copy did not reach requested write')
                time.sleep(.05)
            require(any(d['device'] == 'rootdisk' and d.get('io-status') == 'failed'
                        for d in vm.qmp(stream, 'query-block')), 'wrong device faulted')
        if edit:
            launch(stream, 'editor')
            until(b'[APPS] restored 2', b'[APPS] ready 2')
            key(stream, 'x')
            until(b'[APPS] saved 2')
        log = Path('serial.raw').read_bytes().replace(b'\r', b'')
        require(not any(bad in log for bad in (b'PANIC:', b'[PANIC]', b'[FOREIGN] fault', b'mount FAIL',
                                                b'[APPS] FAIL', b'[HOME] FAIL', b'[HOME] selected copy')),
                'guest failure or copy acknowledged before commit')
        require((b'[ENV] compositor installed\n' in log) == install, 'unexpected package publication')
    require(proc.returncode == 0, 'QEMU shutdown failed')


def interrupted(image, original, bitmap, published):
    with original.open('rb') as seed, image.open('rb') as disk:
        tail, seq = clean(seed, 1)
        desc = sector(disk, 2 + tail)
        magic, serial, count = struct.unpack_from('<3I', desc)
        require(magic == DESC_MAGIC and serial == seq and 0 < count <= 64, 'bad journal descriptor')
        targets = struct.unpack_from(f'<{count}I', desc, 12)
        payload = [sector(disk, 3 + tail + i) for i in range(count)]
        commit = struct.unpack_from('<3I', sector(disk, 3 + tail + count))
        require(commit == (COMMIT_MAGIC, seq, xor_words(desc, *payload)), 'incomplete journal record')
        head = (tail + count + 2) % JOURNAL_SECTORS
        require(journal(disk) == ((LOG_MAGIC, head, tail, seq, 1) if published else journal(seed)),
                'wrong publication boundary')
        require(len(set(targets)) == count and bitmap in targets, 'missing or duplicate journal target')
        for i, target in enumerate(targets):
            if published and i < targets.index(bitmap):
                home = payload[i]
            else:
                home = bytearray(sector(seed, target))
                if target == 0:
                    # Mount #2 completed before the interrupted action.
                    struct.pack_into('<I', home, 68, 2)
            require(sector(disk, target) == home, f'unexpected checkpoint at {target}')
        # Check every newly referenced sector *before* letting recovery run.
        files = snapshot(seed)
        copied = dict(files, copy=files['scratch'])
        require(snapshot(disk, dict(zip(targets, payload))) == copied, 'incomplete document in committed tree')
        return ((head, seq + 1), copied) if published else ((tail, seq), files)


def main():
    with Path('seed.img').open('rb') as disk:
        require(clean(disk, 0) == (0, 0), 'need a fresh seed')
        files = snapshot(disk)
    source = Path('document.fs').read_bytes()
    require(140 * SECTOR < len(source) <= 256 * 1024 - 9 and
            all(c == 10 or 32 <= c <= 126 for c in source), 'need a large printable ASCII document')
    require(files.get('grants') == b'\1\1' and 'copy' not in files, 'need the original document grant')
    files['scratch'] = struct.pack('<4sI', b'DOC1', len(source)) + source
    files['Composit.rbo.new'] = Path('package.rbo').read_bytes()
    folder = Path('stage')
    folder.mkdir()
    for name, data in files.items():
        (folder / name).write_bytes(data)
    original = Path('installed.img')
    provision(original, folder)
    boot('install', original, install=True)
    files['Composit.rbo'] = files['Composit.rbo.new']
    files.setdefault('installations', bytes([1, 1, 1, 1, 0]))
    with original.open('rb') as disk:
        clean(disk, 1)
        require(snapshot(disk) == files, 'wrong installed resources')
        bitmap = next(i for i in range(BLOCK_BITMAP, INODE_TABLE) if sector(disk, i) != b'\xff' * SECTOR)
    for case, cut, published in [('unpublished', 1, False), ('checkpoint', bitmap, True)]:
        image = Path(case + '.img')
        shutil.copyfile(original, image)
        boot(case, image, cut=cut)
        pos, expected = interrupted(image, original, bitmap, published)
        if published:
            boot('interrupted-replay', image, cut=cut, replay=True)
            interrupted(image, original, bitmap, True)
        boot(case + '-recover', image)
        with image.open('rb') as disk:
            require(clean(disk, 3) == pos and snapshot(disk) == expected, 'recovery changed the wrong tree')
        print(f'PASS: {case}: recovered without resubmitting the document copy', flush=True)
    boot('editor-save', image, edit=True)
    expected['scratch'] = struct.pack('<4sI', b'DOC1', len(source) + 1) + b'x' + source
    boot('editor-restart', image)
    with image.open('rb') as disk:
        require(clean(disk, 5)[1] == pos[1] + 1 and snapshot(disk) == expected,
                'editor save changed the independent copy or leaked blocks')
    print(f'PASS: published compositor, copied and edited {len(source)}-byte document, clean restart')


if __name__ == '__main__':
    signal.signal(signal.SIGTERM, lambda signo, _: sys.exit(128 + signo))
    try:
        main()
    except (RuntimeError, OSError, ValueError, struct.error) as error:
        sys.exit(f'Root resource: {error}')

"""Interrupt real RootVolume.write calls; never manufacture journal records.

The root pair reads a durable implementation pin, loads that module, then
publishes the other version on every launch. Stop before the *next* journal
descriptor to inspect recovery independently of that subsequent transaction.
"""
from contextlib import ExitStack, chdir
import os
from pathlib import Path
import shutil
import signal
import struct
import subprocess
import sys
import time

sys.path.insert(0, str(Path(__file__).resolve().parent))
import qemu_session as vm
from jfs_recovery import COMMIT_MAGIC, DESC_MAGIC, u32, xor_words
from root_disk import (BASE, BLOCK_BITMAP, DATA_START, DIRECT, INODE_TABLE, JFS_MAGIC,
                       JOURNAL_SECTORS, LOG_MAGIC, SECTOR)


def require(ok, message):
    if not ok:
        raise RuntimeError(message)


def change_binding(stream, interrupt):
    # Relative PS/2 input: establish the origin, open Apps, then switch Lights.
    def send(event):
        vm.qmp(stream, 'input-send-event', events=[event])
        time.sleep(.05)

    def move(axis, delta):
        send({'type': 'rel', 'data': {'axis': axis, 'value': delta}})

    def click():
        for down in (True, False):
            send({'type': 'btn', 'data': {'button': 'left', 'down': down}})

    for axis in 'xy':
        for _ in range(11):
            move(axis, -100)
    move('x', 32)
    move('y', 18)
    click()
    move('x', 64)
    for delta in (100, 100, 68):
        move('y', delta)
    # The press triggers the write. A stopped VM cannot take a release.
    if interrupt:
        send({'type': 'btn', 'data': {'button': 'left', 'down': True}})
    else:
        click()


def boot(label, image, *, cut=None, transition=None, home=False, change=False):
    """werror=stop freezes the guest before the failed write can be retried."""
    print(f'{label}: ' + (f'interrupt at JFS sector {cut}' if cut is not None else transition), flush=True)
    Path(label).mkdir()
    with ExitStack() as stack:
        stack.enter_context(chdir(label))
        shutil.copyfile(os.environ['OVMF_VARS'], 'vars.fd')
        Path('serial.raw').touch()
        media = f'../{image}'
        args = sys.argv[2:] + ['-fw_cfg', 'name=opt/fsc/' + ('home' if home else 'dinah') + ',string=1']
        if cut is not None or change:
            args += ['-qmp', 'unix:qmp.sock,server=on,wait=off']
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
        if cut is not None or change:
            stream = vm.qmp_session(proc, stack, deadline)
        if change:
            vm.supervise(proc, deadline, [b'[HOME] restored catalog', b'[HOME] ready 1024 768'], None, None, None, None)
            change_binding(stream, cut is not None)
        if cut is not None:
            while vm.qmp(stream, 'query-status')['status'] != 'io-error':
                require(time.monotonic() < deadline, 'did not reach the requested write')
                time.sleep(.05)
            devices = vm.qmp(stream, 'query-block')
            require(any(d['device'] == 'rootdisk' and d.get('io-status') == 'failed' for d in devices),
                    'unexpected device stopped the VM')
        else:
            markers = [b'[HOME] ready 1024 768'] if home else [b'[ENV] private count=0', b'[ENV] durable count=0']
            vm.supervise(proc, deadline, [transition.encode(), *markers], None, None, None, None)
        log = Path('serial.raw').read_bytes().replace(b'\r', b'')
        require(b'FSCROOT-JFS' in log and b'[JFS] mount: journal=1\n' in log and b'[JFS] mount OK\n' in log,
                'root JFS mount failed')
        require(not any(bad in log for bad in (b'PANIC:', b'[PANIC]', b'[FOREIGN] fault', b'mount FAIL')),
                'guest failure')
        if home:
            require(b'[HOME] FAIL' not in log and (b'[HOME] binding ' in log) == (change and cut is None),
                    'catalog write acknowledged at the wrong boundary')
        else:
            selected = [line.decode() for line in log.splitlines() if line.startswith(b'[ENV] shared renderer; accent ')]
            require(selected == ([] if cut is not None else [transition]), f'unexpected module selection: {selected}')
    require(proc.returncode == 0, f'QEMU shutdown failed: {proc.returncode}')


def sector(disk, number):
    disk.seek(BASE + number * SECTOR)
    data = disk.read(SECTOR)
    require(len(data) == SECTOR, f'short read at sector {number}')
    return data


def journal(disk):
    return struct.unpack_from('<5I', sector(disk, 1))


def clean(disk, mounts):
    sb = sector(disk, 0)
    require(u32(sb) == JFS_MAGIC and u32(sb, 68) == mounts, f'expected root mount #{mounts}')
    magic, head, tail, seq, state = journal(disk)
    require(magic == LOG_MAGIC and head == tail < JOURNAL_SECTORS and state == 0, 'journal not clean')
    return head, seq


def inode(disk, number):
    raw = sector(disk, INODE_TABLE + number // 4)
    offset = number % 4 * 128
    return raw[offset:offset + 128]


def blocks(disk, node):
    count = u32(node, 12)
    refs = struct.unpack_from('<12I', node, 32)
    if count <= DIRECT:
        return refs[:count]
    indirect = sector(disk, DATA_START + u32(node, 80))
    return refs + struct.unpack_from(f'<{count - DIRECT}I', indirect)


def lookup(disk, name):
    matches = []
    for block in blocks(disk, inode(disk, 1)):
        for ino, kind, size, key in struct.iter_unpack('<IHH56s', sector(disk, DATA_START + block)):
            if kind == 1 and key[:size] == name:
                matches.append(ino)
    require(len(matches) == 1, f'expected one {name!r} file')
    return matches[0]


def check_record(disk, name, value):
    ino = lookup(disk, name)
    node = inode(disk, ino)
    require(u32(node, 8) == len(value), f'{name!r}: wrong length')
    refs = blocks(disk, node)
    require(len(refs) == (len(value) + SECTOR - 1) // SECTOR, f'{name!r}: wrong block count')
    for i, block in enumerate(refs):
        bitmap = sector(disk, BLOCK_BITMAP + block // (SECTOR * 8))
        require(block and bitmap[block // 8 % SECTOR] & (1 << (block % 8)), f'unallocated block {block}')
        part = value[i * SECTOR:(i + 1) * SECTOR]
        require(sector(disk, DATA_START + block)[:len(part)] == part, f'{name!r}: torn record at block {i}')
    return INODE_TABLE + ino // 4


def interrupted(seed, disk, node_sector, published):
    # A complete descriptor, payload and commit must already be on media at
    # both cuts. Only the published range authorizes replay, not the checksum.
    tail, seq = clean(seed, 1)
    desc = sector(disk, 2 + tail)
    magic, serial, count = struct.unpack_from('<3I', desc)
    require(magic == DESC_MAGIC and serial == seq and 0 < count <= 64, 'missing replacement descriptor')
    targets = struct.unpack_from(f'<{count}I', desc, 12)
    payload = [sector(disk, 3 + tail + i) for i in range(count)]
    commit = struct.unpack_from('<3I', sector(disk, 3 + tail + count))
    require(commit == (COMMIT_MAGIC, seq, xor_words(desc, *payload)), 'incomplete commit before cut')
    head = (tail + count + 2) % JOURNAL_SECTORS
    expected = (LOG_MAGIC, head, tail, seq, 1) if published else journal(seed)
    require(journal(disk) == expected, 'wrong publication boundary')
    changes = dict(zip(targets, payload))
    require(node_sector in changes and BLOCK_BITMAP in changes, 'missing inode or allocation map')
    # At the second cut the inode points to new blocks but the allocation
    # map still owns the old ones. A mount without replay cannot be valid.
    for target in (node_sector, BLOCK_BITMAP):
        old = sector(seed, target)
        require(changes[target] != old, f'unchanged transaction target {target}')
        checkpointed = published and target == node_sector
        require(sector(disk, target) == (changes[target] if checkpointed else old),
                f'unexpected checkpoint at sector {target}')
    return (head if published else tail), changes


def main():
    home = os.getenv('HOME_DESKTOP') == '1'
    seed = Path('seed.img')
    with seed.open('rb') as disk:
        require(clean(disk, 0) == (0, 0), 'expected a fresh root image')
    name = b'installations' if home else b'version'
    prefix = '[ENV] shared renderer; accent '
    old, new = (bytes([1, 1, 1, 1, 0]), bytes([1, 1, 0, 1, 0])) if home else (b'\x03', b'\x02')
    boot('create', seed, home=home, transition='[HOME] ready 1024 768' if home else prefix + '2 -> 3')
    with seed.open('rb') as original:
        node = check_record(original, name, old)
        for case, cut, published in [('unpublished', 1, False), ('checkpoint', BLOCK_BITMAP, True)]:
            image = Path(case + '.img')
            shutil.copyfile(seed, image)
            boot(case, image, cut=cut, home=home, change=home)
            with image.open('rb') as disk:
                next_pos, changes = interrupted(original, disk, node, published)
            if home:
                boot(case + '-recover', image, home=True, transition='[HOME] restored catalog')
            else:
                boot(case + '-recover', image, cut=2 + next_pos)
            value, next_value = (new, old) if published else (old, new)
            with image.open('rb') as disk:
                require(clean(disk, 3)[0] == next_pos, 'recovery advanced beyond the published range')
                for target in (node, BLOCK_BITMAP):
                    expected = changes[target] if published else sector(original, target)
                    require(sector(disk, target) == expected, f'wrong recovered sector {target}')
                check_record(disk, name, value)
            expected = f'[HOME] binding 2 {next_value[2]}' if home else prefix + f'{value[0]} -> {next_value[0]}'
            boot(case + '-restart', image, transition=expected, home=home, change=home)
            with image.open('rb') as disk:
                clean(disk, 4)
                check_record(disk, name, next_value)
            print(f'PASS: {case}: recovered {name.decode()} {value.hex()}, clean restart published {next_value.hex()}', flush=True)


if __name__ == '__main__':
    signal.signal(signal.SIGTERM, lambda signo, _: sys.exit(128 + signo))
    try:
        main()
    except (RuntimeError, OSError, struct.error) as error:
        sys.exit(f'Root recovery: {error}')

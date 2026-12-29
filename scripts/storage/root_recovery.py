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
from jfs2 import Volume, SECTOR, u64
from root_disk import BASE


def require(ok, message):
    if not ok:
        raise RuntimeError(message)


def key(stream, *keys):
    vm.qmp(stream, 'send-key', keys=[{'type': 'qcode', 'data': k} for k in keys], **{'hold-time': 30})
    time.sleep(.08)


def launch(stream, text):
    key(stream, 'meta_l', 'e')
    for c in text:
        key(stream, 'spc' if c == ' ' else c)
    key(stream, 'ret')


def boot(label, image, *, cut=None, transition=None, home=False, binding=None):
    """werror=stop freezes the guest before the failed write can be retried."""
    print(f'{label}: ' + (f'interrupt at JFS sector {cut}' if cut is not None else transition), flush=True)
    Path(label).mkdir()
    with ExitStack() as stack:
        stack.enter_context(chdir(label))
        shutil.copyfile(os.environ['OVMF_VARS'], 'vars.fd')
        Path('serial.raw').touch()
        media = f'../{image}'
        args = sys.argv[2:] + ['-fw_cfg', 'name=opt/fsc/' + ('home' if home else 'dinah') + ',string=1']
        if cut is not None or binding is not None:
            args += ['-qmp', 'unix:qmp.sock,server=on,wait=off']
        if cut is not None:
            Path('cut.conf').write_text('[inject-error]\nevent = "write_aio"\niotype = "write"\n'
                                        f'sector = "{BASE // SECTOR + cut}"\nerrno = "5"\nonce = "on"\n')
            media = f'blkdebug:cut.conf:{media}'
        args += ['-drive', f'if=none,id=rootdisk,format=raw,file={media},werror=stop',
                 '-device', 'ide-hd,drive=rootdisk,bus=ide.5']
        output = stack.enter_context(open('qemu.out', 'wb'))
        deadline = time.monotonic() + int(sys.argv[1])
        proc = subprocess.Popen(args, stdout=output, stderr=subprocess.STDOUT)
        stack.callback(vm.stop_process, proc)
        if cut is not None or binding is not None:
            stream = vm.qmp_session(proc, stack, deadline)
        if binding is not None:
            vm.supervise(proc, deadline, [b'[HOME] restored catalog', b'[HOME] ready 1024 768'], None, None, None, None)
            # Lights is the first store binding (the editor uses a document).
            # Search for its current mode, independent of panel row positions.
            launch(stream, 'store' if binding else 'scratch')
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
            require(b'[HOME] FAIL' not in log and (b'[HOME] binding ' in log) == (binding is not None and cut is None),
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


def clean(disk, mounts):
    volume = Volume(disk, BASE)
    require(volume.mounts == mounts and volume.count == 0, f'expected clean root mount #{mounts}')
    return volume.seq


def check_record(disk, name, value):
    volume = Volume(disk, BASE)
    require(volume.snapshot().get(name.decode()) == value, f'torn or missing record {name!r}')
    return volume.geo.physical(u64(volume.directory(1, set().add)[name], 8))


def interrupted(seed, disk, node_sector, published):
    seq = clean(seed, 1)
    volume = Volume(disk, BASE)
    require(volume.seq == seq and bool(volume.count) == published, 'wrong publication boundary')
    changes = volume.redo(unpublished=not published)
    maps = [target for target in changes if target < volume.geo.pool]
    require(node_sector in changes and maps, 'missing inode or allocation map')
    for target in (node_sector, *maps):
        old = sector(seed, target)
        require(changes[target] != old, f'unchanged transaction target {target}')
        checkpointed = published and target == node_sector
        require(sector(disk, target) == (changes[target] if checkpointed else old),
                f'unexpected checkpoint at sector {target}')
    Volume(disk, BASE, changes).snapshot()
    return seq + int(published), changes


def main():
    home = os.getenv('HOME_DESKTOP') == '1'
    seed = Path('seed.img')
    with seed.open('rb') as disk:
        require(clean(disk, 0) == 0, 'expected a fresh root image')
    name = b'installations' if home else b'version'
    prefix = '[ENV] shared renderer; accent '
    old, new = (bytes([1, 1, 1, 1, 0]), bytes([1, 1, 0, 1, 0])) if home else (b'\x03', b'\x02')
    boot('create', seed, home=home, transition='[HOME] ready 1024 768' if home else prefix + '2 -> 3')
    with seed.open('rb') as original:
        node = check_record(original, name, old)
        volume = Volume(original, BASE)
        bitmap = next(volume.geo.map_start + i for i in range(volume.geo.maps)
                      if volume.bitmap(i) != b'\xff' * 496)
        for case, cut, published in [('unpublished', 1, False), ('checkpoint', bitmap, True)]:
            image = Path(case + '.img')
            shutil.copyfile(seed, image)
            boot(case, image, cut=cut, home=home, binding=old[2] if home else None)
            with image.open('rb') as disk:
                next_pos, changes = interrupted(original, disk, node, published)
            if home:
                boot(case + '-recover', image, home=True, transition='[HOME] restored catalog')
            else:
                boot(case + '-recover', image, cut=2)
            value, next_value = (new, old) if published else (old, new)
            with image.open('rb') as disk:
                require(clean(disk, 3) == next_pos, 'recovery advanced beyond the published range')
                for target in changes:
                    expected = changes[target] if published else sector(original, target)
                    require(sector(disk, target) == expected, f'wrong recovered sector {target}')
                check_record(disk, name, value)
            expected = f'[HOME] binding 2 {next_value[2]}' if home else prefix + f'{value[0]} -> {next_value[0]}'
            boot(case + '-restart', image, transition=expected, home=home, binding=value[2] if home else None)
            with image.open('rb') as disk:
                clean(disk, 4)
                check_record(disk, name, next_value)
            print(f'PASS: {case}: recovered {name.decode()} {value.hex()}, clean restart published {next_value.hex()}', flush=True)


if __name__ == '__main__':
    signal.signal(signal.SIGTERM, lambda signo, _: sys.exit(128 + signo))
    try:
        main()
    except (RuntimeError, OSError, ValueError, struct.error) as error:
        sys.exit(f'Root recovery: {error}')

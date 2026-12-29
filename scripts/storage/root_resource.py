"""Interrupt a real desktop document copy; recover without repeating the action.

Run via ROOT_RESOURCE=... bash scripts/storage/test_root_recovery.sh SEED EFI.
The installer receives an actual compiler bundle. The editor receives a DOC1
source file spanning multiple radix leaves, not generated test bytes.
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
from jfs2 import Volume, SECTOR
from root_disk import BASE, provision
from root_recovery import clean, key, launch, require, sector


def snapshot(disk):
    return Volume(disk, BASE).snapshot()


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
            Path('cut.conf').write_text('[inject-error]\nevent = "write_aio"\niotype = "write"\n'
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
        seq = clean(seed, 1)
        volume = Volume(disk, BASE)
        require(volume.seq == seq and bool(volume.count) == published, 'wrong publication boundary')
        changes = volume.redo(unpublished=not published)
        require(bitmap in changes, 'missing allocation map')
        for target, raw in changes.items():
            # COW data are outside redo. New metadata, including formerly
            # free pages, are not written home before publication.
            home = raw if published and target >= volume.geo.pool else sector(seed, target)
            require(sector(disk, target) == home, f'unexpected checkpoint at {target}')
        files = snapshot(seed)
        copied = dict(files, copy=files['scratch'])
        require(Volume(disk, BASE, changes).snapshot() == copied, 'incomplete document in committed tree')
        return (seq + 1, copied) if published else (seq, files)


def main():
    with Path('seed.img').open('rb') as disk:
        require(clean(disk, 0) == 0, 'need a fresh seed')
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
        volume = Volume(disk, BASE)
        bitmap = next(volume.geo.map_start + i for i in range(volume.geo.maps)
                      if volume.bitmap(i) != b'\xff' * 496)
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
        require(clean(disk, 5) == pos + 1 and snapshot(disk) == expected,
                'editor save changed the independent copy or leaked blocks')
    print(f'PASS: published compositor, copied and edited {len(source)}-byte document, clean restart')


if __name__ == '__main__':
    signal.signal(signal.SIGTERM, lambda signo, _: sys.exit(128 + signo))
    try:
        main()
    except (RuntimeError, OSError, ValueError, struct.error) as error:
        sys.exit(f'Root resource: {error}')

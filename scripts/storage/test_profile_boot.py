#!/usr/bin/env python3
"""KVM: operate Notes and reopen its profile on a second cold boot.

Run inside a VM slot with EFI, pkg-notes.rbo and a fresh app_disk.fsx image
as arguments. Only a private copy of the image is ever attached.
"""
from contextlib import ExitStack
from pathlib import Path
import hashlib
import os
import shutil
import subprocess
import sys
import tempfile
import time

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / 'harness/hv'))
from desktop_session import Desktop, qmp_session, stop_process


def sha256_file(path):
    """Hash a file in 1 MiB chunks so large disk images stay out of memory."""
    digest = hashlib.sha256()
    with open(path, 'rb') as file:
        for chunk in iter(lambda: file.read(1 << 20), b''):
            digest.update(chunk)
    return digest.digest()


def notes_card(desktop, label, click=False):
    """Return the painted counter card's bytes, or (before, after) if click."""
    desktop.wait(r'\[GFX\] guest viewport \d+ \d+ 540 380')
    x, y, _, _ = desktop.viewport()

    def painted(previous=None):
        until = time.monotonic() + 6
        while time.monotonic() < until:
            desktop.update()
            image = desktop.shot(label)
            card = image.crop((x + 30, y + 222, x + 440, y + 265)).tobytes()
            if card.count(bytes.fromhex('f4f7ff')) > 100 and card != previous:
                if label == 'reopened' and os.getenv('WORKDIR'):
                    image.save(Path.cwd().parent / 'profile-reopened.png')
                return card
            time.sleep(.1)
        raise RuntimeError('Notes counter did not paint')

    card = painted()
    if click:
        desktop.move_guest((540, 380), 120, 310)
        desktop.button(True)
        desktop.button(False)
        return card, painted(card)
    return card


def boot(label, attach=True, persistent=True, click=False, unavailable=False):
    args = [os.getenv('QEMU_BIN', 'qemu-system-x86_64'), '-machine', 'q35,accel=kvm',
            '-cpu', 'host', '-m', '2048', '-smp', '2', '-display', 'none', '-no-reboot',
            '-drive', 'if=pflash,format=raw,readonly=on,file=' + os.environ['OVMF_CODE'],
            '-drive', 'if=pflash,format=raw,file=vars.fd', '-drive', 'format=raw,file=fat:rw:esp',
            '-nic', 'none', '-vga', 'none', '-device', 'virtio-gpu-pci,xres=1024,yres=768',
            '-serial', 'file:serial.log', '-monitor', 'none', '-qmp', 'unix:qmp.sock,server=on,wait=off',
            '-fw_cfg', 'name=opt/rbt-os/desktop-home,string=1',
            '-fw_cfg', 'name=opt/fsc/start-profile,string=pkg-notes',
            '-fw_cfg', 'name=opt/fsc/pkg-notes,file=notes.rbo']
    if persistent:
        args += ['-fw_cfg', 'name=opt/fsc/app-blocks,string=1']
    if attach:
        args += ['-drive', 'if=none,id=apps,file=apps.raw,format=raw',
                 '-device', 'nvme,drive=apps,serial=APPBLOCKS']
    shutil.copyfile(os.environ['OVMF_VARS'], 'vars.fd')
    with ExitStack() as stack:
        serial = stack.enter_context(open('serial.log', 'w+b'))
        proc = subprocess.Popen(args)
        stack.callback(stop_process, proc)
        deadline = time.monotonic() + 30
        stream = qmp_session(proc, stack, deadline)
        desktop = Desktop(proc, stream, serial, deadline, Path.cwd())
        try:
            if unavailable:
                desktop.wait(r'persistent BlockPool unavailable; app blocks disabled')
                desktop.wait(r'\[PKG-APP\] FAIL profile block store unavailable')
                return
            desktop.wait(r'\[PKG-APP\] dynamic .+ blocks=64$')
            return notes_card(desktop, label, click)
        except Exception:
            print(desktop.log[-1800:], file=sys.stderr)
            raise


def main():
    efi, package, image = map(Path, sys.argv[1:])
    with tempfile.TemporaryDirectory(dir=os.environ.get('WORKDIR')) as work:
        root = Path(work).resolve()
        esp = root / 'esp/EFI/BOOT'
        esp.mkdir(parents=True)
        shutil.copyfile(efi, esp / 'BOOTX64.EFI')
        shutil.copyfile(package, root / 'notes.rbo')
        shutil.copyfile(image, root / 'apps.raw')
        previous = Path.cwd()
        try:
            os.chdir(root)
            empty, saved = boot('first', click=True)
            if boot('reopened') != saved:
                raise RuntimeError('saved counter changed after cold boot')
            if boot('temporary', persistent=False) != empty:
                raise RuntimeError('temporary profile inherited persistent state')
            boot('missing', attach=False, unavailable=True)
            with open('apps.raw', 'r+b') as disk:
                disk.seek(1 << 20)
                disk.write(b'\\xa5' * 8192)
            damaged = sha256_file('apps.raw')
            boot('damaged', unavailable=True)
            if sha256_file('apps.raw') != damaged:
                raise RuntimeError('damaged pool was modified')
        finally:
            os.chdir(previous)
    print('PASS: Notes committed, reopened after reboot, temporary isolated, missing store refused')


if __name__ == '__main__':
    main()

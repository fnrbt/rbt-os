"""Run in a KVM slot: source scripts/hostfiles.sh; python3 scripts/test_button_boot.py IMAGE.efi"""
from contextlib import ExitStack
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import time

sys.path.insert(0, str(Path(__file__).resolve().parent / 'storage'))
from qemu_session import qmp, qmp_session, stop_process


def exercise(image):
    with ExitStack() as stack:
        work = Path(stack.enter_context(tempfile.TemporaryDirectory()))
        stack.callback(os.chdir, Path.cwd())
        os.chdir(work)
        Path('esp/EFI/BOOT').mkdir(parents=True)
        shutil.copyfile(image, 'esp/EFI/BOOT/BOOTX64.EFI')
        shutil.copyfile(os.environ['OVMF_VARS'], 'vars.fd')
        proc = subprocess.Popen([
            os.getenv('QEMU_BIN', 'qemu-system-x86_64'), '-machine', 'q35,accel=kvm',
            '-cpu', 'host', '-m', '2048', '-smp', '2', '-display', 'none', '-no-reboot',
            '-drive', 'if=pflash,format=raw,readonly=on,file=' + os.environ['OVMF_CODE'],
            '-drive', 'if=pflash,format=raw,file=vars.fd', '-drive', 'format=raw,file=fat:rw:esp',
            '-nic', 'none', '-monitor', 'none', '-serial', 'file:serial.log',
            '-qmp', 'unix:qmp.sock,server=on,wait=off'])
        stack.callback(stop_process, proc)
        deadline = time.monotonic() + 35
        stream = qmp_session(proc, stack, deadline)
        serial = stack.enter_context(open('serial.log', 'rb'))
        log = b''

        def wait(marker):
            nonlocal log
            while time.monotonic() < deadline and proc.poll() is None:
                log += serial.read()
                if any(err in log for err in (b'[PANIC]', b'KERNEL PANIC', b'driver fault', b'driver unavailable', b'invalid driver action')):
                    break
                if marker in log:
                    log = log.split(marker, 1)[1]
                    return
                time.sleep(.05)
            raise RuntimeError(f'waiting for {marker!r}: {log[-1500:]!r}')

        wait(b'[KEYS] platform buttons:')
        # QMP raises the PM1 event, not a keyboard scancode. Require a second
        # complete cycle to catch a lost subscription or a stuck continuation.
        for _ in range(2):
            qmp(stream, 'system_powerdown')
            for state in (b'1', b'0'):
                wait(b'[KEYS] input dev=6 KEY code=0x0c30 value=' + state)
        print('PASS: two ACPI power events delivered as down/up pairs through the button driver')


if __name__ == '__main__':
    exercise(Path(sys.argv[1]).resolve())

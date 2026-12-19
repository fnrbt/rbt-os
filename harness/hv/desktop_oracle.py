#!/usr/bin/env python3
"""Exercise the desktop with real QEMU devices, serial and QMP input."""
from contextlib import ExitStack
import json
from pathlib import Path
import socket
import struct
import subprocess
import sys
import time

sys.path.insert(0, str(Path(__file__).resolve().parent))
from desktop_live import DesktopProbe, INITIAL
from qemu_session import qmp, stop_process

BOOT_RGB = ('5cc8acedee5004658e809425bb207e6c731a384ae61fef7d72af2936c33c0774',
            '40e0c1d68acd9c136ec6a64e5e5e2876c9cb595a485c1b342d88d5615acb6c8d')


def connect_vnc(sock, stack):
    vnc = stack.enter_context(socket.socket(socket.AF_UNIX))
    vnc.settimeout(10)
    vnc.connect(sock + '.vnc')

    def receive(count):
        data = bytearray()
        while len(data) < count:
            part = vnc.recv(count - len(data))
            if not part:
                raise RuntimeError('VNC disconnected')
            data.extend(part)
        return data

    if receive(12) != b'RFB 003.008\n':
        raise RuntimeError('unexpected VNC version')
    vnc.sendall(b'RFB 003.008\n')
    if 1 not in receive(receive(1)[0]):
        raise RuntimeError('VNC does not offer no-auth')
    vnc.sendall(b'\x01')
    if receive(4) != b'\0\0\0\0':
        raise RuntimeError('VNC authentication failed')
    vnc.sendall(b'\x01')
    info = receive(24)
    receive(struct.unpack_from('>I', info, 20)[0])
    vnc.sendall(struct.pack('>BBHi', 2, 0, 1, -308))  # ExtendedDesktopSize
    return vnc


class Oracle(DesktopProbe):
    def resize(self, _previous, size):
        w, h = size
        # RFB SetDesktopSize travels through real QEMU UI info and virtio EDID.
        self.vnc.sendall(struct.pack('>BBHHBBIHHHHI', 251, 0, w, h, 1, 0,
                                     0, 0, 0, w, h, 0))

    def move_guest(self, size, x, y):
        self.send(*({'type': 'abs', 'data': {'axis': axis,
                                           'value': round(p * 32767 / (extent - 1))}}
                    for axis, p, extent in zip('xy', (x, y), size)))

    def exercise(self, sock, stack):
        self.guest('HV-DESKTOP-READY')
        reference = self.reference(0)
        if reference != BOOT_RGB:
            raise RuntimeError(f'desktop initial RGB reference changed: {reference}')
        self.compare('screen', INITIAL, reference)
        self.vnc = connect_vnc(sock, stack)
        resize_start = self.live_resize()
        self.guest('HV-TYPED-OK', self.command('proof'), 30)
        self.compare('snap', INITIAL, self.reference(self.command('snap')))
        self.check_modes(resize_start)
        self.key('power', True)
        if self.process.wait(timeout=10) != 0:
            raise RuntimeError('guest power key did not shut down cleanly')
        print(f'DESKTOP-ORACLE-PASS initial RGB24 SHA256={reference[0]} left={reference[1]}', flush=True)


def main(sock, output, kernel, initrd):
    out = Path(output)
    serial = out / 'serial.log'
    cmd = ['/usr/bin/qemu-system-x86_64', '-machine', 'q35,accel=kvm,i8042=off', '-cpu', 'host',
           '-m', '1024', '-smp', '1', '-nodefaults', '-no-reboot', '-display', 'none',
           '-serial', f'file:{serial}', '-qmp', f'unix:{sock},server=on,wait=off',
           '-vnc', f'unix:{sock}.vnc',
           '-device', 'virtio-gpu-pci', '-device', 'virtio-keyboard-pci',
           '-device', 'virtio-tablet-pci', '-kernel', kernel, '-initrd', initrd,
           '-append', 'console=ttyS0 rdinit=/init quiet panic=-1']
    with ExitStack() as stack:
        log = stack.enter_context((out / 'qemu.log').open('wb'))
        source = stack.enter_context(serial.open('w+b'))
        proc = subprocess.Popen(cmd, stdout=log, stderr=subprocess.STDOUT)
        stack.callback(stop_process, proc)
        deadline = time.monotonic() + 150
        conn = stack.enter_context(socket.socket(socket.AF_UNIX))
        while proc.poll() is None and time.monotonic() < deadline:
            try:
                conn.connect(sock)
                break
            except (FileNotFoundError, ConnectionRefusedError):
                time.sleep(.1)
        else:
            raise RuntimeError('QEMU did not open its QMP socket')
        conn.settimeout(5)
        stream = stack.enter_context(conn.makefile('rwb'))
        greeting = stream.readline()
        if not greeting or 'QMP' not in json.loads(greeting):
            raise RuntimeError('bad QMP greeting')
        qmp(stream, 'qmp_capabilities')
        oracle = Oracle(proc, stream, source, deadline, out)
        try:
            oracle.exercise(sock, stack)
        except Exception:
            print(oracle.log[-1800:], file=sys.stderr)
            raise


if __name__ == '__main__':
    main(*sys.argv[1:])

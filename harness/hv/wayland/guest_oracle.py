#!/usr/bin/env python3
"""Exercise real guest libwayland surfaces through virtio-console hvc0."""
import os
from pathlib import Path
import socket
import struct
import subprocess
import sys

HEADER = struct.Struct('<11I')


def exact(sock, count):
    data = bytearray()
    while len(data) < count:
        part = sock.recv(count - len(data))
        if not part:
            raise RuntimeError('guest transport closed')
        data.extend(part)
    return bytes(data)


def record(sock, kind, ident=0):
    h = HEADER.unpack(exact(sock, HEADER.size))
    if h[10] > 4 * 1024 * 1024:
        raise RuntimeError('oversized guest record')
    body = exact(sock, h[10])
    if h[:2] != (kind, ident):
        raise RuntimeError(f'unexpected record {h}, wanted {kind} {ident}')
    return h, body


def main():
    if len(sys.argv) != 6:
        raise SystemExit('usage: guest_oracle.py QEMU KERNEL INITRD SOCKET WORKDIR')
    qemu, kernel, initrd, path, work = sys.argv[1:]
    out = Path(work)
    listener = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
    listener.bind(path)
    listener.listen(1)
    listener.settimeout(60)
    args = [qemu, '-machine', 'q35,accel=kvm', '-cpu', 'host', '-m', '512',
            '-smp', '1', '-nodefaults', '-no-reboot', '-display', 'none',
            '-monitor', 'none', '-nic', 'none', '-serial', f'file:{out}/serial.log',
            '-device', 'virtio-serial-pci',
            '-chardev', f'socket,id=way,path={path},server=off',
            '-device', 'virtconsole,chardev=way',
            '-kernel', kernel, '-initrd', initrd,
            '-append', 'console=ttyS0 rdinit=/init quiet panic=-1']
    with (out / 'qemu.log').open('wb') as log:
        proc = subprocess.Popen(args, stdout=log, stderr=log)
        try:
            sock, _ = listener.accept()
            with sock:
                sock.settimeout(60)
                def cmd(n):
                    sock.sendall(struct.pack('<I', n))
                def response(value):
                    _, body = record(sock, 5)
                    if body != value.encode():
                        raise RuntimeError(f'client response {body!r} != {value!r}')
                def frame(ident, dimensions, pixels, damage=None):
                    h, body = record(sock, 2, ident)
                    if h[2:5] != dimensions or body != pixels:
                        raise RuntimeError(f'bad surface {ident}: {h}, {body!r}')
                    if damage is not None and h[6:10] != damage:
                        raise RuntimeError(f'bad damage: {h}')
                record(sock, 1, 1); record(sock, 1, 2)
                frame(1, (3, 2, 12), struct.pack('<I', 0xff112233) * 6)
                frame(2, (2, 2, 8), struct.pack('<I', 0xff445566) * 4)
                response('ready')
                cmd(100)
                frame(1, (4, 3, 16), struct.pack('<I', 0xff778899) * 12)
                response('ok 0 0 0 0')
                cmd(101)
                frame(2, (2, 2, 8), struct.pack('<4I', 0xff445566, 0xffabcdef, 0xff445566, 0xff445566), (1, 0, 1, 1))
                response('ok 0 0 0 0')
                cmd(1); record(sock, 4, 1); cmd(104); response('ok 1 0 0 0')
                cmd(2); record(sock, 4, 2); cmd(104); response('ok 1 1 1 0')
                cmd(102); record(sock, 3, 1); response('ok 1 1 1 0')
                cmd(101)
                frame(2, (2, 2, 8), struct.pack('<4I', 0xff445566, 0xffabcdef, 0xff445566, 0xff445566), (1, 0, 1, 1))
                response('ok 1 1 1 0')
                cmd(103); record(sock, 4, 0); record(sock, 3, 2); response('ok 1 1 1 0')
                cmd(105); record(sock, 6)
            if proc.wait(timeout=30) != 0:
                raise RuntimeError('QEMU failed')
            text = (out / 'serial.log').read_text(errors='replace')
            if 'WAYLAND-GUEST-EXIT 0' not in text:
                raise RuntimeError('guest did not report orderly teardown')
            print('PASS: guest hvc0 surface snapshots, resize, damage, focus and teardown')
        except Exception:
            log.flush()
            for name in ('serial.log', 'qemu.log'):
                p = out / name
                if p.exists():
                    print(f'--- {name} ---\n{p.read_text(errors="replace")[-12000:]}', file=sys.stderr)
            raise
        finally:
            listener.close()
            if proc.poll() is None:
                proc.kill()
                proc.wait()
            try:
                os.unlink(path)
            except FileNotFoundError:
                pass


if __name__ == '__main__':
    main()

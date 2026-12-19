#!/usr/bin/env python3
"""Record a stock ReactOS LiveCD boot; PPM files are QEMU framebuffer dumps."""
import hashlib
import json
import os
from pathlib import Path
import socket
import subprocess
import sys
import time


def check_stock(out, last):
    from PIL import Image

    serial = (out / 'serial.log').read_text(errors='replace').lower()
    at = 0
    for marker in ('commit d23dbdda4cf1d30a7d518cc1c01bb4daebc33b7f', 'videoprt.sys at ',
                   'session 0 is ready', 'win32k.sys at ', 'ftfd.dll at ', 'framebuf.dll at ',
                   '/base/system/winlogon/'):
        found = serial.find(marker, at)
        if found < 0:
            raise RuntimeError(f'missing or out-of-order stock initialization: {marker}')
        at = found + len(marker)
    # Only the stock English x86 LiveCD is pinned to these exact pixels.
    # Exclude the clock, pointer and build watermark.
    with Image.open(out / f'desktop-{last:03d}s.ppm') as image:
        if image.size != (800, 600):
            raise RuntimeError(f'unexpected desktop extent: {image.size}')
        for name, box, digest in (
            ('My Computer', (0, 0, 72, 85), '72fa01b14906afb617682b29d4ca282504bdccb99e860ffdc2f6a1c89b8abc31'),
            ('Start', (4, 570, 64, 600), '8a1c85c125e2bd3ee3fdaf7a3d3fefb44dd2287464f616af691ed1df48007ab1'),
        ):
            if hashlib.sha256(image.crop(box).tobytes()).hexdigest() != digest:
                raise RuntimeError(f'stock desktop did not show {name}')
    print('PASS: stock ReactOS x86 video, session, Win32k, fonts, framebuffer, Winlogon and shell')


def main():
    out = Path(sys.argv[1]).resolve()
    duration = int(sys.argv[2])
    qemu, accel, iso = sys.argv[3:6]
    advance = int(sys.argv[6])
    qmp_path = out / 'qmp.sock'
    os.chdir(out)
    command = [qemu, '-machine', f'pc,accel={accel}', '-m', '512', '-smp', '2',
               '-boot', 'order=d', '-cdrom', iso, '-nic', 'none', '-display', 'none',
               '-serial', f'file:{out / "serial.log"}', '-monitor', 'none', '-no-reboot',
               '-qmp', 'unix:qmp.sock,server=on,wait=off']
    (out / 'command.json').write_text(json.dumps(command, indent=2) + '\n')
    started = time.monotonic()
    with (out / 'qemu.log').open('wb') as log:
        proc = subprocess.Popen(command, cwd=out, stdout=log, stderr=subprocess.STDOUT)
        try:
            with socket.socket(socket.AF_UNIX) as sock:
                deadline = time.monotonic() + 15
                while True:
                    try:
                        sock.connect('qmp.sock')
                        break
                    except (FileNotFoundError, ConnectionRefusedError):
                        if proc.poll() is not None or time.monotonic() >= deadline:
                            raise RuntimeError('QEMU did not start QMP; see qemu.log')
                        time.sleep(0.1)
                sock.settimeout(15)
                stream = sock.makefile('rwb', buffering=0)
                greeting = json.loads(stream.readline())
                if 'QMP' not in greeting:
                    raise RuntimeError('invalid QMP greeting')

                def execute(name, args=None):
                    req = {'execute': name}
                    if args is not None:
                        req['arguments'] = args
                    stream.write((json.dumps(req) + '\n').encode())
                    while True:
                        response = json.loads(stream.readline())
                        if 'error' in response:
                            raise RuntimeError(f'QMP {name}: {response["error"]}')
                        if 'return' in response:
                            return response['return']

                execute('qmp_capabilities')
                version = execute('query-version')
                (out / 'qemu-version.json').write_text(json.dumps(version, indent=2) + '\n')
                for query in ('info qtree', 'info pci', 'info block'):
                    text = execute('human-monitor-command', {'command-line': query})
                    (out / (query.replace(' ', '-') + '.txt')).write_text(text)
                confirm = advance + 30 if advance else 0
                for second in sorted({10, 30, 60, 90, 120, 150, 180, duration, advance, confirm}):
                    if second == 0:
                        continue
                    if second > duration:
                        continue
                    delay = started + second - time.monotonic()
                    if delay > 0:
                        time.sleep(delay)
                    if proc.poll() is not None:
                        raise RuntimeError('QEMU exited before capture; see qemu.log')
                    execute('screendump', {'filename': str(out / f'desktop-{second:03d}s.ppm')})
                    if second == advance or second == confirm:
                        # Accept the language page, then its default Run Live CD button.
                        execute('send-key', {'keys': [{'type': 'qcode', 'data': 'ret'}]})
                execute('quit')
                proc.wait(timeout=10)
                if proc.returncode:
                    raise RuntimeError(f'QEMU exited with {proc.returncode}; see qemu.log')
        finally:
            if proc.poll() is None:
                proc.terminate()
                try:
                    proc.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    proc.kill()
                    proc.wait()
            if qmp_path.exists():
                os.unlink(qmp_path)
    if sys.argv[7] == 'bdbdad1ec81220ff8e8c55c12b3db7630376bd42f7c7f4bb435f86dedeaa9e80':
        check_stock(out, duration)
    print(f'Boot evidence written to {out}; inspect serial.log and desktop-*.ppm')


if __name__ == '__main__':
    main()

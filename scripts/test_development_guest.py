#!/usr/bin/env python3
"""KVM Development test: source scripts/hostfiles.sh; python3 scripts/test_development_guest.py EFI COMPILER_DIR.

Requires QEMU, OVMF, mtools, dosfstools, Pillow and English Tesseract. Uses a fresh JFS disk.
"""
from argparse import ArgumentParser
from io import BytesIO
import os
from pathlib import Path
import re
import shutil
import socket
import subprocess
import sys
from tempfile import TemporaryDirectory
import time

from PIL import Image
from render_probe_qmp import Qmp

ROOT = Path(__file__).resolve().parents[1]


def read_panel(panel):
    """OCR light text on the dark panel. Returns (output below the toolbar, all text)."""
    # Stretch contrast, invert to dark on light, and enlarge the 15px glyphs for Tesseract.
    ink = panel.convert('L').point(lambda p: 255 - max(0, min(255, (p - 70) * 255 // 110)))
    ink = ink.resize((ink.width * 3, ink.height * 3), Image.Resampling.LANCZOS)
    png = BytesIO()
    ink.save(png, 'PNG')
    tsv = subprocess.run(['tesseract', 'stdin', 'stdout', '-l', 'eng', '--psm', '6', 'tsv'],
                         input=png.getvalue(), stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                         timeout=20, check=True).stdout.decode('utf-8')
    rows = {}
    for record in tsv.splitlines()[1:]:
        fields = record.split('\t')
        if len(fields) == 12 and fields[0] == '5' and fields[11].strip():
            rows.setdefault(tuple(map(int, fields[1:5])), []).append(fields[11])
    lines = [' '.join(words) for words in rows.values()]
    # The toolbar separates source text from output; neither may satisfy an expectation.
    toolbar = next((i for i, line in enumerate(lines) if re.search(r'\bBuild\b.*\bRun\b', line)), len(lines))
    return '\n'.join(lines[toolbar + 1:]), '\n'.join(lines)


def boot(work, compiler, restore):
    shutil.copyfile(os.environ['OVMF_VARS'], work / 'vars.fd')
    serial = work / 'serial'
    serial.unlink(missing_ok=True)
    args = ['qemu-system-x86_64', '-machine', 'q35,accel=kvm', '-cpu', 'host',
            '-smp', '1', '-m', '3072', '-nodefaults', '-no-reboot', '-display', 'none',
            '-serial', 'file:serial', '-qmp', 'unix:qmp,server=on,wait=off',
            '-drive', f'if=pflash,format=raw,unit=0,readonly=on,file={os.environ["OVMF_CODE"]}',
            '-drive', 'if=pflash,format=raw,unit=1,file=vars.fd',
            '-drive', 'format=raw,file=esp.img,if=ide',
            '-drive', 'format=raw,file=data.img,if=none,id=data',
            '-device', 'nvme,drive=data,serial=workspace',
            '-device', 'virtio-gpu-pci,xres=1024,yres=768',
            '-fw_cfg', 'name=opt/rbt-os/desktop-home,string=1',
            '-fw_cfg', 'name=opt/fsc/start-profile,string=development',
            '-fw_cfg', 'name=opt/fsc/development-jfs,string=1',
            '-fw_cfg', 'name=opt/fsc/fonts,file=fonts.rbtf',
            '-fw_cfg', f'name=opt/fsc/dotnet-app,file={compiler}/coreclr-host.elf',
            '-fw_cfg', f'name=opt/fsc/dotnet-app-pkg,file={compiler}/rbtc.rpk1',
            '-fw_cfg', 'name=opt/fsc/dotnet-app-title,string=rbtc']
    vm = subprocess.Popen(args, cwd=work)
    try:
        deadline = time.monotonic() + 45
        while True:
            log = serial.read_bytes() if serial.exists() else b''
            match = re.search(rb'\[GFX\] guest viewport (\d+) (\d+) 800 540', log)
            if match:
                x, y = map(int, match.groups())
                break
            if vm.poll() is not None or time.monotonic() > deadline:
                raise RuntimeError('Development did not open')
            time.sleep(.1)
        with socket.socket(socket.AF_UNIX) as sock:
            sock.settimeout(5)
            sock.connect(str(work / 'qmp'))
            stream = sock.makefile('rw', encoding='utf-8')
            qmp = Qmp(stream).command

            def keys(*sequence):
                for key in sequence:
                    qmp('send-key', keys=[dict(type='qcode', data=k) for k in key.split('-')],
                        **{'hold-time': 45})
                    time.sleep(.12)

            def expect(*messages):
                until = time.monotonic() + 135
                previous = None
                while True:
                    qmp('screendump', filename='frame.ppm')
                    with Image.open(work / 'frame.ppm') as frame:
                        # Toolbar and output fill about the bottom third; start above it to keep the toolbar.
                        panel = frame.convert('RGB').crop((x, y+324, x+800, y+540))
                    # Read the displayed output, not the compiler's serial trace.
                    pixels = panel.tobytes()
                    if pixels != previous:
                        text, seen = read_panel(panel)
                        previous = pixels
                    if all(message in text for message in messages):
                        print(text, flush=True)
                        return
                    if time.monotonic() > until or text.startswith(('worker ', 'rbtc: error:', 'Compiler unavailable')):
                        raise AssertionError(f'expected {messages}, saw {text!r} in panel {seen!r}')
                    time.sleep(.25)

            if not restore:
                expect('New project')
                keys(*(['down'] * 5), 'end', 'backspace', '7', 'ctrl-s')
                expect('Saved Main.fs')
            else:
                expect('Opened Main.fs')
                keys('f6')
                expect('Saved Main.rbo')
                keys('f5')
                expect('result 43')  # square 6 + 7, not the pristine sample's 42
                keys(*(['down'] * 5), 'end', 'backspace', 'x', 'f5')
                expect('Main.fs(6,', 'FS0039')
    except Exception:
        if serial.exists():
            print(serial.read_text(errors='replace')[-2000:], file=sys.stderr)
        raise
    finally:
        vm.terminate()
        vm.wait(timeout=5)


def main():
    parser = ArgumentParser(description=__doc__)
    parser.add_argument('efi', type=Path)
    parser.add_argument('compiler', type=Path)
    args = parser.parse_args()
    with TemporaryDirectory() as directory:
        work = Path(directory)
        (work / 'empty').mkdir()
        subprocess.run([sys.executable, ROOT / 'scripts/storage/root_disk.py', 'data.img',
                        'empty', '--mib', '512'], cwd=work, check=True)
        with (work / 'esp.img').open('xb') as esp:
            esp.truncate(96 << 20)
        subprocess.run(['mkfs.vfat', 'esp.img'], cwd=work, check=True)
        subprocess.run(['mmd', '-i', 'esp.img', '::EFI', '::EFI/BOOT'], cwd=work, check=True)
        subprocess.run(['mcopy', '-i', 'esp.img', args.efi.resolve(), '::EFI/BOOT/BOOTX64.EFI'],
                       cwd=work, check=True)
        subprocess.run([sys.executable, '-B', ROOT / 'scripts/mk_font_pack.py', '--desktop', 'fonts.rbtf'],
                       cwd=work, check=True)
        boot(work, args.compiler.resolve(), False)
        boot(work, args.compiler.resolve(), True)


if __name__ == '__main__':
    main()

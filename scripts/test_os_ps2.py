"""Exercise the q35 i8042 with the same QMP reports on Linux evdev and RBT."""

import argparse
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import time


INIT = '''#!/bin/busybox sh
set -eu
/bin/busybox --install -s /bin
mount -t devtmpfs devtmpfs /dev
mount -t sysfs sysfs /sys
insmod /psmouse.ko proto="$mouse_proto"
watch_keyboard() (
    exec 4<"$1"
    echo "[atkbd] ready"
    while true; do
        set -- $(dd bs=24 count=1 <&4 2>/dev/null | od -An -j16 -td4)
        if [ $(( $1 & 65535 )) -eq 1 ]; then echo "[atkbd] $(( $1 >> 16 )) $2"; fi
    done
)
for node in /sys/class/input/event*; do
    case $(cat "$node/device/name") in
        *keyboard*) watch_keyboard "/dev/input/${node##*/}" & break ;;
    esac
done
for attempt in $(seq 1 50); do
    for node in /sys/class/input/event*; do
        name=$(cat "$node/device/name")
        case "$name" in
            *Mouse*)
                exec 3<"/dev/input/${node##*/}"
                echo "[evdev] $name"
                # x86_64 input_event: discard timeval, print type|code<<16 and signed value.
                while true; do
                    set -- $(dd bs=24 count=1 <&3 2>/dev/null | od -An -j16 -td4)
                    echo "[event] $1 $2"
                done ;;
        esac
    done
    sleep 0.1
done
poweroff -f
'''


def linux_initrd(work):
    root = work / 'initrd'
    for directory in ('bin', 'dev', 'sys'):
        (root / directory).mkdir(parents=True)
    shutil.copy(os.environ['BUSYBOX'], root / 'bin/busybox')
    module = Path(os.environ['MOD_DIR']) / 'kernel/drivers/input/mouse/psmouse.ko'
    with (root / 'psmouse.ko').open('wb') as out:
        for suffix, tool in [('.zst', 'zstd'), ('.xz', 'xz'), ('.gz', 'gzip')]:
            if Path(str(module) + suffix).exists():
                subprocess.run([tool, '-dc', str(module) + suffix], stdout=out, check=True)
                break
        else:
            with module.open('rb') as source:
                shutil.copyfileobj(source, out)
    (root / 'init').write_text(INIT)
    (root / 'init').chmod(0o755)
    initrd = work / 'linux.cpio'
    with initrd.open('wb') as out:
        subprocess.run(['cpio', '--quiet', '-o', '-H', 'newc'], cwd=root, stdout=out,
                       input=b'bin\nbin/busybox\ndev\nsys\npsmouse.ko\ninit\n', check=True)
    return initrd


# QMP name, USB HID usage (0x0cxx for consumer keys), evdev code. Check
# both edges, including synthetic Shift/Ctrl suppression on Print and Pause.
KEYS = (
    ('less', 0x64, 86), ('compose', 0x65, 127), ('print', 0x46, 99), ('pause', 0x48, 119),
    ('audiomute', 0x0ce2, 113), ('volumedown', 0x0cea, 114), ('volumeup', 0x0ce9, 115),
    ('audioplay', 0x0ccd, 164), ('audioprev', 0x0cb6, 165), ('audionext', 0x0cb5, 163),
    ('audiostop', 0x0cb7, 166), ('ctrl_r', 0xe4, 97), ('f7', 0x40, 65),
)


def key_event(name, down):
    return {'type': 'key', 'data': {'key': {'type': 'qcode', 'data': name}, 'down': down}}


def button(name, down):
    return {'type': 'btn', 'data': {'button': name, 'down': down}}


def gestures(mode):
    def move(axis, value):
        return [{'type': 'rel', 'data': {'axis': axis, 'value': value}}], ('rel', int(axis == 'y'), value)

    def edge(name, down):
        code = ('left', 'right', 'middle', 'side', 'extra').index(name)
        return [button(name, down)], ('btn', code, int(down))

    def wheel(direction, count):
        events = [button('wheel-' + direction, down) for down in (True, False)] * count
        code = 8 if direction in ('up', 'down') else 6
        return events, ('rel', code, count if direction in ('up', 'right') else -count)

    yield move('x', -17)
    yield move('y', 13)
    for name in ('left', 'right', 'middle'):
        yield edge(name, True)
        yield edge(name, False)
    if mode == 'imps':
        # Distinguish signed-byte IMPS from the signed nibble used by Explorer.
        yield wheel('up', 11)
        yield wheel('down', 9)
    elif mode == 'exps':
        yield edge('side', True)
        yield wheel('down', 3)
        yield edge('extra', True)
        yield wheel('up', 7)
        # Tilt carries no side-button bits. Neither edge may be synthesized.
        yield wheel('left', 17)
        yield wheel('right', 3)
        yield move('x', 31)
        yield edge('side', False)
        yield edge('extra', False)
    yield move('y', -23)


def events(log, linux):
    if not linux:
        return [(kind.decode(), int(code), int(value)) for kind, code, value in
                re.findall(rb'\[PTR\] (\w+) dev=2 code=(\d+) value=(-?\d+)\n', log)]
    result = []
    for header, value in re.findall(rb'\[event\] (\d+) (-?\d+)\n', log):
        kind, code = int(header) & 65535, int(header) >> 16
        if kind == 2:
            result.append(('rel', code, int(value)))
        elif kind == 1:
            result.append(('btn', code - 272, int(value)))
        elif kind != 0 or code != 0:
            raise RuntimeError(f'unexpected evdev record {kind}:{code}')
    return result


def exercise(work, boot, linux, mode):
    serial = work / 'serial.log'
    serial.touch()
    command = []
    if os.environ.get('B_PIN_DIR'):
        b = Path(__file__).resolve().parents[1] / 'tools/build/b'
        command.extend([b, 'vm', '--kvm', '--mem', '512', '--tag', 'ps2', '--max', '40', '--'])
    # Without vmport=off Linux switches to VMware's absolute VMMouse.
    command.extend([os.environ.get('QEMU_BIN', 'qemu-system-x86_64'), '-machine', 'q35,accel=kvm,vmport=off',
                    '-cpu', 'host', '-smp', '1', '-m', '512', '-display', 'none', '-vga', 'none',
                    '-monitor', 'none', '-qmp', 'stdio', '-serial', f'file:{serial}', '-net', 'none',
                    '-no-reboot', *boot])
    vm = subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True)

    def reply():
        for line in vm.stdout:
            message = json.loads(line)
            if 'event' not in message:
                return message
        raise RuntimeError('QMP disconnected')

    def qmp(command, **args):
        vm.stdin.write(json.dumps({'execute': command, 'arguments': args}) + '\n')
        vm.stdin.flush()
        response = reply()
        if 'return' not in response:
            raise RuntimeError(f'QMP {command}: {response}')

    def until(check, description, seconds=4):
        deadline = time.monotonic() + seconds
        while True:
            log = serial.read_bytes().replace(b'\r', b'')
            if check(log):
                return
            if vm.poll() is not None or time.monotonic() > deadline or b'KERNEL PANIC' in log:
                raise RuntimeError(f'guest did not report {description}')
            time.sleep(0.01)

    try:
        if 'QMP' not in reply():
            raise RuntimeError('missing QMP greeting')
        qmp('qmp_capabilities')
        if linux:
            name = {'bare': b'PS/2', 'imps': b'ImPS/2', 'exps': b'ImExPS/2'}[mode]
            until(lambda log: b'[atkbd] ready\n' in log and re.search(rb'\[evdev\] .+\n', log), name, 20)
            if b'[evdev] ' + name + b' ' not in serial.read_bytes():
                raise RuntimeError(f'Linux did not bind {name.decode()}')
        else:
            ident = {'bare': 0, 'imps': 3, 'exps': 4, 'raw': 4}[mode]
            mouse = f'[PS2] mouse ready packet-bytes={4 if ident else 3} id={ident}\n'.encode()
            keyboard_ready = f'[PS2] keyboard ready xlat={int(mode != "raw")} irq=1 '.encode()
            until(lambda log: keyboard_ready in log and mouse in log and b'type help + Enter' in log, mouse, 20)
            for key in (*'keys', 'ret'):
                for down in (True, False):
                    qmp('input-send-event', events=[key_event(key, down)])
            until(lambda log: b'[KBD] usage=0028 up\n' in log, 'keyboard trace')
        if mode in ('exps', 'raw'):
            edges = []

            def keyboard(log):
                if linux:
                    actual = [(int(k), int(v)) for k, v in re.findall(rb'\[atkbd\] (\d+) ([01])\n', log)]
                else:
                    actual = [(int(k, 16), int(v == b'down')) for k, v in
                              re.findall(rb'\[KBD\] usage=([0-9a-fA-F]+) (down|up)\n',
                                         log.split(b'[KBD] usage=0028 up\n', 1)[1])]
                if actual != edges[:len(actual)]:
                    raise RuntimeError(f'got key edges {actual}, expected {edges}')
                return actual == edges

            for name, usage, code in KEYS:
                # Pause's make sequence may already contain its break.
                edges.extend((code if linux else usage, value) for value in (1, 0))
                qmp('input-send-event', events=[key_event(name, True), key_event(name, False)])
                until(keyboard, name)
            print(f'PASS: {"Linux" if linux else "RBT"} {mode} {len(edges)} keyboard edges', flush=True)
        expected = []

        def received(log):
            actual = events(log, linux)
            if actual != expected[:len(actual)]:
                raise RuntimeError(f'got {actual}, expected {expected}')
            return actual == expected

        for batch, event in gestures(mode):
            expected.append(event)
            qmp('input-send-event', events=batch)
            until(received, event)
        qmp('quit')
        if vm.wait(5) != 0:
            raise RuntimeError(f'QEMU exited with status {vm.returncode}')
        print(f'PASS: {"Linux" if linux else "RBT"} PS/2 {mode}: {expected}', flush=True)
    except Exception:
        print(serial.read_bytes()[-2000:].decode(errors='replace'), flush=True)
        raise
    finally:
        if vm.poll() is None:
            vm.terminate()
            try:
                vm.wait(5)
            except subprocess.TimeoutExpired:
                vm.kill()
                vm.wait()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--linux', action='store_true', help='use VMLINUZ, MOD_DIR, BUSYBOX')
    parser.add_argument('--efi', type=Path, help='RBT EFI; use OVMF_CODE and OVMF_VARS')
    args = parser.parse_args()
    if not (args.efi or args.linux):
        parser.error('specify --linux and/or --efi')
    with tempfile.TemporaryDirectory(prefix='ps2-', dir=os.getenv('WORKDIR')) as directory:
        root = Path(directory)
        if args.linux:
            initrd = linux_initrd(root)
        if args.efi:
            esp = root / 'esp'
            (esp / 'EFI/BOOT').mkdir(parents=True)
            shutil.copyfile(args.efi, esp / 'EFI/BOOT/BOOTX64.EFI')
        for mode in ('exps', 'imps', 'bare', 'raw'):
            if args.linux and mode != 'raw':
                work = root / ('linux-' + mode)
                work.mkdir()
                exercise(work, ['-kernel', os.environ['VMLINUZ'], '-initrd', initrd, '-append',
                                f'console=ttyS0 quiet panic=1 mouse_proto={mode}'], True, mode)
            if args.efi:
                work = root / ('rbt-' + mode)
                work.mkdir()
                shutil.copyfile(os.environ['OVMF_VARS'], work / 'vars.fd')
                boot = ['-drive', f'if=pflash,format=raw,readonly=on,file={os.environ["OVMF_CODE"]}',
                        '-drive', f'if=pflash,format=raw,file={work}/vars.fd',
                        '-drive', f'format=raw,file=fat:rw:{esp}',
                        '-fw_cfg', 'name=opt/fsc/ps2-mouse,string=1']
                if mode != 'exps':
                    boot.extend(['-fw_cfg', f'name=opt/fsc/ps2,string={mode[0]}'])
                exercise(work, boot, False, mode)


if __name__ == '__main__':
    main()

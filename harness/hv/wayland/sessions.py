"""Run in a private sessions.sh work directory. QMP drives only the outer VM."""
import json
import os
import re
from pathlib import Path
import subprocess
import sys
import time


def qmp(vm, command=None, **args):
    if command:
        vm.stdin.write(json.dumps({'execute': command, 'arguments': args}) + '\n')
        vm.stdin.flush()
    while True:
        line = vm.stdout.readline()
        if not line:
            raise RuntimeError('QEMU stopped')
        reply = json.loads(line)
        if 'event' not in reply:
            if 'error' in reply:
                raise RuntimeError(reply)
            return reply


def session(kind, name, accent):
    def cfg(key, value):
        return ['-fw_cfg', 'name=opt/fsc/hv/' + key + ',' + value]

    log = Path(name + '.log')
    log.write_bytes(b'')
    ovmf = os.environ['OVMF_CODE']
    variables = os.environ['OVMF_VARS']
    command = ['timeout', '60', os.environ.get('QEMU_BIN', 'qemu-system-x86_64'),
               '-machine', 'q35', '-enable-kvm', '-cpu', 'host', '-smp', '4', '-m', '6144',
               '-drive', 'if=pflash,format=raw,readonly=on,file=' + ovmf,
               '-drive', 'if=pflash,format=raw,snapshot=on,file=' + variables,
               '-drive', 'format=raw,file=fat:rw:esp', '-vga', 'none',
               '-device', 'virtio-gpu-pci,xres=1024,yres=768', '-display', 'none',
               '-nic', 'none', '-serial', 'file:' + str(log), '-qmp', 'stdio', '-no-reboot',
               '-fw_cfg', 'name=opt/rbt-os/desktop-home,string=1',
               '-fw_cfg', 'name=opt/fsc/start-profile,string=machines',
               '-fw_cfg', 'name=opt/fsc/hv,string=linux',
               *cfg('eager', 'string=1'), *cfg('linux-kind', f'string={kind}'),
               *cfg('x11', 'string=1'), *cfg('ram-mib', 'string=2048'),
               *cfg('kernel', 'file=' + os.environ['KERNEL']), *cfg('initrd', 'file=initrd.gz'),
               *cfg('cmdline', 'string=loglevel=4')]
    if kind == 2:
        # Re-running this fixture must prove a fresh write, not a stale marker.
        with open('disk.raw', 'r+b') as disk:
            disk.seek((2048 + 8) * 512)
            disk.write(bytes(512))
        command += ['-drive', 'file=disk.raw,if=none,id=linux,format=raw',
                    '-device', 'nvme,serial=proof,drive=linux', *cfg('disk', 'string=FSCVM-proof')]
    with subprocess.Popen(command, text=True, stdin=subprocess.PIPE, stdout=subprocess.PIPE) as vm:
        try:
            qmp(vm)
            qmp(vm, 'qmp_capabilities')
            stages = [('rbt-native', '19af93', 'a'), ('rbt-X11', 'cb4567', 'b')]
            label = f'label={name} Linux ssd=1'
            while vm.poll() is None:
                serial = log.read_text(errors='replace')
                if any(s in serial for s in ('[WAYLAND-WIN] FAIL', '[HV-WAYLAND] err=', 'KERNEL PANIC', 'Kernel panic', ' LEAK', 'retirement failed')):
                    raise RuntimeError(serial[-1500:])
                if '[HV] desktop session retired' in serial and '[LINUX-GUEST-INIT] session exit=' not in serial:
                    raise RuntimeError('Linux worker retired before the guest session finished: ' + serial[-900:])
                if '[LINUX-GUEST-INIT] session exit=' in serial:
                    required = ['SESSION native key=a', 'SESSION X11 key=b', 'session exit=0', label]
                    if kind == 1:
                        required.append('SESSION inside Flatpak')
                    if stages or not all(s in serial for s in required):
                        raise RuntimeError(serial[serial.index('[LINUX-GUEST-INIT] session exit=') - 900:])
                    chunks = re.search(r'teardown: high chunks before=(\d+) after=(\d+)', serial)
                    if chunks and chunks[1] != chunks[2]:
                        raise RuntimeError('guest RAM was not reclaimed')
                    if (chunks and ' RETIRED' in serial and
                            (kind == 1 or '[HV] desktop session retired' in serial) and
                            (kind != 2 or '[HV] scoped disk provider retired' in serial)):
                        break
                if stages and 'attached real Wayland window title=' + stages[0][0] in serial:
                    title, color, key = stages[0]
                    image = Path(f'{name}-{title}.ppm')
                    qmp(vm, 'screendump', filename=str(image))
                    rgb = image.read_bytes().split(b'\n', 3)[3]
                    if rgb.count(bytes.fromhex(color)) > 30000 and rgb.count(bytes.fromhex(accent)) > 500:
                        print(name, title, 'client color and trusted accent visible; sending', key, flush=True)
                        qmp(vm, 'send-key', keys=[{'type': 'qcode', 'data': key}])
                        stages.pop(0)
                time.sleep(0.1)
            else:
                raise RuntimeError(f'{name} timed out; see {log}')
        finally:
            if vm.poll() is None:
                qmp(vm, 'quit')
    if kind == 2:
        with open('disk.raw', 'rb') as disk:
            disk.seek((2048 + 8) * 512)
            if disk.read(11) != b'persistent\n':
                raise RuntimeError('component write did not reach its backing partition')
    print(name, 'PASS', flush=True)


os.chdir(sys.argv[1])
session(1, 'System', '2f4858')
session(2, 'Component', '2563eb')
session(3, 'Ephemeral', 'd97706')

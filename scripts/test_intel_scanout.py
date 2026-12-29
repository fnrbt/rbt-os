"""Run with OS_EFI, OVMF_CODE and a QEMU_BIN supporting vfio-user-pci.

Model only the firmware handoff, not modesetting or GPU execution. BAR0
is trapped to catch writes. BAR2 is shared so we observe actual WC stores.
"""
import json
import mmap
import os
from pathlib import Path
import shutil
import socket
import struct
import subprocess
import signal
import traceback
import tempfile
import time

import fake_gpu_vfio_user as vf

BASE = 0x200000
PITCH = 3328
SIZE = 0x800000


class Handoff(vf.VfioUserFakeGpu):
    def _init_bar(self):
        legacy = self.args.device in (0x0126, 0x0166, 0x0A16, 0x1616)
        # B only; the previous surface and each scanline's padding are guards.
        for reg, value in [(0x70180, 0x98000000 if legacy else 0x84000000),
                           (0x70188, PITCH if legacy else PITCH // 64),
                           (0x7019c, BASE), (0x701ac, BASE),
                           (0x6001c if legacy else 0x70190,
                            (799 << 16 | 599) if legacy else (599 << 16 | 799))]:
            vf.put_u32(self.bar, reg + 0x1000, value)
        if self.args.device == 0x1916:
            # HSW_PWR_WELL_CTL2: PW1 and PW2 are up. Pipe B needs PW2.
            vf.put_u32(self.bar, 0x45404, 0x50000000)

    def _reply(self, conn, msg_id, cmd, payload=b'', error=0):
        if cmd == vf.VFIO_USER_DEVICE_GET_REGION_INFO and not error and struct.unpack_from('<I', payload, 8)[0] == 2:
            # VFIO_REGION_INFO_FLAG_MMAP, file offset zero.
            data = struct.pack('<IIIIQQ', 32, 7, 2, 0, SIZE, 0)
            header = vf.HDR.pack(msg_id, cmd, vf.HDR_SIZE + len(data), vf.VFIO_USER_F_REPLY, 0)
            socket.send_fds(conn, [header, data], [self.fd])
        else:
            super()._reply(conn, msg_id, cmd, payload, error)

    def _write_region(self, region, off, data):
        if region == 0:
            raise RuntimeError(f'firmware register write {off:#x}')
        super()._write_region(region, off, data)

    def _passed(self):
        return self.saw_pixels

    def _finish(self):
        with mmap.mmap(self.fd, SIZE, access=mmap.ACCESS_READ) as fb:
            colors = [struct.unpack_from('<I', fb, BASE + 105 * PITCH + (32 + i * 64) * 4)[0] for i in range(3)]
            self.saw_pixels = colors == [0xff0000, 0xff00, 0xff] and not any(
                fb[BASE + y * PITCH + 3200:BASE + (y + 1) * PITCH] != bytes(128) for y in range(600))
            print('BAR2 colors:', colors, flush=True)
        super()._finish()


def run(work, did, gen):
    sock = str(work / 'gpu.sock')
    args = vf.parse_args(['--socket', sock, '--device', hex(did), '--bar2-size', str(SIZE)])
    gpu = Handoff(args)
    device = dict(driver='vfio-user-pci', socket=dict(type='unix', path=sock), addr='02.0', romfile='')
    cmd = [os.environ['QEMU_BIN'], '-machine', 'q35,accel=kvm,memory-backend=ram', '-cpu', 'host',
           '-object', 'memory-backend-memfd,id=ram,size=1024M,share=on', '-m', '1024',
           '-drive', 'if=pflash,format=raw,readonly=on,file=' + os.environ['OVMF_CODE'],
           '-drive', 'format=raw,file=fat:rw:' + str(work / 'esp'), '-device', json.dumps(device),
           '-fw_cfg', 'name=opt/fsc/compdemo,string=1',
           '-vga', 'none', '-net', 'none', '-display', 'none', '-serial', 'stdio', '-no-reboot']
    with tempfile.TemporaryFile() as aperture:
        aperture.truncate(SIZE)
        gpu.fd = aperture.fileno()
        pid = os.fork()
        if pid == 0:
            try:
                os._exit(gpu.serve())
            except Exception:
                traceback.print_exc()
                os._exit(1)
        try:
            deadline = time.monotonic() + 5
            while not os.path.exists(sock):
                if time.monotonic() > deadline:
                    raise TimeoutError(sock)
                time.sleep(.02)
            with subprocess.Popen(cmd, stdout=subprocess.PIPE) as vm:
                try:
                    signal.alarm(30)
                    log = bytearray()
                    for line in vm.stdout:
                        log.extend(line)
                        if b'[GPU' in line or b'[GFX]' in line:
                            print(line.decode(errors='replace').strip(), flush=True)
                        if b'demo scene presented' in line or b'PANIC' in line:
                            break
                    expected = f'aperture gen={gen} pipe=1 mode=800x600 pitch={PITCH}'.encode()
                    if expected not in log or b'demo scene presented' not in log:
                        raise RuntimeError(log[-1200:])
                finally:
                    signal.alarm(0)
                    vm.terminate()
        finally:
            _, status = os.waitpid(pid, 0)
        if status:
            raise RuntimeError(f'BAR2 proof failed for {did:04x}')
        print(f'PASS: 8086:{did:04x}', flush=True)


def timeout(signum, frame):
    raise TimeoutError('no demo scene')


if __name__ == '__main__':
    signal.signal(signal.SIGALRM, timeout)
    with tempfile.TemporaryDirectory() as directory:
        work = Path(directory)
        boot = work / 'esp/EFI/BOOT'
        boot.mkdir(parents=True)
        shutil.copyfile(os.environ['OS_EFI'], boot / 'BOOTX64.EFI')
        for case in [(0x0126, 6), (0x0166, 7), (0x0A16, 7), (0x1616, 8), (0x1916, 9), (0x8a52, 11)]:
            run(work, *case)

"""Record two live Win32k scanouts. Never synthesize or overlay guest pixels."""
from contextlib import ExitStack
import os
from pathlib import Path
import signal
import subprocess
import sys
import time
from tempfile import TemporaryDirectory

from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parent))
from win_exec_check import SCREEN, qmp, qmp_session, stop_process, titlebar_close
from windows_apps_video import PERIOD_NS, Recording

BARS = [(255, 255, 255), (255, 255, 0), (0, 255, 255), (0, 255, 0),
        (255, 0, 255), (255, 0, 0), (0, 0, 255), (0, 0, 0)]
LEFT = (96, 96, 736, 576)
RIGHT = (544, 168, 1184, 648)


class Scanout(Recording):
    def update(self):
        super().update()
        if any(b' failed' in line for line in self.log.splitlines() if line.startswith(b'[WIN-APP]')):
            raise RuntimeError('hosted driver failed')

    def sample(self):
        self.check_deadline()
        target = self.next_capture
        time.sleep(max(0, target - time.monotonic_ns()) / 1e9)
        image, now = self.shot()
        self.next_capture = target + max(1, (now - target) // PERIOD_NS + 1) * PERIOD_NS
        if image.size != SCREEN:
            raise RuntimeError('unexpected display extent')
        image.save(self.frames / f'{len(self.timestamps):04d}.png', compress_level=1)
        self.timestamps.append(now)
        return image

    def capture(self, name, checks):
        def observe():
            qmp(self.qmp, 'screendump', filename=name + '.ppm')
            with Image.open(name + '.ppm') as image:
                if image.size != SCREEN:
                    return None
                for box, top, colors in checks:
                    for i, color in enumerate(colors):
                        x, y = box[0] + i * 80, box[1] + top
                        if image.crop((x, y, x + 80, y + 8)).getcolors(1) != [(640, color)]:
                            return None
            return True
        self.until(name, observe, 5)

    def run(self):
        self.until('two presents', lambda: True if self.log.count(b'[WIN] present accepted bytes=1228800') == 2 else None)
        # The opposite edges are visible regardless of which client started first.
        self.capture('both', [(LEFT, 16, BARS), (RIGHT, 448, BARS[::-1])])
        self.recording = True
        self.next_capture = time.monotonic_ns()
        self.park = (1350, 700)
        self.pause(.65)
        self.click((1000, 350))
        self.pause(.35)
        self.click(titlebar_close('both', RIGHT))
        self.until('right exit', lambda: True if b'[WIN-APP] client=2 exited PASS' in self.log else None, 4)
        self.capture('left', [(LEFT, 16, BARS), (LEFT, 448, BARS)])
        self.pause(.4)
        self.click(titlebar_close('left', LEFT))
        self.until('left exit', lambda: True if b'[WIN-APP] client=1 exited PASS' in self.log else None, 4)
        self.pause(.35)
        if self.log.count(b'[WIN] closed hwnd=1') != 2:
            raise RuntimeError('incomplete surface teardown')


def main():
    work, seconds, _, *command = sys.argv[1:]
    os.chdir(work)
    deadline = time.monotonic() + int(seconds)
    sock = Path('qmp.sock')
    sock.unlink(missing_ok=True)
    with ExitStack() as stack:
        stack.callback(sock.unlink, missing_ok=True)
        out = stack.enter_context(open('qemu.out', 'wb'))
        serial = stack.enter_context(open('serial.log', 'w+b'))
        proc = subprocess.Popen([*command, '-fw_cfg', f'name=opt/fsc/win-epoch,string={time.time_ns() // 1000000}'],
                                stdout=out, stderr=subprocess.STDOUT)
        stack.callback(stop_process, proc)
        stream = qmp_session(proc, stack, deadline)
        frames = stack.enter_context(TemporaryDirectory(prefix='.framebuf-', dir=work))
        recording = Scanout(proc, stream, serial, deadline, Path(frames), None)
        recording.run()
        qmp(stream, 'quit')
        if proc.wait(timeout=5):
            raise RuntimeError('QEMU shutdown failed')
        recording.encode()
    print('PASS: two independent framebuf.dll scanouts, desktop occlusion and close')


if __name__ == '__main__':
    signal.signal(signal.SIGTERM, lambda signo, _: sys.exit(128 + signo))
    main()

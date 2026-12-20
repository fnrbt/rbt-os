"""Drive the outer QEMU only. All guest input must traverse the native desktop."""
from contextlib import ExitStack
import os
from pathlib import Path
import re
import subprocess
import sys
import time

sys.path.insert(0, str(Path(__file__).resolve().parent))
from desktop_live import DesktopProbe, FULL, INITIAL
from qemu_session import qmp_session, stop_process

VIEWPORT = re.compile(r'^\[GFX\] guest viewport (\d+) (\d+) (\d+) (\d+)$', re.M)


class Desktop(DesktopProbe):
    guest_prefix = r'\[G0\] '
    pointer = None

    def viewport(self):
        boxes = VIEWPORT.findall(self.log)
        if not boxes:
            raise RuntimeError('no native compositor viewport')
        return tuple(map(int, boxes[-1]))

    def resize(self, previous, size):
        start = self.update()
        x, y, w, h = self.viewport()
        if FULL in (previous, size):
            self.key('alt', True)
            self.key('ret', True)
            self.key('ret', False)
            self.key('alt', False)
        else:
            # Drag the real native frame grip, rather than issuing a
            # Linux xrandr command or changing the boot-mode fw_cfg.
            self.move_to(x + w - 2, y + h + 1)
            self.button(True)
            self.move_to(x + size[0] - 2, y + size[1] + 1)
            self.button(False)
        self.wait(rf'^\[GFX\] guest viewport \d+ \d+ {size[0]} {size[1]}$', start, 15)
        if FULL not in (previous, size) and self.viewport()[:2] != (x, y):
            raise RuntimeError('drag resize moved the native guest window')

    def move_to(self, x, y):
        # The outer QEMU exposes a relative PS/2 mouse. Rebase against
        # the clipped origin and keep deltas within the packet range.
        def move(dx, dy):
            self.send({'type': 'rel', 'data': {'axis': 'x', 'value': dx}},
                      {'type': 'rel', 'data': {'axis': 'y', 'value': dy}})
            time.sleep(.06)

        if self.pointer is None:
            for _ in range(11):
                move(-100, -100)
            self.pointer = (0, 0)
        dx, dy = x - self.pointer[0], y - self.pointer[1]
        while dx or dy:
            sx, sy = max(-100, min(100, dx)), max(-100, min(100, dy))
            move(sx, sy)
            dx, dy = dx - sx, dy - sy
        self.pointer = x, y

    def move_guest(self, size, x, y):
        vx, vy, w, h = self.viewport()
        if (w, h) != size:
            raise RuntimeError(f'unexpected native viewport {w}x{h}, expected {size}')
        self.move_to(vx + x, vy + y)

    def button(self, down):
        self.send({'type': 'btn', 'data': {'button': 'left', 'down': down}})
        time.sleep(.15)

    def click_frame(self, close=False):
        # Refocus through the native title bar without changing X focus.
        x, y, w, _ = self.viewport()
        self.move_to(x + w - 10 if close else x + 8, y - 10)
        self.button(True)
        self.button(False)

    def prove_focus(self):
        focused = self.command('help')
        self.wait(r'^\[G0\] HV-TYPED-OK$', self.command('proof'), 45)
        if '[CON] $ help' in self.log[focused:]:
            raise RuntimeError('focused guest keyboard input also reached the host console')
        for key, down in (('ctrl', True), ('alt', True), ('esc', True),
                          ('esc', False), ('alt', False), ('ctrl', False)):
            self.key(key, down)
        self.wait(r'\[CON\] commands: help', self.command('help'), 15)
        self.click_frame()

    def scanout(self, image, size):
        x, y, w, h = self.viewport()
        if (w, h) != size or x + w > image.width or y + h > image.height:
            raise RuntimeError(f'wrong or clipped guest viewport {(x, y, w, h)} for {size}')
        return image.crop((x, y, x + w, y + h))

    def exercise(self):
        self.wait(r'^\[HV\] virtio-gpu \+ keyboard \+ tablet$')
        for boot in (1, 2):
            start = self.wait(rf'^\[HV\] guest start, RAM .* boot {boot} free pages=\d+$').end()
            self.wait(r'^\[G0\] HV-DESKTOP-READY$', start)
            if os.environ['INTERACTIVE'] == '1':
                break
            if boot == 2 and os.environ['PERSIST'] == '1':
                self.wait(r'^\[G0\] HV-DESKTOP-PERSIST-OK$', start, 15)
            # Do not race the initial guest reference capture with typed commands.
            self.wait(r'^\[G0\] HV-DESKTOP-LEFT-SHA256 [a-f0-9]{64}$', start, 30)
            if boot == 1:
                resize_start = self.live_resize()
            else:
                self.pointer_probe(INITIAL)
                self.guest('HV-DESKTOP-TERM', self.command('term'), 30)
            if boot == 1 and os.environ['RECORD'] == '1':
                self.wait(r'^\[REC\] started rc=0$', self.command('film'), 60)
                self.shot('record')
            self.prove_focus()
            image = self.compare(f'desktop-{boot}', INITIAL, self.reference(self.command('snap')))
            image.save(self.output / f'desktop-{boot}.png')
            if boot == 1:
                self.check_modes(resize_start)
                if os.environ['RECORD'] == '1':
                    self.wait(r'^\[REC\] DONE rc=0 frames=12 .*file=screen.h264$', start)
                self.wait(r'^\[HV\] guest reboot$', self.command('again'))
            else:
                self.click_frame(close=True)
                self.wait(r'^\[HV\] guest halted with interrupts off \(power off\)$', start, 30)
        self.wait(r'^\[HV\] teardown: free pages before=\d+ after=\d+ guard-tables=\d+ host-cpu-pages=\d+ OK$')


def main(driver=Desktop):
    work, seconds, *command = sys.argv[1:]
    os.chdir(work)
    deadline = time.monotonic() + int(seconds)
    with ExitStack() as stack:
        out = stack.enter_context(open('qemu.out', 'wb'))
        serial = stack.enter_context(open('serial.log', 'w+b'))
        process = subprocess.Popen(command, stdout=out, stderr=subprocess.STDOUT)
        stack.callback(stop_process, process)
        stream = qmp_session(process, stack, deadline)
        desktop = driver(process, stream, serial, deadline, Path.cwd())
        try:
            desktop.exercise()
        except Exception:
            print(desktop.log[-1800:], file=sys.stderr)
            raise
    print('PASS: Linux desktop lifecycle')


if __name__ == '__main__':
    main()

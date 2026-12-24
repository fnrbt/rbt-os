#!/usr/bin/env python3
"""Boot tear-free rootless Win32 with native wm2 SSD titlebars and record a demo."""
from contextlib import ExitStack
from pathlib import Path
import os
import re
import subprocess
import sys
import time
from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parent))
sys.path.insert(0, str(Path(__file__).resolve().parent / 'storage'))
from engine_screen import Drive, LAST, qmp
from qemu_session import qmp_session, stop_process


CAP_PASS = b'RBT CapSymbiosis: PASS (RbtCap + Powerbox + LiveRevoke + DomainNS)'
RL_PASS = b'RBT Rootless: PASS (2 toplevels + popup + zero bleed + resize + destroy)'


class Recorder(Drive):
    def __init__(self, *args):
        super().__init__(*args)
        self.recording = False
        self.stamps = []
        self.next_frame = 0.0
        Path('frames').mkdir(exist_ok=True)

    def update(self):
        super().update()
        if self.recording and time.monotonic() >= self.next_frame:
            image = self.capture()
            stamp = time.monotonic_ns()
            image.save(f'frames/{len(self.stamps):05d}.png', compress_level=2)
            self.stamps.append(stamp)
            self.next_frame = stamp / 1e9 + 0.12

    def capture(self):
        qmp(self.stream, 'screendump', filename=str(LAST))
        with Image.open(LAST) as image:
            return image.copy()

    def save_shot(self, name):
        image = self.capture()
        image.save(name)
        if self.recording:
            stamp = time.monotonic_ns()
            image.save(f'frames/{len(self.stamps):05d}.png', compress_level=2)
            self.stamps.append(stamp)
            self.next_frame = stamp / 1e9 + 0.12
        return image

    def pause(self, seconds):
        end = time.monotonic() + seconds
        self.until('capture interval', lambda: time.monotonic() >= end, seconds + 4, 0.02)

    def click(self, point, button='left'):
        self.move(point)
        self.button(True, button)
        self.button(False, button)

    def drag(self, start, end, steps=20):
        self.move(start)
        self.button(True)
        self.pause(0.15)
        for i in range(1, steps + 1):
            x = start[0] + (end[0] - start[0]) * i // steps
            y = start[1] + (end[1] - start[1]) * i // steps
            self.move((x, y))
            self.pause(0.03)
        self.button(False)
        self.pause(0.4)

    def chord(self, modifier, key):
        def edge(down):
            self.input({'type': 'key', 'data': {'key': {'type': 'qcode', 'data': modifier}, 'down': down}})
            self.drain_ps2()
        edge(True)
        try:
            self.key(key)
        finally:
            edge(False)

    def type_text(self, text):
        shift_map = {
            '!': '1', '@': '2', '#': '3', '$': '4', '%': '5',
            '^': '6', '&': '7', '*': '8', '(': '9', ')': '0',
            '_': 'minus', '+': 'equal', ':': 'semicolon',
        }
        plain_map = {
            ' ': 'spc', '-': 'minus', '=': 'equal', '.': 'dot',
            ',': 'comma', '/': 'slash', ';': 'semicolon', "'": 'apostrophe',
        }
        for ch in text:
            if ch in shift_map:
                self.chord('shift', shift_map[ch])
            elif ch.isupper():
                self.chord('shift', ch.lower())
            elif ch in plain_map:
                self.key(plain_map[ch])
            else:
                self.key(ch)
            self.pause(0.06)

    def origin(self, i):
        return (100, 80) if i == 0 else (1060, 80)

    def ready(self, i, gen=1):
        mark = f'word=0x000000000ce7000{"ab"[i]}'.encode()
        self.until(f'desktop {i} gen {gen}', lambda: self.log.count(mark) >= gen, 60)

    def focus_editor(self, i):
        mark = f'{10 + i}: Desktop: editor click'.encode()
        n = self.log.count(mark)
        x, y = self.origin(i)
        self.click((x + 560, y + 400))
        self.until(f'editor {i} click', lambda: self.log.count(mark) > n, 8)

    def launch(self, i, key, app):
        pat = re.compile(rb'\[COMP-LOG\] %d: Desktop: [^\n]*\\%s\.exe launched pid [1-9][0-9]*\b'
                         % (10 + i, app.encode()))
        start = len(self.log)
        self.key(key)
        self.until(f'desktop {i} {app}', lambda: pat.search(self.log, start), 20)

    def find_tab_for_window(self, x_hint, y_hint):
        # wm2 vertical left tab sits ~14-24px left of window content origin.
        return (x_hint - 14, y_hint + 40)

    def encode(self):
        if len(self.stamps) < 2:
            print('Not enough frames for mp4', flush=True)
            return
        with open('frames/clip.ffconcat', 'w', encoding='ascii') as clip:
            clip.write('ffconcat version 1.0\n')
            for i, stamp in enumerate(self.stamps):
                clip.write(f'file {i:05d}.png\noption framerate 1000\n')
                if i + 1 < len(self.stamps):
                    clip.write(f'duration {(self.stamps[i + 1] - stamp) / 1e9:.9f}\n')
        subprocess.run(['ffmpeg', '-nostdin', '-loglevel', 'error', '-y',
                        '-f', 'concat', '-safe', '0', '-i', 'frames/clip.ffconcat',
                        '-fps_mode', 'passthrough', '-enc_time_base', '1:1000',
                        '-c:v', 'libx264', '-threads', '4', '-crf', '18', '-pix_fmt', 'yuv420p',
                        '-movflags', '+faststart', 'wm2-rootless-nt-demo.mp4'], check=True, timeout=60)


def main():
    workdir, timeout_s, *cmd = sys.argv[1:]
    workdir = Path(workdir)
    os.chdir(workdir)
    timeout_s = float(timeout_s)
    serial_path = workdir / 'serial.log'
    serial_path.write_bytes(b'')
    qmp_path = workdir / 'qmp.sock'
    if qmp_path.exists():
        qmp_path.unlink()

    with ExitStack() as stack:
        proc = subprocess.Popen(cmd, cwd=workdir, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        stack.callback(stop_process, proc)
        serial = stack.enter_context(serial_path.open('rb'))
        deadline = time.monotonic() + timeout_s
        while not qmp_path.exists() and time.monotonic() < deadline:
            if proc.poll() is not None:
                raise RuntimeError(f'QEMU exited before QMP socket (rc={proc.returncode})')
            time.sleep(0.05)
        stream = qmp_session(proc, stack, deadline)
        d = Recorder(proc, stream, serial, deadline)

        print('Waiting for both wm2 SSD rootless NT domains...', flush=True)
        d.ready(0)
        d.ready(1)
        d.until('CAP_PASS x2', lambda: d.log.count(CAP_PASS) >= 2, 10)
        d.until('RL_PASS x2', lambda: d.log.count(RL_PASS) >= 2, 10)
        d.pause(1.8)

        d.recording = True
        d.save_shot('wm2-rootless-01-initial.png')
        print('Saved wm2-rootless-01-initial.png', flush=True)

        # Beat 2: Focus Domain 0's Editor and type
        d.focus_editor(0)
        d.pause(0.4)
        d.type_text('Native wm2 SSD rootless Win32!')
        d.pause(0.8)
        d.save_shot('wm2-rootless-02-typed.png')
        print('Saved wm2-rootless-02-typed.png', flush=True)

        # Beat 3: Launch Calculator, compute 7*6=, drag via wm2 SSD vertical tab to open gray desktop!
        start_len = len(d.log)
        d.launch(0, 'f6', 'calc')
        vp = re.compile(rb'\[GFX\] guest viewport (\d+) (\d+) 252 \d+|\[GFX\] guest viewport (\d+) (\d+) 2\d\d 2\d\d')
        d.until('calc viewport', lambda: vp.search(d.log, start_len), 15)
        m = vp.search(d.log, start_len)
        cx = int(m.group(1) or m.group(3))
        cy = int(m.group(2) or m.group(4))
        print(f'Calc spawned at ({cx}, {cy})', flush=True)
        d.pause(1.2)
        d.type_text('7*6=')
        d.pause(0.8)
        # Drag Calculator smoothly by its wm2 SSD vertical tab to wide-open gray desktop at (780, 620)!
        d.drag(d.find_tab_for_window(cx, cy), (766, 660))
        d.pause(0.8)
        d.save_shot('wm2-rootless-03-calc-wm2-drag.png')
        print('Saved wm2-rootless-03-calc-wm2-drag.png', flush=True)

        # Beat 4: Focus Editor 0, launch Notepad, type (updates title to *Untitled - Notepad), open File menu!
        d.focus_editor(0)
        d.pause(0.4)
        d.launch(0, 'f7', 'notepad')
        d.pause(1.8)
        d.type_text('Tear-free wm2 SSD!')
        d.pause(0.8)
        d.chord('alt', 'f')
        d.pause(1.2)
        d.save_shot('wm2-rootless-04-notepad-menu.png')
        print('Saved wm2-rootless-04-notepad-menu.png', flush=True)
        d.key('esc')
        d.pause(0.5)

        # Beat 5: Focus Domain 1 on the right and launch Calculator there too
        d.focus_editor(1)
        d.pause(0.4)
        d.type_text('Domain 1 isolated!')
        d.pause(0.6)
        d.launch(1, 'f6', 'calc')
        d.pause(1.6)
        d.type_text('1337+42=')
        d.pause(1.5)
        d.save_shot('wm2-rootless-05-dual-domain.png')
        print('Saved wm2-rootless-05-dual-domain.png', flush=True)

        d.recording = False
        d.encode()
        print(f'Encoded wm2-rootless-nt-demo.mp4 with {len(d.stamps)} frames', flush=True)

        cap_n = d.log.count(CAP_PASS)
        rl_n = d.log.count(RL_PASS)
        creates = re.findall(rb'\[COMP-LOG\] [^\n]*\[ROOTLESS\] CREATE[^\n]*', d.log)
        viewports = re.findall(rb'\[GFX\] guest viewport[^\n]*', d.log)
        print(f'SUMMARY: CAP_PASS={cap_n} RL_PASS={rl_n} CREATE={len(creates)} VIEWPORTS={len(viewports)}', flush=True)
        for line in viewports[:20]:
            print(line.decode('ascii', 'replace'), flush=True)


if __name__ == '__main__':
    main()

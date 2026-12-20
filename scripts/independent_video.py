#!/usr/bin/env python3
"""Record and prove the live independent Win32 converter beside CapClock."""
from contextlib import ExitStack
import os
from pathlib import Path
import shutil
import signal
import subprocess
import sys
from tempfile import TemporaryDirectory
import time

# The app launchers use python3 -IB (which omits the script directory).
sys.path.insert(0, str(Path(__file__).resolve().parent))
from PIL import Image
from windows_apps_video import CLOCK_CLIENT, glyph_match, paint_text
from engine_screen import FRAME, TITLE
from win_exec_check import motif_frame
from windows_apps_video import (
    CLIENT, CLIP_NS, PERIOD_NS, SCREEN, Recording, client_origins, clock_seconds,
    movie_crop, qmp, qmp_session, region, stop_process, titlebar_close,
)

BACKGROUND = (34, 53, 76)
CARD = (18, 32, 49)
LABEL = (165, 204, 222)
RESULT = (139, 238, 219)
WHITE = (237, 247, 253)
WITNESSES = ('before', 'clicked', 'typed', 'swapped', 'edited', 'reset',
             'clock', 'closing', 'survivor', 'closed', 'last')
EXIT_MARKERS = tuple(f'[WIN-APP] client={i} exited PASS'.encode() for i in (1, 2))


class ConverterRecording(Recording):
    def __init__(self, proc, stream, serial, deadline, frames):
        super().__init__(proc, stream, serial, deadline, frames, None)
        self.glyphs = {}
        for ink, paper in ((WHITE, BACKGROUND), (LABEL, CARD), (RESULT, CARD)):
            face = self.glyphs[ink, paper] = {}
            for code in range(32, 127):
                image = Image.new('RGB', (8, 16), paper)
                paint_text(image, chr(code), (0, 0), (8, 16), ink)
                face[image.tobytes()] = chr(code)

    def text(self, image, grant, dx, dy, columns, ink, paper):
        face = self.glyphs[ink, paper]
        text = []
        for i in range(columns):
            pixels = image.crop(region(grant, dx + 8 * i, dy, 8, 16)).tobytes()
            char = face.get(pixels)
            if char is None:
                char = next((ch for mask, ch in face.items() if glyph_match(pixels, mask)), None)
                if char is None:
                    return None
            text.append(char)
        return ''.join(text).rstrip()

    def distance_state(self, image, grant):
        return (
            self.text(image, grant, 20, 38, 16, LABEL, CARD),
            self.text(image, grant, 20, 57, 10, LABEL, CARD),
            self.text(image, grant, 172, 38, 16, LABEL, CARD),
            self.text(image, grant, 172, 57, 11, RESULT, CARD),
        )

    def initial_apps(self, image):
        grants = client_origins(image)
        if len(grants) != 2:
            return None
        for converter, clock in (grants, grants[::-1]):
            if (clock_seconds(image, clock) is None or
                    self.text(image, converter, 12, 5, 18, WHITE, BACKGROUND) != 'Distance converter'):
                continue
            pid = self.text(image, converter, 228, 5, 10, WHITE, BACKGROUND)
            if (pid and pid.isascii() and pid.isdecimal() and int(pid) > 0 and
                    self.distance_state(image, converter) == ('Miles (mi)', '0', 'Kilometers (km)', '0.000')):
                return converter, clock
        return None

    def sample(self):
        # Use the shared recorder's scanout cadence, not MineSprites' timer.
        self.check_deadline()
        target = self.next_capture
        time.sleep(max(0, target - time.monotonic_ns()) / 1e9)
        image, now = self.shot()
        self.next_capture = target + max(1, (now - target) // PERIOD_NS + 1) * PERIOD_NS
        if image.size != SCREEN or image.mode != 'RGB':
            raise RuntimeError(f'unexpected scanout: {image.mode} {image.size}')
        image.crop(self.crop).save(self.frames / f'{len(self.timestamps):04d}.png')
        self.timestamps.append(now)
        clock = clock_seconds(image, self.clock)
        if clock is not None and clock not in self.clock_patterns:
            self.clock_patterns.add(clock)
            if len(self.clock_patterns) == 3:
                self.witness('clock')
        return image

    def press(self, key):
        for down in (True, False):
            qmp(self.qmp, 'input-send-event', events=[{
                'type': 'key', 'data': {'key': {'type': 'qcode', 'data': key}, 'down': down},
            }])
            self.pause(.07)

    def verify_conversion(self, amount, result, reverse=False, witness=None):
        units = ('Kilometers (km)', 'Miles (mi)') if reverse else ('Miles (mi)', 'Kilometers (km)')
        expected = (units[0], amount, units[1], result)
        self.observe(f'{amount} {units[0]} → {result} {units[1]}',
                     lambda image: True if self.distance_state(image, self.converter) == expected else None, 3)
        if witness:
            self.witness(witness)
            self.pause(.65)

    def check_viewport(self):
        x, y = self.converter
        def drag(start, end):
            self.move(start)
            self.button(True)
            time.sleep(.1)
            self.move(end)
            self.button(False)
            self.move((0, 0))

        def restored(origin):
            return self.initial_apps(self.shot()[0]) == (origin, self.clock) or None

        def framed(origin, width, height):
            image = self.shot()[0]
            left, top = origin
            return (self.text(image, origin, 12, 5, 18, WHITE, BACKGROUND) == 'Distance converter'
                    and motif_frame(image, origin, (width, height))
                    and image.getpixel((left + width - 20, top + height - 20)) == BACKGROUND) or None

        # Move away from the clock so its left bevel remains unshaded.
        moved = x - 32, y + 24
        drag((x + 48, y - 10), (x + 16, y + 14))
        self.until('dragged converter and live sibling', lambda: restored(moved), 5)
        x, y = moved
        grip = (x + CLIENT[0] + 1, y + CLIENT[1] + 1)
        grown = (grip[0] + 32, grip[1] + 24)
        drag(grip, grown)
        self.until('repainted larger client', lambda: framed(moved, CLIENT[0] + 32, CLIENT[1] + 24), 5)
        drag(grown, grip)
        self.until('restored viewport', lambda: restored(moved), 5)
        self.click((x + CLIENT[0] - 10, y - 11))
        self.until('maximized converter', lambda: framed((FRAME, TITLE), SCREEN[0] - 2 * FRAME,
                                                        SCREEN[1] - TITLE - FRAME), 5)
        self.click((SCREEN[0] - FRAME - 10, TITLE - 11))
        self.until('restored converter and unobscured sibling', lambda: restored(moved), 5)
        self.converter = moved

    def run(self):
        self.until('native PS/2 mouse', lambda: b'[PS2] mouse ready' in self.log or None)
        self.move((0, 0))
        self.converter, self.clock = self.until(
            'Distance converter and CapClock in two decorated grants',
            lambda: self.initial_apps(self.shot()[0]), interval=.2)
        self.park = (0, 0)
        self.check_viewport()
        self.crop = movie_crop((self.converter, self.clock))
        self.park = (self.converter[0] + 4, self.converter[1] + 176)
        self.recording = True
        self.next_capture = time.monotonic_ns()
        self.sample()
        self.witness('before')
        self.pause(.7)

        x, y = self.converter
        self.click((x + 42, y + 141))
        self.verify_conversion('1', '1.609', witness='clicked')
        for key in ('2', 'dot', '5'):
            self.press(key)
        self.verify_conversion('12.5', '20.117', witness='typed')

        self.click((x + 254, y + 95))
        self.verify_conversion('12.5', '7.767', reverse=True, witness='swapped')
        self.press('backspace')
        self.verify_conversion('12.', '7.456', reverse=True, witness='edited')
        self.press('tab')
        self.verify_conversion('12.', '19.312')
        self.press('delete')
        self.verify_conversion('0', '0.000', witness='reset')

        while self.timestamps[-1] - self.timestamps[0] < CLIP_NS:
            self.sample()
        elapsed = self.timestamps[-1] - self.timestamps[0]
        spacing = max(b - a for a, b in zip(self.timestamps, self.timestamps[1:]))
        if elapsed > 15_000_000_000 or spacing > 500_000_000:
            raise RuntimeError('scanout sampling did not produce a regular 10–15 second clip')
        if len(self.clock_patterns) < 3:
            raise RuntimeError('CapClock seconds did not show three distinct glyph patterns')
        print(f'Captured {len(self.timestamps)} scanouts in {elapsed / 1e9:.2f}s; '
              'mouse and PS/2 keyboard changed exact converter values and units; CapClock ticked', flush=True)
        self.recording = False
        self.close_apps()

    def close_apps(self):
        def exits():
            return sum(marker in self.log for marker in EXIT_MARKERS)

        self.update()
        if exits():
            raise RuntimeError('an application exited before its titlebar close')
        self.shot()
        self.witness('closing')
        self.click(titlebar_close('apps-closing', region(self.converter, 0, 0, *CLIENT)))
        self.until('converter exit', lambda: True if exits() == 1 else None, 15)

        def survivor():
            image, _ = self.shot()
            if client_origins(image) == [self.clock]:
                return clock_seconds(image, self.clock)
            return None

        initial = self.until('live CapClock after converter exit', survivor, 5)
        self.until('CapClock ticks after converter exit',
                   lambda: True if (current := survivor()) is not None and current != initial else None, 5)
        self.witness('survivor')
        self.click(titlebar_close('apps-survivor', region(self.clock, 0, 0, *CLOCK_CLIENT)))
        self.until('both application exit records', lambda: True if exits() == 2 else None, 15)
        self.until('both windows retired', lambda: not client_origins(self.shot()[0]) or None, 5)
        self.witness('closed')
        print('PASS: both application message loops exited via their native titlebar close buttons', flush=True)


def main():
    work, seconds, _sprites, *command = sys.argv[1:]
    os.chdir(work)
    if not shutil.which('ffmpeg'):
        raise RuntimeError('ffmpeg is required')
    for name in ('apps.mp4', 'apps.gif', 'apps-frames.tsv', *(f'apps-{s}.ppm' for s in WITNESSES)):
        Path(name).unlink(missing_ok=True)
    deadline = time.monotonic() + int(seconds)
    socket = Path('qmp.sock')
    socket.unlink(missing_ok=True)
    with TemporaryDirectory(prefix='.apps-', dir=work) as frames:
        with ExitStack() as stack:
            stack.callback(socket.unlink, missing_ok=True)
            out = stack.enter_context(open('qemu.out', 'wb'))
            serial = stack.enter_context(open('serial.log', 'w+b'))
            epoch_ms = time.time_ns() // 1_000_000
            proc = subprocess.Popen([*command, '-fw_cfg', f'name=opt/fsc/win-epoch,string={epoch_ms}'],
                                    stdout=out, stderr=subprocess.STDOUT)
            stack.callback(stop_process, proc)
            stream = qmp_session(proc, stack, deadline)
            recording = ConverterRecording(proc, stream, serial, deadline, Path(frames))
            try:
                recording.run()
            except (OSError, RuntimeError):
                if recording.scanout.is_file():
                    recording.witness('last')
                raise
            qmp(stream, 'quit')
            if proc.wait(timeout=5) != 0:
                raise RuntimeError(f'QEMU shutdown failed (rc={proc.returncode})')
        recording.encode()
    print(f'PASS: {work}/apps.mp4 and apps.gif (with original PPM evidence and frame timestamps)')


if __name__ == '__main__':
    signal.signal(signal.SIGTERM, lambda signo, _: sys.exit(128 + signo))
    try:
        main()
    except (OSError, RuntimeError, ValueError, subprocess.SubprocessError) as exc:
        sys.exit(f'Independent app video: {exc} (see {sys.argv[1]}/serial.log and qemu.out)')

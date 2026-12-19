#!/usr/bin/env python3
"""Record exact stock Calculator LCD values driven by the native PS/2 mouse."""
from contextlib import ExitStack
import os
from pathlib import Path
import shutil
import signal
import subprocess
import sys
from tempfile import TemporaryDirectory
import time

from PIL import Image

# The app launcher uses python3 -IB, which omits the script directory.
sys.path.insert(0, str(Path(__file__).resolve().parent))
from windows_apps_video import glyph_match, paint_text
from windows_apps_video import (
    CLIENT, CLIP_NS, CLOCK_CLIENT, PERIOD_NS, SCREEN, Recording, client_origins,
    clock_seconds, movie_crop, qmp, qmp_session, region, stop_process, titlebar_close,
)

WITNESSES = ('before', 'seven', 'five', 'result', 'clear', 'clock', 'closing',
             'survivor', 'closed', 'last')
CALC_EXIT = b'[WIN-APP] client=1 exited PASS'
CLOCK_EXIT = b'[WIN-APP] client=2 exited PASS'
APP_FAILURES = (b'[WIN-APP] client=1 failed', b'[WIN-APP] client=2 failed')

# Standard en-US Calc dialog (RT_DIALOG 102) is 169×128 DLU at an 8×16
# base. Its body starts below the caption and menu within the centered dialog.
DLU_PX = 2
CHROME_HEIGHT = 18 + 16
DIALOG_BODY = ((CLIENT[0] - 169 * DLU_PX) // 2,
               (CLIENT[1] - 128 * DLU_PX - CHROME_HEIGHT) // 2 + CHROME_HEIGHT)
KEYS = {'7': (48, 54), '+': (126, 114), '5': (74, 74), '=': (152, 114), 'C': (143, 32)}


def _dialog_point(x, y):
    left, top = DIALOG_BODY
    return left + x * DLU_PX, top + y * DLU_PX


# IDC_TEXT_OUTPUT is at (5, 1) with size 159×14 DLU.
LCD_RECT = (*_dialog_point(5, 1), *_dialog_point(164, 15))
GLYPH = (8, 16)
WHITE = (255, 255, 255)
BLACK = (0, 0, 0)


def button(grant, key):
    x, y = grant
    dx, dy = _dialog_point(*KEYS[key])
    return x + dx, y + dy


def lcd_mask(text):
    left, top, right, bottom = LCD_RECT
    width, height = right - left - 2, bottom - top - 2  # one-pixel client edge
    cell_w, cell_h = GLYPH
    mask = Image.new('RGB', (width, height), WHITE)
    x = width - len(text) * cell_w  # SS_RIGHT aligns to the child client edge
    y = (height - cell_h) // 2
    paint_text(mask, text, (x, y), GLYPH, BLACK)
    return mask.tobytes()


class CalculatorRecording(Recording):
    def __init__(self, proc, stream, serial, deadline, frames):
        super().__init__(proc, stream, serial, deadline, frames, None)
        self.lcd_masks = {text: lcd_mask(text) for text in ('0.', '7.', '5.', '12.')}

    def update(self):
        super().update()
        if any(marker in self.log for marker in APP_FAILURES):
            raise RuntimeError('Windows application owner reported failure')

    def shot(self):
        image, now = super().shot()
        if image.size != SCREEN or image.mode != 'RGB':
            raise RuntimeError(f'unexpected scanout: {image.mode} {image.size}')
        return image, now

    def has_value(self, image, grant, value):
        x, y = grant
        left, top, right, bottom = LCD_RECT
        lcd = image.crop((x + left + 1, y + top + 1, x + right - 1, y + bottom - 1))
        return glyph_match(lcd.tobytes(), self.lcd_masks[value])

    def initial_apps(self):
        image, _ = self.shot()
        grants = sorted(client_origins(image))
        if len(grants) != 2:
            return None
        calc, clock = grants
        if (calc[0] + CLIENT[0] <= clock[0] and self.has_value(image, calc, '0.')
                and clock_seconds(image, clock) is not None):
            return calc, clock
        return None

    def sample(self):
        self.check_deadline()
        target = self.next_capture
        time.sleep(max(0, target - time.monotonic_ns()) / 1e9)
        image, now = self.shot()
        self.next_capture = target + max(1, (now - target) // PERIOD_NS + 1) * PERIOD_NS
        image.crop(self.crop).save(self.frames / f'{len(self.timestamps):04d}.png')
        self.timestamps.append(now)
        clock = clock_seconds(image, self.clock)
        if clock is not None and clock not in self.clock_patterns:
            self.clock_patterns.add(clock)
            if len(self.clock_patterns) == 3:
                self.witness('clock')
        return image

    def press_value(self, key, value, witness):
        self.click(button(self.calc, key))
        self.observe(f'LCD {value!r} after the {key} button',
                     lambda image: True if self.has_value(image, self.calc, value) else None, 3)
        self.witness(witness)
        self.pause(.65)

    def run(self):
        self.until('native PS/2 mouse', lambda: b'[PS2] mouse ready' in self.log or None)
        self.move((0, 0))
        self.calc, self.clock = self.until('standard Calculator left of CapClock', self.initial_apps, interval=.2)
        self.crop = movie_crop((self.calc, self.clock))
        self.park = (self.calc[0] + DIALOG_BODY[0] - 12, self.calc[1] + CLIENT[1] // 2)
        self.recording = True
        self.next_capture = time.monotonic_ns()
        self.sample()
        self.witness('before')
        self.pause(.7)

        self.press_value('7', '7.', 'seven')
        self.click(button(self.calc, '+'))
        self.press_value('5', '5.', 'five')
        self.press_value('=', '12.', 'result')
        self.press_value('C', '0.', 'clear')
        while self.timestamps[-1] - self.timestamps[0] < CLIP_NS:
            self.sample()
        elapsed = self.timestamps[-1] - self.timestamps[0]
        spacing = max(b - a for a, b in zip(self.timestamps, self.timestamps[1:]))
        if elapsed > 15_000_000_000 or spacing > 500_000_000:
            raise RuntimeError('scanout sampling did not produce a regular 10–15 second clip')
        if len(self.clock_patterns) < 3:
            raise RuntimeError('CapClock seconds did not show three distinct glyph patterns')
        print(f'Captured {len(self.timestamps)} scanouts in {elapsed / 1e9:.2f}s; '
              'PS/2 mouse produced exact Calculator LCD 7 + 5 = 12 and cleared to 0; CapClock ticked', flush=True)
        self.recording = False
        self.close_apps()

    def close_apps(self):
        self.update()
        if CALC_EXIT in self.log or CLOCK_EXIT in self.log:
            raise RuntimeError('an application exited before its titlebar close')
        self.shot()
        self.witness('closing')
        self.click(titlebar_close('apps-closing', region(self.calc, 0, 0, *CLIENT)))
        self.until('Calculator message-loop exit', lambda: CALC_EXIT in self.log or None, 15)
        if CLOCK_EXIT in self.log:
            raise RuntimeError('CapClock exited before its titlebar close')

        def survivor():
            image, _ = self.shot()
            if client_origins(image) == [self.clock]:
                return clock_seconds(image, self.clock)
            return None

        initial = self.until('live CapClock after Calculator closed', survivor, 5)
        self.until('CapClock ticks after Calculator closed',
                   lambda: True if (current := survivor()) is not None and current != initial else None, 5)
        self.witness('survivor')
        self.click(titlebar_close('apps-survivor', region(self.clock, 0, 0, *CLOCK_CLIENT)))
        self.until('CapClock message-loop exit', lambda: CLOCK_EXIT in self.log or None, 15)
        self.until('both windows retired', lambda: not client_origins(self.shot()[0]) or None, 5)
        self.witness('closed')
        print('PASS: Calculator and CapClock exited via their native titlebar buttons', flush=True)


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
            recording = CalculatorRecording(proc, stream, serial, deadline, Path(frames))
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
        sys.exit(f'Calculator video: {exc} (see {sys.argv[1]}/serial.log and qemu.out)')

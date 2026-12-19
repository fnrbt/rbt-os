#!/usr/bin/env python3
"""Prove stock Character Map grid navigation and clipboard copy beside CapClock."""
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

# The en-US IDD_CHARMAP template is 292×224 DLU with an 8×16 base.
# ChangeView puts it at the root origin above a 16 px status bar.
DLU_PX = 2
ROOT_WIDTH, ROOT_HEIGHT = 292 * DLU_PX, 224 * DLU_PX + 16
DIALOG_ORIGIN = ((CLIENT[0] - ROOT_WIDTH) // 2, (CLIENT[1] - ROOT_HEIGHT) // 2)


def dialog_rect(x, y, w, h):
    left, top = DIALOG_ORIGIN
    return left + x * DLU_PX, top + y * DLU_PX, w * DLU_PX, h * DLU_PX


MAP_RECT = dialog_rect(20, 22, 266, 156)
COLUMNS, ROWS = 20, 10
CELL = ((MAP_RECT[2] - 12) // COLUMNS, MAP_RECT[3] // ROWS)  # 12 px vertical scrollbar
ZOOM_MARGIN = (25, 15)
EDIT_RECT = dialog_rect(74, 186, 114, 13)
SELECT_RECT = dialog_rect(194, 186, 44, 13)
COPY_RECT = dialog_rect(242, 186, 44, 13)
GRID_FONT = (9, 19)   # 96 DPI / 5, then half-height fixed pitch
ZOOM_FONT = (24, 48)  # 96 DPI / 2, then half-height fixed pitch
EDIT_FONT = (8, 16)
GRID_PROBES = 'ABQZgk'
CLICKED, SELECTED = 'A', 'B'
BLACK, WHITE = (0, 0, 0), (255, 255, 255)
EDGE, CARET = (128, 128, 128), (16, 16, 16)
WITNESSES = ('before', 'grid-click', 'grid-key', 'selected', 'erased', 'pasted', 'clock',
             'closing', 'survivor', 'closed', 'last')
CHARMAP_EXIT = b'[WIN-APP] client=1 exited PASS'
CLOCK_EXIT = b'[WIN-APP] client=2 exited PASS'
APP_FAILURES = (b'[WIN-APP] client=1 failed', b'[WIN-APP] client=2 failed')


def cell_rect(char):
    # The Unicode grid starts at '!' and the installed raster face covers this run.
    row, col = divmod(ord(char) - ord('!'), COLUMNS)
    x, y, _, _ = MAP_RECT
    w, h = CELL
    return x + 1 + col * w, y + 1 + row * h, w + 1, h + 1


def zoom_rect(char):
    x, y, w, h = cell_rect(char)
    mx, my = ZOOM_MARGIN
    return x - mx, y - my, w + 2 * mx, h + 2 * my


def glyph_box(char, rect, font):
    _, _, w, h = rect
    image = Image.new('RGB', (w, h), BLACK)
    image.paste(WHITE, (1, 1, w - 1, h - 1))
    fw, fh = font
    x, y = (w - fw) // 2, (h - fh) // 2
    # The default opaque DC also clears the clipped glyph background.
    image.paste(WHITE, (x, y, x + fw, y + fh))
    paint_text(image, char, (x, y), font, BLACK)
    return image.tobytes()


def edit_bitmaps(text):
    _, _, w, h = EDIT_RECT
    fw, fh = EDIT_FONT
    image = Image.new('RGB', (w, h), WHITE)
    image.paste(EDGE, (0, 0, w, 1))
    image.paste(EDGE, (0, 0, 1, h))
    y = (h - fh) // 2  # single-line RichEdit centers the text inside its edge
    paint_text(image, text, (3, y), EDIT_FONT, BLACK)
    unfocused = image.tobytes()
    x = 3 + len(text) * fw
    image.paste(CARET, (x, y + 2, x + 1, y + fh - 2))
    return unfocused, image.tobytes()


def center(grant, rect):
    x, y, w, h = rect
    return grant[0] + x + w // 2, grant[1] + y + h // 2


class CharMapRecording(Recording):
    def __init__(self, proc, stream, serial, deadline, frames):
        super().__init__(proc, stream, serial, deadline, frames, None)
        self.grid = {cell_rect(ch): glyph_box(ch, cell_rect(ch), GRID_FONT) for ch in GRID_PROBES}
        self.zooms = {ch: glyph_box(ch, zoom_rect(ch), ZOOM_FONT) for ch in (CLICKED, SELECTED)}
        self.edits = {text: edit_bitmaps(text) for text in ('', SELECTED)}

    def update(self):
        super().update()
        if any(marker in self.log for marker in APP_FAILURES):
            raise RuntimeError('Windows application owner reported failure')

    def shot(self):
        image, now = super().shot()
        if image.size != SCREEN or image.mode != 'RGB':
            raise RuntimeError(f'unexpected scanout: {image.mode} {image.size}')
        return image, now

    @staticmethod
    def bitmap(image, grant, rect):
        return image.crop(region(grant, *rect)).tobytes()

    def initial_apps(self):
        image, _ = self.shot()
        grants = sorted(client_origins(image))
        if len(grants) != 2:
            return None
        left, right = grants
        if (left[0] + CLIENT[0] <= right[0] and clock_seconds(image, right) is not None
                and self.bitmap(image, left, EDIT_RECT) in self.edits['']
                and all(glyph_match(self.bitmap(image, left, rect), pixels) for rect, pixels in self.grid.items())):
            return left, right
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

    def key_event(self, key, down):
        qmp(self.qmp, 'input-send-event', events=[{
            'type': 'key', 'data': {'key': {'type': 'qcode', 'data': key}, 'down': down},
        }])
        self.pause(.07)

    def press(self, key):
        self.key_event(key, True)
        self.key_event(key, False)

    def verify(self, label, predicate, witness, hold=.65):
        self.observe(label, lambda image: True if (
            clock_seconds(image, self.clock) is not None and predicate(image)
        ) else None, 4)
        self.witness(witness)
        self.pause(hold)

    def verify_zoom(self, text, witness):
        self.verify(f'magnified glyph {text!r}', lambda image:
                    glyph_match(self.bitmap(image, self.charmap, zoom_rect(text)), self.zooms[text]), witness)

    def verify_edit(self, text, witness):
        self.verify(f'Characters to copy showing {text!r}', lambda image:
                    any(glyph_match(self.bitmap(image, self.charmap, EDIT_RECT), mask)
                        for mask in self.edits[text]), witness)

    def run(self):
        self.until('native PS/2 keyboard and mouse', lambda: True if (
            b'[PS2] keyboard ready' in self.log and b'[PS2] mouse ready' in self.log
        ) else None)
        self.park = (0, 0)
        self.move(self.park)
        self.charmap, self.clock = self.until('Character Map glyph grid left of CapClock', self.initial_apps, interval=.2)
        self.crop = movie_crop((self.charmap, self.clock))
        self.recording = True
        self.next_capture = time.monotonic_ns()
        self.sample()
        self.witness('before')
        self.pause(.7)

        self.click(center(self.charmap, cell_rect(CLICKED)))
        self.verify_zoom(CLICKED, 'grid-click')
        self.press('right')
        self.verify_zoom(SELECTED, 'grid-key')
        self.click(center(self.charmap, SELECT_RECT))
        self.verify_edit(SELECTED, 'selected')
        self.click(center(self.charmap, COPY_RECT))

        # Copy can leave the screen unchanged. Prove it via the actual edit:
        # erase the one selected glyph, then recover it solely via Ctrl+V.
        self.click(center(self.charmap, EDIT_RECT))
        self.press('end')
        self.press('backspace')
        self.verify_edit('', 'erased')
        self.key_event('ctrl', True)
        self.press('v')
        self.key_event('ctrl', False)
        self.verify_edit(SELECTED, 'pasted')

        while self.timestamps[-1] - self.timestamps[0] < CLIP_NS:
            self.sample()
        elapsed = self.timestamps[-1] - self.timestamps[0]
        spacing = max(b - a for a, b in zip(self.timestamps, self.timestamps[1:]))
        if elapsed > 15_000_000_000 or spacing > 500_000_000:
            raise RuntimeError('scanout sampling did not produce a regular 10–15 second clip')
        if len(self.clock_patterns) < 3:
            raise RuntimeError('CapClock seconds did not show three distinct glyph patterns')
        print(f'Captured {len(self.timestamps)} scanouts in {elapsed / 1e9:.2f}s; '
              f'PS/2 mouse selected {CLICKED}, Right moved to {SELECTED}, and Select/Copy/Ctrl+V proved {SELECTED}; '
              'CapClock ticked', flush=True)
        self.recording = False
        self.close_apps()

    def close_apps(self):
        self.update()
        if CHARMAP_EXIT in self.log or CLOCK_EXIT in self.log:
            raise RuntimeError('an application exited before its titlebar close')
        self.shot()
        self.witness('closing')
        self.click(titlebar_close('apps-closing', region(self.charmap, 0, 0, *CLIENT)))
        self.until('Character Map exit', lambda: True if CHARMAP_EXIT in self.log else None, 15)
        if CLOCK_EXIT in self.log:
            raise RuntimeError('CapClock exited before its titlebar close')

        def survivor():
            image, _ = self.shot()
            if client_origins(image) == [self.clock]:
                return clock_seconds(image, self.clock)
            return None

        initial = self.until('live CapClock after Character Map exit', survivor, 5)
        self.until('CapClock ticks after Character Map exit',
                   lambda: True if (current := survivor()) is not None and current != initial else None, 5)
        self.witness('survivor')
        self.click(titlebar_close('apps-survivor', region(self.clock, 0, 0, *CLOCK_CLIENT)))
        self.until('CapClock exit', lambda: True if CLOCK_EXIT in self.log else None, 15)
        self.until('both windows retired', lambda: not client_origins(self.shot()[0]) or None, 5)
        self.witness('closed')
        print('PASS: Character Map and CapClock exited through their native titlebar buttons', flush=True)


def main():
    work, seconds, _sprites, *command = sys.argv[1:]
    work = Path(work).resolve()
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
            recording = CharMapRecording(proc, stream, serial, deadline, Path(frames))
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
        sys.exit(f'Character Map video: {exc} (see {sys.argv[1]}/serial.log and qemu.out)')

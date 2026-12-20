#!/usr/bin/env python3
"""Record stock Notepad editing and grip resizing through PS/2 beside CapClock."""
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
from composit_qmp import active
from engine_screen import FRAME, TITLE
from win_exec_check import motif_frame
from windows_apps_video import glyph_match, paint_text
from windows_apps_video import (
    CLIENT, CLIP_NS, CLOCK_CLIENT, PERIOD_NS, SCREEN,
    Recording, client_origins, clock_seconds, movie_crop, qmp, qmp_session,
    region, stop_process, titlebar_close,
)

NOTEPAD_ORIGIN, CLOCK_ORIGIN = (96, 96), (1040, 168)
SHRUNK_CLIENT = (640, 460)
TEXT = 'Hello 42'
WITNESSES = ('before', 'typed', 'save', 'new', 'open', 'reopened', 'shrunk-drag', 'shrunk',
             'edited', 'restored-drag', 'restored', 'reset', 'clock', 'closing', 'discard',
             'survivor', 'closed', 'last')
NOTEPAD_EXIT = b'[WIN-APP] client=1 exited PASS'
CLOCK_EXIT = b'[WIN-APP] client=2 exited PASS'
APP_FAILURES = (b'[WIN-APP] client=1 failed', b'[WIN-APP] client=2 failed')
BLACK, WHITE = (0, 0, 0), (255, 255, 255)

# The menu takes the first 16 pixels of the grant. Notepad's EDIT starts at
# the client origin and has WS_EX_CLIENTEDGE; its 10 point font is 13 px at 96 DPI.
MENU_HEIGHT = 16
MENU_PAPER, MENU_INK = (222, 222, 222), (24, 24, 24)
MENU_ITEMS = (('File', 0), ('Edit', 0), ('Format', 1), ('View', 0), ('Help', 0))
EDIT_CELL = (6, 13)
EDIT_X = 3
EDIT_WIDTH = 256
EDIT_HEIGHT = 1 + 2 * EDIT_CELL[1]
EDGE = (128, 128, 128)
CARET = (16, 16, 16)
SCROLL_WIDTH, STATUS_HEIGHT = 12, 16
SCROLL_TRACK, CONTROL_GRAY = (224, 224, 224), (192, 192, 192)

# The file pickers and the discard MessageBoxW center the same 280×120
# panel in Notepad's restored content area, below the menu.
PANEL_X = (CLIENT[0] - 280) // 2
PANEL_Y = MENU_HEIGHT + (CLIENT[1] - MENU_HEIGHT - 120) // 2
PROMPT_CAPTION = (PANEL_X + 1, PANEL_Y + 1, 278, 18)
PROMPT_BLUE = (24, 68, 117)
NO_BUTTON = (PANEL_X + 110, PANEL_Y + 90, 60, 20)
BUTTON_EDGE, BUTTON_PAPER = (96, 96, 96), (231, 231, 231)


def menu_bitmap(width):
    """Match the stock Notepad menu resources, including mnemonic underlines."""
    image = Image.new('RGB', (width, MENU_HEIGHT), MENU_PAPER)
    x = 2 + 7
    for label, accelerator in MENU_ITEMS:
        paint_text(image, label, (x, 0), (8, 16), MENU_INK)
        start = x + accelerator * 8
        image.paste(MENU_INK, (start, 13, start + 8, 14))
        x += len(label) * 8 + 14
    return image.tobytes()


def edit_masks(text):
    """Check text, background, and surrounding blank space, with or without the caret."""
    image = Image.new('RGB', (EDIT_WIDTH, EDIT_HEIGHT), WHITE)
    image.paste(EDGE, (0, 0, EDIT_WIDTH, 1))
    image.paste(EDGE, (0, 1, 1, EDIT_HEIGHT))
    paint_text(image, text, (EDIT_X, 1), EDIT_CELL, BLACK)
    unmarked = image.tobytes()
    x = EDIT_X + len(text) * EDIT_CELL[0]
    image.paste(CARET, (x, 3, x + 1, EDIT_CELL[1] - 1))
    return unmarked, image.tobytes()


def no_button_bitmap():
    _, _, w, h = NO_BUTTON
    image = Image.new('RGB', (w, h), BUTTON_EDGE)
    image.paste(BUTTON_PAPER, (1, 1, w - 1, h - 1))
    paint_text(image, 'No', ((w - 16) // 2, (h - 16) // 2), (8, 16), BLACK)
    return image.tobytes()


def caption_bitmap(text):
    _, _, w, h = PROMPT_CAPTION
    image = Image.new('RGB', (w, h), PROMPT_BLUE)
    paint_text(image, text, (5, 1), (8, 16), WHITE)
    return image.tobytes()


def solid(image, box, color):
    patch = image.crop(box)
    return patch.getcolors(1) == [(patch.width * patch.height, color)]


def grip_point(origin, size):
    # Both axes must be in the five-pixel border to grab the Motif corner.
    return origin[0] + size[0] + 1, origin[1] + size[1] + 1


def frame_shows(image, origin, size):
    x, y, right, bottom = region(origin, 0, 0, *size)
    left, top = x - FRAME, y - TITLE
    outer_right, outer_bottom = right + FRAME, bottom + FRAME
    if not motif_frame(image, origin, size):
        return False
    # Check the rails on all four edges, the lower resize segments and the
    # transition to shadow. The pointer covers only the extreme corner.
    if active(image, origin):
        highlight, base = (137, 165, 203), (85, 136, 204)
        upper_left = base
        if image.getpixel((right + 1, bottom - 19)) != (71, 90, 116):
            return False
    else:
        highlight, base = (157, 157, 157), (111, 111, 111)
        upper_left = (90, 90, 90)  # Motif's inactive 36-pixel inset strip

    def shadow(box):
        # Neither the title rail nor the client may extend past the bevel.
        return all(high < 80 for _, high in image.crop(box).getextrema())

    return (solid(image, (x + 25, top, right - 40, top + 1), highlight)
            and solid(image, (left + 3, y + 1, x - 1, y + 36), upper_left)
            and solid(image, (left + 3, y + 36, x - 1, bottom - 20), base)
            and solid(image, (right + 1, y + 1, right + 2, bottom - 20), base)
            and solid(image, (right + 1, bottom - 16, right + 2, bottom - 1), base)
            and solid(image, (x + 25, bottom + 1, right - 40, bottom + 2), base)
            and shadow((outer_right, top, outer_right + 1, bottom))
            and shadow((left, outer_bottom, right, outer_bottom + 1)))


class NotepadRecording(Recording):
    def __init__(self, proc, stream, serial, deadline, frames):
        super().__init__(proc, stream, serial, deadline, frames, None)
        self.edits = {text: edit_masks(text) for text in ('', TEXT, TEXT[:-1])}
        self.no_button = no_button_bitmap()
        self.captions = {text: caption_bitmap(text) for text in ('Save As', 'Open', 'Notepad')}
        self.menus = {w: menu_bitmap(w) for w in (CLIENT[0], SHRUNK_CLIENT[0])}

    def update(self):
        super().update()
        if any(marker in self.log for marker in APP_FAILURES):
            raise RuntimeError('Windows application owner reported failure')

    def shot(self):
        image, now = super().shot()
        if image.size != SCREEN or image.mode != 'RGB':
            raise RuntimeError(f'unexpected scanout: {image.mode} {image.size}')
        return image, now

    def editor_shows(self, image, grant, size, expected):
        x, y, right, bottom = region(grant, 0, 0, *size)
        width = size[0]
        editor_top = y + MENU_HEIGHT
        status_top = bottom - STATUS_HEIGHT
        scroll_left, scroll_top = right - SCROLL_WIDTH, status_top - SCROLL_WIDTH
        probe_x, probe_y = x + width // 2, y + size[1] // 2
        menu = image.crop((x, y, right, editor_top))
        editor = image.crop((x, editor_top, x + EDIT_WIDTH, editor_top + EDIT_HEIGHT))
        # Exact native glyphs rule out scaling. At the new edges, stock
        # Notepad must move both scrollbar tracks and its status bar. A
        # clipped old paint cannot match those edges; padding cannot match
        # the white editor across the resized area.
        return (glyph_match(menu.tobytes(), self.menus[width])
                and any(glyph_match(editor.tobytes(), mask) for mask in self.edits[expected])
                and solid(image, (scroll_left, probe_y, right, probe_y + 1), SCROLL_TRACK)
                and solid(image, (probe_x, scroll_top, probe_x + 1, status_top), SCROLL_TRACK)
                and solid(image, (scroll_left, scroll_top, right, status_top), CONTROL_GRAY)
                and solid(image, (x, status_top, right, status_top + 1), WHITE)
                and solid(image, (x, bottom - 1, right, bottom), CONTROL_GRAY)
                and solid(image, (x + 1, editor_top + EDIT_HEIGHT, scroll_left, scroll_top), WHITE))

    def initial_apps(self):
        image, _ = self.shot()
        if (sorted(client_origins(image)) == [NOTEPAD_ORIGIN, CLOCK_ORIGIN]
                and frame_shows(image, NOTEPAD_ORIGIN, CLIENT)
                and clock_seconds(image, CLOCK_ORIGIN) is not None
                and self.editor_shows(image, NOTEPAD_ORIGIN, CLIENT, '')):
            return NOTEPAD_ORIGIN, CLOCK_ORIGIN
        return None

    def sample(self):
        # The shared recorder's cadence, without WinMine-specific tile probes.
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

    def shortcut(self, key):
        self.key_event('ctrl', True)
        self.press(key)
        self.key_event('ctrl', False)

    def confirm_file(self, key, witness, caption):
        self.shortcut(key)
        self.observe(f'{caption} dialog', lambda image: self.caption_shows(image, caption) or None, 3)
        self.witness(witness)
        self.press('ret')

    def caption_shows(self, image, caption):
        return glyph_match(image.crop(region(self.notepad, *PROMPT_CAPTION)).tobytes(), self.captions[caption])

    def verify_edit(self, text, witness, *, size=CLIENT, hold=.5):
        self.observe(f'Notepad EDIT showing {text!r} at {size[0]}×{size[1]}', lambda image: (
            frame_shows(image, self.notepad, size)
            and self.editor_shows(image, self.notepad, size, text)
            and clock_seconds(image, self.clock) is not None
        ) or None, 3)
        self.witness(witness)
        self.pause(hold)

    def resize(self, before, after, text, witness):
        self.move(grip_point(self.notepad, before))
        self.button(True)
        try:
            self.pause(.12)
            self.move(grip_point(self.notepad, after))
            self.observe(f'held resize grip at {after[0]}×{after[1]}', lambda image: (
                frame_shows(image, self.notepad, after)
                and clock_seconds(image, self.clock) is not None
            ) or None, 2)
            self.witness(f'{witness}-drag')
        finally:
            self.button(False)

        # Keep the cursor clear of both layouts without traversing the screen.
        _, _, right, bottom = region(self.notepad, 0, 0, *CLIENT)
        self.move((right + FRAME + 8, bottom + FRAME + 8))
        self.verify_edit(text, witness, size=after)

    def run(self):
        self.until('native PS/2 keyboard and mouse', lambda: True if (
            b'[PS2] keyboard ready' in self.log and b'[PS2] mouse ready' in self.log
        ) else None)
        self.park = (0, 0)
        self.move(self.park)
        self.notepad, self.clock = self.until('native 800×600 Notepad and 320×200 CapClock clients',
                                              self.initial_apps, interval=.2)
        self.crop = movie_crop((self.notepad, self.clock))
        self.recording = True
        self.next_capture = time.monotonic_ns()
        self.verify_edit('', 'before')

        x, y = self.notepad
        self.click((x + 16, y + MENU_HEIGHT + 8))
        for char in TEXT:
            if char.isupper():
                self.key_event('shift', True)
            self.press('spc' if char == ' ' else char.lower())
            if char.isupper():
                self.key_event('shift', False)
        self.verify_edit(TEXT, 'typed', hold=.8)
        self.confirm_file('s', 'save', 'Save As')
        self.shortcut('n')
        self.verify_edit('', 'new')
        self.confirm_file('o', 'open', 'Open')
        # Opening a file places the caret before its first character.
        self.press('end')
        self.verify_edit(TEXT, 'reopened')
        self.resize(CLIENT, SHRUNK_CLIENT, TEXT, 'shrunk')
        self.press('backspace')
        self.verify_edit(TEXT[:-1], 'edited', size=SHRUNK_CLIENT)
        self.resize(SHRUNK_CLIENT, CLIENT, TEXT[:-1], 'restored')
        for _ in TEXT[:-1]:
            self.press('backspace')
        self.verify_edit('', 'reset')

        while self.timestamps[-1] - self.timestamps[0] < CLIP_NS:
            self.sample()
        elapsed = self.timestamps[-1] - self.timestamps[0]
        spacing = max(b - a for a, b in zip(self.timestamps, self.timestamps[1:]))
        if elapsed > 15_000_000_000 or spacing > 500_000_000:
            raise RuntimeError('scanout sampling did not produce a regular 10–15 second clip')
        if len(self.clock_patterns) < 3:
            raise RuntimeError('CapClock seconds did not show three distinct glyph patterns')
        print(f'Captured {len(self.timestamps)} scanouts in {elapsed / 1e9:.2f}s; '
              f'PS/2 keyboard produced {TEXT!r}, saved, created a blank document, reopened session.dat, '
              f'grip-resized to {SHRUNK_CLIENT[0]}×{SHRUNK_CLIENT[1]}, backspaced to {TEXT[:-1]!r}, '
              'restored the native layout, and cleared the EDIT; CapClock ticked', flush=True)
        self.recording = False
        self.close_apps()

    def discard_prompt(self):
        image, _ = self.shot()
        button = region(self.notepad, *NO_BUTTON)
        if self.caption_shows(image, 'Notepad') and glyph_match(image.crop(button).tobytes(), self.no_button):
            left, top, right, bottom = button
            return (left + right) // 2, (top + bottom) // 2
        return None

    def close_apps(self):
        self.update()
        if NOTEPAD_EXIT in self.log or CLOCK_EXIT in self.log:
            raise RuntimeError('an application exited before its titlebar close')
        self.shot()
        self.witness('closing')
        self.click(titlebar_close('apps-closing', region(self.notepad, 0, 0, *CLIENT)))
        # Returning to empty doesn't clear EDIT's modified flag. Discard by
        # clicking the real No button, only after seeing its exact glyphs.
        no = self.until('Notepad save confirmation with visible No', self.discard_prompt, 5)
        self.witness('discard')
        self.click(no)
        self.until('Notepad exit', lambda: True if NOTEPAD_EXIT in self.log else None, 15)
        if CLOCK_EXIT in self.log:
            raise RuntimeError('CapClock exited before its titlebar close')

        def survivor():
            image, _ = self.shot()
            if client_origins(image) == [self.clock]:
                return clock_seconds(image, self.clock)
            return None

        initial = self.until('live CapClock after Notepad exit', survivor, 5)
        self.until('CapClock ticks after Notepad exit',
                   lambda: True if (current := survivor()) is not None and current != initial else None, 5)
        self.witness('survivor')
        self.click(titlebar_close('apps-survivor', region(self.clock, 0, 0, *CLOCK_CLIENT)))
        self.until('CapClock exit', lambda: True if CLOCK_EXIT in self.log else None, 15)
        self.until('both windows retired', lambda: not client_origins(self.shot()[0]) or None, 5)
        self.witness('closed')
        print('PASS: Notepad discarded its unsaved edit and both applications exited cleanly', flush=True)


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
            recording = NotepadRecording(proc, stream, serial, deadline, Path(frames))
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
        sys.exit(f'Notepad video: {exc} (see {sys.argv[1]}/serial.log and qemu.out)')

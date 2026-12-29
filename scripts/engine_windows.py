#!/usr/bin/env python3
"""Operate two real Win32 editors through QEMU's i8042 and inspect scanout."""
from functools import partial
from hashlib import sha256
from pathlib import Path
import os
import re
import signal
import subprocess
import sys
import time
from PIL import Image, ImageChops

sys.path.insert(0, str(Path(__file__).resolve().parent))
from composit_qmp import active
from engine_screen import Drive, FRAME, LAST, PASS, SCREEN, SIZES, close_point, qmp, run_session
from qemu_session import io_break


INK = [255 if value < 125 else 0 for value in range(256)]


def same_ink(actual, expected):
    # Ignore at most one vertical caret stroke per frame, not arbitrary
    # glyph differences or a different selection.
    delta = ImageChops.difference(actual, expected)
    columns = [x for x, changed in enumerate(delta.getprojection()[0]) if changed]
    return len(columns) <= 2 and all(caret_only(delta, x) for x in columns)


def caret_only(ink, x):
    stroke = ink.crop((x, 0, x + 1, ink.height))
    _, top, _, bottom = stroke.getbbox()
    return bottom - top >= 12 and stroke.histogram()[255] == bottom - top


def blank_ink(ink):
    return sum(ink.getprojection()[0]) <= 1


def overlay(before, after, box):
    # A modal window or system menu replaces a sizable patch of edit paper.
    # Neither an EDIT caret nor a focus repaint in the caption counts.
    delta = ImageChops.difference(before.crop(box), after.crop(box)).convert('L')
    bounds = delta.getbbox()
    return (bounds is not None and bounds[2] - bounds[0] >= 80 and
            bounds[3] - bounds[1] >= 35 and sum(delta.histogram()[16:]) >= 1000)


# rbtlogon starts captest.exe itself at every desktop startup.
CAP_FAIL = re.compile(rb'\[COMP-LOG\] 1[01]: (?:RBT captest FAIL\b|Desktop: [^\n]*captest\.exe launch failed\b)[^\n]*\n',
                      re.IGNORECASE)


class PowerCut(Exception):
    """The QEMU process was intentionally killed with a hive flush outstanding."""


class Windows(Drive):
    recording = False
    right = 544
    linux = os.getenv('LINUX_DESKTOP') == '1'
    capdlls = os.getenv('NT_CAPDLLS') == '1'

    def __init__(self, *args, phase=None):
        super().__init__(*args)
        self.interrupt = phase == 'interrupt'
        self.recovering = phase == 'recover'

    def update(self):
        super().update()
        if self.capdlls and (bad := CAP_FAIL.search(self.log)):
            raise RuntimeError(bad.group().decode('ascii', 'replace').strip())
        if self.recording and time.monotonic() >= self.next_frame:
            image = self.capture()
            stamp = time.monotonic_ns()
            image.save(f'frames/{len(self.stamps):05d}.png', compress_level=2)
            self.stamps.append(stamp)
            self.next_frame = stamp / 1e9 + .10

    def pause(self, seconds):
        end = time.monotonic() + seconds
        self.until('capture interval', lambda: time.monotonic() >= end, seconds + 2, .01)

    def encode(self):
        with open('frames/clip.ffconcat', 'w', encoding='ascii') as clip:
            clip.write('ffconcat version 1.0\n')
            for i, stamp in enumerate(self.stamps):
                clip.write(f'file {i:05d}.png\noption framerate 1000\n')
                if i + 1 < len(self.stamps):
                    clip.write(f'duration {(self.stamps[i+1] - stamp) / 1e9:.9f}\n')
        subprocess.run(['ffmpeg', '-nostdin', '-loglevel', 'error', '-y',
                        '-f', 'concat', '-safe', '0', '-i', 'frames/clip.ffconcat',
                        '-fps_mode', 'passthrough', '-enc_time_base', '1:1000',
                        '-c:v', 'libx264', '-threads', '4', '-crf', '15', '-pix_fmt', 'yuv420p',
                        '-movflags', '+faststart', 'desktops.mp4'], check=True, timeout=45)

    def capture(self):
        qmp(self.stream, 'screendump', filename=str(LAST))
        with Image.open(LAST) as image:
            return image.copy()

    def ready(self, i, generation):
        mark = f'word=0x000000000ce7000{"ab"[i]}'.encode()
        self.until(f'desktop {i} generation {generation}', lambda: self.log.count(mark) == generation, 45)
        if self.capdlls:
            self.captest(i, generation)

    def captest(self, i, generation):
        mode = 10 + i
        marker = re.compile(rb'\[COMP-LOG\] %d: RBT captest PASS(?: [^\n]*)?\n' % mode)
        # The reap line follows the old instance's join and precedes its
        # replacement's launch, so it separates their output exactly. PASS
        # may come before or after the desktop-ready report.
        reap = re.compile(rb'\[PAGER\] reap mode=%d [^\n]*\n' % mode)

        def passed():
            starts = [0, *(m.end() for m in reap.finditer(self.log))]
            if len(starts) > generation:
                raise RuntimeError(f'desktop {mode} generation {generation}: retired before captest PASS')
            if len(starts) < generation:
                return None
            runs = [list(marker.finditer(self.log, start, end))
                    for start, end in zip(starts, [*starts[1:], len(self.log)])]
            for number, found in enumerate(runs, 1):
                if len(found) > 1 or (number < generation and not found):
                    raise RuntimeError(f'desktop {mode} generation {number}: '
                                       f'expected one captest PASS, found {len(found)}')
            return runs[-1] and runs[-1][0]

        proof = self.until(f'desktop {mode} generation {generation} captest PASS', passed, 30)
        line = self.log.count(b'\n', 0, proof.start()) + 1
        print(f'NT capability DLLs: engine {mode} generation {generation}: '
              f'{proof.group().decode("ascii", "replace").strip()} (serial line {line})', flush=True)

    def click(self, point, button='left'):
        self.move(point)
        self.button(True, button)
        self.button(False, button)

    def origin(self, i):
        if self.linux:
            return (24, 48) if i == 0 else (self.right, 48)
        return (96, 96) if i == 0 else (self.right, 168)

    def launch(self, i, key, app):
        marker = re.compile(rb'\[COMP-LOG\] %d: Desktop: [^\n]*\\%s\.exe launched pid [1-9][0-9]*\b'
                            % (10 + i, app.encode()))
        start = len(self.log)
        self.key(key)
        self.until(f'desktop {i} {app} process', lambda: marker.search(self.log, start), 15)

    def arrange(self):
        # Keep the peer EDIT visible even when the left frame is on top.
        # A new right-hand window starts at (544,168), even after restart.
        # Drag its exposed title until the outer Motif bevel meets screen right.
        right = SCREEN[0] - SIZES[1][0] - FRAME
        self.move((544 + 696, 168 - 11))
        self.button(True)
        self.move((right + 696, 168 - 11))
        self.button(False)
        self.right = right
        self.witness('arranged', lambda im: active(im, self.origin(1))
                     and im.getpixel((SCREEN[0] - 1, 300)) == (22, 25, 29), 15)

    def focus(self, i):
        mark = f'{10+i}: Desktop: editor click'.encode()
        n = self.log.count(mark)
        # USER cascades Calculator farther into the EDIT after every launch.
        x, y = self.origin(i)
        self.click((x + 440, y + 180))
        self.until(f'editor {i} WM_LBUTTONDOWN', lambda: self.log.count(mark) > n, 5)

    def witness(self, name, accept, seconds=5):
        def check():
            image = self.capture()
            if result := accept(image):
                image.save(name + '.png')
                return result
        return self.until(name, check, seconds, .10)

    def editor_text(self, image, i, line=0):
        x, y = self.origin(i)
        x += 10
        y += 27 + line * 31
        return image.crop((x, y, x + 345, y + 30)).convert('L')

    def observe(self, i, name, accept, line=0):
        def check(image):
            text = self.editor_text(image, i, line)
            if accept(text):
                return text
        return self.witness(name, check)

    def type_text(self, words):
        for char in words:
            self.key('spc' if char == ' ' else char)
            if self.recording:
                self.pause(.11)

    def write(self, i, words, name, line=0):
        self.type_text(words)
        self.pause(.35)
        def ink(text):
            bounds = text.point(lambda v: 255 if v < 125 else 0).getbbox()
            return bounds and bounds[2] - bounds[0] > 9 * len(words) and bounds[3] - bounds[1] >= 12
        return self.observe(i, name, ink, line)

    def chord(self, modifier, key):
        def edge(down):
            self.input({'type': 'key', 'data': {'key': {'type': 'qcode', 'data': modifier},
                                                'down': down}})
            self.drain_ps2()

        edge(True)
        try:
            self.key(key)
        finally:
            edge(False)

    def fast_alt_tab(self):
        # Queue the complete chord in one QMP command so Alt release can
        # reach USER before the switcher has started processing Tab.
        self.input(*({'type': 'key', 'data': {'key': {'type': 'qcode', 'data': key}, 'down': down}}
                     for key, down in (('alt', True), ('tab', True), ('tab', False), ('alt', False))))
        self.drain_ps2()

    def editor_ink(self, i, name, accept, line=0):
        return self.witness(name, lambda image: accept(self.editor_text(image, i, line).point(INK)))

    def edit_blank_line(self, i, name):
        self.key('end')
        self.key('ret')
        self.editor_ink(i, name, blank_ink, 1)

    def remove_last_line(self):
        self.key('end')
        self.chord('shift', 'home')
        self.key('delete')
        self.key('backspace')

    def empty_clipboard(self, i, original, name):
        # Paste before a known line. Only the following Return can move that
        # line down intact, so a pre-dispatch blank frame cannot pass.
        self.chord('ctrl', 'home')
        self.chord('ctrl', 'v')
        self.key('ret')
        self.witness(name, lambda image:
                     blank_ink(self.editor_text(image, i).point(INK)) and
                     same_ink(self.editor_text(image, i, 1).point(INK), original))
        self.key('backspace')

    def clipboard_line(self, i, original, name, *, seed):
        if seed:
            self.chord('ctrl', 'home')
            self.chord('shift', 'end')
            self.chord('ctrl', 'c')
        self.edit_blank_line(i, name + '-before')
        self.chord('ctrl', 'v')
        self.witness(name, lambda image:
                     same_ink(self.editor_text(image, i).point(INK), original) and
                     same_ink(self.editor_text(image, i, 1).point(INK), original))
        self.remove_last_line()

    def peer_clipboard(self, original):
        self.focus(1)
        self.editor_ink(1, 'notepad-peer-before-paste', lambda im: same_ink(im, original))
        self.empty_clipboard(1, original, 'notepad-peer-blocked')
        self.edit_blank_line(1, 'notepad-peer-before-copy')
        # Positive control in the very same peer EDIT: Ctrl+V wasn't ignored.
        expected = self.write(1, 'peer only', 'notepad-peer-local-source', 1).point(INK)
        self.chord('shift', 'home')
        self.chord('ctrl', 'c')
        self.key('delete')
        self.editor_ink(1, 'notepad-peer-local-erased', blank_ink, 1)
        self.chord('ctrl', 'v')
        self.editor_ink(1, 'notepad-peer-local-paste', lambda im: same_ink(im, expected), 1)
        self.remove_last_line()

    def edit_paper(self, image, i=0):
        # Notepad uses CW_USEDEFAULT (3/4 of the work area in USER).
        # Sample beyond the short test lines, well within both EDITs.
        x = self.origin(i)[0] + 355
        end = image.width if i else self.right
        column = image.crop((x, 0, x + 1, image.height)).convert('L').tobytes()
        mark = max(re.finditer(rb'\xff{160,}', column), key=lambda m: m.end() - m.start(), default=None)
        if mark is None:
            return None
        top, bottom = mark.span()
        # A software cursor can split one scanline in either desktop layout.
        def spans():
            for k in (1, 2, 3):
                y = top + (bottom - top) * k // 4
                row = image.crop((0, y, end, y + 1)).convert('L').tobytes()
                for m in re.finditer(rb'\xff{160,}', row):
                    if m.start() <= x < m.end():
                        yield m.start(), top, m.end(), bottom
        return max(spans(), key=lambda box: box[2] - box[0], default=None)

    @staticmethod
    def notepad_ink(image, box):
        x, y, _, _ = box
        return image.crop((x, y, x + 280, y + 54)).convert('L').point(INK)

    def notepad(self, payload, texts):
        self.focus(0)
        # A second focus click after the hotkey checks can double-click a
        # word. Restore the unselected raster before comparing across Alt+Tab.
        self.key('end')
        editor_ink = texts[0].point(INK)
        self.editor_ink(0, 'notepad-source', lambda im: same_ink(im, editor_ink))
        # With the left client raised its drop shadow falls across the first
        # columns of the peer. Compare the same stacking order on every switch.
        def baseline(image):
            if active(image, self.origin(0)) and (paper := self.edit_paper(image)):
                return paper, self.editor_text(image, 1).point(INK)

        editor_paper, shaded_peer = self.witness('notepad-before-launch', baseline)
        self.launch(0, 'f7', 'notepad')

        def launched(image):
            if (box := self.edit_paper(image)) and box[3] - box[1] > editor_paper[3] - editor_paper[1] + 24:
                if blank_ink(self.notepad_ink(image, box)):
                    return box

        box = self.witness('notepad-launched', launched, 10)
        print(f'Notepad edit paper in QEMU pixels: {box}', flush=True)

        def pad(name, accept):
            def check(image):
                if self.edit_paper(image) == box:
                    ink = self.notepad_ink(image, box)
                    if accept(ink):
                        return ink
            return self.witness(name, check)

        # Calibrate the exact glyph raster in Notepad's own font, then erase
        # it. The next transition from blank to these pixels is only Ctrl+V.
        self.type_text(payload)
        self.pause(.35)
        expected = pad('notepad-reference', lambda im: sum(im.getprojection()[0]) > 30)
        self.chord('ctrl', 'a')
        self.key('delete')
        pad('notepad-reference-erased', blank_ink)

        self.chord('alt', 'tab')
        self.editor_ink(0, 'notepad-switch-to-editor', lambda im: same_ink(im, editor_ink))
        self.key('home')
        self.chord('shift', 'end')
        # Draining the PS/2 controller doesn't mean USER has dispatched
        # the selection or finished copying before the next task switch.
        self.editor_ink(0, 'notepad-editor-selected',
                        lambda im: im.histogram()[255] > editor_ink.histogram()[255] * 2)
        self.chord('ctrl', 'c')
        self.key('end')
        self.editor_ink(0, 'notepad-editor-copied', lambda im: same_ink(im, editor_ink))
        self.chord('alt', 'tab')
        pad('notepad-switch-back', blank_ink)
        self.chord('ctrl', 'v')
        pad('notepad-paste-from-editor', lambda im: same_ink(im, expected))

        peer_ink = texts[1].point(INK)
        self.peer_clipboard(peer_ink)
        left, top, right, bottom = box
        self.click(((left + 3 * right) // 4, (top + 3 * bottom) // 4))
        self.chord('ctrl', 'end')
        self.key('ret')
        reply = 'notepad return'
        self.type_text(reply)
        self.pause(.35)
        first_line_end = expected.getbbox()[3]
        document = pad('notepad-two-lines', lambda im: sum(
            im.crop((0, first_line_end, im.width, im.height)).getprojection()[0]) > 30)

        before = self.capture()
        self.chord('alt', 'spc')
        self.witness('notepad-size-menu', lambda image: overlay(before, image, box))
        self.key('esc')
        self.witness('notepad-menu-closed', lambda image: not overlay(before, image, box))
        # Drag the native frame past the vertical scroll bar. Keyboard Size
        # warps the NT cursor independently of the compositor's pointer.
        edge = right + 19
        middle = (top + bottom) // 2
        self.move((edge, middle))
        self.pause(.25)
        self.button(True)
        for distance in range(8, 81, 8):
            self.move((edge - distance, middle))
            self.pause(.06)
        self.button(False)
        # PS/2 drain precedes USER's final WM_EXITSIZEMOVE repaint.
        self.pause(.45)

        def shrunk(image):
            new = self.edit_paper(image)
            if (new and new[:2] == box[:2] and new[3] == box[3] and new[2] <= right - 24
                    and same_ink(self.notepad_ink(image, new), document)):
                return new

        box = self.witness('notepad-resized', shrunk)
        print(f'Notepad resized edit paper: {box}', flush=True)

        # Start on line 1. Only a successful Go To line 2 can put the
        # Notepad-only reply in the clipboard for the reverse transfer.
        self.chord('ctrl', 'home')
        before = self.capture()
        self.chord('ctrl', 'g')
        self.witness('notepad-dialog', lambda image: overlay(before, image, box))
        self.key('home')
        self.chord('shift', 'end')
        self.key('2')
        self.key('ret')
        self.witness('notepad-dialog-accepted', lambda image: not overlay(before, image, box) and
                     self.edit_paper(image) == box and same_ink(self.notepad_ink(image, box), document))
        self.chord('shift', 'end')
        pad('notepad-reply-selected', lambda im: im.histogram()[255] > document.histogram()[255] * 2)
        self.chord('ctrl', 'c')
        self.key('end')
        pad('notepad-reply-copied', lambda im: same_ink(im, document))

        self.chord('alt', 'tab')
        self.editor_ink(0, 'notepad-switch-to-editor-again', lambda im: same_ink(im, editor_ink))
        self.edit_blank_line(0, 'notepad-editor-before')
        expected = self.write(0, reply, 'notepad-editor-reference', 1).point(INK)
        self.chord('shift', 'home')
        self.key('delete')
        self.editor_ink(0, 'notepad-editor-reference-erased', blank_ink, 1)
        self.chord('ctrl', 'v')
        self.editor_ink(0, 'notepad-paste-into-editor', lambda im: same_ink(im, expected), 1)

        # Both apps now hold two lines, in different fonts. Gate each next
        # chord on the actual destination and the peer in the same frame.
        def on_editor(image):
            return (self.edit_paper(image) == editor_paper and
                    same_ink(self.editor_text(image, 0).point(INK), editor_ink) and
                    same_ink(self.editor_text(image, 0, 1).point(INK), expected))

        def on_notepad(image):
            return (self.edit_paper(image) == box and
                    same_ink(self.notepad_ink(image, box), document))

        def peer_unchanged(image):
            return (same_ink(self.editor_text(image, 1).point(INK), shaded_peer) and
                    blank_ink(self.editor_text(image, 1, 1).point(INK)))

        for turn in range(1, 5):
            for target, visible in (('notepad', on_notepad), ('editor', on_editor)):
                self.fast_alt_tab()
                self.witness(f'notepad-fast-{turn}-{target}',
                             lambda image: visible(image) and peer_unchanged(image))
        print('Notepad: 4 fast Alt+Tab round trips preserved both documents and the peer editor',
              flush=True)
        self.remove_last_line()

        self.chord('alt', 'tab')
        pad('notepad-before-close', lambda im: same_ink(im, document))
        before = self.capture()
        self.chord('alt', 'f4')
        self.witness('notepad-discard-dialog', lambda image: overlay(before, image, box))
        self.key('n')  # Unsaved-changes dialog: &No.
        self.witness('notepad-closed', lambda image: self.edit_paper(image) == editor_paper and
                     same_ink(self.editor_text(image, 0).point(INK), editor_ink))
        print('Notepad: native resize and Go To worked; clipboard round trip stayed on the left desktop',
              flush=True)

    def winmine_settings(self, i, editor, restored=False, cold=False):
        # WinMine saves the board dimensions in HKCU on WM_DESTROY. Use
        # different non-default choices so a shared hive cannot satisfy both.
        x, y = self.origin(i)
        level, columns = (('a', 16), ('e', 30))[i]  # Advanced, Expert
        action = 'cold' if cold else 'restore' if restored else 'save'
        name = f'winmine-{action}-{i}'
        self.move((x + 540, y + 200))
        self.launch(i, 'f5', 'winmine')

        def board(image, cols, rows):
            left, top = x + 8, y + 75
            right, bottom = left + 16 * cols, top + 16 * rows
            field = image.crop((left, top, right, bottom))
            # A smaller field is a prefix of a larger one. Require the
            # raised tiles to end on both edges, not merely fill the crop.
            tile = field.crop((0, 0, 16, 16))
            return (tile.convert('L').getextrema() == (128, 255) and
                    tile != image.crop((right, top, right + 16, top + 16)) and
                    tile != image.crop((left, bottom, left + 16, bottom + 16)) and
                    field == ImageChops.offset(field, 16, 0) and
                    field == ImageChops.offset(field, 0, 16))

        beginner, chosen = (9, 9), (columns, 16)
        before, after = (chosen, beginner) if restored else (beginner, chosen)
        # No input to the fresh process until its restored board is visible.
        initial = self.witness(name + '-opened', lambda im: board(im, *before) and im, 10)
        self.click((x + 23, y + 33))
        self.witness(name + '-options', lambda im: overlay(initial, im, (x + 8, y + 75, x + 152, y + 219)))
        # Reset to Beginner after checking, including for reused raw media.
        self.key('b' if restored else level)
        self.witness(name + '-changed', lambda im: board(im, *after))
        self.move((x + 540, y + 200))  # Clear the editor text before closing.
        self.chord('alt', 'f4')
        self.editor_ink(i, name + '-closed', lambda im: same_ink(im, editor))
        if restored:
            event = 'cold boot' if cold else 'F12'
            print(f'WinMine {i}: reopened with its {columns}x16 board after {event}, reset to Beginner',
                  flush=True)

    def calculator(self, calc, original):
        self.focus(1)
        # Calibrate the right EDIT without putting the answer on its clipboard.
        self.edit_blank_line(1, 'calc-editor-before')
        answer = self.write(1, '42', 'calc-editor-reference', 1).point(INK)
        self.chord('shift', 'home')
        self.key('delete')
        self.editor_ink(1, 'calc-editor-erased', blank_ink, 1)

        calc.start('calc')
        for key in ('7', 'asterisk', '6', 'ret'):
            self.key(key)
            self.pause(.3)
        result = self.witness('result', lambda im: (lcd := calc.lcd(im)) != calc.zero and lcd)

        # Paste after closing Calculator: a changed LCD alone could also
        # have meant "76", or an error instead of a numeric result.
        self.chord('ctrl', 'c')
        self.chord('alt', 'f4')
        self.editor_ink(1, 'calc-closed', lambda im: same_ink(im, original))
        self.editor_ink(1, 'calc-editor-before-paste', blank_ink, 1)
        self.chord('ctrl', 'v')
        self.editor_ink(1, 'calc-pasted', lambda im: same_ink(im, answer), 1)
        self.remove_last_line()
        print('Calculator: 7 * 6 copied as 42 into the right editor after close', flush=True)
        return result

    def terminal(self, command, marker=None):
        self.click((1064, 437))
        # Keep all 19 rows of the compositor cursor outside the Xorg digest.
        self.move((1064, 410))
        start = len(self.log)
        for char in command:
            self.key({' ': 'spc', '-': 'minus', '=': 'equal'}.get(char, char))
            self.pause(.10)
        self.key('ret')
        if marker:
            self.until(command, lambda: marker in self.log[start:], 30)

    def open_terminal(self):
        self.terminal('term', b'[G0] HV-DESKTOP-TERM')
        # Only this interactive xterm shell knows the alias. Reopening a
        # terminal (or rebooting Linux) cannot satisfy a later frame check.
        self.terminal('alias alive=snap')

    def linux_scanout(self, name, accept=None):
        start = len(self.log)
        self.terminal('alive', b'[G0] HV-DESKTOP-LEFT-SHA256 ')
        digest = re.search(rb'\[G0\] HV-DESKTOP-SHA256 ([0-9a-f]{64})', self.log[start:])
        if not digest:
            raise RuntimeError('missing Xorg frame digest')
        def matches(image):
            frame = image.crop((560, 448, 1360, 1048)).convert('RGB')
            return (sha256(frame.tobytes()).hexdigest().encode() == digest[1]
                    and (accept is None or accept(image)))
        self.witness(name, matches, 8)

    def writing_restart(self, i, peer, text, cut=False):
        from engine_nt_disks import IMAGE, capture, check_pending, check_unpublished, pending_writes, trace_mark
        # Every CowFs commit flushes its new pages before it writes the root
        # that publishes them. Hold that flush of the checkpoint's first commit.
        loaded = re.findall(rb'(?m)^\[COMP-LOG\] %d: RBT hive loaded generation=(\d+) identity=%d$'
                            % (10 + i, 10 + i), self.log)
        if not loaded:
            raise RuntimeError(f'desktop {i}: missing active hive generation')
        generation = int(loaded[-1])
        name = f'{"cut" if cut else "pending"}-{i}'
        before = capture(name + '-before.raw')
        mark = trace_mark()
        io_break(self.stream, 'break flush_to_disk')
        # wait_break occupies QEMU's monitor thread. Don't block delivery of
        # the writes needed to reach it; first observe the controller flush.
        self.key('f12')
        pending = self.until('NVMe checkpoint flush', lambda: pending_writes(i, mark), 5)
        io_break(self.stream, 'wait_break')
        held = capture(name + '-held.raw')
        check_pending(i, pending, before, held)
        if peer:
            # The live peer has a hidden value: an old or frozen frame
            # cannot show both this transition and the subsequent clear.
            peer.recall(name + '-recall')
            peer.clear(name + '-clear')
        else:
            self.focus(1 - i)
            self.clipboard_line(1 - i, text.point(INK), name + '-paste', seed=False)
        check_pending(i, pending, before, IMAGE)
        if cut:
            self.proc.kill()
            if self.proc.wait(timeout=5) != -signal.SIGKILL:
                raise RuntimeError('QEMU did not stop by SIGKILL')
        else:
            io_break(self.stream, 'resume')
        # Reading CowFs takes too long to do within the guest's NVMe timeout.
        check_unpublished(i, generation, before, held)
        for image in (before, held):
            image.unlink()
        print(f'Desktop {i} F12: {len(pending)} CowFs writes awaited the held flush, '
              f'with generation {generation} still the newest', flush=True)
        if cut:
            print('QEMU killed with the left checkpoint flush held; rebooting both desktops', flush=True)
            raise PowerCut
        print(f'Desktop {1-i} took input during desktop {i} F12 checkpoint flush', flush=True)

    def client_release(self, label, start):
        released = re.compile(rb'\[GPU-P\] client (\d+) gone: surfaces destroyed, bufs released\n')
        return self.until(f'{label} surface release', lambda: released.search(self.log, start), 15)

    def run(self):
        joined = os.getenv('HOME_DESKTOP') == '1'
        if self.linux:
            self.right = 1080
        for i in (0, 1):
            self.ready(i, 1)
        if joined:
            # Keep the left frame's shadow off the first line of the right EDIT.
            x, y = self.origin(1)
            self.click((x + 600, y - 11))
        def rendered():
            image = self.capture()
            # Home can obscure most of the left desktop, but neither first line.
            if joined:
                painted = all(self.editor_text(image, i).histogram()[255] > 9000 for i in (0, 1))
            else:
                painted = image.histogram()[255] > 300000
            if painted:
                image.save('before.png')
                return True
        self.until('both editors painted', rendered, 5, .20)
        if self.linux:
            self.until('Linux Xorg', lambda: b'[G0] HV-DESKTOP-LEFT-SHA256 ' in self.log, 150)
        self.recording = os.getenv('RECORD') == '1'
        if self.recording:
            Path('frames').mkdir(exist_ok=True)
            self.stamps = []
            self.next_frame = 0
            self.pause(.7)
        if not self.linux:
            self.arrange()
        texts = [None, None]
        messages = ('left desktop', 'right desktop')
        for i, message in enumerate(messages):
            self.focus(i)
            texts[i] = self.write(i, message, f'typed-{i}')
        if joined:
            from engine_home import exercise_home
            self.open_terminal()
            exercise_home(self, texts)
            self.linux_scanout('linux-after-home')
        if self.recovering:
            for i in (0, 1):
                self.focus(i)
                self.empty_clipboard(i, texts[i].point(INK), f'cold-clipboard-{i}')
                self.winmine_settings(i, texts[i].point(INK), restored=True, cold=True)
            print('Cold boot: both WinMine boards restored and both clipboards empty', flush=True)
        if os.getenv('NT_HOTKEYS') == '1':
            from engine_nt_hotkeys import check_hotkeys
            check_hotkeys(self, messages, texts)
        files = None
        if any(os.getenv(flag) == '1' for flag in ('NT_DOCUMENTS', 'NT_PUZZLES', 'NT_REGEDIT')):
            from engine_documents import Documents
            files = Documents(self)
            for i in (0, 1):
                files.exercise(i, texts[i].point(INK), restored=False)
        winapps = os.getenv('WINAPPS') == '1'
        if winapps:
            from engine_nt_apps import Calculator, winmine
            if os.getenv('NOTEPAD') == '1':
                self.notepad(messages[0], texts)
            self.focus(0)
            winmine(self, texts[0].point(INK))
            calcs = [Calculator(self, i) for i in (0, 1)]
            answer = self.calculator(calcs[1], texts[1].point(INK))
        disks = os.getenv('NT_DISKS') == '1'
        winmine_hives = winapps and disks
        # Give both instances distinct, proven clipboard contents regardless
        # of which optional apps ran. F12 must retire only its own clipboard.
        for i in (0, 1):
            self.focus(i)
            original = texts[i].point(INK)
            self.clipboard_line(i, original, f'clipboard-seeded-{i}', seed=True)
            if winmine_hives:
                self.winmine_settings(i, original)
        if self.linux:
            if not joined:
                self.open_terminal()
            self.capture().save('three.png')
        if winapps:
            for i, digit in enumerate(('3', '7')):
                self.focus(i)
                calcs[i].store(f'calc-first-{i}', digit)
        for i in (0, 1):
            other = 1 - i
            if winapps:
                # F12 lands on a live, nonempty Calculator, not the launcher.
                calcs[i].recall(f'calc-retiring-{i}')
            else:
                self.focus(i)
            start = len(self.log)
            if disks:
                self.writing_restart(i, calcs[other] if winapps else None, texts[other])
            else:
                self.key('f12')
            retired = f'[PAGER] retired desktop mode={10+i}'.encode()
            self.until('old engine retired', lambda: self.log.find(retired, start) >= 0, 10)
            self.ready(i, 2)
            if i == 1 and not self.linux:
                self.arrange()
            self.focus(i)
            self.observe(i, f'empty-{i}', lambda im: sum(im.histogram()[:125]) < 40)
            texts[i] = self.write(i, ('left restarted', 'right restarted')[i], f'restarted-{i}')
            original = texts[i].point(INK)
            self.empty_clipboard(i, original, f'clipboard-reset-{i}')
            # Positive control in the new instance; also seed the next survivor.
            self.clipboard_line(i, original, f'clipboard-reseeded-{i}', seed=True)
            if files:
                files.exercise(i, original, restored=True)
            if winmine_hives:
                self.winmine_settings(i, original, restored=True)
            if winapps:
                calcs[i].store(f'calc-new-{i}', ('6', '4')[i])
            if self.linux:
                self.linux_scanout(f'linux-after-restart-{i}')
            if winapps:
                # Neither shell nor calculator has re-entered the peer digit.
                # Its MR must restore it, then mouse-only arithmetic must draw
                # the exact 42 previously verified via the EDIT clipboard.
                peer = calcs[other]
                peer.recall(f'calc-survived-{other}')
                peer.multiply(f'calc-product-{other}', ('6', '7')[i], answer)
            self.focus(other)
            self.observe(other, f'survived-{other}', lambda im: sum(ImageChops.difference(im, texts[other]).histogram()[64:]) < 60)
            self.clipboard_line(other, texts[other].point(INK), f'clipboard-survived-{other}', seed=False)
            self.key('end')
            self.key('ret')
            self.write(other, 'still running', f'live-{other}', 1)
            if winapps:
                self.chord('alt', 'tab')
                peer.expect(f'calc-switched-{other}', answer)
                if i == 0 or self.interrupt:
                    peer.clear(f'calc-hidden-again-{other}')
                else:
                    self.chord('alt', 'f4')
                    self.editor_ink(other, 'calc-survivor-closed', lambda im: same_ink(im, texts[other].point(INK)))
                print(f'Calculator {i} restarted empty; peer {other} recalled its memory and computed 42',
                      flush=True)
            print(f'Desktop {i} restarted with an empty clipboard, desktop {other} retained '
                  'editor pixels and clipboard and took input', flush=True)
        if self.interrupt:
            # Both first checkpoints contain the different non-default boards.
            # Both replacement processes have since selected Beginner.
            calcs[1].clear('cut-peer-hidden')
            calcs[0].recall('cut-retiring')
            self.writing_restart(0, calcs[1], texts[1], cut=True)
        self.pause(1.2)
        if winapps:
            if self.linux:
                self.focus(0)
                winmine(self)
            calcs[1].recall('calc-final')
        if self.linux:
            self.terminal('uname -a')
            self.pause(.7)
            self.linux_scanout('survivors')
            self.pause(2)
        # F12 retains the surface. Final close must actually release that
        # GPU client, in addition to finishing the second pager instance.
        clients = set()
        for i in (0, 1):
            mode = 10 + i
            start = len(self.log)
            self.click(close_point(self.origin(i)))
            client = self.client_release(f'desktop {i}', start)
            clients.add(client[1])
            retired = f'[PAGER] retired desktop mode={mode}\n'.encode()
            images = re.compile(rb'\[PAGER\] image mode=%d faults=[1-9]\d* unmaps=[1-9]\d*\n' % mode)
            if (self.log.count(retired) != 1 or len(images.findall(self.log)) != 2
                    or not images.search(self.log, start, client.start())):
                raise RuntimeError(f'desktop {mode}: expected one restart and both pager exits')
        self.until('both instances retired', lambda: PASS in self.log, 15)
        if len(clients) != 2:
            raise RuntimeError('missing distinct GPU client releases')
        print('Both pager pairs exited; two GPU clients released surfaces and buffers', flush=True)
        if self.linux:
            # Reap both peer owners before the standalone VM's global
            # free-page check. The Linux shell must remain responsive.
            self.terminal('finish', b'[HV] guest halted with interrupts off')
            self.until('Linux resource accounting', lambda: b'[HV] teardown: free pages before=' in self.log, 15)
            self.until('VM resource return', lambda: re.search(
                rb'(?m)^\[HV\] teardown: free pages before=[^\r\n]+ OK\r?$', self.log), 5)
        self.pause(.3)
        if self.recording:
            self.recording = False
            self.encode()


def run_windows(phase=None):
    signal.signal(signal.SIGTERM, lambda signo, _: sys.exit(128 + signo))
    try:
        run_session(partial(Windows, phase=phase))
    except PowerCut:
        if phase != 'interrupt':
            raise
    else:
        if phase == 'interrupt':
            raise RuntimeError('missing interrupted checkpoint')


if __name__ == '__main__':
    run_windows()

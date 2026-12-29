#!/usr/bin/env python3
"""Record Japanese and Russian typed into the native Write on one RBT desktop, each chosen in its source menu.

python3 -IB scripts/record_orbit_input_vst.py --efi BOOTX64.EFI --assets DIR --atlas UiTextData.bin --output DIR

The EFI has the desktop and Write linked in as its native app. --assets has the prebuilt fonts.rbtf and
art/{prism,sumi,solstice}.rbta, and --atlas is the lib/graphics/UiTextData.bin of the same build. As in
record_prism_vst.py, a private copy of the EFI boots from a temporary FAT ESP, without any other disk, network or GL,
while this holds the VM lock.

The desktop is 1152x720, with Spine frames, the floating Sumi panel and the Solstice wallpaper. It opens Write by
itself, centered, as its only window. Any sign of a nested desktop, a machine, a package app or a launch from the
panel in the serial log fails the run.

The input source changes only by pointer: clicks in the panel and its source menu go from English to Japanese, and
later to Russian. Each must highlight the row before its click, close the menu, change the source named in the panel,
be traced by Write's host, and leave Write's text and caret alone. Which source the panel names is for a visual check,
of crops/*-indicator.png and the *-menu, *-row and *-chosen shots.

All input is PS/2 through QMP, and all pictures are QMP screendumps. The video is the whole screen, not cropped,
scaled, labelled, cut or retimed. Each milestone must appear on the scanout before the tour goes on. Write's page is
compared exactly with one painted from the atlas: text, caret, underline and active clause, also for Russian.
Candidates are compared exactly too.

After encoding, the MP4 is decoded again. Its frames must be the raw frames, one for one and at the same times, and each
milestone must look like its raw frame. "playback" in report.json has the first and last change and the longest gap of
each of "regions" and of all combined, for the raw and the decoded pixels at the same raw times. In both, each region
must change often enough, and all combined must never stand still for longer than ACTIVITY_GAP, including at the start
and the end.

DIR must be new or empty. It gets tour.mp4, shots/ (raw milestones, the same from the video as decoded-*, and
setup-ready from before the recording), crops/, serial.log, qemu.out and report.json. After a failure there is also
failure.png, and the footage, if any, is failed-tour.mp4 instead.
"""
import argparse
from contextlib import chdir, contextmanager, suppress
from functools import partial
import hashlib
import json
import math
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import time

from PIL import Image, ImageChops, ImageStat

sys.path.insert(0, str(Path(__file__).resolve().parent))
from record_prism_vst import (ART, QEMU, ROOT, Recorder, check_host, cli, firmware, frame_bytes, launch, new_output,
                              session)
from test_ime_qmp import (BLUE, INK, PAD, PAPER, PITCH, SELECTED, SELECTED_INK, font_reader, selected_text,
                          selection)

SIZE = WIDTH, HEIGHT = 1152, 720
THEME = 'p:s:v:l:1:0:12'        # Base Prism, panel Sumi, frames Spine, wallpaper Solstice; motion, floating, gap 12.
PARKED = 1092, 690              # Bare desktop, for the pointer check at startup.
SESSION_SECONDS = 300
TOUR_SECONDS, TOUR_FPS = 45, 30 # Generous estimates, for the space check.
FAILED_VIDEO = 'failed-tour.mp4'
FAILED_SHOTS = 6                # How many of the last distinct frames of a failed phase to keep as shots.

# Pass criteria for the recording and the decoded video.
ACTIVITY_GAP = 1.0              # Seconds without a visible change in any region.
CHANGED_LEVEL = 40              # How much a channel of a changed pixel differs.
VISIBLE_PIXELS = 12             # Changed pixels which count as visible.
LEAST_CHANGES = {'text': 10, 'candidates': 5, 'indicator': 2, 'menu': 4, 'pointer': 4}
PLAYBACK_ERROR = 4              # Mean difference of a channel from the raw frame, of 255.
PTS_ERROR = .005

# The panel's source control and its menu, from user/home/OsPanel.fs, as measured with this theme.
SOURCE_BUTTON = WIDTH - 339, 32
INDICATOR = WIDTH - 395, 16, WIDTH - 299, 48
MENU = WIDTH - 535, 60, WIDTH - 300, 250
ROW_X, ROWS_TOP, ROW_PITCH = WIDTH - 405, MENU[1] + 10, 34
ENGLISH, JAPANESE, RUSSIAN_ROW = 0, 3, 4        # Rows of the menu, which are also the IDs of the sources.
MENU_OPENED, MENU_CLOSED = 2500, 1000   # Changed pixels of MENU: at least, and less than. The pointer has under 300.
ROW_MARK = (200, 255), (60, 140), (30, 110)     # Sumi's vermilion bar, at the left of the highlighted row.
ROW_MARK_WIDTH, ROW_MARK_PIXELS = 20, 60        # Where to look for it, and how much of its 3x32 to require.

# The native Write, whose content user/home/DesktopHome.fs centers. Its page is as in Wisp's NativeHost.fs and
# Editors.fs: inside a margin, a focus ring and a bevel, the paper begins one pixel before the text.
WRITE_SIZE = 760, 420
WRITE_AT = (WIDTH - WRITE_SIZE[0]) // 2, (HEIGHT - WRITE_SIZE[1]) // 2
WRITE_BOX = *WRITE_AT, WRITE_AT[0] + WRITE_SIZE[0], WRITE_AT[1] + WRITE_SIZE[1]
SHEET = tuple(edge + inset for edge, inset in zip(WRITE_BOX, (PAD + 2, PAD + 2, -PAD - 2, -PAD - 2)))
SHEET_SIZE = SHEET[2] - SHEET[0], SHEET[3] - SHEET[1]
TEXT = 1                        # Of the first line's corner, from the corner of the paper, on both axes.
ACTIVE = 199, 225, 255          # Behind the clause being converted.
BESIDE_MENU = MENU[0] - SHEET[0]        # The width of the paper that neither the menu nor a pointer in it covers.

OPTION_INK, OPTION = (43, 50, 61), (251, 252, 253)      # Candidates which are not selected.
OPTION_PITCH = 38
PANEL_AREA = WRITE_BOX[0] - 40, WRITE_BOX[1], *SIZE     # Where candidates can be.

REST = 1008, 154                # Where the pointer waits: bare wallpaper right of Write, below the panel.
REGIONS = {                     # To watch for changes.
    'text': (SHEET[0], SHEET[1], MENU[0], SHEET[1] + TEXT + 3 * PITCH),
    'candidates': (WRITE_BOX[0], MENU[3], WRITE_BOX[2], WRITE_BOX[3]),
    'indicator': INDICATOR, 'menu': MENU, 'pointer': (972, 58, 1100, 200)}

KYO_PACE, SENTENCE_PACE, RUSSIAN_PACE = (.150, .185), (.125, .165), (.160, .170)
DWELL = .32                     # After a milestone is seen.
PRESS = .06                     # Of the pointer's button.
START_SECONDS, MENU_SECONDS, HOVER_SECONDS = .25, .25, .3   # To read the first view, the menu and the chosen row.
FINAL_SECONDS = .55
SECONDS = 8                     # For any response,
SOURCE_SECONDS = 3              # but for those of the source menu.

READINGS = 'きょ', '今日', '京都'
WEATHER, ALTERNATIVE = '今日は天気がいいです', '経は天気がいいです'
CLAUSES = '今日は', '経は'
RUSSIAN = 'Привет, мир!'
RUSSIAN_KEYS = [('shift', 'g'), *((key,) for key in 'hbdtn'), ('shift', 'slash'), ('spc',),
                *((key,) for key in 'vbh'), ('shift', '1')]
RUSSIAN_STEPS = 8               # How many of its 12 beginnings the frames must show.

# Serial lines. The first two are required, and none of the others may appear.
DESKTOP_READY = rb'^.*\[DESKTOP-HOME\] ready'
WRITE_PRESENTED = rb'^.*\[WINDOW\] software frame presented'
FORBIDDEN = re.compile(
    rb'^.*(?:\[GUEST-DESKTOP\]|\[RBT-MACHINE\] started|\[PKG-APP\]|'
    rb'\[MACHINES\] software frame presented|\[PANEL\] launch|'
    rb'\[DESKTOP-HOME\] (?:dynamic launch|unknown initial profile)|'
    rb'\[WINDOW\] (?:closed|.*\bFAIL)|\[IME\] FAIL|\[FOREIGN\] fault).*$', re.M)
# The compositor logs this once, for the physical provider to desktop root relation. A second one is a nested desktop.
NESTED = re.compile(rb'\[NEST\] parent surface configured(?=[^\n]*\n)')
# Each surface reports its viewport once: first the whole desktop, then the one Write.
VIEWPORT = re.compile(rb'\[GFX\] guest viewport (\d+) (\d+) (\d+) (\d+)(?=\r?\n)')
VIEWPORTS = (0, 0, *SIZE), (*WRITE_AT, *WRITE_SIZE)


def check(passed, message):
    if not passed:
        raise RuntimeError(message)


def difference(a, b):
    """How many pixels visibly differ between two pictures of one size."""
    red, green, blue = ImageChops.difference(a, b).split()
    worst = ImageChops.lighter(ImageChops.lighter(red, green), blue)
    return sum(worst.histogram()[CHANGED_LEVEL + 1:])


def pixels_within(image, *ranges):
    """How many pixels have each channel in its inclusive range."""
    masks = [channel.point([255 if low <= value <= high else 0 for value in range(256)])
             for channel, (low, high) in zip(image.split(), ranges)]
    return ImageChops.darker(ImageChops.darker(masks[0], masks[1]), masks[2]).histogram()[255]


def marked(image, row):
    """Whether the source menu highlights this row."""
    top = ROWS_TOP + row * ROW_PITCH
    mark = image.crop((MENU[0], top, MENU[0] + ROW_MARK_WIDTH, top + ROW_PITCH - 2))
    return pixels_within(mark, *ROW_MARK) >= ROW_MARK_PIXELS


class Changes:
    """When a part of the screen visibly changed."""
    def __init__(self, box):
        self.box, self.last, self.stamps = box, None, []

    def add(self, stamp, image):
        shown = image.crop(self.box)
        if self.last is None:
            self.last = shown
        elif difference(self.last, shown) >= VISIBLE_PIXELS:
            self.last = shown
            self.stamps.append(stamp)


class Watched:
    """The changes of each region, and of any of them."""
    def __init__(self):
        self.parts = {name: Changes(box) for name, box in REGIONS.items()}

    def add(self, stamp, image):
        for part in self.parts.values():
            part.add(stamp, image)

    def report(self, end):
        stamps = {name: part.stamps for name, part in self.parts.items()}
        stamps['combined'] = sorted(set().union(*stamps.values()))
        report = {}
        for name, changes in stamps.items():
            edges = [0, *changes, end]
            gap, since = max(((b - a, a) for a, b in zip(edges, edges[1:])), key=lambda gap: gap[0])
            report[name] = {'changes': len(changes), 'first_change': changes[0] if changes else None,
                            'last_change': changes[-1] if changes else None,
                            'longest_gap_seconds': round(gap, 6), 'longest_gap_start': since}
        return report


def presentation(video):
    """The presentation time of each frame, and the duration."""
    probe = json.loads(subprocess.run(
        ['ffprobe', '-v', 'error', '-select_streams', 'v:0', '-show_entries',
         'frame=best_effort_timestamp_time:format=duration', '-of', 'json', str(video)],
        stdout=subprocess.PIPE, check=True, timeout=300).stdout)
    return [float(frame['best_effort_timestamp_time']) for frame in probe['frames']], float(probe['format']['duration'])


def decoded(video, count):
    """Yield exactly `count` frames as RGB images."""
    size = WIDTH * HEIGHT * 3
    with subprocess.Popen(['ffmpeg', '-nostdin', '-loglevel', 'error', '-i', str(video),
                           '-vf', 'scale=in_color_matrix=bt709:in_range=tv:out_range=pc,format=rgb24',
                           '-fps_mode', 'passthrough', '-enc_time_base', '1:1000', '-f', 'rawvideo', '-'],
                          stdout=subprocess.PIPE) as proc:
        for number in range(count):
            data = proc.stdout.read(size)
            check(len(data) == size, f'the video ends at frame {number} of {count}, or is not {WIDTH}x{HEIGHT}')
            yield Image.frombytes('RGB', SIZE, data)
        check(not proc.stdout.read(1), f'the video has more than {count} frames, or is not {WIDTH}x{HEIGHT}')
        check(proc.wait(timeout=30) == 0, 'the video does not decode')


class DesktopRecorder(Recorder):
    """The Prism recorder with smooth input, serial evidence and milestones, for a desktop with only Write."""
    def __init__(self, output, *args):
        super().__init__(*args, size=SIZE, parked=PARKED)
        self.output = output
        self.searched = 0           # How much of the log has been checked.
        self.encoding = False       # Whether tour.mp4 was at least begun.
        self.check_video = None     # Set by the tour: verifies the encoded video.
        self.evidence |= {'theme': THEME, 'serial': [], 'parent_surfaces': 0, 'viewports': [], 'pointer': []}

    # ---- serial log ----

    def update(self):
        super().update()
        if len(self.log) > self.searched:
            start = self.log.rfind(b'\n', 0, self.searched) + 1     # The last line may have been incomplete.
            self.searched = len(self.log)
            if found := FORBIDDEN.search(self.log, start):
                raise RuntimeError(f'not a desktop with only Write: {found[0].decode("ascii", "replace").strip()}')
            self.evidence['parent_surfaces'] += len(NESTED.findall(self.log, start))
            check(self.evidence['parent_surfaces'] <= 1, 'a nested desktop: more than one [NEST] parent surface')
            viewports = self.evidence['viewports']
            viewports += [tuple(map(int, found.groups())) for found in VIEWPORT.finditer(self.log, start)]
            check(viewports == list(VIEWPORTS)[:len(viewports)], f'unexpected guest viewports: {viewports}')

    def check_surfaces(self):
        """Require exactly the one root relation, and the viewports of the desktop and then Write."""
        self.update()
        count, viewports = self.evidence['parent_surfaces'], self.evidence['viewports']
        check(count == 1, f'{count} [NEST] parent surface lines, not 1')
        check(viewports == list(VIEWPORTS), f'the guest viewports are {viewports}, not {list(VIEWPORTS)}')

    def mark(self):
        self.update()
        return len(self.log)

    def witness(self, pattern, start=0, seconds=60):
        """Wait for a serial line, and keep it for the report."""
        regex = re.compile(pattern, re.M)
        found = self.until(pattern.decode(), lambda: regex.search(self.log, start), seconds)
        self.evidence['serial'].append(found[0].decode('ascii', 'replace').strip())

    # ---- input ----

    def pause(self, seconds):
        end = time.monotonic() + seconds
        while time.monotonic() < end:
            self.update()
            time.sleep(.002)

    def move(self, target):
        super().move(target)
        if self.recording:
            self.evidence['pointer'].append((self.now(), *self.pointer))

    def glide(self, target):
        """Move smoothly, starting and stopping slowly."""
        start, begin = self.pointer, time.monotonic()
        seconds, part = .25 + math.dist(start, target) / 2000, 0
        while part < 1:
            part = min(1, (time.monotonic() - begin) / seconds)
            ease = part * part * (3 - 2 * part)
            self.move(tuple(round(a + (b - a) * ease) for a, b in zip(start, target)))
            self.pause(.008)        # Captures every frame which is due meanwhile.

    def tap(self):
        """A quick click where the pointer is. It does not wait: what follows must see its effect."""
        with self.action('tap', self.pointer):
            self.button(True)
            self.pause(PRESS)
            self.button(False)

    def strike(self, *names):
        """Press these keys in order and release them in reverse, without a pause that would slow the typing."""
        for name, down in [(name, True) for name in names] + [(name, False) for name in names[::-1]]:
            self.input({'type': 'key', 'data': {'key': {'type': 'qcode', 'data': name}, 'down': down}})
            self.drain_ps2()

    # ---- pixels ----

    def image(self, data):
        return Image.frombytes('RGB', SIZE, data[len(self.header):])

    def screen(self):
        """The latest frame, or before the recording a new screenshot."""
        if self.recording:
            return self.image(self.last)
        self.capture('probe.ppm')
        return self.image(Path('probe.ppm').read_bytes())

    def file_image(self, file):
        return self.image(Path(f'frames/{file:05d}.ppm').read_bytes())

    # ---- evidence ----

    @contextmanager
    def action(self, *what):
        now = self.now()
        event = {'action': what, 'due': now, 'start': now}
        self.events.append(event)
        yield event
        event['end'] = self.now()

    def seconds(self, stamp):
        """When this was in the recording."""
        return round((stamp - self.frames[0][0]) / 1e9, 6)

    def files_since(self, first):
        """The distinct files, in order, of the frames from this number on."""
        return list(dict.fromkeys(file for _, file, _ in self.frames[first:]))

    def keep_failure(self, first):
        with suppress(Exception):  # The failure itself matters more.
            self.frame()
        self.shots |= {f'failed-{n + 1}': file for n, file in enumerate(self.files_since(first)[-FAILED_SHOTS:])}

    # ---- video ----

    def encode(self, output):
        self.encoding = True
        super().encode(output)
        try:
            self.check_video(output)
        except Exception:
            # The session deletes tour.mp4 after a failure.
            output.rename(output.with_name(FAILED_VIDEO))
            self.evidence['video'] = {'file': FAILED_VIDEO, 'result': 'fail'}
            raise
        self.evidence['video'] = {'file': output.name, 'result': 'pass'}

    def encode_failed(self):
        """After a failure, encode all the footage there is, and add it to the report as failed.

        The session has already written the report and released the VM lock.
        """
        if not self.frames or self.encoding:  # Encoding the same frames again would not help.
            return
        path, video = self.output / FAILED_VIDEO, {'file': FAILED_VIDEO, 'result': 'fail'}
        print(f'Failed, now encoding the footage as {path}', flush=True)
        try:
            super().encode(path)
        except Exception as exc:
            path.unlink(missing_ok=True)
            video = {'file': None, 'result': 'fail', 'error': str(exc) or type(exc).__name__}
        report = self.output / 'report.json'
        report.write_text(json.dumps({**json.loads(report.read_text(encoding='utf-8')), 'video': video}, indent=1)
                          + '\n', encoding='utf-8')


class WritePixels:
    """What a picture of the desktop shows in Write. This needs only the atlas, not a recorder."""
    def __init__(self, glyphs):
        self.glyphs = glyphs

    def sheet(self, lines, preedit='', clause=None):
        """Write's paper with these lines, painted in the order of Editors.fs.

        A preedit follows the last line, and the paper then ends below it, as candidates may cover the rest.
        `clause` is (text before it in the preedit, its text). The caret is at its start, over its fill, or else
        at the end of all text.
        """
        width, height = SHEET_SIZE
        if preedit:
            height = TEXT + len(lines) * PITCH
        image = Image.new('RGB', (width, height), PAPER)
        for n, line in enumerate(lines):
            y = TEXT + n * PITCH
            if n < len(lines) - 1:
                self.glyphs.paint(image, TEXT, y, line, INK)
                continue
            start = TEXT + self.glyphs.width(line)
            end = caret = start + self.glyphs.width(preedit)
            if clause:
                before, active = clause
                caret = start + self.glyphs.width(before)
                image.paste(ACTIVE, (caret, y, caret + self.glyphs.width(active), y + PITCH))
            image.paste(INK, (caret - 1, y, caret + 1, y + PITCH))
            self.glyphs.paint(image, TEXT, y, line + preedit, INK)
            if preedit:
                image.paste(BLUE, (start, y + PITCH - 2, end, y + PITCH - 1))
        # The editor clears this edge last. It hides the left half of a caret at the start of a line.
        image.paste(PAPER, (0, 0, TEXT, height))
        image.paste(PAPER, (0, 0, width, TEXT))
        return image

    @staticmethod
    def shows(image, sheet, width=SHEET_SIZE[0]):
        """Whether Write shows exactly this paper, up to a width."""
        left, top = SHEET[:2]
        part = image.crop((left, top, left + width, top + sheet.height))
        return part.tobytes() == sheet.crop((0, 0, width, sheet.height)).tobytes()

    def offers(self, image, options, selected):
        """Whether the panel shows these candidates in adjacent rows, with this one selected."""
        area = image.crop(PANEL_AREA)
        found = selected_text(area, self.glyphs(options[selected], SELECTED_INK, SELECTED))
        if not found:
            return False
        for n, option in enumerate(options):
            if n != selected:
                bitmap = self.glyphs(option, OPTION_INK, OPTION)
                x, y = found[0], found[1] + OPTION_PITCH * (n - selected)
                if area.crop((x, y, x + bitmap.width, y + bitmap.height)).tobytes() != bitmap.tobytes():
                    return False
        return True

    # ---- looks: functions of a picture, for WriteInput.see ----

    def composing(self, lines, preedit, options, selected=0, clause=None):
        """A look for this preedit after the last of these lines, with its candidates."""
        sheet = self.sheet(lines, preedit, clause)
        return lambda image: self.shows(image, sheet) and self.offers(image, options, selected)

    def committed(self, *lines):
        """A look for a page with only these lines, the caret after them, and no candidates."""
        sheet = self.sheet(lines)
        return lambda image: self.shows(image, sheet) and selection(image.crop(PANEL_AREA)) is None


class WriteInput(WritePixels):
    """The tour, driven through a DesktopRecorder."""
    def __init__(self, recorder, glyphs):
        super().__init__(glyphs)
        self.recorder = recorder
        self.source = ENGLISH
        self.indicators = []        # The names seen in the panel, as pictures.
        self.milestones = []        # (name, number of its raw frame)
        self.russian = None         # The first raw frame in which it can be seen.
        recorder.check_video = self.verify_video
        recorder.evidence |= {'write': WRITE_BOX, 'regions': REGIONS, 'milestones': [], 'pace': {}, 'criteria': {
            'activity_gap_seconds': ACTIVITY_GAP, 'visible_pixels': VISIBLE_PIXELS, 'least_changes': LEAST_CHANGES,
            'playback_mean_error': PLAYBACK_ERROR, 'presentation_time_error_seconds': PTS_ERROR}}

    def keep_indicator(self, name):
        """Save the source's name as the panel shows it."""
        self.indicators.append(self.recorder.screen().crop(INDICATOR))
        self.indicators[-1].save(self.recorder.output / f'crops/{name}-indicator.png')

    def keep_text(self, name):
        self.recorder.screen().crop(REGIONS['text']).save(self.recorder.output / f'crops/{name}-text.png')

    # ---- steps ----

    def type(self, name, keys, pace):
        """Type chords at a slightly uneven pace, measured from press to press. Return right after the last one."""
        low, high = pace
        starts = []
        with self.recorder.action('type', name):
            for n, names in enumerate(keys):
                if starts:
                    interval = low + (high - low) * (n * 3 % 5) / 4
                    self.recorder.pause(max(0, starts[-1] + interval - time.monotonic()))
                starts.append(time.monotonic())
                self.recorder.strike(*names)
        self.recorder.evidence['pace'][name] = {
            'target_ms': [low * 1e3, high * 1e3],
            'measured_ms': [round((b - a) * 1e3, 1) for a, b in zip(starts, starts[1:])]}

    def milestone(self, name):
        """Keep the latest raw frame under this name."""
        recorder, number = self.recorder, len(self.recorder.frames) - 1
        recorder.shots[name] = recorder.frames[number][1]
        self.milestones.append((name, number))
        recorder.evidence['milestones'].append(
            {'name': name, 'frame': number, 'seconds': recorder.seconds(recorder.frames[number][0])})

    def see(self, name, look, dwell=DWELL, seconds=SECONDS):
        """Wait until the scanout has this look, keep that very frame, and stay on it."""
        seen = None

        def observe():
            nonlocal seen
            if self.recorder.last is seen:  # Look only once at each frame.
                return False
            seen = self.recorder.last
            return look(self.recorder.image(seen))

        self.recorder.until(name, observe, seconds)
        self.milestone(name)
        self.recorder.pause(dwell)

    def step(self, name, keys, look, dwell=DWELL):
        with self.recorder.action('key', *keys):
            self.recorder.strike(*keys)
        self.see(name, look, dwell)

    def choose_source(self, name, row, *lines):
        """Choose a row of the source menu by pointer, from REST and back. Write must go on showing these lines."""
        recorder = self.recorder
        before = recorder.screen()
        menu, sheet = before.crop(MENU), self.sheet(lines)

        def opened(image):
            return difference(menu, image.crop(MENU)) >= MENU_OPENED and marked(image, self.source)

        def chosen(image):
            indicator = image.crop(INDICATOR)
            return (difference(menu, image.crop(MENU)) < MENU_CLOSED
                    and all(difference(old, indicator) >= VISIBLE_PIXELS for old in self.indicators)
                    and self.shows(image, sheet, BESIDE_MENU))  # The pointer is still where the menu was.

        with recorder.action('source', name):
            recorder.glide(SOURCE_BUTTON)
            recorder.tap()
            self.see(f'{name}-menu', opened, MENU_SECONDS, SOURCE_SECONDS)
            recorder.glide((ROW_X, ROWS_TOP + row * ROW_PITCH + ROW_PITCH // 2))
            self.see(f'{name}-row', lambda image: marked(image, row), HOVER_SECONDS, SOURCE_SECONDS)
            start = recorder.mark()
            recorder.tap()
            self.see(f'{name}-chosen', chosen, 0, SOURCE_SECONDS)
            recorder.witness(rb'^.*\[IME\] source %d\b' % row, start, SOURCE_SECONDS)
            self.source = row
            self.keep_indicator(name)
            recorder.glide(REST)    # Takes over .25 s, in which the new source can be read.

    # ---- the tour ----

    def prepare(self):
        """Wait for the desktop, and for the Write that it opened: blank, focused and in its place."""
        recorder = self.recorder
        recorder.ready()
        recorder.witness(DESKTOP_READY)
        recorder.witness(WRITE_PRESENTED)
        recorder.glide(REST)
        blank = self.committed('')
        shown, since = None, 0

        def settled():
            nonlocal shown, since
            image = recorder.screen()
            indicator = image.crop(INDICATOR).tobytes()
            if not blank(image) or indicator != shown:
                shown, since = indicator, time.monotonic()
            return time.monotonic() - since >= .5

        recorder.until(f'a blank, focused Write at {WRITE_AT} and a steady panel', settled, 30, .05)
        recorder.check_surfaces()   # No key is sent before this.
        recorder.screen().save(recorder.output / 'shots/setup-ready.png')

    @contextmanager
    def phase(self, name):
        """One step of the tour. On failure, keep its last frames."""
        recorder = self.recorder
        print(f'{recorder.now():8.3f} s  {name}', flush=True)
        first = len(recorder.frames)
        try:
            with recorder.action('phase', name):
                yield
        except Exception:
            recorder.keep_failure(first)
            raise

    def play_japanese(self):
        self.milestone('english')
        self.keep_indicator('english')
        self.recorder.pause(START_SECONDS)
        self.choose_source('japanese', JAPANESE, '')

    def play_predictions(self):
        self.type('kyo', [(key,) for key in 'kyo'], KYO_PACE)
        first, second, third = READINGS
        self.see('kyo', self.composing([''], first, READINGS, 0))
        self.step('kyo-today', ['down'], self.composing([''], second, READINGS, 1))
        self.step('kyo-kyoto', ['down'], self.composing([''], third, READINGS, 2))
        self.step('kyoto-committed', ['ret'], self.committed(third))
        self.step('second-line', ['ret'], self.committed(third, ''), dwell=0)

    def play_sentence(self):
        above = READINGS[2]
        first, alternative = CLAUSES
        rest, second, last = WEATHER[len(first):], '天気が', 'いいです'
        self.type('sentence', [(key,) for key in 'kyouhatenkigaiidesu'], SENTENCE_PACE)
        self.see('live-sentence', self.composing([above, ''], WEATHER, [WEATHER]), dwell=.45)
        on_first = self.composing([above, ''], WEATHER, CLAUSES, 0, clause=('', first))
        self.step('first-clause', ['spc'], on_first)
        self.step('alternative', ['down'],
                  self.composing([above, ''], ALTERNATIVE, CLAUSES, 1, clause=('', alternative)))
        self.step('restored', ['up'], on_first)
        self.step('second-clause', ['right'], self.composing([above, ''], WEATHER, [second], clause=(first, second)))
        self.step('first-again', ['left'], on_first)
        # From here on, the first clause is committed text before the preedit.
        on_second = self.composing([above, first], rest, [second], clause=('', second))
        self.step('partly-committed', ['shift', 'ret'], on_second, dwell=.45)
        self.step('last-clause', ['right'], self.composing([above, first], rest, [last], clause=(second, last)))
        self.step('second-again', ['left'], on_second)
        self.step('sentence-committed', ['ret'], self.committed(above, WEATHER))
        self.keep_text('japanese')
        self.step('third-line', ['ret'], self.committed(above, WEATHER, ''), dwell=0)

    def play_russian(self):
        above = READINGS[2], WEATHER
        self.choose_source('russian', RUSSIAN_ROW, *above, '')
        self.russian = len(self.recorder.frames)
        self.type('russian', RUSSIAN_KEYS, RUSSIAN_PACE)
        self.see('russian', self.committed(*above, RUSSIAN), FINAL_SECONDS)
        self.keep_text('russian')

    def play(self):
        recorder = self.recorder
        try:
            self.prepare()
        except Exception:
            with suppress(Exception):
                recorder.capture('probe.ppm')  # For failure.png.
            raise
        print('Recording', flush=True)
        try:
            recorder.start()
            for name, part in (('Japanese from the source menu', self.play_japanese),
                               ('kyo and its predictions', self.play_predictions),
                               ('a sentence, clause by clause', self.play_sentence),
                               ('Russian from the source menu', self.play_russian)):
                with self.phase(name):
                    part()
            recorder.finish()
            recorder.check_surfaces()
        except Exception:
            if recorder.recording:  # The footage ends here.
                recorder.recording, recorder.end = False, time.monotonic_ns()
            raise
        self.verify_recording()

    # ---- after the recording ----

    def verify_recording(self):
        """Require frames of the Russian line growing letter by letter, each exactly as from the atlas."""
        recorder = self.recorder
        line = 0, TEXT + 2 * PITCH, SHEET_SIZE[0], TEXT + 3 * PITCH
        lengths = {self.sheet([READINGS[2], WEATHER, RUSSIAN[:n]]).crop(line).tobytes(): n
                   for n in range(len(RUSSIAN) + 1)}
        seen, other = [], 0
        for file in recorder.files_since(self.russian):
            length = lengths.get(recorder.file_image(file).crop(SHEET).crop(line).tobytes())
            if length is None:      # A screendump can fall into the middle of an update.
                other += 1
            elif not seen or seen[-1] != length:
                seen.append(length)
        recorder.evidence['russian'] = {'text': RUSSIAN, 'lengths_seen': seen, 'other_frames': other}
        check(seen == sorted(seen) and len(set(seen) - {0}) >= RUSSIAN_STEPS and seen[-1] == len(RUSSIAN),
              f'the Russian line did not grow steadily: {seen}')

    def verify_video(self, video):
        """Compare the decoded video with the raw frames, and measure both at the times of the raw frames."""
        recorder = self.recorder
        times = [recorder.seconds(stamp) for stamp, _, _ in recorder.frames]
        end = recorder.seconds(recorder.end)
        stamps, duration = presentation(video)
        # Recorder.encode shows the last frame once more, for 1 ms at the end.
        check(len(stamps) - len(times) in (0, 1), f'the video has {len(stamps)} frames, for {len(times)} raw ones')
        errors = [abs(shown - at) for shown, at in zip(stamps, [*times, end])]
        worst = max(range(len(errors)), key=errors.__getitem__)
        check(errors[worst] <= PTS_ERROR, f'frame {worst} of the video is {errors[worst]:.3f} s off its raw time')

        wanted = {}
        for name, number in self.milestones:
            wanted.setdefault(number, []).append(name)
        boxes = {'screen': (0, 0, *SIZE), 'menu': MENU, 'write': WRITE_BOX}
        raw, playback, compared = Watched(), Watched(), []
        source = shown = None
        for n, image in enumerate(decoded(video, len(stamps))):
            at = times[n] if n < len(times) else end
            file = recorder.frames[min(n, len(times) - 1)][1]
            if file != shown:
                shown, source = file, recorder.file_image(file)
            raw.add(at, source)
            playback.add(at, image)
            for name in wanted.get(n, ()):
                image.save(recorder.output / f'shots/decoded-{name}.png')
                error = {where: round(max(ImageStat.Stat(ImageChops.difference(
                    image.crop(box), source.crop(box))).mean), 3) for where, box in boxes.items()}
                compared.append({'name': name, 'frame': n, 'raw_seconds': times[n], 'video_seconds': stamps[n],
                                 'mean_error': error})

        reports = {'raw': raw.report(end), 'decoded': playback.report(end)}
        recorder.evidence['playback'] = {
            'raw_frames': len(times), 'video_frames': len(stamps), 'raw_seconds': end, 'video_seconds': duration,
            'worst_time_error_seconds': round(errors[worst], 6), **reports, 'milestones': compared}
        problems = []
        for pixels, report in reports.items():
            gap, since = report['combined']['longest_gap_seconds'], report['combined']['longest_gap_start']
            if gap > ACTIVITY_GAP:
                problems.append(f'nothing changes in the {pixels} frames for {gap:.2f} s from {since:.2f} s')
            problems += [f'the region "{name}" changes only {report[name]["changes"]} of {least} times '
                         f'in the {pixels} frames'
                         for name, least in LEAST_CHANGES.items() if report[name]['changes'] < least]
        problems += [f'{entry["name"]} differs from its raw frame: {entry["mean_error"]}'
                     for entry in compared if max(entry['mean_error'].values()) > PLAYBACK_ERROR]
        check(not problems, 'the video: ' + '; '.join(problems))


def boot(stack, code, output):
    # As record_prism_vst.boot, but with this tour's display size, theme and recorder, and Write as the first app.
    return launch(
        stack,
        [QEMU, '-machine', 'q35,accel=kvm', '-cpu', 'host', '-m', '2048', '-smp', '2',
         '-drive', 'if=pflash,format=raw,readonly=on,file=' + str(code).replace(',', ',,'),
         '-drive', 'if=pflash,format=raw,file=vars.fd', '-drive', 'format=raw,snapshot=on,file=fat:esp',
         '-display', 'none', '-vga', 'none', '-device', f'virtio-gpu-pci,xres={WIDTH},yres={HEIGHT}',
         '-nic', 'none', '-monitor', 'none', '-fw_cfg', f'name=opt/fsc/theme,string={THEME}',
         '-fw_cfg', 'name=opt/fsc/fonts,file=fonts.rbtf',
         *(arg for name in ART for arg in ('-fw_cfg', f'name=opt/fsc/{name},file=art/{name}')),
         '-fw_cfg', 'name=opt/rbt-os/desktop-home,string=1',
         '-fw_cfg', 'name=opt/rbt-os/native-app-title,string=Write',
         '-fw_cfg', 'name=opt/rbt-os/ime-trace,string=1',
         '-fw_cfg', 'name=opt/fsc/start-profile,string=native-app',
         '-serial', 'file:serial.log', '-no-reboot', '-qmp', 'unix:qmp.sock,server=on,wait=off'],
        SESSION_SECONDS, partial(DesktopRecorder, output))


def record(code, output, glyphs, inputs):
    """Run the session. If it fails after the recording started, still encode the footage, marked as failed."""
    recorder = tour = None

    def start(stack):
        nonlocal recorder, tour
        recorder = boot(stack, code, output)
        recorder.evidence['inputs'] = inputs
        tour = WriteInput(recorder, glyphs)
        return recorder

    try:
        session(start, lambda _: tour.play(), output, SIZE)
    except Exception:
        if recorder:
            try:
                recorder.encode_failed()
            except Exception as exc:  # The first failure matters more.
                print(f'Could not keep the failed footage: {exc}', file=sys.stderr, flush=True)
        raise


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('--efi', type=Path, required=True, help='the BOOTX64.EFI with the native Write, a regular file')
    parser.add_argument('--assets', type=Path, required=True, metavar='DIR',
                        help='the prebuilt fonts.rbtf and art/*.rbta')
    parser.add_argument('--atlas', type=Path, required=True, help='lib/graphics/UiTextData.bin of the same build')
    parser.add_argument('--output', type=Path, required=True, help='a new or empty directory')
    args = parser.parse_args()
    if not args.efi.is_file() or args.efi.read_bytes()[:2] != b'MZ':
        parser.error(f'--efi is not a regular EFI executable: {args.efi}')
    # Where each input goes in the working directory.
    sources = {'esp/EFI/BOOT/BOOTX64.EFI': args.efi,
               **{name: args.assets / name for name in ('fonts.rbtf', *(f'art/{name}' for name in ART))}}
    for source in sources.values():
        if not source.is_file() or not source.stat().st_size:
            parser.error(f'not a regular file with content: {source}')
    try:
        glyphs = font_reader(args.atlas)
        for text in (*READINGS, WEATHER, ALTERNATIVE, RUSSIAN):
            glyphs.width(text)  # Every glyph must be there.
    except (OSError, ValueError) as exc:
        parser.error(f'--atlas: {exc}')
    check_host(parser, 'ffprobe')
    cache = ROOT / '.cache'
    cache.mkdir(exist_ok=True)
    needed = TOUR_SECONDS * TOUR_FPS * frame_bytes(SIZE)
    frames_root = next((root for root in (Path('/dev/shm'), cache) if shutil.disk_usage(root).free >= needed), None)
    if frames_root is None:
        parser.error(f'/dev/shm or {cache} needs {needed >> 20} MiB free')
    output = new_output(parser, args.output)
    code, variables = firmware()
    with (tempfile.TemporaryDirectory(prefix='write-input.', dir=cache) as name,
          tempfile.TemporaryDirectory(prefix='write-input-frames.', dir=frames_root) as frames):
        work = Path(name)
        (work / 'frames').symlink_to(frames)
        inputs = {}
        for target, source in sources.items():
            (work / target).parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(source, work / target)
            inputs[target] = hashlib.sha256((work / target).read_bytes()).hexdigest()
        shutil.copyfile(variables, work / 'vars.fd')
        for directory in ('shots', 'crops'):
            (output / directory).mkdir(parents=True)
        with chdir(work):
            record(code, output, glyphs, inputs)


if __name__ == '__main__':
    cli(main, 'Write input recording')

#!/usr/bin/env python3
"""Record two real nested RBT desktops running signed apps side by side, one without a VM and one in a VM.

python3 -IB scripts/record_twins_vst.py --generation FIXTURE --output DIR

FIXTURE comes from `test_installed_boot.py prepare-generation --compositor FILE`, without
--retain-candidate: disk.raw with signed generation 1 installed, package.pub and boot.pub. Its catalog must
start with Orbit, and also have Editor and Write. Its render worker must be a QA build (RBT_GPU_QA), which
logs [GPU-DRAW]. Only a private copy of the disk is attached, and there is no network. Run this from a
checkout, or a staged copy of its scripts/ and harness/hv/, on the VST host. It holds /tmp/vst-qemu.lock
while QEMU runs. Needs mtools.

Nothing overrides the fonts or the render worker. report.json has the SHA-256 and size of the font pack on the
disk's ESP, and the host must report that it loaded a pack of that size. Both guests must select Inter.

Everything happens through PS/2 and QMP keys. Before the recording, Machines starts the current OS with "Run
desktop" and "Run full OS", and is minimized while the VM boots. The recording starts once both guests show a moving Orbit:

  1. Both Orbits turn. The left one is paused, dragged to another pose, resumed, closed and launched again,
     while the right one keeps turning.
  2. Editor replaces Orbit on the left, and Write on the right. Each document is replaced, saved, closed and
     opened again. The same text must come back, and the other guest must not change.
  3. Write opens beside Editor in the left guest. The focus goes to Editor and back, and Write is moved and
     resized. A resize only clips these apps: they keep the size of their pixels.

The host must log a new depth-tested draw for each launch of Orbit, on different lanes for the two guests, and
compose both guests with VirGL. QEMU's i915 render time must grow in every phase. That time includes the
host's own desktop and the capture, not only the guests.

Each watch of a turning Orbit lasts until the frames show enough views of it and the host has logged enough of its
images, within a time limit. The capture never stops, and after the recording, even a failed one, the views are
counted again from its files. No watched Orbit may stand still for more than 1.2 s, nor may the right one at any
time from the first frame until the left one has restarted. "motion" in report.json has the longest stall and every
one over 0.7 s, by guest. A guest whose parent stops acknowledging frames, a failed guest service or a retired
machine also fails the run, and "failure_lines" has their serial lines.

DIR must be new or empty. It gets tour.mp4 (real time, without cuts), shots/, crops/ (unscaled text),
serial.log, qemu.out and report.json, and on failure also failure.png if there was a frame. If the recording had
started, a failure leaves all of its footage as failed-tour.mp4 instead of tour.mp4, and "video" in report.json
says that it failed. shots/setup-* are from before the recording. A failed phase also leaves its last distinct
frames.
"""
import argparse
from contextlib import chdir, contextmanager, suppress
from dataclasses import dataclass, field
from functools import partial
import hashlib
import json
import math
import os
from pathlib import Path
import re
import shutil
import statistics
import subprocess
import sys
import tempfile
import time

from PIL import Image, ImageChops

sys.path.insert(0, str(Path(__file__).resolve().parent))
from record_prism_vst import (QEMU, ROOT, VIDEO_FILTER, Recorder, check_host, cli, firmware, frame_bytes, launch,
                              new_output, session)
from d3d9_check import egl_scanout
from engine_screen import BAD
from installed_disk import ESP, MIB
from test_environment_desktop import SNAPSHOT, check, check_disk, press, regular, selector

RENDER_NODE = '/dev/dri/renderD128'
SIZE = 2560, 960
SESSION_SECONDS = 900
TOUR_SECONDS = 290      # An estimate with every watch at its limit, for the space check.
TOUR_FPS = 22           # Also for it. The host was measured to capture 16.7 frames per second.
FAILED_VIDEO = 'failed-tour.mp4'
STILL_SECONDS = .3
LATENCY = .45           # For a nested guest to follow the pointer, before and after each click.
KEY_SECONDS = .025      # Between key transitions.
CLOSE_SECONDS = 1.2     # For a closed app to retire. Until then the next window would not be centered.
DRAG_SECONDS = 2
DRAG_STEP = .09         # Between pointer moves in a drag, for the VM to keep up. Capture stays at 30 Hz.
FAILED_SHOTS = 6        # How many of the last distinct frames of a failed phase to keep as shots.

NAMES = 'left', 'right'
LABELS = 'No VM', 'VM'
GUEST = 1216, 800
HOMES = (32, 90), (1296, 90)    # Guest content.
FRAME_BOTTOM = 892              # Below both guests' Prism frames.
PARKED = 1272, 926              # Bare desktop, between the labels.
REST = 1190, 775                # In a guest: bare desktop, clear of every place where an app is checked.

# The host uses Prism without tiling, like both guests.
THEME = 'prism:prism:prism:prism:1:0:12'
APPS = 48, 32                   # In a desktop's panel. The launcher searches as one types.
TITLE = 200, -18                # In a title bar, relative to its content.
CLOSE = -17, -17                # A close button, relative to the top right corner of the content.
# DesktopHome.fs centers the content of Machines, 940x620: it is at (810, 170) to (1750, 790).
MACHINES_TITLE = 1510, 153      # Not covered by the left guest.
MACHINES_MINIMIZE = 1677, 153   # While Machines is in front.
GAP_BOX = 1256, 300, 1288, 500  # Between the guests, where Machines shows until it is minimized.

HOST = r'^(?!\[G\d+\]).*'       # A VM's own serial lines start with [G<number>].
LINES = HOST, r'^\[G\d+\] .*'   # Where each guest's own lines are.
END = r'(?=\n)'                 # Not a partly written line.
# Per guest: how its launch is reported, and its title.
RUNS = ('desktop', 'RBT desktop: Current OS'), ('VM', 'RBT VM: Current OS')
# Both are the third Overview action of the current OS: first userspace, VM, desktop, and then, as the
# desktop runs, Stop, userspace, VM.
RUN_KEYS = 'end', '1', 'tab', 'tab', 'tab'
# Whole lines, from the host or either guest. None of them may appear.
FAILURE = re.compile(rb'^.*(?:\[NEST\] (?:parent stopped acknowledging|repeated frame rejection)|\[RBT-NATIVE\] FAILED|'
                     rb'\[NATIVE-DESKTOP\] FAIL|\[RBT-MACHINE\] retire(?:d|ment not confirmed)).*$', re.M)
IMPORT = re.compile(rb'^(?!\[G\d+\]).*\[NEST-3D\] virgl title=(RBT (?:desktop|VM): Current OS) '
                    rb'appFrame=\d+ serial=(\d+) size=960x620 rects=[1-9]\d*$', re.M)
FONTS = 'fonts.rbtf'            # The ESP's pack, extracted only to be reported.


# ---- apps -------------------------------------------------------------------

@dataclass(frozen=True)
class App:
    label: str
    package: str
    ui: str                 # Whether it takes the desktop's Inter,
    mono: str               # and its monospace face.
    size: tuple
    origin: tuple           # In a guest, as its only window.


@dataclass(frozen=True)
class TextApp(App):
    text: tuple             # Top left corner of the first line, relative to the app.
    pitch: int              # Between lines.
    width: int              # Of the part of each line to check.
    paper: bytes
    blank: tuple            # A box which stays empty below the texts used here.
    status: tuple           # A box which has at least `unsaved_pixels` of `unsaved` if there are unsaved edits.
    unsaved: bytes
    unsaved_pixels: int
    dark: bool              # Whether the ink is darker than the paper.
    cell: int = 0           # Width of a character, if they all have the same.


# Orbit has no text, so its App.fs refuses both faces.
ORBIT = App('Orbit', 'pkg-orbit', 'no', 'no', (960, 620), (128, 90))
# Colours and layout are from EditorApp.fs. The lines of CODE are short enough to stay clear of the second window.
EDITOR = TextApp('Editor', 'pkg-editor', 'yes', 'yes', (960, 620), (128, 90), text=(55, 72), pitch=21,
                 width=9 * 41, paper=bytes.fromhex('121c28'), blank=(60, 400, 380, 560), status=(90, 10, 300, 30),
                 unsaved=bytes.fromhex('e0c193'), unsaved_pixels=8, dark=False, cell=9)
# From pkg_write/App.fs and Window.fs. Its Save button is filled while there are unsaved edits.
WRITE = TextApp('Write', 'pkg-write', 'yes', 'no', (640, 440), (288, 180), text=(32, 76), pitch=24, width=570,
                paper=bytes.fromhex('fbf8f1'), blank=(40, 300, 600, 390), status=(546, 14, 606, 40),
                unsaved=bytes.fromhex('2d2923'), unsaved_pixels=300, dark=True)
SECOND = 544, 328               # Where GuestDesktop.place puts a Write beside another window.

CODE = '''module Tides

// High water, in hours after midnight.
let first = 3.2
let interval = 12.42

let highs =
    [ for n in 0 .. 3 ->
        first + float n * interval ]

for hour in highs do
    printfn "high water %5.2f" hour'''
PROSE = '''Notes from the second desktop

This window belongs to a whole operating system,
running in its own virtual machine.
The desktop beside it shares the host kernel.

Each one keeps its own documents.'''
ASIDE = '''Tide notes

The next high water comes twelve hours
and twenty-five minutes after the last.

Check the table in the editor.'''

# The rest of the US layout, as QEMU key codes.
PLAIN = {' ': 'spc', '\n': 'ret', '\t': 'tab', '-': 'minus', '=': 'equal', '[': 'bracket_left',
         ']': 'bracket_right', '\\': 'backslash', ';': 'semicolon', "'": 'apostrophe', '`': 'grave_accent',
         ',': 'comma', '.': 'dot', '/': 'slash'}
SHIFTED = dict(zip('!@#$%^&*()_+{}|:"~<>?', '1234567890-=[]\\;\'`,./'))


@dataclass
class Window:
    guest: int
    app: App
    origin: tuple           # In the guest.

    @property
    def at(self):
        return add(HOMES[self.guest], self.origin)

    def box(self, margin=0):
        width, height = self.app.size
        return margin, margin, width - margin, height - margin


# ---- checks -----------------------------------------------------------------

ORBIT_ROI = 192, 62, 768, 558   # The middle 60% x 80% of Orbit.
ROI_SIZE = ORBIT_ROI[2] - ORBIT_ROI[0], ORBIT_ROI[3] - ORBIT_ROI[1]
CHANGED_LEVEL = 40              # How much a channel of a changed pixel differs.
MOVED_PIXELS = 1000             # Changed pixels between two views of a turning Orbit: far more than a pointer has.
POSED_PIXELS = 10000            # And after the drag.
BOTH = 0, 1
INITIAL_COUNT = 30              # Different views of each Orbit, and also images of it which the host reports.
INITIAL_SECONDS = 4.2, 30       # The least and the most time for them.
WATCH_COUNT = 8                 # The same for the later, shorter watches.
WATCH_SECONDS = 1.6, 15
TAIL_SECONDS = .5               # Recorded after a watch has enough, so that none of it depends on its last frame.
STALL_SECONDS = 1.2             # The longest that an Orbit may stand still while it should turn.
LONG_GAP_SECONDS = .7           # Every longer one is reported.
PARTS = 4                       # Equal parts of the left Orbit's restart,
MOVING_PARTS = 3                # how many of them must show the right Orbit moving,
PART_CHANGES = 2                # and in how many changes of view each.
POSE_DRAG = (450, 330), (510, 300)  # Relative to Orbit: right 60, up 30.

MOVE = 16, -128                 # The second window's drag. It leaves the lines of CODE uncovered.
MOVING_CARD = 24, 64, 168, 110  # Its first typed line, to look for in each frame: clear of the pointer and the caret.
MOVING_POSITIONS = 5            # Distinct places, between its ends, at which the frames must show it.
NARROWER = 120
SHADES = 24                     # The least number of colours in antialiased text.
INKED_PIXELS = 100              # The least number of nearly solid pixels in it.


def add(a, b):
    return a[0] + b[0], a[1] + b[1]


def picture(data, box):
    return Image.frombytes('RGB', (box[2] - box[0], box[3] - box[1]), data)


def changed_pixels(a, b, size=ROI_SIZE):
    """How many pixels differ by more than CHANGED_LEVEL in some channel."""
    red, green, blue = ImageChops.difference(Image.frombytes('RGB', size, a), Image.frombytes('RGB', size, b)).split()
    worst = ImageChops.lighter(ImageChops.lighter(red, green), blue)
    return sum(worst.histogram()[CHANGED_LEVEL + 1:])


def pixels_within(channels, *ranges):
    """How many pixels have each channel in its inclusive range."""
    masks = [channel.point([255 if low <= value <= high else 0 for value in range(256)])
             for channel, (low, high) in zip(channels, ranges)]
    return ImageChops.darker(ImageChops.darker(masks[0], masks[1]), masks[2]).histogram()[255]


def shows_orbit(roi):
    """Whether this is Orbit's orange and cyan knot on navy."""
    channels = Image.frombytes('RGB', ROI_SIZE, roi).split()
    return (pixels_within(channels, (180, 255), (80, 200), (0, 100)) > 3000
            and pixels_within(channels, (0, 90), (100, 255), (100, 255)) > 3000
            and pixels_within(channels, (0, 24), (0, 40), (24, 80)) > 50000)


def gaps(stamps, start, end):
    """Each time from `start` to `end` without a stamp, and when it began."""
    edges = [start, *stamps, end]
    return [(b - a, a) for a, b in zip(edges, edges[1:])]


def longest_gap(stamps, start, end):
    return max(gaps(stamps, start, end), key=lambda gap: gap[0])


class Views:
    """The different views of one turning Orbit: each shows it, MOVED_PIXELS away from the one before."""
    def __init__(self):
        self.last, self.stamps, self.deltas = None, [], []
        self.rejected = 0       # Changes to something which is not an Orbit.

    def add(self, stamp, roi):
        if roi == self.last:
            return
        delta = None if self.last is None else changed_pixels(self.last, roi)
        if delta is not None and delta < MOVED_PIXELS:
            return
        if not shows_orbit(roi):
            self.rejected += 1
            return
        if delta is not None:
            self.deltas.append(delta)
        self.last = roi
        self.stamps.append(stamp)

    def parts(self, start, end):
        """The number of changes of view in each of PARTS equal parts of this time."""
        counts = [0] * PARTS
        for stamp in self.stamps[1:]:
            counts[min(PARTS - 1, (stamp - start) * PARTS // (end - start))] += 1
        return counts


def moving_parts(counts):
    return sum(count >= PART_CHANGES for count in counts)


@dataclass
class Watch:
    """A part of the recording in which these guests must show a turning Orbit."""
    name: str
    guests: tuple
    count: int                  # Of views, and of images.
    spread: bool                # Whether to require MOVING_PARTS.
    first: int                  # Its frames are [first, end).
    views: dict                 # Per guest, as seen live.
    end: int = None
    file: int = None            # The last one looked at.
    missing: list = field(default_factory=list)


def middle(text):
    """The numbers of the lines to compare: never the first or last, where the caret can be."""
    return range(1, text.count('\n'))


def strokes(character):
    """The keys to hold together for a character."""
    if character in SHIFTED:
        base = SHIFTED[character]
        return 'shift', PLAIN.get(base, base)
    if character.isupper():
        return 'shift', character.lower()
    return (PLAIN.get(character, character),)


def labels_filter():
    """Name each guest under its frame. The font is label.font in the current directory."""
    y = (FRAME_BOTTOM + SIZE[1]) // 2
    return ','.join([f"drawtext=fontfile=label.font:text='{text}':fontsize=30:fontcolor=white"
                     f':box=1:boxcolor=0x0b1020@0.6:boxborderw=12:x={x + GUEST[0] // 2}-text_w/2:y={y}-text_h/2'
                     for text, (x, _) in zip(LABELS, HOMES)] + [VIDEO_FILTER])


class Twins(Recorder):
    def __init__(self, output, *args):
        super().__init__(*args, size=SIZE, parked=PARKED, video_filter=labels_filter())
        self.output = output
        self.parsed = 0             # How much of the log has been searched for IMPORT.
        self.imports = [], []       # Per guest: (monotonic ns, serial) of each Orbit image the host has shown.
        self.lanes = [None, None]   # Per guest: the render lane of its live Orbit.
        self.closing = {}           # Per guest: (label, log position) of an app whose retirement is not yet seen.
        self.active = None          # The guest with the host's focus, if known.
        self.checks = []            # To run on the frames after the recording.
        self.watching = None        # The Watch which looks at each new frame.
        self.encoding = False       # Whether tour.mp4 was at least begun.
        self.setup_shots = 0
        pack = Path(FONTS).read_bytes()
        self.font_bytes = len(pack)
        self.evidence |= {'serial': [], 'gpu': [], 'motion': [], 'text': {}, 'lanes': [], 'watches': [],
                          'fonts': {'source': 'ESP /firmware/fonts.rbtf', 'size': len(pack),
                                    'sha256': hashlib.sha256(pack).hexdigest()}}

    def capture(self, path):
        egl_scanout(path)  # QMP has no surface to dump for a GL texture.

    def frame(self):
        super().frame()
        watch, (stamp, file, _) = self.watching, self.frames[-1]
        if watch and file != watch.file:
            watch.file = file
            for guest, views in watch.views.items():
                views.add(stamp, self.roi(guest, self.last))

    def encode(self, output):
        self.encoding = True
        super().encode(output)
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

    # ---- host GPU ----

    def render_ns(self):
        """The render engine time of each of QEMU's i915 clients, by ID. File descriptors may share one."""
        clients = {}
        for path in Path(f'/proc/{self.proc.pid}/fdinfo').iterdir():
            try:
                fields = dict(re.findall(r'^(drm-[^:\s]+):[ \t]*(.*)$', path.read_text(), re.M))
            except FileNotFoundError:
                continue  # Closed since it was listed.
            spent = re.fullmatch(r'(\d+) ns', fields.get('drm-engine-render', ''))
            if spent and fields.get('drm-driver') == 'i915' and 'drm-client-id' in fields:
                clients[fields['drm-client-id']] = int(spent[1])
        return clients

    @contextmanager
    def phase(self, name):
        """One step of the tour. Require i915 render time in it, and on failure keep its last frames."""
        print(f'{self.now():8.3f} s  {name}', flush=True)
        first, before = len(self.frames), self.render_ns()
        try:
            with self.action('phase', name):
                yield
            after = self.render_ns()
            delta = {client: after[client] - before[client] for client in before if client in after}
            self.evidence['gpu'].append({'phase': name, 'driver': 'i915', 'pid': self.proc.pid,
                                         'before_ns': before, 'after_ns': after, 'delta_ns': delta})
            check(any(spent > 0 for spent in delta.values()), f'no i915 render time during: {name}')
        except Exception:
            self.keep_failure(first)
            raise

    def keep_failure(self, first):
        with suppress(Exception):  # The failure itself matters more.
            self.frame()
        files = list(dict.fromkeys(file for _, file, _ in self.frames[first:]))[-FAILED_SHOTS:]
        self.shots |= {f'failed-{n + 1}': file for n, file in enumerate(files)}

    # ---- serial log ----

    def update(self):
        # As Recorder.update, but it searches only new lines: Orbit makes the host log one for every image.
        exited = self.proc.poll() is not None
        if exited or os.fstat(self.serial.fileno()).st_size > self.serial.tell():
            line = self.log.rfind(b'\n') + 1
            self.log += self.serial.read().replace(b'\r', b'')
            if bad := BAD.search(self.log, line):
                raise RuntimeError(bad[0].decode('ascii', 'replace'))
            if failed := FAILURE.search(self.log, line):
                raise RuntimeError(failed[0].decode('ascii', 'replace'))
            if exited:
                raise RuntimeError(f'QEMU exited early (rc={self.proc.returncode})')
            end, now = self.log.rfind(b'\n') + 1, time.monotonic_ns()
            for found in IMPORT.finditer(self.log, self.parsed, end):
                guest = [title for _, title in RUNS].index(found[1].decode())
                self.imports[guest].append((now, int(found[2])))
            self.parsed = end
        if self.recording and time.monotonic_ns() >= self.next:
            self.frame()

    def mark(self):
        self.update()
        return len(self.log)

    def wait(self, pattern, start=0, seconds=30):
        regex = re.compile(pattern.encode(), re.M)
        return self.until(pattern, lambda: regex.search(self.log, start), seconds, .03)

    def witness(self, pattern, start=0, seconds=60):
        """Wait for a line, and keep it for the report. Return its groups as text."""
        found = self.wait(pattern, start, seconds)
        self.evidence['serial'].append(found[0].decode('ascii', 'replace'))
        return [group.decode('ascii', 'replace') for group in found.groups()]

    def require_launch(self, window, start):
        """Require the lines of an app that opened at this place since `start`, and for Orbit a new GPU session."""
        lines, app = LINES[window.guest], window.app
        version, = self.witness(lines + rf'\[GUEST-DESKTOP\] launched {app.label} (\S+)' + END, start, 120)
        self.witness(lines + r'\[GFX\] guest viewport {} {} {} {}'.format(*window.origin, *app.size) + END, start)
        self.witness(lines + rf'\[PKG-APP\] package={app.package} ui={app.ui} mono={app.mono}' + END, start)
        self.witness(lines + r'\[PKG-APP\] dynamic \.rbo ready sha256=[0-9a-f]+.*' + END, start)
        self.witness(lines + rf'\[PKG-VERSION\] started version={re.escape(version)}' + END, start)
        if app is ORBIT:
            self.require_draw(window.guest, start)

    def require_draw(self, guest, start):
        """Require the first image of a new render session, drawn as one depth-tested indexed knot.

        Serials start at 1 in each session. The worker and the host must agree on lane, serial and ticket.
        """
        lane, ticket = self.witness(HOST + r'\[GPU-DRAW\] lane=(\d+) serial=1 ticket=(\d+) indexed=1 '
                                    r'indices=10752 depth=1' + END, start)
        self.witness(HOST + rf'\[WIN-GPU\] first image lane={lane} serial=1 ticket={ticket}' + END, start)
        check(lane != self.lanes[1 - guest], f'both guests render on lane {lane}')
        self.lanes[guest] = lane
        self.evidence['lanes'].append({'side': NAMES[guest], 'lane': int(lane), 'ticket': int(ticket)})

    def require_scene(self, guest):
        """Require that VirGL composed this guest's ordinary windows. The host reports the first such frame."""
        self.witness(HOST + rf'\[NEST-GPU\] virgl scene title={RUNS[guest][1]} rects=[1-9]\d* frame=[1-9]\d*' + END)

    # ---- input ----

    def pause(self, seconds):
        end = time.monotonic() + seconds
        while time.monotonic() < end:
            self.update()
            time.sleep(.002)

    def glide(self, target, seconds=None, step=.008):
        """Move smoothly, starting and stopping slowly, every `step` seconds. Return every point visited."""
        start, begin = self.pointer, time.monotonic()
        seconds = seconds or .25 + math.dist(start, target) / 2000
        points, part = [start], 0
        while part < 1:
            part = min(1, (time.monotonic() - begin) / seconds)
            ease = part * part * (3 - 2 * part)
            self.move(tuple(round(a + (b - a) * ease) for a, b in zip(start, target)))
            points.append(self.pointer)
            self.pause(step)  # Captures every frame which is due meanwhile.
        return points

    def click(self, point):
        self.glide(point)
        self.pause(LATENCY)
        self.button(True)
        self.pause(.1)
        self.button(False)
        self.pause(LATENCY)

    def rest(self, guest):
        """Leave the pointer where it covers nothing that is checked."""
        self.glide(add(HOMES[guest], REST))
        self.pause(LATENCY)

    def focus(self, guest):
        """Click a guest's outer title bar, which its own desktop does not see, unless it has the focus.

        Never twice in a row: two quick presses on a title bar maximize the window.
        """
        if self.active != guest:
            with self.action('focus', NAMES[guest]):
                self.click(add(HOMES[guest], TITLE))
            self.active = guest

    def chord(self, *names):
        """Press keys in this order and release them in reverse. Unlike `press`, this keeps the capture going."""
        for name, down in [(name, True) for name in names] + [(name, False) for name in names[::-1]]:
            self.input({'type': 'key', 'data': {'key': {'type': 'qcode', 'data': name}, 'down': down}})
            self.drain_ps2()
            self.pause(KEY_SECONDS)

    def type(self, text):
        for character in text:
            self.chord(*strokes(character))

    def drag(self, start, end, seconds=DRAG_SECONDS):
        """Drag with the left button. Return the points visited, and the range of frames taken meanwhile."""
        with self.action('drag', start, end) as event:
            self.glide(start)
            self.pause(LATENCY)
            self.button(True)
            self.pause(LATENCY)
            event['down'] = self.now()
            with self.span() as span:
                points = self.glide(end, seconds, DRAG_STEP)
                self.pause(LATENCY)
            event['up'] = self.now()
            self.button(False)
            self.pause(LATENCY)
        return points, span

    # ---- pixels ----

    def screen(self):
        """The PPM of the latest frame, or before the recording of a new screenshot."""
        if self.recording:
            return self.last
        self.capture('probe.ppm')
        return Path('probe.ppm').read_bytes()

    def crop(self, origin, box, data):
        stride = self.size[0] * 3
        (x, y), (left, top, right, bottom) = origin, box
        rows = range(len(self.header) + (y + top) * stride, len(self.header) + (y + bottom) * stride, stride)
        return b''.join(data[row + (x + left) * 3:row + (x + right) * 3] for row in rows)

    def still(self, label, look, accept=lambda shown: True, seconds=15, hold=STILL_SECONDS):
        """Return what `look` takes from the screen, once accepted and unchanged for `hold` seconds."""
        data, shown, accepted, since = None, None, False, 0

        def observe():
            nonlocal data, shown, accepted, since
            latest = self.screen()
            if latest is not data:  # Look only once at each frame.
                data = latest
                now = look(data)
                if now != shown:
                    shown, accepted, since = now, accept(now), time.monotonic()
            return shown if accepted and time.monotonic() - since >= hold else None

        return self.until(label, observe, seconds)

    def roi(self, guest, data=None):
        return self.crop(add(HOMES[guest], ORBIT.origin), ORBIT_ROI, self.screen() if data is None else data)

    def client(self, window, data=None):
        return self.crop(window.at, window.box(), self.screen() if data is None else data)

    def shows(self, window, data):
        """Whether an app is on the screen, unless another window covers it."""
        if window.app is ORBIT:
            return shows_orbit(self.roi(window.guest, data))
        blank = self.crop(window.at, window.app.blank, data)
        return blank == window.app.paper * (len(blank) // 3)

    def orbiting(self, guest):
        """Whether this guest shows a turning Orbit now."""
        before = self.roi(guest)
        if not shows_orbit(before):
            return False
        self.pause(.25)
        return changed_pixels(before, self.roi(guest)) >= MOVED_PIXELS

    # ---- evidence ----

    @contextmanager
    def action(self, *what):
        now = self.now()
        event = {'action': what, 'due': now, 'start': now}
        self.events.append(event)
        yield event
        event['end'] = self.now()

    @contextmanager
    def span(self):
        """Yield the [first, end) numbers of the frames taken in the body. The end is known only after it."""
        span = [len(self.frames), None]
        yield span
        span[1] = len(self.frames)

    def keep(self, name):
        with self.action('shot', name) as event:
            event['frame'] = self.shot(name)

    def keep_setup(self, name):
        """Save a screenshot at once: the frames which `shots` refers to exist only in the recording."""
        self.setup_shots += 1
        self.capture('probe.ppm')
        with Image.open('probe.ppm') as image:
            image.save(self.output / f'shots/setup-{self.setup_shots:02d}-{name}.png')

    def frame_data(self, span):
        """The time and PPM of each frame in a span which differs from the one before it."""
        last = None
        for stamp, file, _ in self.frames[slice(*span)]:
            if file != last:
                last = file
                yield stamp, Path(f'frames/{file:05d}.ppm').read_bytes()

    def seconds(self, stamp):
        """When this was in the recording."""
        return round((stamp - self.frames[0][0]) / 1e9, 6)

    def motion(self, name, guest, views, start, end):
        """What to report about the views of an Orbit in this time."""
        gap, since = longest_gap(views.stamps, start, end)
        return {'phase': name, 'side': NAMES[guest], 'start': self.seconds(start), 'seconds': (end - start) / 1e9,
                'views': len(views.stamps), 'rejected': views.rejected,
                'longest_still_seconds': gap / 1e9, 'longest_still_start': self.seconds(since),
                'long_gaps': [{'start': self.seconds(at), 'end': self.seconds(at + length), 'seconds': length / 1e9}
                              for length, at in gaps(views.stamps, start, end) if length > LONG_GAP_SECONDS * 1e9],
                'changes_in_parts': views.parts(start, end),
                'changed_pixels': {'least': min(views.deltas), 'median': statistics.median(views.deltas)}
                                  if views.deltas else None}

    def verify_orbit(self, name, guest, span, count=None, spread=False):
        """After the recording: require this many views of a turning Orbit in a span, or without `count` just one.

        A turning one may not stand still for more than STALL_SECONDS. `spread` requires MOVING_PARTS.
        """
        start, end = self.frames[span[0]][0], self.frames[span[1] - 1][0]
        distinct, views = set(), Views()
        for stamp, data in self.frame_data(span):
            roi = self.roi(guest, data)
            distinct.add(hashlib.sha256(roi).digest())
            views.add(stamp, roi)
        motion = self.motion(name, guest, views, start, end)
        self.evidence['motion'].append({**motion, 'frames': span[1] - span[0], 'distinct': len(distinct)})
        orbit = f'the {NAMES[guest]} Orbit'
        if count is None:
            check(len(distinct) == 1 and len(views.stamps) == 1, f'{name}: {orbit} was not steady')
        else:
            gap, since = motion['longest_still_seconds'], motion['longest_still_start']
            check(gap <= STALL_SECONDS, f'{name}: {orbit} stood still for {gap:.3f} s from {since:.3f} s')
            check(len(views.stamps) >= count, f'{name}: only {len(views.stamps)} of {count} views of {orbit}')
        if spread:
            moving = moving_parts(motion['changes_in_parts'])
            check(moving >= MOVING_PARTS, f'{name}: {orbit} moved in only {moving} of {PARTS} parts')

    def verify_later(self, *args, **options):
        self.checks.append(partial(self.verify_orbit, *args, **options))

    def images(self, guest, start, end):
        """The (monotonic ns, serial) of each image which the host reported in this time."""
        return [image for image in self.imports[guest] if start <= image[0] <= end]

    def missing(self, watch):
        """What a watch still lacks, judged by its frames until now."""
        if len(self.frames) <= watch.first:
            return ['no frames']
        start, end = self.frames[watch.first][0], self.frames[-1][0]
        missing = []
        for guest, views in watch.views.items():
            for what, found in ('views', views.stamps), ('images', self.images(guest, start, end)):
                if len(found) < watch.count:
                    missing.append(f'only {len(found)} of {watch.count} {what} of the {NAMES[guest]} Orbit')
            if watch.spread and (moving := moving_parts(views.parts(start, end))) < MOVING_PARTS:
                missing.append(f'the {NAMES[guest]} Orbit moved in only {moving} of {PARTS} parts')
        return missing

    @contextmanager
    def watch(self, name, guests, count, spread=False):
        """Require turning Orbits in the frames taken in the body, which must end with `gather`.

        The host must also have reported as many images of each, ever newer. All of the views are checked again
        after the recording.
        """
        watch = Watch(name, guests, count, spread, len(self.frames), {guest: Views() for guest in guests})
        self.watching = watch
        try:
            yield watch
        finally:
            self.watching, watch.end = None, len(self.frames)
            watch.missing = self.missing(watch)
            if watch.end > watch.first:
                self.report_watch(watch)
        check(not watch.missing, f'{name}: {", ".join(watch.missing)}')
        start, end = self.frames[watch.first][0], self.frames[watch.end - 1][0]
        for guest in guests:
            serials = [serial for _, serial in self.images(guest, start, end)]
            check(all(a < b for a, b in zip(serials, serials[1:])),
                  f'{name}: the {NAMES[guest]} Orbit images are out of order')
            self.verify_later(name, guest, (watch.first, watch.end), count=count, spread=spread)

    def report_watch(self, watch):
        start, end = self.frames[watch.first][0], self.frames[watch.end - 1][0]
        for guest, views in watch.views.items():
            images = self.images(guest, start, end)
            gap, since = longest_gap([stamp for stamp, _ in images], start, end)
            self.evidence['watches'].append({
                **self.motion(watch.name, guest, views, start, end), 'required': watch.count, 'missing': watch.missing,
                'longest_import_gap_seconds': gap / 1e9, 'longest_import_gap_start': self.seconds(since),
                'imports': [(self.seconds(stamp), serial) for stamp, serial in images]})

    def gather(self, watch, least, most):
        """Record for `least` seconds, and on until the watch has had enough for TAIL_SECONDS, or for `most`.

        If it still lacks something then, `watch` fails.
        """
        begin, enough = time.monotonic(), None
        while (now := time.monotonic()) - begin < most:
            if self.missing(watch):
                enough = None
            elif enough is None:
                enough = now
            elif now - enough >= TAIL_SECONDS and now - begin >= least:
                return
            self.pause(.05)

    # ---- setup, before the recording ----

    def refresh(self):
        """Require Machines to have the keyboard."""
        self.pause(.5)
        start = self.mark()
        press(self, 'f5')
        self.wait(SNAPSHOT, start)

    def run_machine(self, guest):
        """Start a guest from the current OS, the last row. It must open at its home and show a turning Orbit.

        The VM must not launch before that: the first guest's app still initializes its storage.
        """
        mode, _ = RUNS[guest]
        press(self, *RUN_KEYS)
        self.keep_setup(f'launch-{NAMES[guest]}')
        start = self.mark()
        press(self, 'ret')
        reply = self.wait(r'\[machines\] (accepted|rejected)$', start, 120)
        check(reply[1] == b'accepted', 'Machines rejected the launch')
        if guest == 1:
            self.wait(SNAPSHOT, reply.end())
            self.hide_machines()
        for line in (HOST + rf'\[RBT-MACHINE\] started {mode} 1',
                     HOST + r'\[GFX\] guest viewport {} {} {} {}'.format(*HOMES[guest], *GUEST),
                     LINES[guest] + r'\[GUEST-DESKTOP\] fonts selected=Inter regular=411640 semibold=419744 lucida=1',
                     LINES[guest] + r'\[GUEST-DESKTOP\] ready'):
            self.witness(line + END, start, 120)
        self.require_launch(Window(guest, ORBIT, ORBIT.origin), start)
        self.wait(SNAPSHOT, reply.end())  # Machines ignores commands until then.
        self.until(f'an image of the {NAMES[guest]} Orbit', lambda: self.imports[guest], 60)
        self.until(f'a turning {NAMES[guest]} Orbit', lambda: self.orbiting(guest), 60)
        self.keep_setup(f'{NAMES[guest]}-running')

    def hide_machines(self):
        """Minimize Machines while it is still in front, as the VM boots and has no window yet.

        Once both guests present frames, these gestures would compete with them for the display.
        """
        def gap(data):
            return self.crop((0, 0), GAP_BOX, data)

        machines = gap(self.screen())
        self.click(MACHINES_MINIMIZE)
        self.glide(PARKED)
        self.still('no Machines between the guests', gap, lambda now: now != machines)
        self.keep_setup('machines-minimized')

    def prepare(self):
        # The status comes from the package store: a retained g2 would show here.
        self.wait(r'\[UPDATES\] status ok=1 active=1 trial=0 .*candidate=0$', seconds=90)
        self.wait(r'\[MACHINES\] delegated RBT-OS$', seconds=90)
        self.wait(r'\[HOME-UPDATE\] ready$', seconds=90)
        self.ready()
        for line in (rf'\[DESKTOP-HOME\] loaded fonts\.rbtf \({self.font_bytes} B\)',
                     rf'\[PROFILES\] loaded fonts\.rbtf \({self.font_bytes} B\)',
                     r'\[DESKTOP-HOME\] UI fonts loaded \(lucida=1\)',
                     r'\[DESKTOP-HOME\] panel scalable=Inter regular=-?\d+ bold=-?\d+',
                     r'\[RENDER-INSTALL\] worker version=\S+ bytes=[1-9]\d*'):
            self.witness(HOST + line + END)
        self.keep_setup('desktop')

        self.click(APPS)
        press(self, *'machines', 'ret')
        self.wait(r'\[MACHINES\] software frame presented$')
        self.wait(SNAPSHOT)
        self.refresh()
        self.run_machine(0)
        self.click(MACHINES_TITLE)  # The guest's window took the focus.
        self.refresh()
        self.run_machine(1)
        self.witness(HOST + r'\[WIN-GPU\] backend=virgl' + END)

        for guest in BOTH:
            self.until(f'a turning {NAMES[guest]} Orbit beside the other', lambda: self.orbiting(guest), 30)
        self.keep_setup('both-running')

    # ---- windows ----

    def open(self, guest, app, origin=None):
        """Launch an app from a guest's own Apps, and require it at `origin`."""
        window = Window(guest, app, origin or app.origin)
        with self.action('launch', NAMES[guest], app.label):
            self.focus(guest)
            self.click(add(HOMES[guest], APPS))
            self.pause(LATENCY)
            start = self.mark()
            self.type(app.label.lower())
            self.pause(LATENCY)
            self.chord('ret')
            self.require_launch(window, start)
            if guest in self.closing:  # The guest may notice only now that the last app has retired.
                label, closed = self.closing.pop(guest)
                self.witness(LINES[guest] + rf'\[GUEST-DESKTOP\] closed {label}' + END, closed)
            self.rest(guest)
            self.until(f'{app.label} in the {NAMES[guest]} guest', lambda: self.shows(window, self.screen()), 30)
        return window

    def close(self, window):
        guest, app = window.guest, window.app
        with self.action('close', NAMES[guest], app.label):
            self.focus(guest)
            self.closing[guest] = app.label, self.mark()
            self.click(add(window.at, (app.size[0] + CLOSE[0], CLOSE[1])))
            self.rest(guest)
            self.until(f'no {app.label} in the {NAMES[guest]} guest', lambda: not self.shows(window, self.screen()), 15)
            if app is ORBIT:
                self.lanes[guest] = None
            self.pause(CLOSE_SECONDS)

    # ---- text ----

    def lines(self, window, text, data=None):
        """The pixels of each middle line of a text."""
        data = self.screen() if data is None else data
        (x, y), app = window.app.text, window.app
        return [self.crop(window.at, (x, y + n * app.pitch, x + app.width, y + (n + 1) * app.pitch), data)
                for n in middle(text)]

    def unsaved(self, window, data):
        app = window.app
        return self.crop(window.at, app.status, data).count(app.unsaved) >= app.unsaved_pixels

    def check_ink(self, window, text, shown):
        """Require ink exactly where the typed lines have some: in each cell if they are known, or else each line."""
        app, box = window.app, (0, 0, window.app.width, window.app.pitch)
        paper = Image.new('RGB', box[2:], tuple(app.paper))
        for n, pixels in zip(middle(text), shown):
            line = text.split('\n')[n]
            ink = ImageChops.difference(picture(pixels, box), paper)
            if app.cell:
                # Only the middle of each cell, as a wide glyph may touch the next one.
                seen = [ink.crop((x + 2, 0, x + app.cell - 2, app.pitch)).getbbox() is not None
                        for x in range(0, app.width, app.cell)]
                expected = [not character.isspace() for character in line.ljust(len(seen))]
            else:
                seen, expected = ink.getbbox() is not None, bool(line.strip())
            check(seen == expected, f'{app.label} does not show line {n + 1} as typed: {line!r}')

    def keep_text(self, name, window, shown):
        """Save the unscaled middle lines, and require solid and antialiased ink in them."""
        app, pixels = window.app, b''.join(shown)
        image = picture(pixels, (0, 0, app.width, app.pitch * len(shown)))
        image.save(self.output / f'crops/{name}.png')
        levels = image.convert('L').histogram()
        solid = sum(levels[:81] if app.dark else levels[200:])
        shades = len(image.getcolors(image.width * image.height))
        self.evidence['text'][name] = {'app': app.label, 'side': NAMES[window.guest], 'size': image.size,
                                       'shades': shades, 'solid_ink_pixels': solid,
                                       'ink': 'dark' if app.dark else 'bright',
                                       'sha256': hashlib.sha256(pixels).hexdigest()}
        check(shades >= SHADES and solid >= INKED_PIXELS,
              f'{name}: the text has {shades} shades and {solid} pixels of solid ink')

    def keep_client(self, name, window):
        picture(self.client(window), window.box()).save(self.output / f'crops/{name}.png')

    def edit(self, name, window, text, other):
        """Replace a document and save it. Only this app may change, not `other`. Return its middle lines."""
        app = window.app
        self.focus(window.guest)
        self.rest(window.guest)
        # Taken with the focus already here: Write shows its caret only while focused.
        before, elsewhere = self.still(f'a steady {app.label}',
                                       lambda data: (self.client(window, data), self.client(other, data)))
        with self.action('type', NAMES[window.guest], app.label):
            self.chord('ctrl', 'a')
            self.pause(.6)  # Show the selection.
            # Tab inserts four spaces in the editor.
            self.type(text.replace('    ', '\t') if app is EDITOR else text)
        self.still(f'the typed text in {app.label}',
                   lambda data: (self.client(window, data), self.unsaved(window, data)),
                   lambda now: now[0] != before and now[1], hold=.8)  # The guest may still be catching up.
        shown = self.lines(window, text)
        self.check_ink(window, text, shown)
        with self.action('save', NAMES[window.guest], app.label):
            start = self.mark()
            self.chord('ctrl', 's')
            self.witness(LINES[window.guest] + rf'\[PKG-APP\] flushed {app.package}' + END, start)
            self.still(f'the saved text in {app.label}',
                       lambda data: (self.lines(window, text, data), self.unsaved(window, data)),
                       lambda now: now == (shown, False))
        self.keep_text(f'{name}-saved', window, shown)
        self.keep(f'{name}-saved')
        check(self.client(other) == elsewhere, f'{other.app.label} changed while {app.label} was edited')
        return shown

    def reopen(self, name, window, text, saved, other):
        """Close and launch an app, and require the pixels of its saved lines. Return its new window."""
        self.focus(window.guest)
        self.rest(window.guest)
        elsewhere = self.still(f'a steady {other.app.label}', partial(self.client, other))
        self.close(window)
        self.keep(f'{name}-closed')
        window = self.open(window.guest, window.app)
        shown = self.still(f'the saved text in the reopened {window.app.label}',
                           lambda data: self.lines(window, text, data), lambda now: now == saved)
        self.keep_text(f'{name}-reopened', window, shown)
        self.keep(f'{name}-reopened')
        check(self.client(other) == elsewhere, f'{other.app.label} changed while {window.app.label} was reopened')
        self.pause(.8)
        return window

    # ---- the tour ----

    def play_orbits(self):
        with self.phase('both Orbits turn'):
            with self.watch('both turn', BOTH, INITIAL_COUNT) as watch:
                self.gather(watch, *INITIAL_SECONDS)
            self.keep('orbits')

        with self.phase('the left Orbit pauses'):
            self.focus(0)
            self.rest(0)
            self.chord('spc')
            paused = self.still('a paused left Orbit', partial(self.roi, 0), shows_orbit, hold=.6)
            with self.watch('left paused', (1,), WATCH_COUNT) as watch:
                self.gather(watch, *WATCH_SECONDS)
            check(self.roi(0) == paused, 'the paused left Orbit moved')
            self.verify_later('left paused', 0, (watch.first, watch.end))
            self.keep('left-paused')

        with self.phase('the paused Orbit is turned by hand'):
            at = add(HOMES[0], ORBIT.origin)
            self.drag(*(add(at, point) for point in POSE_DRAG), seconds=1.2)
            self.rest(0)
            posed = self.still('another pose of the left Orbit', partial(self.roi, 0),
                               lambda now: now != paused and shows_orbit(now), hold=.6)
            changed = changed_pixels(paused, posed)
            self.evidence['pose_changed_pixels'] = changed
            check(changed >= POSED_PIXELS, f'the drag changed only {changed} pixels of the left Orbit')
            self.keep('left-posed')

        with self.phase('the left Orbit resumes'):
            self.chord('spc')
            self.until('a resumed left Orbit', lambda: changed_pixels(posed, self.roi(0)) >= MOVED_PIXELS, 10)
            with self.watch('left resumed', BOTH, WATCH_COUNT) as watch:
                self.gather(watch, *WATCH_SECONDS)
            self.keep('left-resumed')

        with self.phase('the left Orbit restarts'):
            with self.watch('left restarted', (1,), WATCH_COUNT, spread=True) as watch:
                self.close(Window(0, ORBIT, ORBIT.origin))
                self.keep('left-closed')
                known, (_, newest) = len(self.imports[0]), self.imports[0][-1]
                self.open(0, ORBIT)
                self.until('an image of the new left Orbit', lambda: len(self.imports[0]) > known, 30)
                first = self.imports[0][known][1]
                check(first < newest, f'the new left Orbit continues at image {first}, after {newest}')
                self.until('a turning new left Orbit', lambda: self.orbiting(0), 30)
                self.gather(watch, *WATCH_SECONDS)
            self.keep('left-restarted')

    def play_documents(self):
        """Edit, save and reopen a document in each guest. Return the left Editor."""
        with self.phase('both Orbits close'):
            for guest in range(len(HOMES)):
                self.close(Window(guest, ORBIT, ORBIT.origin))
            self.keep('no-apps')
        with self.phase('Editor and Write open'):
            editor = self.open(0, EDITOR)
            self.require_scene(0)
            note = self.open(1, WRITE)
            self.require_scene(1)
            self.witness(HOST + r'\[GPU-IMAGE\] composed count=[1-9]\d*(?: .*)?' + END)
            self.keep_client('editor-original', editor)
            self.keep_client('write-original', note)
            self.keep('originals')
            self.pause(1.2)
        with self.phase('code is typed and saved on the left'):
            code = self.edit('editor', editor, CODE, note)
        with self.phase('prose is typed and saved on the right'):
            prose = self.edit('write', note, PROSE, editor)
        with self.phase('Editor reopens'):
            editor = self.reopen('editor', editor, CODE, code, note)
        with self.phase('Write reopens'):
            self.note = self.reopen('write', note, PROSE, prose, editor)
        return editor

    def play_windows(self, editor):
        """Use two windows in the left guest."""
        with self.phase('Write opens beside Editor'):
            self.focus(0)
            self.rest(0)
            alone = self.client(editor)
            aside = self.open(0, WRITE, SECOND)
            self.edit('aside', aside, ASIDE, self.note)
            whole = self.still('a steady second window', partial(self.client, aside))

        with self.phase('the focus goes to Editor and back'):
            # Empty toolbar, clear of the second window. All of Editor must then show above it.
            self.click(add(editor.at, (380, 20)))
            self.rest(0)
            self.still('Editor in front', partial(self.client, editor), lambda now: now == alone)
            self.keep('editor-in-front')
            self.pause(.8)
            # Its footer, right of Editor, where a click does not move the caret.
            self.click(add(aside.at, (592, 423)))
            self.rest(0)
            self.still('Write in front', partial(self.client, aside), lambda now: now == whole)
            self.keep('write-in-front')
            self.pause(.5)

        with self.phase('the second window moves'):
            grab, old = add(aside.at, TITLE), aside.at
            points, span = self.drag(grab, add(grab, MOVE))
            aside.origin = add(aside.origin, MOVE)
            self.rest(0)
            self.still('the moved window, unchanged', partial(self.client, aside), lambda now: now == whole)
            card = self.crop(aside.at, MOVING_CARD, self.screen())
            self.checks.append(partial(self.verify_move, points, span, card, old, aside.at))
            self.keep('moved')

        with self.phase('the second window is resized'):
            width, height = aside.app.size
            kept, lost = (0, 0, width - NARROWER - 4, height), (width - NARROWER + 10, 0, width, height)

            def sides(data):
                return [self.crop(aside.at, box, data) for box in (kept, lost)]

            before = sides(self.screen())
            edge = add(aside.at, (width, height // 2))  # The frame's right border.
            narrow = add(edge, (-NARROWER, 0))
            self.drag(edge, narrow, seconds=1.4)
            self.rest(0)
            self.still('the narrower window', sides, lambda now: now[0] == before[0] and now[1] != before[1])
            self.keep('narrower')
            self.pause(.5)
            self.drag(narrow, edge, seconds=1.4)
            self.rest(0)
            self.still('the window at its first size', partial(self.client, aside), lambda now: now == whole)
            self.keep('restored')

    def verify_move(self, points, span, card, old, new):
        """After the recording: require frames of the window on its way, at places where the pointer took it."""
        places = [(x - TITLE[0], y - TITLE[1]) for x, y in dict.fromkeys(points)]
        seen = {}
        for _, data in self.frame_data(span):
            if place := next((place for place in places if self.crop(place, MOVING_CARD, data) == card), None):
                seen[place] = True
        moving = [place for place in seen if place not in (old, new)]
        self.evidence['move_positions'] = list(seen)
        check(len(moving) >= MOVING_POSITIONS,
              f'the frames show the moved window at only {len(moving)} places between the ends of its drag')

    def verify(self):
        """After the recording, even a failed one: run every check, for the report. Return what is wrong."""
        errors = []
        for verify in self.checks:
            try:
                verify()
            except Exception as exc:
                errors.append(str(exc) or type(exc).__name__)
        self.log += self.serial.read().replace(b'\r', b'')  # Also what followed a failure.
        lines = [line.decode('ascii', 'replace') for line in FAILURE.findall(self.log)]
        self.evidence |= {'check_errors': errors, 'failure_lines': lines}
        return errors + lines

    def tour(self):
        try:
            self.prepare()
        except Exception:
            with suppress(Exception):
                self.capture('probe.ppm')  # For failure.png.
            raise
        print('Recording', flush=True)
        try:
            self.start()
            try:
                self.play_orbits()
            finally:  # Every frame until now, also those between the watches.
                self.verify_later('right throughout', 1, (0, len(self.frames)), count=WATCH_COUNT)
            self.play_windows(self.play_documents())
            with self.phase('the final view'):
                self.glide(PARKED)
                self.pause(3)
                self.keep('final')
            self.finish()
            check(b'[WIN-GPU] backend=software' not in self.log, 'the render worker used its software backend')
        except Exception:
            if self.recording:  # The footage ends here.
                self.recording, self.end = False, time.monotonic_ns()
            self.verify()  # Only for the report: the first failure matters more.
            raise
        print(f'Recorded {self.now():.1f} s, now checking its frames', flush=True)
        errors = self.verify()
        check(not errors, '; '.join(errors))


def boot(stack, code, output):
    # test_environment_desktop.boot, but with VirGL on the render node, a wider screen and Prism.
    return launch(
        stack,
        ['setpriv', '--pdeathsig', 'KILL', QEMU, '-machine', 'q35,accel=kvm',
         '-cpu', 'host', '-m', '6144', '-smp', '4',
         '-display', f'egl-headless,rendernode={RENDER_NODE}', '-vnc', 'unix:scanout.sock', '-no-reboot',
         '-drive', 'if=pflash,format=raw,readonly=on,file=' + str(code).replace(',', ',,'),
         '-drive', 'if=pflash,format=raw,file=vars.fd',
         '-drive', 'if=none,id=disk,file=disk.raw,format=raw',
         '-device', 'nvme,drive=disk,serial=INSTALLED,bootindex=1',
         '-vga', 'none', '-device', 'virtio-gpu-gl-pci,xres={},yres={}'.format(*SIZE),
         '-serial', 'file:serial.log', '-monitor', 'none',
         '-qmp', 'unix:qmp.sock,server=on,wait=off',
         '-fw_cfg', 'name=opt/rbt-os/desktop-home,string=1',
         '-fw_cfg', 'name=opt/fsc/start-profile,string=desktop',
         '-fw_cfg', 'name=opt/fsc/app-blocks,string=1',
         '-fw_cfg', f'name=opt/fsc/theme,string={THEME}',
         '-fw_cfg', 'name=opt/fsc/package-key,file=package.pub',
         '-fw_cfg', 'name=opt/fsc/boot-key,file=boot.pub', '-nic', 'none'],
        SESSION_SECONDS, partial(Twins, output))


def record(code, output):
    """Run the session. If it fails after the recording started, still encode the footage, marked as failed."""
    twins = None

    def start(stack):
        nonlocal twins
        twins = boot(stack, code, output)
        return twins

    try:
        session(start, Twins.tour, output, SIZE)
    except Exception:
        if twins:
            try:
                twins.encode_failed()
            except Exception as exc:  # The first failure matters more.
                print(f'Could not keep the failed footage: {exc}', file=sys.stderr, flush=True)
        raise


def extract_fonts(disk, target):
    """Copy the font pack out of the disk's ESP."""
    _, _, start, _ = ESP
    with target.open('wb') as file:
        subprocess.run(['mtype', '-i', f'{disk}@@{start * MIB}', '::/firmware/fonts.rbtf'], stdout=file, check=True,
                       env={**os.environ, 'MTOOLS_SKIP_CHECK': '1'})
    check(target.stat().st_size > 0, f'{disk}: the font pack on the ESP is empty')


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('--generation', type=Path, required=True, metavar='FIXTURE',
                        help='a fresh fixture from test_installed_boot.py prepare-generation')
    parser.add_argument('--output', type=Path, required=True, help='a new or empty directory')
    args = parser.parse_args()
    fixture = args.generation.resolve()
    for name in ('disk.raw', 'package.pub', 'boot.pub'):
        regular(fixture / name)
    check_host(parser, 'setpriv', 'fc-match', 'mtype')
    if not os.access(RENDER_NODE, os.R_OK | os.W_OK):
        parser.error(f'{RENDER_NODE} is not accessible')
    cache = ROOT / '.cache'
    cache.mkdir(exist_ok=True)
    needed = TOUR_SECONDS * TOUR_FPS * frame_bytes(SIZE)  # Were every frame different.
    # Memory if it has the space, or else the checkout's volume, which must then keep up with the capture.
    frames_root = next((root for root in (Path('/dev/shm'), cache) if shutil.disk_usage(root).free >= needed), None)
    if frames_root is None:
        parser.error(f'/dev/shm or {cache} needs {needed >> 20} MiB free')
    output = new_output(parser, args.output)
    code, variables = firmware()
    font = subprocess.run(['fc-match', '-f', '%{file}', 'sans:semibold:variable=false'],
                          stdout=subprocess.PIPE, text=True, check=True).stdout
    with (tempfile.TemporaryDirectory(prefix='twins.', dir=cache) as name,
          tempfile.TemporaryDirectory(prefix='twins-frames.', dir=frames_root) as frames):
        print(f'Frames: {frames}', flush=True)
        work = Path(name)
        (work / 'frames').symlink_to(frames)
        disk = work / 'disk.raw'
        subprocess.run(['cp', '--sparse=always', '--reflink=auto', '--', str(fixture / 'disk.raw'), str(disk)],
                       check=True)
        disk.chmod(0o600)  # cp copies the mode, and the source may be read-only.
        check_disk(disk, selector(disk))
        extract_fonts(disk, work / FONTS)
        for source, target in ((fixture / 'package.pub', 'package.pub'), (fixture / 'boot.pub', 'boot.pub'),
                               (variables, 'vars.fd'), (font, 'label.font')):
            shutil.copyfile(source, work / target)
        for directory in ('shots', 'crops'):
            (output / directory).mkdir(parents=True)
        with chdir(work):
            record(code, output)


if __name__ == '__main__':
    cli(main, 'Twin desktops recording')

#!/usr/bin/env python3
"""Record animated window management in two nested RBT desktops, one without a VM and one in a VM, as raw footage.

python3 -IB scripts/record_tiles_vst.py --generation FIXTURE --output DIR

FIXTURE, the host and the VM lock are as for record_twins_vst.py, whose boot, input and evidence this uses, but the
signed catalog must start with Write and also have Editor. The installed production render worker is enough.

The host is 2560x960 with the Prism base, Sumi panel, Spine frames and Solstice wallpaper. Its guests start with the
default Prism. Before the recording, Machines starts both, a line is typed in the first Write of each, and Spine frames
are chosen in the Appearance menu of each. The pixels must then show Write's vertical tab, and no longer its title bar.
Both guests are dragged inward by their own tabs until they overlap, the right one in front. The recording is:

  1. Super+T: the host springs both guests to halves of the screen. The pointer rests.
  2. In the left guest and then the right one, Editor is launched from Apps and dragged by its tab to the right
     edge, and Write to the left edge. On release each springs to its half.

All input is PS/2 through QMP, and all pictures are the EGL scanout. Each spring must show the unchanged pixels of its
window at two or more places within 5% to 95% of its way, before it first reaches 95%, in frames taken after the key or
the release, while the pointer rests. Overshoot, returns and settling do not count. Each must also keep to
SPRING_BUDGET, and end exactly at its half.
The compositor must be able to tile and snap windows of a fixed size: without that, the run fails and says so.

DIR must be new or empty. It gets tour.mp4 (real time, without cuts, labelled "No VM" and "VM"), shots/ (setup-* are
from before the recording), crops/ (unscaled text), serial.log, qemu.out and report.json. In the report, "timeline"
has the moments to cut at, "events" each phase, launch, drag and shot, "pointer" every move, "geometry" what the
compositors logged, and "moves" where the frames show each window: "seen" is every place, and "travel" those within 5% to
95%, also after a return, with their percentage of the way. "places_between" counts the distinct ones, and
"places_before_95" only those before the window first reached 95%. Their times are seconds in the video. "timing" has
what spring_timing measured, in seconds, and its budget.
"wallpaper_strips" has the SHA256 of the host's wallpaper beside the folded guests, in setup-01-desktop and in
host-folded, which must be equal. After a failure the footage, if any, is failed-tour.mp4, and the failed phase leaves its last frames as shots/failed-*.

While recording, each frame is read whole from the scanout. A thread converts and writes those which differ from the
one before. "screendump_ms" has the time for the reading, the comparison and any wait for that thread. If it fails, so
does the run: the footage then ends before the first frame without a file, and "lost_frames" has the error.
"""
import argparse
from collections import deque
from concurrent.futures import Future, ThreadPoolExecutor
from contextlib import chdir, contextmanager, suppress
from dataclasses import dataclass, replace
from functools import partial
import hashlib
import math
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import time

from PIL import Image, ImageChops

sys.path.insert(0, str(Path(__file__).resolve().parent))
import record_twins_vst as twins
from d3d9_check import egl_scanout, raw_scanout_session, save_frame
from record_prism_vst import (PERIOD, QEMU, ROOT, VIDEO_FILTER, check_host, cli, firmware, frame_bytes, launch,
                              new_output, ppm_header, session)
from record_twins_vst import (APPS, BOTH, EDITOR, END, GUEST, HOST, LABELS, LATENCY, LINES, NAMES, PARKED, RUN_KEYS,
                              RUNS, SIZE, SNAPSHOT, WRITE, Twins, Window, add, changed_pixels, check, picture,
                              pixels_within, press)

THEME = 'p:s:v:l:1:0:12'        # Base Prism, panel Sumi, frames Spine, wallpaper Solstice; motion, floating, gap 12.
SESSION_SECONDS = 900
TOUR_SECONDS, TOUR_FPS = 60, 30 # Generous estimates, for the space check.
UNWRITTEN = 2                   # The most frames which wait for the writer or are in its hands.

# Pace.
DRAG_SECONDS = 1
REFLOW_SECONDS = 2.3            # The observation window after Super+T or a release: the spring, and then its rest.
READ_SECONDS = .6               # On a result, before the next step.

# On the host. DesktopHome.fs centers the content of Machines, 940x620: it is at (810, 170).
SPINE_GRIP = -23, 32            # On a title tab, below the close button, relative to the content.
MACHINES_GRIP = 787, 202
MACHINES_HEADER = 1530, 182     # Empty toolbar, right of the left guest.
GAP_BOX = 1258, 300, 1288, 500  # Between the guests, below the tab of the right one. Shows Machines until minimized.
FOLD = 330, -280                # How far each guest is dragged inward.
EXPOSED = 1100, 700             # In the right guest: bare wallpaper which the folded left one does not cover.
STRIPS = {'left': (70, 150, 230, 700), 'right': (2350, 150, 2510, 700)}     # Host wallpaper beside the folded guests.
HOST_TRAVEL = 150             # The least distance that Super+T must move each guest.
TILES = [(50, 66, 1222, 880), (1324, 66, 1222, 880)]    # The viewports of both tiled guests.
LABEL_Y = 932

# In a guest.
WALL = 70, 430, 118, 454        # Wallpaper to follow, clear of Write and of the other guest.
MENU = 16, 64, 320, 360         # Where its Apps menu opens.
MENU_PIXELS = 3000              # Changed there by the menu: far more than by a caret.
GUEST_APPS = 50, 32
APPEARANCE = 125, 447           # In the Apps menu.
WINDOWS_PREVIOUS = 157, 186     # In Appearance: the left arrow of Windows. Spine is the one before Prism.
APPEARANCE_CLOSE = 306, 82
EDITOR_SECOND = 224, 148        # Where GuestDesktop.place puts an Editor beside another window.
EDITOR_DROP, WRITE_DROP = (1214, 400), (1, 400)     # Where the pointer releases them. Both are held by SPINE_GRIP.
SNAPS = (50, 66, 550, 720), (652, 66, 550, 720)     # The viewports of the left and right halves.
APP_TRAVEL = 100                # The least distance that an app must spring after its release.
HELD_SECONDS = .2               # How long an app must rest under the pointer before its release.

# Frames, relative to the client. Colours and layout are from Theme.fs and WindowDecorations.fs of rbt-composit.
TITLE_BAR = 40, -36, 560, -2    # Prism's title bar, right of the Appearance menu.
TITLE_BAR_PIXELS = 200          # The least number of its pixels which change when it goes: its rim alone has more.
TITLE_TEXT = 8, -34, 110, -4    # Prism's title.
TITLE_LEVEL, TITLE_PIXELS = 176, 10     # The least brightness of its ink, and the least of that.
RAIL = -38, 0, -8, 56           # The upper part of Spine's tab, whose last column is the hairline of the focus.
RAIL_INK, RAIL_EDGE = (0x23, 0x24, 0x26), (0xe2, 0x7a, 0x56)
RAIL_INK_PIXELS, RAIL_EDGE_PIXELS = 800, 50         # Of 1624, some under the button and the title, and of 56.
RAIL_TOLERANCE = 10
FRAME_BOX = -44, -40, 240, 90   # For the crop: either frame around the top left corner.

TYPED = 'Morning tide', 'Evening sky'
LINE = 30, 76, 602, 100         # The first line of Write.
TYPED_WIDTH = 60                # The least width of its ink, which must reach beyond TYPED_BOX.
TYPED_BOX = 32, 76, 88, 100     # Its start, to follow Write by. The caret after the line changes with the focus.
CODE_BOX = 55, 135, 253, 156    # "let earthYear = 365.25", line 4 of SAMPLE in Editor.
EDITOR_UI = 0, 0, 960, 68       # Its toolbar and file tab, which use the UI faces.
# From user/apps/pkg_editor/Editor.fs, which shows this in a new document.
SAMPLE = '''module Main

// Kepler's third law: distance in AU, period in days.
let earthYear = 365.25

let period distance =
    earthYear * sqrt (distance * distance * distance)

let planets =
    [ "Mercury", 0.387; "Mars", 1.524; "Jupiter", 5.203 ]

for name, distance in planets do
    let days = period distance
    printfn "%-8s %8.1f days" name days
'''
WIDE_EDITOR = replace(EDITOR, width=EDITOR.cell * 60)

PLACES = 2                      # Distinct places at which the frames must show a spring on its first way to the goal.
TRAVEL = .05, .95               # The part of the way, from start to end, in which such a place must be.
CLEAR = 2                       # It is also at least this many pixels from both ends.
# The most seconds for each part of a spring, as spring_timing names them. By design (d=16, q=18 in Motion.fs) it goes
# from 8% to 92% in about 90 ms, peaks at about 175 ms, and every axis is forced to rest by 750 ms. The rest is
# allowance for what the frames also include: the input queue with its slow PS/2 chord, the VM, and the capture.
SPRING_BUDGET = {
    'first_motion': .55,        # Mostly input: the trigger is noted before the first key of the chord goes down.
    'motion_to_95': .24,        # The peak, and about two late frames at 30 Hz.
    'trigger_to_95': .65,       # Less than both of the above, which should not both be at their limits.
    'primary_hold': .1,         # Three frames at 30 Hz. A longer rest on the way is a visible stop.
    'peak_hold': .25,           # Longer, as the slow end of the settling takes a while for each pixel.
    'trigger_to_settled': 1.2,  # The forced rest, and .45 s for input and capture.
}
FINAL_REST = .2                 # The least time at the end in which every frame must show the window at its goal.
LINE_SHADES, UI_SHADES = 12, 24 # The least number of colours. Without antialiasing there would be far fewer.
TEXT_PIXELS = 100               # The least number of pixels unlike the paper.
VIEWPORT = r'\[GFX\] guest viewport (-?\d+) (-?\d+) (\d+) (\d+)'
FIXED = ('the compositor logged no new geometry. gpuPrismTileable in services/graphics/gpu_comp.fs must accept windows '
         'of a fixed size (nested desktops and signed apps), and this build seems not to')


@dataclass
class Pane(Window):
    """An app in a guest, wherever that guest now is."""
    homes: list

    @property
    def at(self):
        return add(self.homes[self.guest], self.origin)


@dataclass
class Patch:
    """Pixels to look for, and where they are in their window."""
    offset: tuple
    rows: list

    def __post_init__(self):
        def colours(row):
            return len({row[n:n + 3] for n in range(0, len(row), 3)})

        self.anchor = max(range(len(self.rows)), key=lambda n: colours(self.rows[n]))  # Rare, so quick to search for.
        check(colours(self.rows[self.anchor]) >= 8, f'the pixels at {self.offset} are too plain to follow')


def labels_filter():
    """Name each guest in the bottom gutter. The font is label.font in the current directory."""
    return ','.join([f"drawtext=fontfile=label.font:text='{text}':fontsize=28:fontcolor=white"
                     f':box=1:boxcolor=0x0b1020@0.6:boxborderw=8:x={SIZE[0] * (1 + 2 * n) // 4}-text_w/2'
                     f':y={LABEL_Y}-text_h/2' for n, text in enumerate(LABELS)] + [VIDEO_FILTER])


def spring_timing(way, primary, reached, settled, start, goal, trigger, last):
    """The seconds which each part of a spring took, or None for what the frames do not show.

    `way` has the time, place and part of the way of each change of place, so a hold is the time between two of them,
    however many frames were taken meanwhile. `primary` has only those within TRAVEL before `reached`, which is when the
    window first was at 95%, so none from a return. `settled` is since when every frame until the `last` one shows it at
    its goal. It may be there earlier, only passing: `trigger_to_goal`.
    """
    moved = next((stamp for stamp, place, _ in way if place != start), None)
    arrived = next((stamp for stamp, place, _ in way if place == goal), None)

    def between(a, b):
        return None if a is None or b is None else round(b - a, 6)

    def longest_hold(end):
        """From the first motion until `end`."""
        if moved is None or end is None:
            return None
        stamps = [stamp for stamp, _, _ in way if moved <= stamp <= end] + [end]
        return max((between(a, b) for a, b in zip(stamps, stamps[1:])), default=None)

    return {'trigger': trigger,
            'first_motion': between(trigger, moved),
            'primary_travel': between(primary[0][0], primary[-1][0]) if primary else None,  # To compare with other runs.
            'motion_to_95': between(moved, reached),
            'trigger_to_95': between(trigger, reached),
            'primary_hold': longest_hold(reached),
            'peak_hold': longest_hold(settled),
            'trigger_to_goal': between(trigger, arrived),
            'trigger_to_settled': between(trigger, settled),
            'final_rest': between(settled, last),
            'budget': {'most': SPRING_BUDGET, 'least': {'final_rest': FINAL_REST}}}


class FrameWriter:
    """Take whole frames, and leave the conversion and writing of the changed ones to one thread, in order.

    Once that has failed, every `take` and `settle` raises its error, so no later frame can replace a lost one.
    """
    def __init__(self, read_frame, size):
        self.read_frame, self.size, self.header = read_frame, size, ppm_header(size)
        self.pool = ThreadPoolExecutor(max_workers=1)
        self.jobs = deque()         # Futures, at most UNWRITTEN.
        self.raw = None             # The pixels of the last frame, to compare the next one with.
        self.error = None           # The first of the thread.

    def take(self, path):
        """Read a frame now. If it differs from the last, return the future PPM, once written to `path`, else None."""
        self.settle(UNWRITTEN)
        size, raw = self.read_frame()
        if size != self.size:
            raise RuntimeError('the scanout is no longer {}x{}: {}x{}'.format(*self.size, *size))
        if raw == self.raw:
            return None
        self.settle(UNWRITTEN - 1)
        job = self.pool.submit(self.write, path, raw)
        self.jobs.append(job)
        self.raw = raw
        return job

    def write(self, path, raw):
        data = self.header + Image.frombytes('RGB', self.size, raw, 'raw', 'BGRX').tobytes()
        try:
            path.write_bytes(data)
        except BaseException:
            with suppress(OSError):
                path.unlink()       # A part must not pass for a frame.
            raise
        return data

    def settle(self, most):
        """Wait until at most `most` jobs are left, and drop all finished ones."""
        while self.jobs and (len(self.jobs) > most or self.jobs[0].done()):
            error = self.jobs[0].exception()  # Waits for it.
            self.jobs.popleft()
            self.error = self.error or error
        if self.error:
            raise self.error

    def close(self):
        """Finish every job and release the frames. An error is only kept in `error`."""
        self.pool.shutdown()
        with suppress(Exception):
            self.settle(0)
        self.raw = None


class WindowTour(Twins):
    def __init__(self, output, *args):
        super().__init__(output, *args)
        self.video_filter = labels_filter()
        self.scanout = egl_scanout  # During the recording, the capture of one lasting connection,
        self.writer = None          # and the FrameWriter on it.
        self.homes = [None, None]   # Per guest: where its pixels are on the host,
        self.views = [None, None]   # the viewport (x, y, w, h) which the host logged,
        self.walls = [None, None]   # its WALL,
        self.notes = [None, None]   # its first Write,
        self.typed = [None, None]   # and the line in that.
        self.evidence |= {'theme': THEME, 'guest_frames': [], 'timeline': [], 'pointer': [], 'geometry': [],
                          'moves': {}}

    # ---- capture ----

    def capture(self, path):
        self.scanout(path)

    @property
    def last(self):
        """The PPM of the latest frame. Waits for the writer to finish it. The same object until a frame differs."""
        return self.newest.result() if isinstance(self.newest, Future) else self.newest

    @last.setter
    def last(self, data):           # Recorder.__init__ also uses this.
        self.newest = data

    def frame(self):
        """As Recorder.frame, but do not wait until the frame is written. This tour has no Orbit to watch."""
        stamp = time.monotonic_ns()
        written = self.writer.take(Path(f'frames/{self.files:05d}.ppm'))
        took = time.monotonic_ns() - stamp
        if written:                 # Otherwise the video repeats the earlier, identical file.
            self.newest = written
            self.files += 1
        self.frames.append((stamp, self.files - 1, took))
        self.next += ((stamp - self.next) // PERIOD + 1) * PERIOD

    def finish(self):
        super().finish()            # Sets the end, before this wait.
        self.writer.settle(0)

    @contextmanager
    def one_connection(self):
        """Capture over one connection in the body. The resolution must not change meanwhile.

        Afterwards every frame is written, also if the body failed.
        """
        with raw_scanout_session() as read_frame:
            self.writer = FrameWriter(read_frame, self.size)
            self.scanout = lambda path: save_frame(path, *read_frame())
            try:
                yield
                self.writer.settle(0)
            except Exception:
                if self.recording:  # The footage ends here, not when the last frames are written.
                    self.recording, self.end = False, time.monotonic_ns()
                raise
            finally:
                self.writer.close()
                self.scanout, self.newest = egl_scanout, None
                if self.writer.error:
                    self.cut_lost(self.writer.error)

    def cut_lost(self, error):
        """End the footage of a failed run before the first frame which has no file."""
        first = next((n for n, (_, file, _) in enumerate(self.frames) if not Path(f'frames/{file:05d}.ppm').exists()),
                     len(self.frames))
        lost = self.frames[first:]
        self.evidence['lost_frames'] = {'count': len(lost), 'error': str(error) or type(error).__name__}
        if lost:
            self.end = lost[0][0]
            del self.frames[first:]
            self.files = self.frames[-1][1] + 1 if self.frames else 0

    # ---- input ----

    def move(self, target):
        super().move(target)
        if self.recording:
            self.evidence['pointer'].append((self.now(), *self.pointer))

    def focus(self, guest):
        """Click a guest's Spine tab, unless it has the focus. Never twice in a row: that would maximize it."""
        if self.active != guest:
            self.click(add(self.views[guest][:2], SPINE_GRIP))
            self.active = guest

    def pull(self, start, end):
        """Drag with the left button, and hold it until the guest has caught up."""
        self.glide(start)
        self.pause(LATENCY)
        self.button(True)
        self.pause(LATENCY)
        self.glide(end, DRAG_SECONDS)
        self.pause(LATENCY)

    # ---- evidence ----

    def milestone(self, name):
        """Note a moment to cut at."""
        now = self.now()
        self.evidence['timeline'].append({'seconds': now, 'name': name})
        print(f'{now:8.3f} s    {name}', flush=True)

    def patch(self, at, box):
        data, step = self.crop(at, box, self.screen()), (box[2] - box[0]) * 3
        return Patch(box[:2], [data[n:n + step] for n in range(0, len(data), step)])

    def find(self, patch, data):
        """Where a window must be for each exact copy of its patch in a frame, from left to right."""
        start, stride, width = len(self.header), self.size[0] * 3, len(patch.rows[0])
        at, found = start + patch.anchor * stride - 1, []
        while (at := data.find(patch.rows[patch.anchor], at + 1)) >= 0:
            y, left = divmod(at - start, stride)
            y -= patch.anchor
            if left % 3 or left + width > stride or y + len(patch.rows) > self.size[1]:
                continue
            top = start + y * stride + left
            if all(data[top + n * stride:top + n * stride + width] == row for n, row in enumerate(patch.rows)):
                found.append((left // 3 - patch.offset[0], y - patch.offset[1]))
        return sorted(found)

    def guests_at(self, data):
        """Where both guests are, or None. They have the same wallpaper, and the left one always stays the left one."""
        left, right = (self.find(wall, data) for wall in self.walls)
        return (left[0], right[-1]) if left and right and left[0] != right[-1] else None

    def app_at(self, guest, patch, data):
        """Where an app is on the host, or None. Only copies of its patch in its own guest count."""
        x, y = self.homes[guest]
        inside = [(left, top) for left, top in self.find(patch, data)
                  if x <= left + patch.offset[0] < x + GUEST[0] and y <= top + patch.offset[1] < y + GUEST[1]]
        return inside[0] if len(inside) == 1 else None

    def viewports(self, guest, start, host=False):
        """Each viewport logged since `start` by a guest's compositor, or by the host's for a guest.

        The left guest logs like the host does, without a prefix. Only guests are wider than Editor.
        """
        self.update()
        lines = re.compile((LINES[guest] + VIEWPORT + END).encode(), re.M)
        # Not a slice of the log: `start` may be within a line, whose rest would then lack its prefix.
        found = [tuple(map(int, line.groups())) for line in lines.finditer(self.log, start)]
        return [view for view in found if (view[2] > EDITOR.size[0]) == host]

    def follow(self, name, look, start, span, least, trigger, goal):
        """After the recording: require frames of a spring on its way from `start` to `goal`.

        The layout and not the frames say where the goal is. Each place is projected onto the line between both.
        Only those within TRAVEL of it count, and only until the window first reaches the end of TRAVEL, so neither
        the window still at `start`, nor its overshoot, return and settling, can pass for the way there.
        The spring must also keep to SPRING_BUDGET from its `trigger`, in seconds, and rest at `goal`.
        """
        seen, settled = [], None
        for stamp, data in self.frame_data(span):
            place = look(data)
            if place != goal:           # Also if it is not in view.
                settled = None
            elif settled is None:
                settled = self.seconds(stamp)
            if place and (not seen or seen[-1][1] != place):
                seen.append((self.seconds(stamp), place))
        first, last = (self.seconds(self.frames[n][0]) for n in (span[0], span[1] - 1))
        end = seen[-1][1] if seen else start
        distance = math.dist(start, goal)
        way = [(stamp, place, sum((c - a) * (b - a) for a, b, c in zip(start, goal, place)) / distance ** 2)
               for stamp, place in seen] if distance else []
        travel = [step for step in way if TRAVEL[0] <= step[2] <= TRAVEL[1]
                  and min(math.dist(step[1], start), math.dist(step[1], goal)) >= CLEAR]
        reached = next((stamp for stamp, _, part in way if part >= TRAVEL[1]), None)
        primary = [step for step in travel if reached is None or step[0] < reached]
        # Distinct along the way, not just beside it.
        between, before = (len({round(part * distance) for _, _, part in steps}) for steps in (travel, primary))
        moves = sum(first <= move[0] <= last for move in self.evidence['pointer'])
        timing = spring_timing(way, primary, reached, settled, start, goal, trigger, last)
        self.evidence['moves'][name] = {
            'from': start, 'to': end, 'start': first, 'end': last, 'pointer_moves': moves,
            'places_between': between, 'places_before_95': before,
            'travel': [{'seconds': stamp, 'place': place, 'percent': round(part * 100, 2)}
                       for stamp, place, part in travel],
            'seen': seen, 'timing': timing}
        check(not moves, f'the pointer moved while {name} should spring by itself')
        check(math.dist(start, end) >= least, f'{name} went only from {start} to {end}')
        for count, when in (between, ''), (before, f' before it first reached {TRAVEL[1]:.0%}'):
            check(count >= PLACES,
                  f'the frames show {name} at only {count} of {PLACES} places within {TRAVEL[0]:.0%} to {TRAVEL[1]:.0%} '
                  f'of its way from {start} to {goal}{when}; seen at {[place for _, place in seen]}')
        check(end == goal, f'{name} was last seen at {end}, not at its goal {goal}')
        rest = timing['final_rest']
        check(rest is not None and rest >= FINAL_REST,
              f'the last frames do not show {name} at rest at {goal} for {FINAL_REST} s: final_rest={rest}')
        over = [f'{part}={timing[part]} (most {most})' for part, most in SPRING_BUDGET.items()
                if timing[part] is None or not 0 <= timing[part] <= most]
        check(not over, f'{name} took too many seconds to spring: {", ".join(over)}')

    def check_type(self, name, window, box, shades):
        """Save an unscaled part of an app, and require antialiased text in it."""
        data = self.crop(window.at, box, self.screen())
        image = picture(data, box)
        image.save(self.output / f'crops/{name}.png')
        pixels = image.width * image.height
        colours = image.getcolors(pixels)
        _, paper = max(colours)
        ink = changed_pixels(data, bytes(paper) * pixels, image.size)
        self.evidence['text'][name] = {'app': window.app.label, 'side': NAMES[window.guest], 'size': image.size,
                                       'shades': len(colours), 'ink_pixels': ink}
        check(len(colours) >= shades and ink >= TEXT_PIXELS,
              f'{name}: the text has {len(colours)} shades and {ink} pixels of ink')

    def line_width(self, window, data):
        """How far the ink of Write's first line reaches. Red tells it from the paper and the caret."""
        image = picture(self.crop(window.at, LINE, data), LINE)
        ink = image.getchannel('R').point([255] * 128 + [0] * 128).getbbox()
        return ink[2] if ink else 0

    def title_ink(self, window, data):
        """A mask of the bright pixels where Prism has the title of an app."""
        image = picture(self.crop(window.at, TITLE_TEXT, data), TITLE_TEXT).convert('L')
        return image.point([0] * TITLE_LEVEL + [255] * (256 - TITLE_LEVEL))

    def rail(self, window, data):
        """How many pixels left of an app have the ink of Spine's tab, and how many the hairline along it."""
        image = picture(self.crop(window.at, RAIL, data), RAIL)
        width, height = image.size
        return tuple(pixels_within(image.crop(box).split(),
                                   *((level - RAIL_TOLERANCE, level + RAIL_TOLERANCE) for level in colour))
                     for box, colour in (((0, 0, width - 1, height), RAIL_INK),
                                         ((width - 1, 0, width, height), RAIL_EDGE)))

    def strip_hashes(self, data):
        """The SHA256 of the native RGB pixels of each strip."""
        return {side: hashlib.sha256(self.crop((0, 0), box, data)).hexdigest() for side, box in STRIPS.items()}

    def check_strip(self, side):
        """After the recording: require the wallpaper beside the folded guests to be as before their launch."""
        strip = self.evidence['wallpaper_strips'][side]
        check(strip['desktop'] == strip['host_folded'],
              f'the {side} wallpaper strip {strip["box"]} changed: SHA256 {strip["desktop"]} on the desktop, '
              f'{strip["host_folded"]} in host-folded')

    # ---- before the recording ----

    def prepare(self):
        for line in (r'\[UPDATES\] status ok=1 active=1 trial=0 .*candidate=0$', r'\[MACHINES\] delegated RBT-OS$',
                     r'\[HOME-UPDATE\] ready$'):
            self.wait(line, seconds=90)
        self.ready()
        for line in (rf'\[DESKTOP-HOME\] loaded fonts\.rbtf \({self.font_bytes} B\)',
                     rf'\[PROFILES\] loaded fonts\.rbtf \({self.font_bytes} B\)',
                     r'\[DESKTOP-HOME\] UI fonts loaded \(lucida=1\)',
                     r'\[DESKTOP-HOME\] panel scalable=Inter regular=-?\d+ bold=-?\d+',
                     r'\[RENDER-INSTALL\] worker version=\S+ bytes=[1-9]\d*'):
            self.witness(HOST + line + END)
        self.keep_setup('desktop')
        desktop = self.strip_hashes(Path('probe.ppm').read_bytes())  # The capture just saved, with the pointer parked.
        self.evidence['wallpaper_strips'] = {side: {'box': box, 'desktop': desktop[side], 'host_folded': None}
                                             for side, box in STRIPS.items()}

        self.click(APPS)
        press(self, *'machines', 'ret')
        self.wait(r'\[MACHINES\] software frame presented$')
        self.wait(SNAPSHOT)
        self.refresh()
        self.start_guest(0)
        self.click(MACHINES_HEADER)  # The guest's window took the focus.
        self.refresh()
        self.start_guest(1)
        self.fold()

    def start_guest(self, guest):
        """Start a guest from Machines, and type a line in the Write which it opens."""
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
        self.witness(HOST + rf'\[RBT-MACHINE\] started {mode} 1' + END, start, 120)
        # The host may move the window from where Machines asked, to make room for its frame.
        home = self.witness(HOST + r'\[GFX\] guest viewport (\d+) (\d+) {} {}'.format(*GUEST) + END, start, 120)
        self.homes[guest] = tuple(map(int, home))
        self.views[guest] = *self.homes[guest], *GUEST
        self.active = guest
        for line in (r'\[GUEST-DESKTOP\] fonts selected=Inter regular=[1-9]\d* semibold=[1-9]\d* lucida=1',
                     r'\[GUEST-DESKTOP\] ready'):
            self.witness(LINES[guest] + line + END, start, 120)
        note = self.notes[guest] = Pane(guest, WRITE, WRITE.origin, self.homes)
        self.require_launch(note, start)
        self.require_scene(guest)   # VirGL composes the guest.
        self.wait(SNAPSHOT, reply.end())  # Machines ignores commands until then.
        self.until(f'Write in the {NAMES[guest]} guest', lambda: self.shows(note, self.screen()), 60)
        self.still(f'a steady {NAMES[guest]} Write', partial(self.client, note))
        self.walls[guest] = self.patch(self.homes[guest], WALL)

        self.type(TYPED[guest])
        self.still(f'the line in the {NAMES[guest]} Write', partial(self.line_width, note),
                   lambda reach: reach >= TYPED_WIDTH, hold=.8)
        self.typed[guest] = self.patch(note.at, TYPED_BOX)
        self.check_type(f'{NAMES[guest]}-write-line', note, LINE, LINE_SHADES)
        self.keep_setup(f'{NAMES[guest]}-typed')
        self.choose_spine(guest)

    def choose_spine(self, guest):
        """Choose Spine frames in a guest's own Appearance menu, and require its pixels to show them around Write."""
        name, home, note = NAMES[guest], self.homes[guest], self.notes[guest]
        menu_size = MENU[2] - MENU[0], MENU[3] - MENU[1]
        bar_size = TITLE_BAR[2] - TITLE_BAR[0], TITLE_BAR[3] - TITLE_BAR[1]
        first = self.screen()
        title, bar, old_rail = self.title_ink(note, first), self.crop(note.at, TITLE_BAR, first), self.rail(note, first)
        ink = title.histogram()[255]
        check(ink >= TITLE_PIXELS, f'the {name} Write has only {ink} pixels of a horizontal title before Spine')
        check(old_rail[1] < RAIL_EDGE_PIXELS, f'the {name} Write already has a vertical tab')

        def step(label, point, shown):
            """Click, wait until the guest shows the result, and keep a screenshot even if it does not."""
            before = self.crop(home, MENU, self.screen())
            self.click(add(home, point))
            try:
                self.until(f'{label} in the {name} guest', lambda: shown(before, self.screen()), 10)
            finally:
                self.keep_setup(f'{name}-{label}')

        def menu_changed(before, data):
            return changed_pixels(before, self.crop(home, MENU, data), menu_size) >= MENU_PIXELS

        def bar_changed(_, data):   # The menu still covers the place of the tab.
            return changed_pixels(bar, self.crop(note.at, TITLE_BAR, data), bar_size) >= TITLE_BAR_PIXELS

        def spine_shown(_, data):
            solid, edge = self.rail(note, data)
            return solid >= RAIL_INK_PIXELS and edge >= RAIL_EDGE_PIXELS

        step('apps', GUEST_APPS, menu_changed)
        step('appearance', APPEARANCE, menu_changed)
        step('windows-previous', WINDOWS_PREVIOUS, bar_changed)
        step('appearance-closed', APPEARANCE_CLOSE, spine_shown)

        self.still(f'the {name} wallpaper without a menu', partial(self.find, self.walls[guest]),
                   lambda places: home in places)
        last = self.screen()
        left = ImageChops.darker(title, self.title_ink(note, last)).histogram()[255]
        changed = changed_pixels(bar, self.crop(note.at, TITLE_BAR, last), bar_size)
        new_rail = self.rail(note, last)
        picture(self.crop(note.at, FRAME_BOX, last), FRAME_BOX).save(self.output / f'crops/{name}-spine.png')
        self.evidence['guest_frames'].append({
            'side': name, 'title_ink_before': ink, 'title_ink_left': left, 'title_bar_changed_pixels': changed,
            'tab_before': old_rail, 'tab_after': new_rail})
        check(spine_shown(None, last), f'the {name} Write has no vertical tab: {new_rail} pixels of ink and hairline')
        check(left <= ink // 4 and changed >= TITLE_BAR_PIXELS,
              f'the {name} Write still has its horizontal title: {left} of {ink} pixels, {changed} changed around it')
        at = self.app_at(guest, self.typed[guest], last)
        check(at == note.at, f'the {name} Write went from {note.at} to {at} with its new frame')

    def hide_machines(self):
        """Minimize Machines while it is still in front, as the VM boots and has no window yet."""
        gap = partial(self.crop, (0, 0), GAP_BOX)
        machines = gap(self.screen())
        self.glide(MACHINES_GRIP)
        self.pause(LATENCY)
        self.button(True, 'middle')  # Spine's tab has no minimize button.
        self.pause(.1)
        self.button(False, 'middle')
        self.glide(PARKED)
        self.still('no Machines between the guests', gap, lambda now: now != machines)
        self.keep_setup('machines-minimized')

    def fold(self):
        """Drag both guests inward by their tabs. The right one ends in front, clear of the left one's tab."""
        for guest in BOTH:
            if guest == 1:          # The left guest now covers its tab.
                self.click(add(self.homes[1], EXPOSED))
            grab, by = add(self.homes[guest], SPINE_GRIP), (FOLD[guest], 0)
            self.pull(grab, add(grab, by))
            self.button(False)
            self.glide(PARKED)
            home = add(self.homes[guest], by)
            self.still(f'the {NAMES[guest]} guest at {home}', partial(self.find, self.walls[guest]),
                       lambda places, home=home: home in places)
            self.homes[guest], self.views[guest] = home, (*home, *GUEST)
        self.active = 1
        self.still('both folded guests', self.guests_at, lambda places: places == tuple(self.homes))
        self.keep_setup('folded')

    # ---- the tour ----

    def play_host(self):
        with self.phase('the host tiles both guests'):
            self.keep('host-folded')
            for side, sha256 in self.strip_hashes(self.last).items():  # Of that very frame.
                self.evidence['wallpaper_strips'][side]['host_folded'] = sha256
                self.checks.append(partial(self.check_strip, side))
            self.pause(READ_SECONDS)
            before, start = tuple(self.homes), self.mark()
            self.milestone('host: Super+T')
            with self.span() as span:
                with self.action('chord', 'meta_l', 't') as event:
                    self.chord('meta_l', 't')
                self.pause(REFLOW_SECONDS)
            self.milestone('host: tiled')
            self.keep('host-tiled')     # Also if it is not.
            for guest in BOTH:
                self.checks.append(partial(
                    self.follow, f'the {NAMES[guest]} guest',
                    lambda data, guest=guest: (self.guests_at(data) or BOTH_LOST)[guest], before[guest], span,
                    HOST_TRAVEL, event['start'], TILES[guest][:2]))

            after, logged = self.guests_at(self.screen()), self.viewports(0, start, host=True)
            half = SIZE[0] // 2
            # Without a new line for a guest, its old viewport is reported, and fails below.
            views = [next((view for view in reversed(logged) if (view[0] + view[2] // 2 >= half) == guest),
                          self.views[guest]) for guest in BOTH]
            self.evidence['geometry'].append({'step': 'Super+T', 'before': before, 'after': after, 'logged': logged,
                                              'views': views})
            check(logged or (after and after != before), f'Super+T left the guests at {before}: {FIXED}')
            check(after, f'the wallpaper of both guests is not in view after Super+T, which logged {logged}')
            for guest, (x, y) in enumerate(after):
                check(math.dist(before[guest], (x, y)) >= HOST_TRAVEL,
                      f'Super+T moved the {NAMES[guest]} guest only from {before[guest]} to {(x, y)}')
                check(views[guest] == TILES[guest] and (x, y) == TILES[guest][:2],
                      f'the {NAMES[guest]} guest is at {(x, y)} in {views[guest]}, not in its tile {TILES[guest]}')
            self.homes[:], self.views[:] = after, views
            self.pause(READ_SECONDS)

    def open_editor(self, guest):
        """Launch Editor from a guest's Apps, and require its sample and its type."""
        name, home = NAMES[guest], self.homes[guest]
        window = Pane(guest, WIDE_EDITOR, EDITOR_SECOND, self.homes)
        self.focus(guest)
        with self.action('launch', name, 'Editor'):
            size = MENU[2] - MENU[0], MENU[3] - MENU[1]
            self.glide(add(home, GUEST_APPS))
            before = self.crop(home, MENU, self.screen())
            self.click(add(home, GUEST_APPS))
            self.until(f'the Apps menu of the {name} guest', lambda: changed_pixels(
                before, self.crop(home, MENU, self.screen()), size) >= MENU_PIXELS, 5)
            self.milestone(f'{name}: Apps menu is open')
            start = self.mark()
            self.type('editor')
            self.pause(LATENCY)
            self.chord('ret')
            self.require_launch(window, start)
            self.until(f'Editor in the {name} guest', lambda: self.shows(window, self.screen()), 30)
            self.still(f'a steady {name} Editor', partial(self.client, window))
        self.milestone(f'{name}: Editor is open')
        code = self.lines(window, SAMPLE)
        self.check_ink(window, SAMPLE, code)
        self.keep_text(f'{name}-editor-code', window, code)
        self.check_type(f'{name}-editor-ui', window, EDITOR_UI, UI_SHADES)
        self.keep(f'{name}-editor')
        return window

    def snap(self, window, patch, drop, right):
        """Drag an app by its tab to an edge of its guest, and require it to spring to that half on release."""
        guest, label = window.guest, window.app.label
        home, name, edge = self.homes[guest], f'{NAMES[guest]} {label}', 'right' if right else 'left'
        look = partial(self.app_at, guest, patch)
        at = look(self.screen())
        check(at == window.at, f'the {name} is at {at}, not {window.at}')
        self.milestone(f'{name}: drag starts')
        with self.action('drag', name, edge) as event:
            self.pull(add(at, SPINE_GRIP), add(home, drop))
            # Its last place in the drag, which a slow guest may reach late. The spring starts there.
            held = self.still(f'the {name} at rest at the {edge} edge', look, lambda place: place is not None, 5,
                              HELD_SECONDS)
            start = self.mark()
            with self.span() as span:   # From the release on: `button` also takes frames, while it drains PS/2.
                event['up'] = self.now()
                self.button(False)
                self.pause(REFLOW_SECONDS)
                self.still(f'the {name} settled in the {edge} half', look,
                           lambda place: place == add(home, SNAPS[right][:2]), seconds=12, hold=.5)
        self.milestone(f'{name}: snapped')
        self.keep(f'{NAMES[guest]}-{label.lower()}-snapped')  # Also if it is not.
        self.checks.append(partial(self.follow, f'the {name}', look, held, span, APP_TRAVEL, event['up'],
                                   add(home, SNAPS[right][:2])))

        end, logged = look(self.screen()), self.viewports(guest, start)
        self.evidence['geometry'].append({'step': f'{name} to the {edge}', 'before': at, 'held': held, 'after': end,
                                          'logged': logged})
        check(logged, f'the {name} did not snap to the {edge}: {FIXED}')
        check(end, f'the {name} is out of view after its snap to {logged[-1]}')
        origin = end[0] - home[0], end[1] - home[1]
        check(logged[-1] == SNAPS[right] and origin == SNAPS[right][:2],
              f'the {name} is at {origin} in {logged[-1]}, not in the {edge} half {SNAPS[right]}')
        window.origin = origin
        self.pause(READ_SECONDS)

    def play_guest(self, guest):
        name = NAMES[guest]
        with self.phase(f'Editor opens in the {name} guest'):
            editor = self.open_editor(guest)
        with self.phase(f'Editor snaps right in the {name} guest'):
            self.snap(editor, self.patch(editor.at, CODE_BOX), EDITOR_DROP, right=True)
        with self.phase(f'Write snaps left in the {name} guest'):
            self.snap(self.notes[guest], self.typed[guest], WRITE_DROP, right=False)

    def tour(self):
        try:
            self.prepare()
        except Exception:
            with suppress(Exception):
                self.capture('probe.ppm')  # For failure.png.
            raise
        print('Recording', flush=True)
        try:
            with self.one_connection():
                self.start()
                self.play_host()
                for guest in BOTH:
                    self.play_guest(guest)
                with self.phase('the final view'):
                    self.glide(PARKED)
                    self.pause(1)
                    self.keep('final')
                    self.milestone('end')
                self.finish()
            check(b'[WIN-GPU] backend=software' not in self.log, 'the render worker used its software backend')
        except Exception:
            self.verify()  # Only for the report: the first failure matters more.
            raise
        print(f'Recorded {(self.end - self.frames[0][0]) / 1e9:.1f} s, now checking its frames', flush=True)
        errors = self.verify()
        check(not errors, '; '.join(errors))


BOTH_LOST = None, None          # In a frame which does not show both guests.


def boot(stack, code, output):
    # As record_twins_vst.boot, but with this tour's theme and recorder.
    return launch(
        stack,
        ['setpriv', '--pdeathsig', 'KILL', QEMU, '-machine', 'q35,accel=kvm',
         '-cpu', 'host', '-m', '6144', '-smp', '4',
         '-display', f'egl-headless,rendernode={twins.RENDER_NODE}', '-vnc', 'unix:scanout.sock', '-no-reboot',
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
        SESSION_SECONDS, partial(WindowTour, output))


def record(code, output):
    """Run the session. If it fails after the recording started, still encode the footage, marked as failed."""
    recorder = None

    def start(stack):
        nonlocal recorder
        recorder = boot(stack, code, output)
        return recorder

    try:
        session(start, WindowTour.tour, output, SIZE)
    except Exception:
        if recorder:
            try:
                recorder.encode_failed()
            except Exception as exc:  # The first failure matters more.
                print(f'Could not keep the failed footage: {exc}', file=sys.stderr, flush=True)
        raise


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('--generation', type=Path, required=True, metavar='FIXTURE',
                        help='a fresh fixture from test_installed_boot.py prepare-generation')
    parser.add_argument('--output', type=Path, required=True, help='a new or empty directory')
    args = parser.parse_args()
    fixture = args.generation.resolve()
    for name in ('disk.raw', 'package.pub', 'boot.pub'):
        twins.regular(fixture / name)
    check_host(parser, 'setpriv', 'fc-match', 'mtype')
    if not os.access(twins.RENDER_NODE, os.R_OK | os.W_OK):
        parser.error(f'{twins.RENDER_NODE} is not accessible')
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
    with (tempfile.TemporaryDirectory(prefix='wm.', dir=cache) as name,
          tempfile.TemporaryDirectory(prefix='wm-frames.', dir=frames_root) as frames):
        work = Path(name)
        (work / 'frames').symlink_to(frames)
        disk = work / 'disk.raw'
        subprocess.run(['cp', '--sparse=always', '--reflink=auto', '--', str(fixture / 'disk.raw'), str(disk)],
                       check=True)
        disk.chmod(0o600)  # cp copies the mode, and the source may be read-only.
        twins.check_disk(disk, twins.selector(disk))
        twins.extract_fonts(disk, work / twins.FONTS)
        for source, target in ((fixture / 'package.pub', 'package.pub'), (fixture / 'boot.pub', 'boot.pub'),
                               (variables, 'vars.fd'), (font, 'label.font')):
            shutil.copyfile(source, work / target)
        for directory in ('shots', 'crops'):
            (output / directory).mkdir(parents=True)
        with chdir(work):
            record(code, output)


if __name__ == '__main__':
    cli(main, 'Window management recording')

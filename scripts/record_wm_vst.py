#!/usr/bin/env python3
"""Record window management in a real RBT desktop and in a second one nested inside it, as raw footage for a cut.

python3 -IB scripts/record_wm_vst.py --generation FIXTURE --output DIR

FIXTURE, the host and the VM lock are as for record_twins_vst.py, whose boot, input and evidence this uses, but the
signed catalog must start with Write and also have Editor. The installed production render worker is enough. Only
"Run desktop" is launched, never a VM guest.

The host is 1440x900 with the Prism base, Sumi panel, Spine frames and Solstice wallpaper. Its guest has the default
Prism. Before the recording, Machines starts the guest, whose first Write is then closed. The recording is:

  1. The guest's window is dragged by its Spine tab, over Machines.
  2. Inside it, Write is launched from Apps, a line is typed, and Write is dragged by its title.
  3. Editor is launched from Apps, and its code stays in view for two seconds. It covers Write.

All input is PS/2 through QMP, and all pictures are the EGL scanout. Both drags must show the unchanged pixels of the
dragged window at several places between their ends. Editor's sample must be there cell by cell, and the text of both
apps must be antialiased.

DIR must be new or empty. It gets tour.mp4 (real time, unlabelled, without cuts), shots/ (setup-* are from before the
recording), crops/ (unscaled text), serial.log, qemu.out and report.json. In the report, "timeline" has the moments to
cut at, "events" each phase, launch, drag and shot, "pointer" every move, and "moves" where the frames show each
dragged window. All of their times are seconds in the video. After a failure the footage, if any, is failed-tour.mp4.
"""
import argparse
from contextlib import chdir, suppress
from dataclasses import dataclass, replace
from functools import partial
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import time

sys.path.insert(0, str(Path(__file__).resolve().parent))
import record_twins_vst as twins
from record_prism_vst import (QEMU, ROOT, VIDEO_FILTER, check_host, cli, firmware, frame_bytes, launch, new_output,
                              ppm_header, session)
from record_twins_vst import (APPS, CLOSE, EDITOR, END, HOST, RUN_KEYS, RUNS, SNAPSHOT, WRITE, Twins, Window, add,
                              changed_pixels, check, picture, press)

SIZE = 1440, 900
THEME = 'p:s:v:l:1:0:12'        # Base Prism, panel Sumi, frames Spine, wallpaper Solstice; motion, floating, gap 12.
PARKED = 1380, 860              # Bare host desktop, for the pointer check at startup.
SESSION_SECONDS = 600
TOUR_SECONDS = 45               # A generous estimate, for the space check.
TOUR_FPS = 30

# Pace.
SETTLE = .2                     # Before and after each press.
PRESS = .08
DRAG_STEP = .035                # Between pointer moves in a drag.
GUEST_DRAG_SECONDS = 1.65
WRITE_DRAG_SECONDS = 1.4
READ_SECONDS = .4               # On a result, before the next step.
EDITOR_SECONDS = 2

# The guest's window on the host.
GUEST = 960, 600
SPINE_GRIP = -23, 32            # On its title tab, below the close button, relative to its content.
GUEST_MOVE = 244, 122
GUEST_REST = 200, 200           # In the guest, where the pointer waits for the recording. Clear of PATCH.
PATCH = 600, 360, 840, 520      # Of the guest's wallpaper, to follow through the drag.
MENU = 16, 64, 320, 360         # In the guest, where its Apps menu opens.
MENU_PIXELS = 3000              # Changed there by the menu: far more than by a caret.

# In the guest, from user/home/GuestDesktop.fs: `center` for the first window, and `fit` and `place` for the second.
WRITE_AT = 160, 88
EDITOR_AT = 32, 88
WRITE_TITLE = 200, -17          # Relative to Write.
WRITE_MOVE = -94, 50
WRITE_CARD = 20, 60, 320, 110   # The part of Write with the typed line, to follow. The pointer never covers it.
LINE = 30, 76, 602, 100         # The first line of Write.
SENTENCE = 'First light over the bay'
SENTENCE_WIDTH = 130            # The least width of its ink.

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
# The guest is too small for the editor's own size. The blank box is between the sample and the footer.
SMALL_EDITOR = replace(EDITOR, size=(920, 504), origin=EDITOR_AT, width=EDITOR.cell * 60, blank=(60, 400, 380, 470))
EDITOR_UI = 0, 0, 920, 68       # Its toolbar and file tab, which use the UI faces.

PLACES = 5                      # Distinct places, between its ends, at which the frames must show a dragged window.
LINE_SHADES, UI_SHADES = 12, 24 # The least number of colours. Without antialiasing there would be far fewer.
TEXT_PIXELS = 100               # The least number of pixels unlike the paper.


@dataclass
class Placed(Window):
    """A window in the guest while the guest's content is at `home`."""
    home: tuple

    @property
    def at(self):
        return add(self.home, self.origin)


class WindowTour(Twins):
    def __init__(self, output, *args):
        super().__init__(output, *args)
        self.size, self.parked, self.video_filter = SIZE, PARKED, VIDEO_FILTER
        self.header, self.frame_bytes = ppm_header(SIZE), frame_bytes(SIZE)
        self.home = None            # Where the guest's content is on the host.
        self.evidence |= {'theme': THEME, 'timeline': [], 'pointer': [], 'moves': {}}

    # ---- input ----

    def move(self, target):
        super().move(target)
        if self.recording:
            self.evidence['pointer'].append((self.now(), *self.pointer))

    def click(self, point):
        if self.pointer != point:
            self.glide(point)
        self.pause(SETTLE)
        self.button(True)
        self.pause(PRESS)
        self.button(False)
        self.pause(SETTLE)

    def drag(self, start, end, seconds):
        """Drag with the left button. Return the points visited, and the range of frames taken meanwhile."""
        with self.action('drag', start, end) as event:
            self.glide(start)
            self.pause(SETTLE)
            self.button(True)
            self.pause(SETTLE)
            event['down'] = self.now()
            with self.span() as span:
                points = self.glide(end, seconds, DRAG_STEP)
                self.pause(SETTLE)
            event['up'] = self.now()
            self.button(False)
            self.pause(SETTLE)
        return points, span

    # ---- evidence ----

    def milestone(self, name):
        """Note a moment to cut at."""
        now = self.now()
        self.evidence['timeline'].append({'seconds': now, 'name': name})
        print(f'{now:8.3f} s    {name}', flush=True)

    def follow(self, name, points, old, box, patch, span):
        """After the recording: require frames of a dragged window on its way, at places where the pointer took it.

        `old` is where the window was, and `patch` its unchanged pixels in `box`, relative to it.
        """
        (x, y), first = points[0], old
        places = list(dict.fromkeys(add(first, (px - x, py - y)) for px, py in points))
        seen = []
        for stamp, data in self.frame_data(span):
            place = next((place for place in places if self.crop(place, box, data) == patch), None)
            if place and (not seen or seen[-1][1] != place):
                seen.append((self.seconds(stamp), place))
        between = {place for _, place in seen} - {places[0], places[-1]}
        self.evidence['moves'][name] = {'from': places[0], 'to': places[-1], 'places_between': len(between),
                                        'seen': seen}
        check(len(between) >= PLACES,
              f'the frames show {name} at only {len(between)} of {PLACES} places between the ends of its drag')

    def drag_window(self, name, at, grip, by, seconds, box, patch):
        """Drag a window at `at` by its grip, and require its pixels at the new place. Return that place."""
        grab, new = add(at, grip), add(at, by)
        check(self.crop(at, box, self.screen()) == patch, f'{name} changed before its drag')
        self.milestone(f'{name}: drag starts')
        points, span = self.drag(grab, add(grab, by), seconds)
        self.checks.append(partial(self.follow, name, points, at, box, patch, span))
        self.still(f'{name}, unchanged, at {new}', partial(self.crop, new, box), lambda shown: shown == patch, 5, .1)
        self.milestone(f'{name}: drag done')
        return new

    def check_type(self, name, window, box, shades):
        """Save an unscaled part of an app, and require antialiased text in it."""
        data = self.crop(window.at, box, self.screen())
        image = picture(data, box)
        image.save(self.output / f'crops/{name}.png')
        pixels = image.width * image.height
        colours = image.getcolors(pixels)
        _, paper = max(colours)
        ink = changed_pixels(data, bytes(paper) * pixels, image.size)
        self.evidence['text'][name] = {'app': window.app.label, 'size': image.size, 'shades': len(colours),
                                       'ink_pixels': ink}
        check(len(colours) >= shades and ink >= TEXT_PIXELS,
              f'{name}: the text has {len(colours)} shades and {ink} pixels of ink')

    def line_width(self, window, data=None):
        """How far the ink of Write's first line reaches. Red tells it from the paper and the caret."""
        image = picture(self.crop(window.at, LINE, self.screen() if data is None else data), LINE)
        ink = image.getchannel('R').point([255] * 128 + [0] * 128).getbbox()
        return ink[2] if ink else 0

    # ---- before the recording ----

    def prepare(self):
        """Start the guest from Machines, and close its first Write."""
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

        self.click(APPS)
        self.pause(.5)
        press(self, *'machines', 'ret')
        self.wait(r'\[MACHINES\] software frame presented$')
        self.wait(SNAPSHOT)
        self.refresh()
        self.keep_setup('machines')
        self.start_guest()
        self.empty_guest()

    def start_guest(self):
        press(self, *RUN_KEYS)
        self.keep_setup('run-desktop')
        start = self.mark()
        press(self, 'ret')
        reply = self.wait(r'\[machines\] (accepted|rejected)$', start, 120)
        check(reply[1] == b'accepted', 'Machines rejected the launch')
        mode, _ = RUNS[0]
        self.witness(HOST + rf'\[RBT-MACHINE\] started {mode} 1' + END, start, 120)
        # Machines asks for (96, 64), but the host may move the window to make room for its frame.
        x, y, *size = map(int, self.witness(HOST + r'\[GFX\] guest viewport (\d+) (\d+) (\d+) (\d+)' + END, start, 120))
        self.home = x, y
        self.evidence['guest'] = {'home': self.home, 'size': size}
        check(tuple(size) == GUEST, f'the guest is {size}, not {GUEST}')
        right, bottom = add(add(self.home, GUEST_MOVE), GUEST)
        check(right < SIZE[0] and bottom < SIZE[1], f'the guest at {self.home} has no room for its move')
        for line in (r'\[GUEST-DESKTOP\] fonts selected=Inter regular=[1-9]\d* semibold=[1-9]\d* lucida=1',
                     r'\[GUEST-DESKTOP\] ready'):
            self.witness(HOST + line + END, start, 120)
        window = Placed(0, WRITE, WRITE_AT, self.home)
        self.require_launch(window, start)
        self.require_scene(0)       # VirGL composes the guest.
        self.wait(SNAPSHOT, reply.end())
        self.until('the first Write', lambda: self.shows(window, self.screen()), 60)
        self.keep_setup('guest')

    def empty_guest(self):
        """Close Write, and wait until only wallpaper is left in its place."""
        window = Placed(0, WRITE, WRITE_AT, self.home)
        shown = self.client(window)
        self.click(add(window.at, (WRITE.size[0] + CLOSE[0], CLOSE[1])))
        self.glide(add(self.home, GUEST_REST))
        self.until('no Write in the guest', lambda: not self.shows(window, self.screen()), 15)
        self.pause(twins.CLOSE_SECONDS)     # Until Write has retired, the next one would open elsewhere.
        self.still('an empty guest', partial(self.client, window), lambda now: now != shown, hold=.6)
        self.keep_setup('guest-empty')
        # The patch must differ from its neighbours, or it could seem to be where it is not.
        data = self.screen()
        patch = self.crop(self.home, PATCH, data)
        for beside in (1, 0), (0, 1):
            check(self.crop(add(self.home, beside), PATCH, data) != patch, f'the wallpaper at {PATCH} is too plain')

    # ---- the tour ----

    def open_app(self, app, origin):
        """Launch an app from the guest's Apps, and require it at `origin`."""
        window = Placed(0, app, origin, self.home)
        with self.action('launch', app.label):
            button, size = add(self.home, APPS), (MENU[2] - MENU[0], MENU[3] - MENU[1])
            self.glide(button)
            before = self.crop(self.home, MENU, self.screen())
            self.click(button)
            self.until("the guest's Apps menu", lambda: changed_pixels(
                before, self.crop(self.home, MENU, self.screen()), size) >= MENU_PIXELS, 5)
            self.milestone(f'{app.label}: Apps menu is open')
            self.pause(SETTLE)
            start = self.mark()
            self.type(app.label.lower())
            self.pause(SETTLE)
            self.chord('ret')
            self.require_launch(window, start)
            self.until(f'{app.label} in the guest', lambda: self.shows(window, self.screen()), 30)
            self.still(f'a steady {app.label}', partial(self.client, window), hold=.15)
        self.milestone(f'{app.label}: visible')
        return window

    def play_guest(self):
        with self.phase('the guest moves'):
            self.keep('guest-before')
            patch = self.crop(self.home, PATCH, self.screen())
            self.home = self.drag_window('the guest', self.home, SPINE_GRIP, GUEST_MOVE, GUEST_DRAG_SECONDS,
                                         PATCH, patch)
            self.keep('guest-moved')

    def play_write(self):
        with self.phase('Write opens'):
            window = self.open_app(WRITE, WRITE_AT)
            check(self.line_width(window) == 0, 'the new document is not empty')
            self.keep('write-empty')

        with self.phase('a line is typed'):
            self.milestone('typing starts')
            with self.action('type', SENTENCE):
                self.type(SENTENCE)
            self.milestone('typing done')
            self.still('the typed line', partial(self.client, window),
                       lambda _: self.line_width(window) >= SENTENCE_WIDTH, 10)
            self.evidence['typed'] = {'text': SENTENCE, 'ink_width': self.line_width(window)}
            self.check_type('write-line', window, LINE, LINE_SHADES)
            self.keep('write-typed')

        with self.phase('Write moves'):
            card = self.crop(window.at, WRITE_CARD, self.screen())
            self.drag_window('Write', window.at, WRITE_TITLE, WRITE_MOVE, WRITE_DRAG_SECONDS, WRITE_CARD, card)
            self.keep('write-moved')
            self.pause(READ_SECONDS)

    def play_editor(self):
        with self.phase('Editor opens'):
            window = self.open_app(SMALL_EDITOR, EDITOR_AT)
            code = self.lines(window, SAMPLE)
            self.check_ink(window, SAMPLE, code)
            self.keep_text('editor-code', window, code)
            self.check_type('editor-ui', window, EDITOR_UI, UI_SHADES)
            self.keep('editor')
        with self.phase('Editor stays in view'):
            self.pause(EDITOR_SECONDS)
            check(self.lines(window, SAMPLE) == code, 'the code in Editor changed')
            self.keep('final')
            self.milestone('end')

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
            self.play_guest()
            self.play_write()
            self.play_editor()
            self.finish()
        except Exception:
            if self.recording:  # The footage ends here.
                self.recording, self.end = False, time.monotonic_ns()
            self.verify()  # Only for the report: the first failure matters more.
            raise
        print(f'Recorded {(self.end - self.frames[0][0]) / 1e9:.1f} s, now checking its frames', flush=True)
        errors = self.verify()
        check(not errors, '; '.join(errors))


def boot(stack, code, output):
    # As record_twins_vst.boot, but with this tour's display size, theme and recorder.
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
    check_host(parser, 'setpriv', 'mtype')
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
                               (variables, 'vars.fd')):
            shutil.copyfile(source, work / target)
        for directory in ('shots', 'crops'):
            (output / directory).mkdir(parents=True)
        with chdir(work):
            record(code, output)


if __name__ == '__main__':
    cli(main, 'Window management recording')

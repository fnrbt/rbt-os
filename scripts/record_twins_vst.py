#!/usr/bin/env python3
"""Record two real nested RBT desktops side by side, one without a VM and one in a VM, on the VST host.

python3 -IB scripts/record_twins_vst.py --generation FIXTURE --output DIR

FIXTURE comes from `test_installed_boot.py prepare-generation --compositor FILE`, without
--retain-candidate: disk.raw with signed generation 1 installed, package.pub and boot.pub. Only a
private copy is attached, and there is no network. Run it from a checkout, or a staged copy of its
scripts/ and harness/hv/. It holds /tmp/vst-qemu.lock while QEMU runs.

Everything happens through PS/2 and QMP keys. The Machines window starts the current OS with "Run
desktop" and then "Run full OS", and the Notes which each opens is closed. Then recording starts: Notes
is launched from each guest's own Apps, +1 is clicked once in the left Notes and twice in the right, and
each Notes is dragged by its title bar, in opposite directions. Each step must change only its own guest,
and the frames must show each drag in motion.

The host must report that it composes both guests with VirGL, and QEMU's i915 render time must grow
during every step. That time includes the host's own desktop and the capture, not only the guest.

DIR must be new or empty. It gets tour.mp4 (real time, without cuts), shots/, serial.log, qemu.out and
report.json, or on failure everything but the video, and failure.png if there was a frame.
"""
import argparse
from contextlib import chdir, contextmanager, suppress
import math
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import time

sys.path.insert(0, str(Path(__file__).resolve().parent))
from record_prism_vst import (QEMU, ROOT, VIDEO_FILTER, Recorder, check_host, cli, firmware, frame_bytes, launch,
                              new_output, session)
from d3d9_check import egl_scanout
from test_environment_desktop import (CARD, CARD_LABEL, CARD_TEXT, GUEST, INCREMENT, NOTES, SNAPSHOT, check,
                                      check_disk, press, regular, selector)

RENDER_NODE = '/dev/dri/renderD128'
SIZE = 2048, 768
SESSION_SECONDS = 600
TOUR_SECONDS = 45       # An estimate, for the space check.
STILL_SECONDS = .3
MOVING_POSITIONS = 5    # Distinct places, between its ends, at which the frames must show a dragged Notes.
MOVING_SHOTS = 3        # How many of those frames to keep as shots.

NAMES = 'left', 'right'
LABELS = 'No VM', 'VM'
HOMES = (32, 90), (1040, 90)    # Guest content, 960x600.
FRAME_BOTTOM = 692              # Below both guests' Prism frames.
PARKED = 1010, 735              # Bare desktop, between the labels.

# The host and both guests use Prism, without tiling on the host.
THEME = 'prism:prism:prism:prism:1:0:12'
# Its panel, from OsPanel.fs and PanelCore.fs, relative to a desktop. The launcher searches as one types.
APPS = 48, 32
TITLE = 200, -18                # In the title bar, relative to a guest's content.
CLOSE = 733, 93                 # The close button of a new Notes, relative to a guest's content.
MACHINES_TITLE = 1250, 60       # Not covered by the left guest.

HOST = r'^(?!\[G\d+\]).*'       # A VM's own serial lines start with [G<number>].
LINES = HOST, r'^\[G\d+\] .*'   # Where each guest's own lines are.
# Per guest: how its launch is reported, and its title.
RUNS = ('desktop', 'RBT desktop: Current OS'), ('VM', 'RBT VM: Current OS')
# Both are the third Overview action of the current OS: first userspace, VM, desktop, and then, as the
# desktop runs, Stop, userspace, VM.
RUN_KEYS = 'end', '1', 'tab', 'tab', 'tab'
LAUNCHED = r'\[GUEST-DESKTOP\] launched Notes 1$'
RETIRED = b'[RBT-MACHINE] retired\n'

# Relative to Notes.
GRAB = 270, -17                 # (480, 93) in the guest: its title bar, away from the buttons.
CLIENT = 0, 0, 540, 380
COUNTER = CARD[0] + CARD_LABEL, *CARD[1:]
COUNTER_LABEL = *CARD[:2], CARD[0] + CARD_LABEL, CARD[3]
CLICKS = 1, 2
DRAGS = (-150, 20), (150, -20)


def add(a, b):
    return a[0] + b[0], a[1] + b[1]


def labels_filter():
    """Name each guest under its frame. The font is label.font in the current directory."""
    y = (FRAME_BOTTOM + SIZE[1]) // 2
    return ','.join([f"drawtext=fontfile=label.font:text='{text}':fontsize=26:fontcolor=white"
                     f':box=1:boxcolor=0x0b1020@0.6:boxborderw=12:x={x + GUEST[0] // 2}-text_w/2:y={y}-text_h/2'
                     for text, (x, _) in zip(LABELS, HOMES)] + [VIDEO_FILTER])


class Twins(Recorder):
    def __init__(self, *args):
        super().__init__(*args, size=SIZE, parked=PARKED, video_filter=labels_filter())
        self.notes = [add(home, NOTES) for home in HOMES]
        self.evidence |= {'serial': [], 'gpu': []}

    def capture(self, path):
        egl_scanout(path)  # QMP has no surface to dump for a GL texture.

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
    def rendering(self, guest, step):
        """Require i915 render time to grow for a client which exists before and after this step."""
        before = self.render_ns()
        yield
        after = self.render_ns()
        delta = {client: after[client] - before[client] for client in before if client in after}
        self.evidence['gpu'].append({'side': NAMES[guest], 'step': step, 'driver': 'i915', 'pid': self.proc.pid,
                                     'before_ns': before, 'after_ns': after, 'delta_ns': delta})
        check(any(spent > 0 for spent in delta.values()), f'no i915 render time during the {NAMES[guest]} {step}')

    # ---- serial log ----

    def update(self):
        known = len(self.log)
        super().update()
        if len(self.log) > known and RETIRED in self.log:
            raise RuntimeError('a machine retired')

    def mark(self):
        self.update()
        return len(self.log)

    def wait(self, pattern, start=0, seconds=30):
        regex = re.compile(pattern.encode(), re.M)
        return self.until(pattern, lambda: regex.search(self.log, start), seconds, .03)

    def witness(self, pattern, start, seconds=120):
        """Wait for a line, and keep it for the report."""
        self.evidence['serial'].append(self.wait(pattern, start, seconds)[0].decode('ascii', 'replace'))

    # ---- input ----

    def pause(self, seconds):
        end = time.monotonic() + seconds
        while time.monotonic() < end:
            self.update()
            time.sleep(.002)

    def glide(self, target, seconds=None):
        """Move smoothly, starting and stopping slowly. Return every point visited."""
        start, begin = self.pointer, time.monotonic()
        seconds = seconds or .25 + math.dist(start, target) / 2000
        points, part = [start], 0
        while part < 1:
            part = min(1, (time.monotonic() - begin) / seconds)
            ease = part * part * (3 - 2 * part)
            self.move(tuple(round(a + (b - a) * ease) for a, b in zip(start, target)))
            points.append(self.pointer)
            self.pause(.008)
        return points

    def click(self, point):
        self.glide(point)
        self.pause(.1)
        self.button(True)
        self.pause(.08)
        self.button(False)
        self.pause(.2)

    def keys(self, *names):
        """Press each key in turn. Unlike `press`, this keeps the capture going."""
        for name in names:
            for down in True, False:
                self.input({'type': 'key', 'data': {'key': {'type': 'qcode', 'data': name}, 'down': down}})
                self.drain_ps2()
                self.pause(.06)

    def drag(self, start, end, seconds=None):
        """Drag with the left button. Return the points visited, and the range of frames taken meanwhile."""
        self.glide(start)
        self.button(True)
        self.pause(.15)
        first = len(self.frames)
        points = self.glide(end, seconds)
        last = len(self.frames)
        self.pause(.15)
        self.button(False)
        return points, slice(first, last)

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

    def still(self, label, look, accept, seconds=15):
        """Return what `look` takes from the screen, once accepted and unchanged for STILL_SECONDS."""
        last, since = None, 0

        def check_screen():
            nonlocal last, since
            shown, now = look(self.screen()), time.monotonic()
            if shown != last:
                last, since = shown, now
            return shown if now - since >= STILL_SECONDS and accept(shown) else None

        return self.until(label, check_screen, seconds)

    def clients(self, data):
        return [self.crop(notes, CLIENT, data) for notes in self.notes]

    def painted(self, data):
        """Whether each Notes shows its counter card."""
        return [self.crop(notes, CARD, data).count(CARD_TEXT) > 100 for notes in self.notes]

    # ---- setup, before the recording ----

    def refresh(self):
        """Require Machines to have the keyboard."""
        self.pause(.5)
        start = self.mark()
        press(self, 'f5')
        self.wait(SNAPSHOT, start)

    def run_machine(self, guest):
        """Start a guest from the current OS, the last row. It must open at its home, composed by VirGL.

        Return only once its Notes has started and shows its card: the VM must not launch while the
        first guest's Notes still initializes its storage.
        """
        mode, title = RUNS[guest]
        press(self, *RUN_KEYS)
        start = self.mark()
        press(self, 'ret')
        reply = self.wait(r'\[machines\] (accepted|rejected)$', start, 120)
        check(reply[1] == b'accepted', 'Machines rejected the launch')
        for line in (HOST + rf'\[RBT-MACHINE\] started {mode} 1$',
                     HOST + r'\[GFX\] guest viewport {} {} {} {}$'.format(*HOMES[guest], *GUEST),
                     LINES[guest] + r'\[GUEST-DESKTOP\] ready$', LINES[guest] + LAUNCHED,
                     HOST + rf'\[NEST-GPU\] virgl scene title={title} rects=[1-9]\d* frame=[1-9]\d*(?=\n)',
                     LINES[guest] + r'\[PKG-APP\] dynamic \.rbo ready sha256=[0-9a-f]+.*(?=\n)',
                     LINES[guest] + r'\[PKG-VERSION\] started version=1(?=\n)'):
            self.witness(line, start)
        self.wait(SNAPSHOT, reply.end())  # Machines ignores commands until then.
        self.still(f'the initial {NAMES[guest]} Notes counter', self.painted, lambda shown: shown[guest], 60)

    def prepare(self):
        # The status comes from the package store: a retained g2 would show here.
        self.wait(r'\[UPDATES\] status ok=1 active=1 trial=0 .*candidate=0$', seconds=90)
        self.wait(r'\[MACHINES\] delegated RBT-OS$', seconds=90)
        self.wait(r'\[HOME-UPDATE\] ready$', seconds=90)
        self.ready()

        self.click(APPS)
        press(self, *'machines', 'ret')
        self.wait(r'\[MACHINES\] software frame presented$')
        self.wait(SNAPSHOT)
        self.refresh()
        self.run_machine(0)
        self.click(MACHINES_TITLE)  # The guest's window took the focus.
        self.refresh()
        self.run_machine(1)
        self.witness(HOST + r'\[GPU-IMAGE\] composed count=[1-9]\d*(?: .*)?(?=\n)', 0, 30)

        for home in HOMES:  # Raise both guests above Machines.
            self.click(add(home, TITLE))
        self.glide(PARKED)
        self.still('both Notes counters', self.painted, all, 60)
        for home in HOMES:
            self.click(add(home, TITLE))
            self.click(add(home, CLOSE))
        self.glide(PARKED)
        self.still('both desktops without Notes', self.painted, lambda shown: not any(shown), 30)

    # ---- the recording ----

    @contextmanager
    def action(self, *what):
        now = self.now()
        event = {'action': what, 'due': now, 'start': now}
        self.events.append(event)
        yield event
        event['end'] = self.now()

    def settle(self, name, accept, what):
        """Park the pointer, require both Notes to be as accepted, and keep a shot."""
        self.glide(PARKED)
        shown = self.still(what, self.clients, accept)
        with self.action('shot', name) as event:
            event['frame'] = self.shot(name)
        return shown

    def launch_notes(self, guest, bare):
        """Launch Notes from a guest's own Apps. Its counter must appear where that desktop was bare."""
        with self.action('launch', NAMES[guest], 'Notes'):
            self.click(add(HOMES[guest], APPS))
            self.pause(.6)
            start = self.mark()
            self.keys(*'notes', 'ret')
            self.witness(LINES[guest] + LAUNCHED, start, 30)
            self.glide(PARKED)
            self.still(f'the {NAMES[guest]} Notes counter', self.painted, lambda shown: shown[guest], 30)
        return self.settle(f'{NAMES[guest]}-launched',
                           lambda now: now[guest] != bare[guest] and now[1 - guest] == bare[1 - guest],
                           f'a new Notes in only the {NAMES[guest]} guest')

    def increment(self, guest):
        """Click +1, and require a new number beside the same label."""
        def look(data):
            return [self.crop(self.notes[guest], box, data) for box in (COUNTER, COUNTER_LABEL)]

        number, label = look(self.screen())
        with self.action('click', NAMES[guest], '+1'):
            self.click(add(self.notes[guest], INCREMENT))
            self.still(f'a new {NAMES[guest]} counter', look, lambda now: now[0] != number and now[1] == label)

    def focus(self, guest):
        """Click a guest's outer title bar, which its own desktop does not see."""
        with self.action('focus', NAMES[guest]):
            self.click(add(HOMES[guest], TITLE))

    def drag_notes(self, guest, delta, before):
        """Drag a Notes by its title bar. Return a check of the frames taken meanwhile, for after the recording."""
        old, new, fixed = self.notes[guest], add(self.notes[guest], delta), self.notes[1 - guest]
        card, grab = self.crop(old, CARD, self.screen()), add(old, GRAB)
        with self.action('drag', NAMES[guest], *delta) as event:
            points, taken = self.drag(grab, add(grab, delta), 1.6)
        self.notes[guest] = new
        self.settle(f'{NAMES[guest]}-dragged', lambda now: now == before,
                    f'both unchanged Notes, with only the {NAMES[guest]} one moved by {delta}')

        def verify():
            # The window follows the pointer, so it can only have been where the pointer took it.
            places = [(x - GRAB[0], y - GRAB[1]) for x, y in dict.fromkeys(points)]
            seen = {}
            for file in dict.fromkeys(file for _, file, _ in self.frames[taken]):
                data = Path(f'frames/{file:05d}.ppm').read_bytes()
                check(self.crop(fixed, CLIENT, data) == before[1 - guest],
                      f'the {NAMES[1 - guest]} Notes changed while the {NAMES[guest]} one was dragged')
                if place := next((place for place in places if self.crop(place, CARD, data) == card), None):
                    seen[place] = file
            moving = [(place, file) for place, file in seen.items() if place not in (old, new)]
            kept = {f'{NAMES[guest]}-moving-{n + 1}': moving[(n + 1) * len(moving) // (MOVING_SHOTS + 1)]
                    for n in range(MOVING_SHOTS if moving else 0)}
            self.shots |= {name: file for name, (_, file) in kept.items()}
            event['positions'] = list(seen)
            event['moving_shots'] = {name: place for name, (place, _) in kept.items()}
            check(len(moving) >= MOVING_POSITIONS,
                  f'the frames show the {NAMES[guest]} Notes at only {len(moving)} places between the ends of its drag')

        return verify

    def tour(self):
        try:
            self.prepare()
        except Exception:
            with suppress(Exception):
                self.capture('probe.ppm')  # For failure.png.
            raise
        print('Recording', flush=True)
        self.start()
        shown = self.settle('bare', lambda now: True, 'two steady desktops')
        self.pause(.7)
        for guest in range(len(HOMES)):
            with self.rendering(guest, 'launch'):
                self.focus(guest)
                shown = self.launch_notes(guest, shown)
        for guest, clicks in enumerate(CLICKS):
            before = shown
            with self.rendering(guest, 'clicks'):
                self.focus(guest)
                for _ in range(clicks):
                    self.increment(guest)
                shown = self.settle(f'{NAMES[guest]}-clicked',
                                    lambda now: now[guest] != before[guest] and now[1 - guest] == before[1 - guest],
                                    f'a change in only the {NAMES[guest]} Notes')
        checks = []
        for guest, delta in enumerate(DRAGS):
            with self.rendering(guest, 'drag'):
                self.focus(guest)
                checks.append(self.drag_notes(guest, delta, shown))
        self.pause(1)
        self.finish()
        for verify in checks:
            verify()


def boot(stack, code):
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
        SESSION_SECONDS, Twins)


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('--generation', type=Path, required=True, metavar='FIXTURE',
                        help='a fresh fixture from test_installed_boot.py prepare-generation')
    parser.add_argument('--output', type=Path, required=True, help='a new or empty directory')
    args = parser.parse_args()
    fixture = args.generation.resolve()
    for name in ('disk.raw', 'package.pub', 'boot.pub'):
        regular(fixture / name)
    check_host(parser, 'setpriv', 'fc-match')
    if not os.access(RENDER_NODE, os.R_OK | os.W_OK):
        parser.error(f'{RENDER_NODE} is not accessible')
    needed = TOUR_SECONDS * 31 * frame_bytes(SIZE)  # Were every frame different.
    if shutil.disk_usage('/dev/shm').free < needed:
        parser.error(f'/dev/shm needs {needed >> 20} MiB free')
    output = new_output(parser, args.output)
    code, variables = firmware()
    font = subprocess.run(['fc-match', '-f', '%{file}', 'sans:semibold:variable=false'],
                          stdout=subprocess.PIPE, text=True, check=True).stdout
    cache = ROOT / '.cache'
    cache.mkdir(exist_ok=True)
    with (tempfile.TemporaryDirectory(prefix='twins.', dir=cache) as name,
          tempfile.TemporaryDirectory(prefix='twins.', dir='/dev/shm') as frames):
        work = Path(name)
        (work / 'frames').symlink_to(frames)
        disk = work / 'disk.raw'
        subprocess.run(['cp', '--sparse=always', '--reflink=auto', '--', str(fixture / 'disk.raw'), str(disk)],
                       check=True)
        disk.chmod(0o600)  # cp copies the mode, and the source may be read-only.
        check_disk(disk, selector(disk))
        for source, target in ((fixture / 'package.pub', 'package.pub'), (fixture / 'boot.pub', 'boot.pub'),
                               (variables, 'vars.fd'), (font, 'label.font')):
            shutil.copyfile(source, work / target)
        output.mkdir(parents=True, exist_ok=True)
        with chdir(work):
            session(lambda stack: boot(stack, code), Twins.tour, output, SIZE)


if __name__ == '__main__':
    cli(main, 'Twin desktops recording')

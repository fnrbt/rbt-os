#!/usr/bin/env python3
"""Record a timed tour of the Prism desktop as real-time video, on the VST host.

python3 -IB scripts/record_prism_vst.py --efi BOOTX64.EFI --output DIR --tour TOUR.json
  ... --tour scripts/prism_tour.json --appearance appearance_tour.json  (staged from rbt-composit/scripts)

Run it from a private staged copy of this checkout's scripts/ and assets/fonts/. It boots a private
copy of the EFI with the bundled fonts, no disk but its ESP and no network, while holding
/tmp/vst-qemu.lock.

It also supplies the Prism, Sumi and Solstice desktop art, which mk_desktop_art.py makes from
../rbt-composit/assets/wallpapers beside the (staged) checkout, or from --art-source DIR.

TOUR.json is a list of [SECONDS, ACTION, ...], in time order. Zero is the first frame:
  [0, "shot", NAME]        keep this frame as shots/NAME.png (unique, of A-Z a-z 0-9 _ -)
  [1, "key", QCODE, ...]   press 1 to 5 keys in this order, release in reverse (a chord)
  [3, "click", X, Y]       move there, then click the left button (inside 1280x800)
  [4, "move", X, Y]
  [15, "end"]              required, last, at most 120
An action that is due while an earlier one still runs starts late, as report.json shows.

DIR must be new or empty. It gets tour.mp4, shots/, serial.log, qemu.out and report.json,
or on failure everything but the video, and failure.png if there was a frame.
"""
import argparse
from contextlib import ExitStack, chdir, contextmanager
import json
import os
from pathlib import Path
import re
import shutil
import signal
import subprocess
import sys
import tempfile
import time

from PIL import Image

ROOT = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(ROOT / 'scripts'), str(ROOT / 'scripts/storage')]
from engine_screen import Drive
from qemu_session import qmp, qmp_session, stop_process

QEMU = '/usr/bin/qemu-system-x86_64'
LOCK, LOCK_SECONDS = '/tmp/vst-qemu.lock', 180
READY = b'[DESKTOP-HOME] ready', b'[APP-MGR] provider ready (AppManager/1)', b'[PS2] mouse ready'
ART = 'prism.rbta', 'sumi.rbta', 'solstice.rbta'  # From mk_desktop_art.py.
PARKED = 960, 720
SIZE = WIDTH, HEIGHT = 1280, 800
VIDEO_FILTER = 'scale=out_color_matrix=bt709:out_range=tv,format=yuv420p'
PERIOD = 1_000_000_000 // 30
BOOT_SECONDS, MAX_SECONDS = 120, 120
APPEARANCE_DELAY = .6
SIGNALS = signal.SIGTERM, signal.SIGINT, signal.SIGHUP
KEYS = {*'abcdefghijklmnopqrstuvwxyz0123456789', *(f'f{n}' for n in range(1, 13)),
        *('shift shift_r ctrl ctrl_r alt alt_r meta_l meta_r menu ret esc tab spc backspace insert delete '
          'home end pgup pgdn up down left right minus equal bracket_left bracket_right backslash '
          'semicolon apostrophe grave_accent comma dot slash caps_lock').split()}


def load_tour(path):
    return check_tour(json.loads(path.read_text(encoding='utf-8')))


def append_appearance(tour, appearance):
    """Play the appearance tour from APPEARANCE_DELAY after the base tour's shot "tiles", in place of its rest."""
    cut = next((number for number, step in enumerate(tour) if step[1:] == ['shot', 'tiles']), None)
    if cut is None:
        raise ValueError('--tour has no shot named "tiles"')
    start = tour[cut][0] + APPEARANCE_DELAY
    return check_tour(tour[:cut + 1] + [[round(start + at, 6), *step] for at, *step in appearance])


def check_tour(tour):
    if not isinstance(tour, list) or not 1 <= len(tour) <= 1000:
        raise ValueError('expected a list of 1 to 1000 actions')
    last, shots = 0, set()
    for number, step in enumerate(tour):
        match step:
            case [at, 'end']:
                ok = at != 0 and number == len(tour) - 1
            case [at, 'shot', str(name)]:
                ok = name not in shots and re.fullmatch(r'[A-Za-z0-9][A-Za-z0-9_-]{0,63}', name)
                shots.add(name)
            case [at, 'key', *keys]:
                ok = 1 <= len(keys) <= 5 and all(type(k) is str and k in KEYS and keys.count(k) == 1 for k in keys)
            case [at, 'click' | 'move', int(x), int(y)]:
                ok = 0 <= x < WIDTH and 0 <= y < HEIGHT
            case _:
                ok = False
        if not ok:
            raise ValueError(f'action {number} {json.dumps(step)} is invalid, see --help; keys: {" ".join(sorted(KEYS))}')
        if type(at) not in (int, float) or not last <= at <= MAX_SECONDS:
            raise ValueError(f'action {number} {json.dumps(step)}: time must be from {last} to {MAX_SECONDS}')
        last = at
    if tour[-1][1] != 'end':
        raise ValueError('the last action must be "end"')
    return tour


def ppm_header(size):
    return b'P6\n%d %d\n255\n' % size


def frame_bytes(size):
    return len(ppm_header(size)) + size[0] * size[1] * 3


class Recorder(Drive):
    """Drive's PS/2 input. Every wait in it also keeps the capture going."""

    def __init__(self, *args, size=SIZE, parked=PARKED, video_filter=VIDEO_FILTER):
        super().__init__(*args)
        self.size, self.parked, self.video_filter = size, parked, video_filter
        self.header, self.frame_bytes = ppm_header(size), frame_bytes(size)
        self.recording, self.next = False, 0  # Whether to capture, and when the next frame is due.
        self.files, self.last = 0, None  # Distinct consecutive scanouts, each one PPM, and the latest's bytes.
        self.frames = []  # (monotonic ns, file number, screendump ns)
        self.shots, self.events, self.end = {}, [], None
        self.evidence = {}  # More fields for report.json.

    def capture(self, path):
        """Write the scanout to `path` as PPM."""
        qmp(self.stream, 'screendump', filename=str(path))

    def update(self):
        # Rescan the log only when it has grown.
        if self.proc.poll() is not None or os.fstat(self.serial.fileno()).st_size > self.serial.tell():
            super().update()
        if self.recording and time.monotonic_ns() >= self.next:
            self.frame()

    def until(self, label, check, seconds, interval=.002):
        return super().until(label, check, seconds, interval)

    def frame(self):
        path = Path(f'frames/{self.files:05d}.ppm')
        stamp = time.monotonic_ns()
        self.capture(path)
        data = path.read_bytes()
        took = time.monotonic_ns() - stamp
        if len(data) != self.frame_bytes or not data.startswith(self.header):
            raise RuntimeError('the scanout is no longer {}x{}: {!r}'.format(*self.size, data[:15]))
        if data == self.last:
            path.unlink()  # The video repeats the earlier, identical file.
        else:
            self.last = data
            self.files += 1
        self.frames.append((stamp, self.files - 1, took))
        # Stay on the 30 Hz grid. This adds nothing if a shot was taken between two ticks.
        self.next += ((stamp - self.next) // PERIOD + 1) * PERIOD

    def ready(self):
        """Wait for the boot markers, then for a composited pointer that follows PS/2 input."""
        self.until('root desktop', lambda: all(mark in self.log for mark in READY), 60)
        width, height = self.size
        away = self.parked[0] - 100, self.parked[1]

        def look(point):
            self.move(point)
            time.sleep(.15)
            self.capture('probe.ppm')
            with Image.open('probe.ppm') as image:
                return image.size, [image.crop((x, y, x + 12, y + 19)).tobytes() for x, y in (away, self.parked)]

        def follows():
            # Recalibrate on every probe: the guest drops movement during its first, expensive render.
            self.pointer = width + 100, height + 100  # Far enough to saturate both axes at the top left.
            self.move((0, 0))
            time.sleep(.2)
            (_, before), (size, after) = look(away), look(self.parked)
            return size == self.size and all(a != b for a, b in zip(before, after))

        self.until(f'the pointer on a {width}x{height} desktop', follows, 35)

    def start(self):
        self.recording, self.next = True, time.monotonic_ns()
        self.frame()

    def now(self):
        """Seconds since the first frame."""
        return round((time.monotonic_ns() - self.frames[0][0]) / 1e9, 6)

    def shot(self, name):
        """Keep a new frame as shots/NAME.png. Return its number."""
        self.frame()
        self.shots[name] = self.frames[-1][1]
        return len(self.frames) - 1

    def finish(self):
        self.recording, self.end = False, time.monotonic_ns()
        self.update()  # A last look for a panic.

    def run(self, tour):
        self.ready()
        print(f'Recording {tour[-1][0]} s', flush=True)
        self.start()
        for at, action, *args in tour:
            self.until(f'{action} at {at} s', lambda: self.now() >= at, MAX_SECONDS + 5)
            event = {'action': [action, *args], 'due': at, 'start': self.now()}
            self.events.append(event)
            if action == 'shot':
                event['frame'] = self.shot(args[0])
            elif action == 'key':
                for key, down in [(key, True) for key in args] + [(key, False) for key in args[::-1]]:
                    self.input({'type': 'key', 'data': {'key': {'type': 'qcode', 'data': key}, 'down': down}})
                    self.drain_ps2()
            elif action != 'end':
                self.move(tuple(args))
                for down in (True, False) if action == 'click' else ():
                    self.button(down)
            event['end'] = self.now()
        self.finish()

    def cadence(self):
        def spread(values):
            values = sorted(values)
            return {name: round(values[int((len(values) - 1) * part)], 3)
                    for name, part in (('median', .5), ('p95', .95), ('max', 1))} if values else None

        stamps = [stamp for stamp, _, _ in self.frames]
        gaps = [(b - a) / 1e6 for a, b in zip(stamps, stamps[1:])]
        seconds = ((self.end or stamps[-1]) - stamps[0]) / 1e9 if stamps else 0
        return {'target_fps': 30, 'seconds': round(seconds, 6), 'frames': len(stamps),
                'mean_fps': round(len(stamps) / seconds, 3) if seconds else None,
                'changed_frames': max(0, self.files - 1),  # From the frame before.
                'interval_ms': spread(gaps), 'screendump_ms': spread(took / 1e6 for _, _, took in self.frames),
                'late_intervals': sum(gap > PERIOD * 1.5 / 1e6 for gap in gaps),
                'max_action_delay_ms': round(max((e['start'] - e['due'] for e in self.events), default=0) * 1e3, 3)}

    def encode(self, output):
        # Differences of rounded offsets, so that rounding cannot accumulate.
        offsets = [(stamp - self.frames[0][0] + 500) // 1000 for stamp in (*(f[0] for f in self.frames), self.end)]
        clip = ''.join(f'file {file:05d}.ppm\noption framerate 1000\nduration {(end - start) / 1e6:.6f}\n'
                       for (_, file, _), start, end in zip(self.frames, offsets, offsets[1:]))
        # ffmpeg ignores the duration of the last entry, so repeat that frame for 1 ms at the end.
        clip += f'file {self.frames[-1][1]:05d}.ppm\noption framerate 1000\n'
        Path('frames/tour.ffconcat').write_text('ffconcat version 1.0\n' + clip, encoding='ascii')
        subprocess.run(['ffmpeg', '-nostdin', '-loglevel', 'error', '-y',
                        '-f', 'concat', '-safe', '0', '-i', 'frames/tour.ffconcat',
                        '-vf', self.video_filter,
                        '-fps_mode', 'passthrough', '-enc_time_base', '1:1000', '-c:v', 'libx264', '-crf', '15',
                        '-colorspace', 'bt709', '-color_primaries', 'bt709', '-color_trc', 'bt709',
                        '-color_range', 'tv', '-movflags', '+faststart', str(output)], check=True, timeout=900)


@contextmanager
def vm_lock():
    """Hold the host's VM lock. Neither QEMU nor ffmpeg inherits it."""
    try:
        fd = os.open(LOCK, os.O_RDONLY)  # O_CREAT may be refused on another user's file in /tmp.
    except FileNotFoundError:
        fd = os.open(LOCK, os.O_RDONLY | os.O_CREAT, 0o666)
    try:
        # flock locks the open file description, which it shares with this process.
        if subprocess.run(['flock', '-w', str(LOCK_SECONDS), str(fd)], pass_fds=[fd]).returncode:
            raise RuntimeError(f'could not lock {LOCK} within {LOCK_SECONDS} s')
        yield
    finally:
        os.close(fd)


def launch(stack, command, seconds, recorder=Recorder):
    """Start QEMU in the current directory, with its serial.log and qmp.sock there. The stack stops it."""
    out = stack.enter_context(open('qemu.out', 'wb'))
    Path('serial.log').touch()
    serial = stack.enter_context(open('serial.log', 'rb'))
    deadline = time.monotonic() + seconds
    proc = subprocess.Popen(command, stdin=subprocess.DEVNULL, stdout=out, stderr=subprocess.STDOUT)
    stack.callback(stop_process, proc)
    return recorder(proc, qmp_session(proc, stack, deadline), serial, deadline)


def boot(stack, code, seconds):
    return launch(
        stack,
        [QEMU, '-machine', 'q35,accel=kvm', '-cpu', 'host', '-m', '2048', '-smp', '2',
         '-drive', 'if=pflash,format=raw,readonly=on,file=' + str(code).replace(',', ',,'),
         '-drive', 'if=pflash,format=raw,file=vars.fd', '-drive', 'format=raw,snapshot=on,file=fat:esp',
         '-display', 'none', '-vga', 'none', '-device', f'virtio-gpu-pci,xres={WIDTH},yres={HEIGHT}',
         '-nic', 'none', '-monitor', 'none', '-fw_cfg', 'name=opt/fsc/theme,string=prism',
         '-fw_cfg', 'name=opt/fsc/fonts,file=fonts.rbtf',
         *(arg for name in ART for arg in ('-fw_cfg', f'name=opt/fsc/{name},file=art/{name}')),
         '-fw_cfg', 'name=opt/rbt-os/desktop-home,string=1', '-fw_cfg', 'name=opt/fsc/start-profile,string=desktop',
         '-serial', 'file:serial.log', '-no-reboot', '-qmp', 'unix:qmp.sock,server=on,wait=off'],
        seconds)


def preserve(output, recorder, error, size=SIZE):
    for name in ('serial.log', 'qemu.out'):
        if Path(name).exists():
            shutil.copyfile(name, output / name)
    report = {'result': 'fail' if error else 'pass', 'error': error, 'size': size}
    if recorder:
        report |= {**recorder.evidence, 'cadence': recorder.cadence(), 'events': recorder.events,
                   'frame_seconds': [round((f[0] - recorder.frames[0][0]) / 1e9, 6) for f in recorder.frames]}
    (output / 'report.json').write_text(json.dumps(report, indent=1) + '\n', encoding='utf-8')
    if recorder:
        (output / 'shots').mkdir(exist_ok=True)
        pictures = {f'shots/{name}.png': f'frames/{file:05d}.ppm' for name, file in recorder.shots.items()}
        if error:
            pictures['failure.png'] = f'frames/{recorder.files - 1:05d}.ppm' if recorder.files else 'probe.ppm'
        for name, source in pictures.items():
            if Path(source).exists():
                Image.open(source).save(output / name)


def session(start, play, output, size=SIZE):
    """Boot, play and encode in the current directory. Always leave a report.

    `start` takes the stack and returns a Recorder, which `play` then takes.
    """
    recorder, error = None, 'interrupted'
    try:
        with vm_lock(), ExitStack() as stack:
            recorder = start(stack)
            try:
                play(recorder)
            except Exception:
                time.sleep(.5)  # Let a panic finish its report on the serial line.
                raise
            qmp(recorder.stream, 'quit')
            if recorder.proc.wait(timeout=10) != 0:
                raise RuntimeError(f'QEMU shutdown failed (rc={recorder.proc.returncode})')
        recorder.encode(output / 'tour.mp4')
        error = None
    except Exception as exc:
        error = str(exc) or type(exc).__name__
        raise
    finally:
        if error:
            (output / 'tour.mp4').unlink(missing_ok=True)
        preserve(output, recorder, error, size)
    print(f'PASS: {output / "tour.mp4"} {json.dumps(recorder.cadence())}')


def record(code, tour, output):
    session(lambda stack: boot(stack, code, BOOT_SECONDS + tour[-1][0]), lambda recorder: recorder.run(tour), output)


def check_host(parser, *tools):
    if missing := [tool for tool in (QEMU, 'ffmpeg', 'flock', *tools) if not shutil.which(tool)]:
        parser.error(f'not installed: {" ".join(missing)}')
    if not os.access('/dev/kvm', os.R_OK | os.W_OK):
        parser.error('/dev/kvm is not accessible')


def new_output(parser, path):
    output = path.resolve()
    if output.exists() and (not output.is_dir() or any(output.iterdir())):
        parser.error(f'--output is not a new or empty directory: {output}')
    return output


def firmware():
    """Return the OVMF code and variables that hostfiles.sh names."""
    found = subprocess.run(['bash', '-c', 'set -eu; source "$1"; printf "%s\\n" "$OVMF_CODE" "$OVMF_VARS"', 'hostfiles',
                            str(ROOT / 'scripts/hostfiles.sh')], stdout=subprocess.PIPE, text=True, check=True)
    code, variables = (Path(path).resolve(strict=True) for path in found.stdout.splitlines())
    return code, variables


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('--efi', type=Path, required=True, help='the desktop BOOTX64.EFI, a regular file')
    parser.add_argument('--output', type=Path, required=True, help='a new or empty directory')
    parser.add_argument('--tour', type=Path, required=True, help='the JSON list of timed actions')
    parser.add_argument('--appearance', type=Path,
                        help='a second such list, played 0.6 s after the shot "tiles" of --tour, in place of its rest')
    parser.add_argument('--art-source', type=Path, metavar='DIR',
                        help='the --source of mk_desktop_art.py, if not its default')
    args = parser.parse_args()
    try:
        tour = load_tour(args.tour)
    except (OSError, ValueError) as exc:
        parser.error(f'--tour: {exc}')
    if args.appearance:
        try:
            tour = append_appearance(tour, load_tour(args.appearance))
        except (OSError, ValueError) as exc:
            parser.error(f'--appearance: {exc}')
    if not args.efi.is_file() or args.efi.read_bytes()[:2] != b'MZ':
        parser.error(f'--efi is not a regular EFI executable: {args.efi}')
    check_host(parser)
    output = new_output(parser, args.output)
    code, variables = firmware()
    cache = ROOT / '.cache'
    cache.mkdir(exist_ok=True)
    needed = int((tour[-1][0] + 1) * 31 * frame_bytes(SIZE)) + (1 << 30)  # Were every frame different, plus the video.
    if shutil.disk_usage(cache).free < needed:
        parser.error(f'{cache} needs {needed >> 20} MiB free for this tour')
    with tempfile.TemporaryDirectory(prefix='prism.', dir=cache) as name:
        work = Path(name)
        (work / 'frames').mkdir()
        (work / 'esp/EFI/BOOT').mkdir(parents=True)
        shutil.copyfile(args.efi, work / 'esp/EFI/BOOT/BOOTX64.EFI')
        shutil.copyfile(variables, work / 'vars.fd')
        subprocess.run([sys.executable, '-B', str(ROOT / 'scripts/mk_font_pack.py'), '--desktop',
                        str(work / 'fonts.rbtf')], check=True)
        subprocess.run([sys.executable, '-B', str(ROOT / 'scripts/mk_desktop_art.py'),
                        *(['--source', str(args.art_source)] if args.art_source else []),
                        str(work / 'art')], check=True)
        output.mkdir(parents=True, exist_ok=True)
        with chdir(work):
            record(code, tour, output)


def interrupt(signo, _):
    for number in SIGNALS:
        signal.signal(number, signal.SIG_IGN)  # Let the cleanup finish.
    sys.exit(128 + signo)


def cli(main, name):
    for number in SIGNALS:
        signal.signal(number, interrupt)
    try:
        main()
    except (OSError, RuntimeError, ValueError, subprocess.SubprocessError) as exc:
        sys.exit(f'{name}: {exc} (see report.json, serial.log and qemu.out in --output)')


if __name__ == '__main__':
    cli(main, 'Prism recording')

"""Accept two recorded Android Calculator runs of scripts/run_waydroid.py.

python3 -IB scripts/check_waydroid_calculator.py FIRST_DIR SECOND_DIR
python3 -IB scripts/check_waydroid_calculator.py --guest-virgl SERIAL_LOG

Each directory is the WORK of one desktop run, which cold-booted its own VM. This
only reads serial.log and the screenshots, judges them with the driver's own
checks, and starts nothing. It demonstrates two cold starts with software
rendering, not a reattachment within one session.

--guest-virgl checks only the Android prerequisite for an accelerated run.
It cannot attest to the host GPU, presentation or interaction.
"""
from pathlib import Path
import re
import sys
from typing import NamedTuple

from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parent))
from run_waydroid import (
    ATTACHED, BRIDGE, CALCULATOR, CAPTURES, DENIED, FRAME, FRAMEWORK, GATES, GUEST, GUEST_START,
    HOME_READY, ISOLATION, ORIGIN, OUTER, RENDERER, RESUMED, STAMP, SYSTEM, calculator_proof,
    gate_pattern, require_app, require_swiftshader, retired_scanout, retirement)

LOG_LIMIT, FILE_LIMIT = 64 << 20, 8 << 20
SCREEN = (0, 0, *OUTER)
WINDOW = (*ORIGIN, ORIGIN[0] + GUEST[0], ORIGIN[1] + GUEST[1])
# Lines that claim a GPU, which a software run must not have.
GPU_CLAIM = re.compile(
    r'^(?:(?:\[PAL-LOG\] )?\[(?:VGW1\] (?:draw|submit|profile|probe)|VGW-GPU\] (?:ready|profile|image|readback)|'
    r'HV-VIRGL\] (?:negotiated|submit|context|export)|HOME\] dedicated window|WAYLAND-WIN\] image accepted)\b|'
    r'.*(?:rbt-android: (?:modules loaded: 9|virtio-gpu render node ready)|RBT-ANDROID virgl verified)).*', re.M)
# The VM or a worker ended by itself, if before the stop. Any teardown line counts, as in
# the driver's revoke(). DENIED and the retirement markers cover the rest.
ENDED = re.compile(r'^\[(?:HV\] (?:guest entered ACPI|teardown:)|(?:VGW1|HV-VIRGL)\] retired).*', re.M)
# Every line of a guest that is a marker, with its slot.
MARKED = re.compile(r'^(\[G\d\] )?.*\b(?:RBT-ANDROID|rbt-android:) ', re.M)
WINDOW_READY = rf'\[WAYLAND-WIN\] ready {GUEST[0]}x{GUEST[1]}'
WINDOW_FRAME = re.compile(r'^\[WAYLAND-WIN\] frame\b.*', re.M)
# What only a running window logs.
LATE_WINDOW = re.compile(r'^\[(?:WAYLAND-WIN\] frame\b|DESKTOP-HOME\] attached real Wayland).*', re.M)
KERNEL_TIME = re.compile(r'\[ *(\d+\.\d{6})\]')

VIRGL_GATES = ('rbt-android: modules loaded: 9', *GATES[1:3],
               'rbt-android: virtio-gpu render node ready', *GATES[3:])
VIRGL_SYSTEM = ('RBT-ANDROID system init=/system/bin/init gralloc=minigbm_gbm_mesa egl=mesa vulkan= '
                f'display={GUEST[0]}x{GUEST[1]}')
# Match SurfaceFlinger's whole GLES line, not "virgl" in some other driver's
# description. As in user/android-guest/app/virgl-check, vet the host name too.
VIRGL = re.compile(r'GLES: Mesa, virgl(?: \([!-~][ -~]*\))?, OpenGL ES [23]\.[0-9] '
                   r'Mesa [0-9]+\.[0-9]+\.[0-9]+(?:-[A-Za-z0-9.]+)?(?: \(git-[0-9a-f]+\))?')
FALLBACK = re.compile(r'llvmpipe|softpipe|swrast|swiftshader|angle|lavapipe|software|zink', re.I)
VIRGL_DRAW = re.compile(rf'package={re.escape(CALCULATOR[1])} pid=([1-9]\d*) '
                        r'node=renderD128 pipeline=SkiaGL frames=[1-9]\d{0,8}')


class Recording(NamedTuple):
    log: str
    screens: dict  # The guest's part of each of CAPTURES, and all of "final".


class Verdict(NamedTuple):
    launch: tuple  # Identifies the cold boot.
    app: str  # The validated component, UID and PID.
    renderer: str
    proof: str


def read_log(path):
    with open(path, 'rb') as file:
        data = file.read(LOG_LIMIT + 1)
    if not data or len(data) > LOG_LIMIT:
        raise RuntimeError(f'{path} is empty or larger than {LOG_LIMIT} bytes')
    return data.decode('ascii', 'replace').replace('\r', '')  # As the driver decodes it.


def read_screen(path, box):
    """Validate one outer screenshot, and return a loaded copy of box alone."""
    if path.stat().st_size > FILE_LIMIT:
        raise RuntimeError(f'{path} is larger than {FILE_LIMIT} bytes')
    try:
        with Image.open(path, formats=('PNG',)) as image:
            if image.size != OUTER or image.mode != 'RGB':
                raise RuntimeError(f'{path} is {image.mode} {image.size}, expected RGB {OUTER}')
            return image.crop(box)
    except (OSError, SyntaxError, ValueError) as error:  # Pillow's reports of a damaged file.
        raise RuntimeError(f'cannot read {path}: {error}') from error


def load(directory):
    """Read the evidence of one run."""
    directory = Path(directory)
    if (directory / 'failure.png').exists():
        raise RuntimeError(f'{directory} is a failed run: it has failure.png')
    screens = {name: read_screen(directory / f'{name}.png', WINDOW) for name in CAPTURES}
    screens['final'] = read_screen(directory / 'final.png', SCREEN)
    return Recording(read_log(directory / 'serial.log'), screens)


def once(log, marker, pattern, start=0, end=None):
    """Match the only occurrence of marker: a complete line that is pattern, within [start, end)."""
    if (seen := log.count(marker)) != 1:
        raise RuntimeError(f'expected 1 of "{marker}", saw {seen}')
    # Guest output cannot match a host pattern: it starts with [G<id>].
    if not (line := re.search(rf'^{pattern}(?=\n)', log, re.M)):
        raise RuntimeError(f'not in the log: {pattern}')
    if not start <= line.start() < (len(log) if end is None else end):
        raise RuntimeError(f'out of order: {line[0]}')
    return line


def require_virgl_renderer(renderer):
    if (len(renderer) > 164 or renderer.count('), ') > 1 or FALLBACK.search(renderer)
            or not VIRGL.fullmatch(renderer)):
        raise RuntimeError(f'expected a Mesa VirGL renderer without software fallback: {renderer}')


def require_virgl_draw(draw, pid):
    # The app emits this only after checking gfxinfo, /proc maps and render-node fd.
    verified = VIRGL_DRAW.fullmatch(draw)
    if not verified or verified[1] != pid:
        raise RuntimeError(f'no verified SkiaGL frames for Calculator pid={pid}: {draw}')


def check_guest(log, start, end, *, virgl=False):
    """Require one guest to have booted Android and resumed the app: (app, renderer, end of its report)."""
    slots = {line[1] for line in MARKED.finditer(log)}
    if len(slots) != 1 or None in slots:
        raise RuntimeError(f'the markers are not all from one guest slot: {sorted(map(str, slots))}')
    prefix = re.escape(slots.pop()) + STAMP

    def step(marker, pattern):
        nonlocal start
        line = once(log, marker, prefix + pattern, start, end)
        start = line.end()
        return line

    # Report the actual renderer mismatch before ancillary boot-profile errors.
    identity = once(log, 'RBT-ANDROID renderer ', prefix + RENDERER, start, end)
    renderer = identity[1]
    if virgl:
        require_virgl_renderer(renderer)
    else:
        require_swiftshader(renderer)

    gates = VIRGL_GATES if virgl else GATES
    step('rbt-android: modules loaded: ', gate_pattern(gates[0]))
    for gate in gates[1:]:
        step(gate, gate_pattern(gate))
    step('RBT-ANDROID framework ', FRAMEWORK)
    step('RBT-ANDROID system ', VIRGL_SYSTEM if virgl else SYSTEM)
    if identity.start() < start:
        raise RuntimeError(f'out of order: {identity[0]}')
    start = identity.end()
    if virgl:
        draw = step('RBT-ANDROID virgl verified ', r'RBT-ANDROID virgl verified (.+)')[1]
    step('RBT-ANDROID isolated ', ISOLATION)
    resumed = step('RBT-ANDROID resumed ', RESUMED)
    uid = require_app('calculator', resumed)
    app = f'{resumed[4]} uid={uid} pid={resumed[3]}'
    if virgl:
        require_virgl_draw(draw, resumed[3])
        app += f'; {draw}'
    return app, renderer, start


def check_virgl_guest(log):
    """Require the accelerated guest's own report from one live Calculator VM."""
    if error := DENIED.search(log):
        raise RuntimeError(f'forbidden log entry: {error[0]}')
    launch = once(log, '[HOME] launch ', rf'\[HOME\] launch {re.escape(CALCULATOR[0])}')
    guest = once(log, '[HV] guest start, RAM ', GUEST_START, launch.end())
    stop = re.search(r'^\[(?:HOME\] (?:stopping|retired) |LINUX\] retired|PANIC\])', log, re.M)
    end = min((match.start() for match in (stop, ENDED.search(log)) if match), default=len(log))
    app, renderer, _ = check_guest(log, guest.end(), end, virgl=True)
    if re.search(r'^\[PANIC\]', log, re.M):
        raise RuntimeError('host panic in the recording')
    return app, renderer


def check_window(log, start, end):
    """Require one window at ORIGIN that became ready once, and only then showed frames."""
    windows = list(ATTACHED.finditer(log))
    if [tuple(map(int, window.groups())) for window in windows] != [(*ORIGIN, *GUEST)]:
        raise RuntimeError(f'expected one window at {(*ORIGIN, *GUEST)}: {[window[0] for window in windows]}')
    if not start <= windows[0].start() < end:
        raise RuntimeError(f'out of order: {windows[0][0]}')
    ready = once(log, '[WAYLAND-WIN] ready ', WINDOW_READY, start, end)
    if early := WINDOW_FRAME.search(log, 0, ready.start()):
        raise RuntimeError(f'frame before the window was ready: {early[0]}')
    # The attachment is logged by another process, so it may come before or after a frame.
    if not re.search(rf'^{FRAME}(?=\n)', log[ready.end():end], re.M):
        raise RuntimeError('the window showed no frame before it was revoked')


def verify(recording):
    """Judge one recording on its own."""
    log, screens = recording
    if error := DENIED.search(log):
        raise RuntimeError(f'forbidden log entry: {error[0]}')
    if claim := GPU_CLAIM.search(log):
        raise RuntimeError(f'a software run claims a GPU: {claim[0]}')
    ending = retirement(CALCULATOR[0])
    ready = once(log, '[HOME] ready ', HOME_READY)
    launch = once(log, '[HOME] launch ', rf'\[HOME\] launch {re.escape(CALCULATOR[0])}', ready.end())
    stop = once(log, '[HOME] stopping ', ending.pop('[HOME] stopping '), launch.end()).start()
    guest = once(log, '[HV] guest start, RAM ', GUEST_START, launch.end(), stop)
    # Independent processes log these, so their order is not fixed.
    for marker, pattern in (('[HV] wayland bridge published', BRIDGE),
                            ('[HV] VMM proc pid=', r'\[HV\] VMM proc pid=[1-9]\d*\b.*'),
                            ('[HV] virtio-blk: scoped disk', r'\[HV\] virtio-blk: scoped disk\b.*')):
        once(log, marker, pattern, launch.end(), guest.start())
    app, renderer, resumed = check_guest(log, guest.end(), stop)
    check_window(log, guest.end(), stop)
    proof = calculator_proof(screens)

    if early := ENDED.search(log, 0, stop):
        raise RuntimeError(f'ended before it was revoked: {early[0]}')
    ends = {marker: once(log, marker, pattern, stop).end() for marker, pattern in ending.items()}
    closed, retired = ends['[WAYLAND-WIN] closed'], ends['[HOME] retired ']
    if late := LATE_WINDOW.search(log, min(closed, retired)) or MARKED.search(log, retired):
        raise RuntimeError(f'activity after the retirement: {late[0]}')
    retired_scanout(screens['final'])

    # The kernel's own microseconds differ in every boot, whatever PIDs and UIDs it had.
    times = tuple(KERNEL_TIME.findall(log[launch.start():resumed]))
    if not times:
        raise RuntimeError('the boot has no kernel timestamps to tell it from another')
    return Verdict(times, app, renderer, proof)


def compare(recordings):
    """Judge each recording in turn, and require them to be of different cold boots."""
    first, second = map(verify, recordings)
    if first.launch == second.launch:
        raise RuntimeError('both recordings are of the same cold boot')
    return first, second


def check(first, second):
    if Path(first).samefile(second):
        raise RuntimeError('both recordings are the same directory')
    return compare(map(load, (first, second)))


def main():
    if len(sys.argv) != 3:
        raise ValueError('usage: check_waydroid_calculator.py FIRST_DIR SECOND_DIR | --guest-virgl SERIAL_LOG')
    if sys.argv[1] == '--guest-virgl':
        app, renderer = check_virgl_guest(read_log(sys.argv[2]))
        print(f'Android guest only (host GPU and presentation not verified):\n  app: {app}\n  renderer: {renderer}')
        return
    directories = sys.argv[1:]
    verdicts = check(*directories)
    print(f'PASS: two independent cold boots of {CALCULATOR[0]}, not a same-session reattachment '
          '(software: ANGLE on SwiftShader, no GPU)')
    for directory, verdict in zip(directories, verdicts):
        print(f'{directory}\n  app: {verdict.app}\n  renderer: {verdict.renderer}\n  sums: {verdict.proof}\n'
              '  retirement: VM ended once, no later activity, and the window is gone from Home')


if __name__ == '__main__':
    try:
        main()
    except (OSError, RuntimeError, ValueError) as error:
        sys.exit(f'check_waydroid_calculator.py: {error}')

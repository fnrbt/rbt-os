"""Private driver for scripts/run_waydroid.sh, which holds the QEMU and VM locks.

python3 -IB scripts/run_waydroid.py {preflight|desktop} {calculator|arm64|dual} WORK SECONDS QEMU ARGS...

Every input is an outer QMP keyboard or PS/2 mouse event, and every image is a
QMP screendump. Evidence stays in WORK: serial.log, qemu.out and *.png.
"""
from contextlib import ExitStack
from itertools import product
import os
from pathlib import Path
import re
import signal
import subprocess
import sys
import time

from PIL import Image, ImageChops, ImageFilter, ImageStat

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'harness/hv'))
from desktop_session import Desktop, qmp_session, stop_process

OUTER = (1024, 768)
GUEST = (400, 640)
# Home centers the window. Its title is the guest's claim: parsed, never trusted.
# The greedy title leaves the compositor's own geometry, which ends the line.
ORIGIN = (312, 24)
ATTACHED = re.compile(r'^\[DESKTOP-HOME\] attached real Wayland window title=.*'
                      r' origin=(\d+),(\d+) (\d+)x(\d+)(?=\n)', re.M)
# Rows below are relative to ORIGIN, the requested place. The window frame puts
# the visible content lower, at outer y=44, so its rows are measured on screen.


def measured(top, bottom):
    """Full-width window rows, from outer screen rows [top, bottom)."""
    return 0, top - ORIGIN[1], GUEST[0], bottom - ORIGIN[1]


# Outer rows: status bar 44..79, dark display 80..264 (the formula 149..198),
# then the keys. DISPLAY keeps a margin from both of its neighbors.
# STEADY leaves out the status bar, whose clock changes on its own.
STEADY = measured(80, ORIGIN[1] + GUEST[1])
DISPLAY = measured(84, 261)
FORMULA = measured(149, 199)
# Outer (320, 165) is beside the text: highlighted while editing, dark at first
# and under a result. Outer (320, 90) is above the formula and always dark.
BESIDE = (320 - ORIGIN[0], 165 - ORIGIN[1])
ADJACENT = (320 - ORIGIN[0], 90 - ORIGIN[1])
# Per channel: the least highlight, the most a dark shade can be, and the most
# that two equivalent dark shades can differ.
HIGHLIGHT, DARK, SAME_SHADE = 48, 64, 8
# Starts below the DEL label, which turns into C when a result is shown.
KEYPAD = (0, 320, 400, 640)
MIN_INK = 80
# White text, but neither the gray result preview nor the editing highlight.
BRIGHT = 170

CALCULATOR = ('Android Calculator', 'com.android.calculator2', 'com.android.calculator2/.Calculator')
PROBE = ('Android ABI', 'org.rbt.abi', 'org.rbt.abi/.MainActivity')
APPS = {'calculator': CALCULATOR, 'arm64': PROBE, 'dual': PROBE}
# The ABI that must run, then the (challenge, result) of each tap in order.
JNI = {'arm64': ('arm64-v8a', ((17, 823), (29, 1747))),
       'dual': ('x86_64', ((17, 827), (29, 1751)))}

GATES = ('rbt-android: modules loaded: 7', 'rbt-android: adb masked', 'rbt-android: binder ready',
         'rbt-android: wayland ready', 'rbt-android: exec /init pid=1',
         'RBT-ANDROID early pid1=/system/bin/init')
STAMP = r'(?:<\d+>)?(?:\[ *\d+\.\d+\](?:\[ *[CT]\d+\])? )?'
# The adapter writes to the tty, so a kernel message can land between its
# complete marker and the newline. Only a timestamped printk may follow.
PRINTK = r'(?:(?:<\d+>)?\[ *\d+\.\d{6}\](?:\[ *[CT]\d+\])? [^\n]+)?'
DENIED = re.compile(
    r'^\[(?:HOME|LINUX)\] .*(?:FAIL|failed|refused|rejected|denied|unavailable|unsupported).*|'
    r'^\[LINUX\] (?:clipboard|document) .*|^\[HV-AGENT\].*|'
    r'^\[HV\] (?:virtio-(?:net|fs)\b|guest (?:reboot|halted)|.*(?:refused|rejected)).*|'
    r'^\[WAYLAND-WIN\] FAIL.*|\bRBT-ANDROID fail stage=.*|\brbt-android: FATAL:.*', re.M)
SIGNALS = (signal.SIGTERM, signal.SIGINT, signal.SIGHUP, signal.SIGALRM)


def ink(mask):
    return mask.histogram()[255]


def changed(before, after):
    """A 0/255 mask of the visibly different pixels."""
    red, green, blue = ImageChops.difference(before, after).split()
    peak = ImageChops.lighter(ImageChops.lighter(red, green), blue)
    return peak.point([255 if value >= 48 else 0 for value in range(256)])


def runs(flags):
    """Half-open ranges of consecutive nonzero flags."""
    padded = [0, *flags, 0]
    edges = [i for i in range(len(padded) - 1) if bool(padded[i]) != bool(padded[i + 1])]
    return list(zip(edges[::2], edges[1::2]))


def foreground(image, box=DISPLAY):
    """A 0/255 mask of the bright text in box, whatever dark shade is behind it."""
    return image.crop(box).convert('L').point([255 if value >= BRIGHT else 0 for value in range(256)])


def added(before, after):
    """A 0/255 mask of the display text in after that is not in before."""
    return ImageChops.subtract(foreground(after), foreground(before))


def editing(image):
    """Whether the formula background is visibly lighter than the display above it."""
    return all(beside - above >= HIGHLIGHT
               for beside, above in zip(image.getpixel(BESIDE), image.getpixel(ADJACENT)))


def unhighlighted(image):
    """Whether the formula background is as dark as the display above it."""
    return all(max(beside, above) < DARK and abs(beside - above) <= SAME_SHADE
               for beside, above in zip(image.getpixel(BESIDE), image.getpixel(ADJACENT)))


def calculator_ready(image):
    """Whether the keys are drawn below a dark, unhighlighted display with no formula."""
    display = image.crop(DISPLAY).convert('L')
    return (image.crop(KEYPAD).getcolors(15) is None and ImageStat.Stat(display).median[0] < 128
            and unhighlighted(image) and not ink(foreground(image, FORMULA)))


def one_result(image):
    """Whether one white glyph is all the text, and the editing highlight is gone."""
    return (unhighlighted(image)
            and all(len(runs(axis)) == 1 for axis in foreground(image).getprojection()))


def text_line(blank, image):
    """The main text line drawn over a blank calculator: (glyphs, origin, mask).

    None unless the change is display-sized text in the display, not the keys.
    """
    display = added(blank, image)
    keys = changed(blank, image).crop(KEYPAD)
    lines = [(top, display.crop((0, top, display.width, bottom)))
             for top, bottom in runs(display.getprojection()[1])]
    if not lines:
        return None
    top, line = max(lines, key=lambda item: ink(item[1]))
    if line.height < 20 or ink(line) < MIN_INK or ink(keys) >= ink(line):
        return None
    glyphs = runs(line.getprojection()[0])
    left, right = glyphs[0][0], glyphs[-1][1]
    return len(glyphs), (left, top), line.crop((left, 0, right, line.height))


def same_digit(first, second):
    """Whether both lines are one glyph of the same shape, size and place.

    Android scales the result into the formula's place, so edges may differ by
    a pixel. Each shape must still lie within one pixel of the other.
    """
    if not first or not second or first[0] != 1 or second[0] != 1:
        return False
    (_, (ax, ay), a), (_, (bx, by), b) = first, second
    if max(abs(ax - bx), abs(ay - by)) > 8 or max(abs(a.width - b.width), abs(a.height - b.height)) > 2:
        return False
    # The shade behind the text moves its antialiased edge across BRIGHT.
    if 2 * min(ink(a), ink(b)) < max(ink(a), ink(b)):
        return False

    def place(mask, dx, dy):
        canvas = Image.new('L', (max(a.width, b.width) + 8, max(a.height, b.height) + 8))
        canvas.paste(mask, (4 + dx, 4 + dy))
        return canvas

    def covers(outer, inner):
        return ink(ImageChops.darker(outer.filter(ImageFilter.MaxFilter(3)), inner)) >= .97 * ink(inner)

    fixed = place(a, 0, 0)
    return any(covers(fixed, moved) and covers(moved, fixed)
               for moved in (place(b, dx, dy) for dx, dy in product(range(-2, 3), repeat=2)))


class Waydroid(Desktop):
    def update(self):
        begin = self.log.rfind('\n') + 1
        try:
            return super().update()
        finally:
            # The guest's own reason outranks the QEMU exit that follows it.
            if error := DENIED.search(self.log, begin):
                raise RuntimeError(error[0])

    # Require the newline: a partly received number must not match.
    def host(self, pattern, *args):
        return self.wait(rf'^{pattern}(?=\n)', *args)

    def guest(self, pattern, *args):
        return self.wait(rf'^{self.guest_prefix}{STAMP}{pattern}(?=\n)', *args)

    def viewport(self):
        """The newest attached window, which must have the expected geometry."""
        windows = ATTACHED.findall(self.log)
        if not windows:
            raise RuntimeError('no Android window on the native desktop')
        box = tuple(map(int, windows[-1]))
        if box != (*ORIGIN, *GUEST):
            raise RuntimeError(f'the Android window is at {box}, expected {(*ORIGIN, *GUEST)}')
        return box

    def shot(self, name='screen'):
        try:
            image = super().shot(name)
        finally:
            (self.output / f'{name}.ppm').unlink(missing_ok=True)
        if image.size != OUTER:
            raise RuntimeError(f'QEMU scanout is {image.size}, expected {OUTER}')
        return image

    def save(self, name, image):
        image.save(self.output / f'{name}.png')
        print(f'screenshot: {name}.png', flush=True)

    def settle(self, name, accept, seconds=30):
        """Save the first stable screen whose Android pixels satisfy accept."""
        end = min(self.deadline, time.monotonic() + seconds)
        previous, repeats = None, 0
        while time.monotonic() < end:
            self.update()
            image = self.shot()
            guest = self.scanout(image, GUEST)
            pixels = guest.crop(STEADY).tobytes()
            repeats = repeats + 1 if pixels == previous else 0
            previous = pixels
            if repeats >= 2 and (value := accept(guest)):
                self.save(name, image)
                return guest, value
            time.sleep(.3)
        raise RuntimeError(f'the Android window never settled in the expected "{name}" state')

    def press(self, *keys):
        for key in keys:
            self.key(key, True)
            self.key(key, False)

    def choose(self):
        self.move_to(32, 18)
        self.button(True)
        self.button(False)
        return self.command('android')

    def boot(self, start=0):
        for gate in GATES:
            suffix = PRINTK if gate.startswith('rbt-android: ') else ''
            start = self.guest(re.escape(gate) + suffix, start).end()
        return start

    def expect_vms(self, count):
        self.update()
        for marker in ('[HV] VMM proc pid=', '[HV] guest start, RAM '):
            if (seen := self.log.count(marker)) != count:
                raise RuntimeError(f'expected {count} of "{marker}", saw {seen}')

    def evaluate(self, before, name, left, right, symbols=3):
        """Erase the previous symbols, then add two digits: (blank, expression, result) screens."""
        def typed(now):
            line = text_line(blank, now)
            return line and line[0] == 3 and editing(now)

        # Measured: Backspace after Enter restores the expression minus its last
        # symbol (5+0 shows 5+), not a clear. Send one per previous symbol.
        self.press(*['backspace'] * symbols)
        blank, _ = self.settle(f'{name}-blank', lambda now: not ink(foreground(now, FORMULA))
                               and ink(added(before, now)) < MIN_INK)
        self.press(left)
        self.key('shift', True)
        self.press('equal')
        self.key('shift', False)
        self.press(right)
        expression, _ = self.settle(f'{name}-expression', typed)
        self.press('ret')
        result, _ = self.settle(f'{name}-result', lambda now: one_result(now) and text_line(blank, now))
        return blank, expression, result

    def calculate(self):
        before, _ = self.settle('before', calculator_ready)
        self.press('5')

        # Wait on the glyph alone: the display may be highlighted or a dark preview.
        def one_digit(now):
            line = text_line(before, now)
            return line and line[0] == 1

        five, _ = self.settle('typed-5', one_digit)
        reference = self.evaluate(before, 'reference-5+0', '5', '0', symbols=1)  # Only the typed 5.
        negative = self.evaluate(before, 'negative-5+1', '5', '1')
        actual = self.evaluate(before, 'actual-2+3', '2', '3')

        if len({foreground(typed).tobytes() for _, typed, _ in (reference, negative, actual)}) != 3:
            raise RuntimeError('the three typed expressions do not look different')
        for name, (blank, _, result), expected in (
                ('5+0', reference, True), ('5+1', negative, False), ('2+3', actual, True)):
            if same_digit(text_line(blank, five), text_line(blank, result)) != expected:
                raise RuntimeError(f'the {name} result {"differs from" if expected else "looks like"} a typed 5')
        if actual[2].crop(DISPLAY).tobytes() != reference[2].crop(DISPLAY).tobytes():
            raise RuntimeError('the 2+3 and 5+0 results are not pixel-identical')
        if same_digit(text_line(reference[0], reference[2]), text_line(negative[0], negative[2])):
            raise RuntimeError('the 5+1 result has the same shape as 5+0')
        return ('typed 2+3 Enter; the result display is pixel-identical to 5+0, has the shape of '
                'a typed 5, and differs from 5+1')

    def probe(self, abi, taps):
        self.move_guest(GUEST, GUEST[0] // 2, GUEST[1] // 2)
        shown, _ = self.settle('before', lambda now: now.getcolors(15) is None)
        for challenge, result in taps:
            start = self.update()
            self.button(True)
            self.button(False)
            # The guest reports only what the verified app's current PID logged.
            self.guest(rf'RBT-ANDROID jni package=org\.rbt\.abi abi={abi} '
                       rf'challenge={challenge} result={result}', start, 60)
            # Exclude the status bar: its clock may change without a tap.
            shown, _ = self.settle(
                f'after-{challenge}',
                lambda now, last=shown: ink(changed(last, now).crop(STEADY)) >= MIN_INK)
        ran = ', '.join(f'challenge {challenge} result {result}' for challenge, result in taps)
        return f'{len(taps)} taps ran {abi} JNI code: {ran}'

    def revoke(self, title):
        start = self.choose()
        if '[HV] teardown:' in self.log[:start] or '[LINUX] retired' in self.log[:start]:
            raise RuntimeError('the VM retired before it was revoked')
        # Independent processes log these, so their order is not fixed.
        for pattern in (
                rf'\[HOME\] stopping {re.escape(title)}',
                r'\[HV\] teardown: free pages before=\d+ after=\d+ .*RETIRED',
                r'\[LINUX\] retired',
                r'\[WAYLAND-WIN\] closed',
                rf'\[HOME\] retired {re.escape(title)}'):
            self.host(pattern, start, 60)
        # The same menu entry must not start another VM.
        end = min(self.deadline, time.monotonic() + 3)
        while time.monotonic() < end:
            self.update()
            time.sleep(.1)
        self.expect_vms(1)
        self.save('final', self.shot())

    def preflight(self):
        self.guest_prefix = ''
        self.boot()
        return 'preflight: bare VM reached Android init as PID 1; no RBT-OS, display or app was exercised'

    def desktop(self, app):
        self.guest_prefix = r'\[G\d\] '
        title, package, activity = APPS[app]
        self.host(r'\[HOME\] ready 1024 768')
        self.expect_vms(0)
        start = self.choose()
        self.host(rf'\[HOME\] launch {title}', start, 20)
        self.host(r'\[HV\] wayland bridge published \(port 5000\) Component Linux', start, 30)
        self.host(r'\[HV\] guest start, RAM .* boot 1 free pages=\d+', start, 60)
        at = self.boot(start)
        for pattern in (
                'framework boot_completed=1 unlocked=1',
                'system init=/system/bin/init gralloc=default egl=angle vulkan=pastel '
                f'display={GUEST[0]}x{GUEST[1]}',
                'isolated adbd=(?:absent|stopped) adbd_pid=none console=(?:absent|stopped) debuggable=0'):
            at = self.guest(f'RBT-ANDROID {pattern}', at).end()
        found = self.guest(
            r'RBT-ANDROID resumed package=(\S+) uid=(\d+) pid=(\d+) activity=(\S+)', at)
        uid, pid = int(found[2]), int(found[3])
        if (found[1], found[4]) != (package, activity) or not 10000 <= uid <= 19999 or pid <= 1:
            raise RuntimeError(f'unexpected Android app: {found[0]}')
        self.wait(ATTACHED.pattern, start, 30)
        self.viewport()
        # The window process may log its first frame before Home logs the attachment.
        self.host(r'\[WAYLAND-WIN\] frame seq=\d+', start, 30)
        self.expect_vms(1)
        proof = self.calculate() if app == 'calculator' else self.probe(*JNI[app])
        self.revoke(title)
        return f'desktop: {activity} (uid {uid}) in one Component Linux VM; {proof}; revoked from Home'


def quiet():
    for number in SIGNALS:
        signal.signal(number, signal.SIG_IGN)


def tail(name, size=6000):
    try:
        with open(name, 'rb') as file:
            file.seek(max(0, file.seek(0, os.SEEK_END) - size))
            text = file.read(size).decode('ascii', 'replace').replace('\r', '')
    except OSError as error:
        text = str(error)
    print(f'--- {name} (tail)\n{text}', file=sys.stderr, flush=True)


def parse(args):
    if len(args) < 6:
        raise ValueError('usage: run_waydroid.py MODE APP WORK SECONDS QEMU ARGS...')
    mode, app, work, seconds, *command = args
    qemu = Path(command[0])
    if mode not in ('preflight', 'desktop') or app not in APPS:
        raise ValueError(f'unsupported mode or app: {mode} {app}')
    if mode == 'preflight' and app != 'calculator':
        raise ValueError('preflight does not run an ABI probe')
    if qemu.name not in ('qemu-system-x86_64', 'qemu-system-aarch64') or not qemu.is_absolute():
        raise ValueError(f'not an absolute QEMU system emulator: {qemu}')
    if mode == 'desktop' and qemu.name != 'qemu-system-x86_64':
        raise ValueError('desktop needs qemu-system-x86_64')
    if ('-nic', 'none') not in zip(command, command[1:]) or {'-netdev', '-net'} & set(command):
        raise ValueError('QEMU must run with -nic none and no other network')
    if not Path(work).is_absolute() or not Path(work).is_dir():
        raise ValueError(f'not an absolute directory: {work}')
    if int(seconds) < 10:
        raise ValueError('the deadline must be at least 10 seconds')
    return mode, app, work, int(seconds), command


def main():
    mode, app, work, seconds, command = parse(sys.argv[1:])

    def stop(number, _):
        if number == signal.SIGALRM:
            raise RuntimeError(f'{seconds} s deadline elapsed')
        sys.exit(128 + number)

    # Only note a signal until QEMU has an owner that will reap it.
    pending = []
    for number in SIGNALS:
        signal.signal(number, lambda number, _: pending.append(number))
    signal.alarm(seconds)
    # Polls end first, so that a timeout names what it was waiting for.
    deadline = time.monotonic() + seconds - 2
    os.chdir(work)
    with ExitStack() as stack:
        out = stack.enter_context(open('qemu.out', 'wb'))
        serial = stack.enter_context(open('serial.log', 'w+b'))
        process = subprocess.Popen(command, stdin=subprocess.DEVNULL, stdout=out, stderr=subprocess.STDOUT)
        stack.callback(stop_process, process)
        stack.callback(quiet)
        driver = None
        try:
            for number in SIGNALS:
                signal.signal(number, stop)
            if pending:
                stop(pending[0], None)
            stream = qmp_session(process, stack, deadline)
            driver = Waydroid(process, stream, serial, deadline, Path.cwd())
            evidence = driver.preflight() if mode == 'preflight' else driver.desktop(app)
            driver.update()
        except BaseException as error:
            quiet()
            if driver and mode == 'desktop' and isinstance(error, Exception):
                try:
                    driver.save('failure', driver.shot())
                except Exception as reason:
                    print(f'no failure screenshot: {reason}', file=sys.stderr)
            tail('serial.log')
            tail('qemu.out', 2000)
            raise
    print(evidence, flush=True)


if __name__ == '__main__':
    try:
        main()
    except (OSError, RuntimeError, ValueError) as error:
        sys.exit(f'run_waydroid.py: {error}')

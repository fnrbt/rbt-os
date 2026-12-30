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
# The centers of the keys whose labels are the reference glyphs for reading the
# display, and the reach of a label around its center.
KEYS = {'7': (53, 287), '8': (140, 287), '9': (226, 287),
        '4': (53, 373), '5': (140, 373), '6': (226, 373),
        '1': (53, 459), '2': (140, 459), '3': (226, 459),
        '0': (140, 546), '+': (325, 556)}
KEY_REACH = (22, 21)
# Glyphs are compared at this size. The distance is the share of ink that is not
# within one pixel of the other glyph: the most for a match, and the least by which
# every other key must be farther away.
GLYPH = (24, 32)
MAX_DISTANCE, MIN_GAP = .2, .05
# Each sum: (capture name, left, right). STEPS are the three captures of each.
SUMS = (('reference-5+0', '5', '0'), ('negative-5+1', '5', '1'), ('actual-2+3', '2', '3'))
STEPS = ('blank', 'expression', 'result')
CAPTURES = ('before', 'typed-5', *(f'{name}-{step}' for name, _, _ in SUMS for step in STEPS))
# Outer boxes for the desktop without the window: Home's toolbar at its Apps menu,
# all of the window below the toolbar, and a point of the desktop beside the window.
TOOLBAR = (0, 0, 64, 36)
VACATED = (ORIGIN[0], TOOLBAR[3], ORIGIN[0] + GUEST[0], 44 + GUEST[1])
DESKTOP = (250, 110)
LABEL_INK = 40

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
HOME_READY = rf'\[HOME\] ready {OUTER[0]} {OUTER[1]}'
BRIDGE = r'\[HV\] wayland bridge published \(port 5000\) Component Linux'
GUEST_START = r'\[HV\] guest start, RAM .* boot 1 free pages=\d+'
FRAME = r'\[WAYLAND-WIN\] frame seq=\d+'
# What Android reports after GATES, in this order. RENDERER is SurfaceFlinger's
# claim of its GL driver, and is required only of the calculator.
FRAMEWORK = 'RBT-ANDROID framework boot_completed=1 unlocked=1'
SYSTEM = ('RBT-ANDROID system init=/system/bin/init gralloc=default egl=angle vulkan=pastel '
          f'display={GUEST[0]}x{GUEST[1]}')
RENDERER = r'RBT-ANDROID renderer (GLES: .+)'
ISOLATION = ('RBT-ANDROID isolated adbd=(?:absent|stopped) adbd_pid=none '
             'console=(?:absent|stopped) debuggable=0')
RESUMED = r'RBT-ANDROID resumed package=(\S+) uid=(\d+) pid=(\d+) activity=(\S+)'
# The device name goes on to mention LLVM, but never another driver.
SWIFTSHADER = re.compile(r'GLES: Google Inc\. \(Google\), ANGLE \(Google, Vulkan \d+\.\d+\.\d+ \(SwiftShader Device\b')
NOT_SWIFTSHADER = re.compile(r'virgl|mesa|swrast|softpipe|llvmpipe', re.I)
DENIED = re.compile(
    r'^\[(?:HOME|LINUX)\] .*(?:FAIL|failed|refused|rejected|denied|unavailable|unsupported).*|'
    r'^\[LINUX\] (?:clipboard|document) .*|^\[HV-AGENT\].*|'
    r'^\[HV\] (?:virtio-(?:net|fs)\b|guest (?:reboot|halted)|.*(?:refused|rejected)).*|'
    r'^\[WAYLAND-WIN\] FAIL.*|\bRBT-ANDROID fail stage=.*|\brbt-android: FATAL:.*', re.M)
SIGNALS = (signal.SIGTERM, signal.SIGINT, signal.SIGHUP, signal.SIGALRM)


def gate_pattern(gate):
    return re.escape(gate) + (PRINTK if gate.startswith('rbt-android: ') else '')


def retirement(title):
    """The lines that end the VM of title, by marker. Independent processes log
    these, so their order is not fixed."""
    title = re.escape(title)
    return {'[HOME] stopping ': rf'\[HOME\] stopping {title}',
            '[HV] teardown: free pages': r'\[HV\] teardown: free pages before=\d+ after=\d+ .*RETIRED',
            '[LINUX] retired': r'\[LINUX\] retired',
            '[WAYLAND-WIN] closed': r'\[WAYLAND-WIN\] closed',
            '[HOME] retired ': rf'\[HOME\] retired {title}'}


def require_swiftshader(renderer):
    if not SWIFTSHADER.match(renderer) or NOT_SWIFTSHADER.search(renderer):
        raise RuntimeError(f'the guest does not render with ANGLE on SwiftShader: {renderer}')


def require_app(app, resumed):
    """Require the RESUMED match to be app, and return its UID."""
    _, package, activity = APPS[app]
    uid, pid = int(resumed[2]), int(resumed[3])
    if (resumed[1], resumed[4]) != (package, activity) or not 10000 <= uid <= 19999 or pid <= 1:
        raise RuntimeError(f'unexpected Android app: {resumed[0]}')
    return uid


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


def covered(outer, inner):
    """How much ink of inner is within one pixel of the ink of outer."""
    return ink(ImageChops.darker(outer.filter(ImageFilter.MaxFilter(3)), inner))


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
        return covered(outer, inner) >= .97 * ink(inner)

    fixed = place(a, 0, 0)
    return any(covers(fixed, moved) and covers(moved, fixed)
               for moved in (place(b, dx, dy) for dx, dy in product(range(-2, 3), repeat=2)))


def cleared(before, image):
    """Whether the formula is empty again, as it was before."""
    return not ink(foreground(image, FORMULA)) and ink(added(before, image)) < MIN_INK


def one_digit(before, image):
    """Whether one glyph was typed. The display may be highlighted or a dark preview."""
    line = text_line(before, image)
    return line and line[0] == 1


def expression_shown(blank, image):
    """Whether three glyphs are being edited."""
    line = text_line(blank, image)
    return line and line[0] == 3 and editing(image)


def result_shown(blank, image):
    return one_result(image) and text_line(blank, image)


def normalized(mask):
    """The one glyph in mask, trimmed and scaled to GLYPH."""
    if not (box := mask.getbbox()):
        raise RuntimeError('there is no glyph to read')
    scaled = mask.crop(box).resize(GLYPH, Image.Resampling.BILINEAR)
    return scaled.point([255 if value >= 128 else 0 for value in range(256)])


def keypad_glyphs(image):
    """The labels that Android itself drew on the keys, by character."""
    dx, dy = KEY_REACH
    return {char: normalized(foreground(image, (x - dx, y - dy, x + dx, y + dy)))
            for char, (x, y) in KEYS.items()}


def distance(first, second):
    """The larger share of either glyph's ink that is not near the other's."""
    return 1 - min(covered(first, second) / max(1, ink(second)),
                   covered(second, first) / max(1, ink(first)))


def read_formula(keys, image):
    """Read the bright formula or result by its likeness to the key labels."""
    mask, text = foreground(image, FORMULA), ''
    for left, right in runs(mask.getprojection()[0]):
        glyph = normalized(mask.crop((left, 0, right, mask.height)))
        (best, char), (second, other) = sorted(
            (distance(glyph, key), char) for char, key in keys.items())[:2]
        if best > MAX_DISTANCE or second - best < MIN_GAP:
            raise RuntimeError(f'unreadable glyph {len(text) + 1} after {text!r}: '
                               f'{char!r} at {best:.3f}, {other!r} at {second:.3f}')
        text += char
    return text


def calculator_proof(shown):
    """Judge the guest screens of CAPTURES, by name, and describe what they prove.

    The sums are judged twice: by comparing results with each other and with a typed
    5, and by reading every expression and result with the glyphs of the keypad.
    """
    before, five = shown['before'], shown['typed-5']
    trials = {name: [shown[f'{name}-{step}'] for step in STEPS] for name, _, _ in SUMS}
    states = {'before': calculator_ready(before), 'typed-5': one_digit(before, five)}
    for name, (blank, expression, result) in trials.items():
        states |= {f'{name}-blank': cleared(before, blank),
                   f'{name}-expression': expression_shown(blank, expression),
                   f'{name}-result': result_shown(blank, result)}
    for name, valid in states.items():
        if not valid:
            raise RuntimeError(f'the screen "{name}" is not in that state')

    reference, negative, actual = trials.values()
    if len({foreground(typed).tobytes() for _, typed, _ in trials.values()}) != 3:
        raise RuntimeError('the three typed expressions do not look different')
    for name, (blank, _, result), expected in (
            ('5+0', reference, True), ('5+1', negative, False), ('2+3', actual, True)):
        if same_digit(text_line(blank, five), text_line(blank, result)) != expected:
            raise RuntimeError(f'the {name} result {"differs from" if expected else "looks like"} a typed 5')
    if actual[2].crop(DISPLAY).tobytes() != reference[2].crop(DISPLAY).tobytes():
        raise RuntimeError('the 2+3 and 5+0 results are not pixel-identical')
    if same_digit(text_line(reference[0], reference[2]), text_line(negative[0], negative[2])):
        raise RuntimeError('the 5+1 result has the same shape as 5+0')

    keys = keypad_glyphs(before)

    def require_text(name, expected):
        if (text := read_formula(keys, shown[name])) != expected:
            raise RuntimeError(f'the screen "{name}" reads {text!r}, expected {expected!r}')

    require_text('typed-5', '5')
    sums = []
    for name, left, right in SUMS:
        total = str(int(left) + int(right))
        require_text(f'{name}-expression', f'{left}+{right}')
        require_text(f'{name}-result', total)
        sums.append(f'{left}+{right}={total}')
    return ('2+3 shown and evaluated; the result display is pixel-identical to 5+0, has the shape of '
            f'a typed 5, and differs from 5+1; read with the keypad glyphs: {", ".join(sums)}')


def retired_scanout(image):
    """Require the outer screen to show Home and its desktop where the window was."""
    toolbar = image.crop(TOOLBAR)
    shade = max(toolbar.getcolors(toolbar.width * toolbar.height))[1]
    if ink(changed(Image.new('RGB', toolbar.size, shade), toolbar)) < LABEL_INK:
        raise RuntimeError("Home's toolbar is blank after the retirement")
    desktop = image.getpixel(DESKTOP)
    if max(desktop) <= SAME_SHADE:
        raise RuntimeError('the desktop is black after the retirement')
    for (low, high), level in zip(image.crop(VACATED).getextrema(), desktop):
        if low < level - SAME_SHADE or high > level + SAME_SHADE:
            raise RuntimeError('the window is still on the desktop after the retirement')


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
            start = self.guest(gate_pattern(gate), start).end()
        return start

    def expect_vms(self, count):
        self.update()
        for marker in ('[HV] VMM proc pid=', '[HV] guest start, RAM '):
            if (seen := self.log.count(marker)) != count:
                raise RuntimeError(f'expected {count} of "{marker}", saw {seen}')

    def evaluate(self, before, name, left, right, symbols):
        """Erase the previous symbols, then add two digits: the screens of STEPS."""
        # Measured: Backspace after Enter restores the expression minus its last
        # symbol (5+0 shows 5+), not a clear. Send one per previous symbol.
        self.press(*['backspace'] * symbols)
        blank, _ = self.settle(f'{name}-blank', lambda now: cleared(before, now))
        self.press(left)
        self.key('shift', True)
        self.press('equal')
        self.key('shift', False)
        self.press(right)
        expression, _ = self.settle(f'{name}-expression', lambda now: expression_shown(blank, now))
        self.press('ret')
        result, _ = self.settle(f'{name}-result', lambda now: result_shown(blank, now))
        return blank, expression, result

    def calculate(self):
        before, _ = self.settle('before', calculator_ready)
        self.press('5')
        five, _ = self.settle('typed-5', lambda now: one_digit(before, now))
        screens = [before, five]
        symbols = 1  # Only the typed 5.
        for name, left, right in SUMS:
            screens += self.evaluate(before, name, left, right, symbols)
            symbols = 3
        return calculator_proof(dict(zip(CAPTURES, screens, strict=True)))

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
        """Stop the running app from Home for good, and return the final screen."""
        start = self.choose()
        if '[HV] teardown:' in self.log[:start] or '[LINUX] retired' in self.log[:start]:
            raise RuntimeError('the VM retired before it was revoked')
        for pattern in retirement(title).values():
            self.host(pattern, start, 60)
        # The same menu entry must not start another VM.
        end = min(self.deadline, time.monotonic() + 3)
        while time.monotonic() < end:
            self.update()
            time.sleep(.1)
        self.expect_vms(1)
        final = self.shot()
        self.save('final', final)
        return final

    def preflight(self):
        self.guest_prefix = ''
        self.boot()
        return 'preflight: bare VM reached Android init as PID 1; no RBT-OS, display or app was exercised'

    def desktop(self, app):
        self.guest_prefix = r'\[G\d\] '
        title, _, activity = APPS[app]
        self.host(HOME_READY)
        self.expect_vms(0)
        start = self.choose()
        self.host(rf'\[HOME\] launch {title}', start, 20)
        self.host(BRIDGE, start, 30)
        self.host(GUEST_START, start, 60)
        at = self.boot(start)
        for pattern in (FRAMEWORK, SYSTEM):
            at = self.guest(pattern, at).end()
        if app == 'calculator':
            renderer = self.guest(RENDERER, at)
            require_swiftshader(renderer[1])
            at = renderer.end()
        at = self.guest(ISOLATION, at).end()
        uid = require_app(app, self.guest(RESUMED, at))
        self.wait(ATTACHED.pattern, start, 30)
        self.viewport()
        # The window process may log its first frame before Home logs the attachment.
        self.host(FRAME, start, 30)
        self.expect_vms(1)
        proof = self.calculate() if app == 'calculator' else self.probe(*JNI[app])
        final = self.revoke(title)
        if app == 'calculator':
            retired_scanout(final)
            proof += f'; {renderer[1]}'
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

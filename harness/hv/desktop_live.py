"""Common scanout and live-session checks for the stock and nested desktops."""
from hashlib import sha256
from pathlib import Path
import re
from secrets import token_hex
import sys
import time

from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / 'scripts/storage'))
from qemu_session import qmp

INITIAL = (800, 600)
FULL = (1024, 768)
SHRUNK = (640, 480)
# Each response adds a previously unseen swatch to the live xterm. These are
# ANSI colors 1–5 from desktop_commands.sh, in proof order.
STAGES = (
    ('before', INITIAL, 'ad3981'),
    ('fullscreen', FULL, '25b767'),
    ('restored', INITIAL, 'd7aa38'),
    ('shrunk', SHRUNK, '5c6ae1'),
    ('returned', INITIAL, '9145bf'),
)
BAD = re.compile(r'KERNEL PANIC|\[PANIC\]|\[HV\] (?:stop:|.* failed|.* LEAK)|'
                 r'(?m:^(?:\[G0\] )?.*(?:Kernel panic|WARNING: CPU|Oops:|Call Trace:|\bBUG:|soft lockup|'
                 r'rcu[^: ]*:.*(?:stall|starved)|HV-DESKTOP-(?:[A-Z]+-)*FAIL))|'
                 r'\[CON\] \$ (?:proof|film|finish|again|snap)\b')


class DesktopProbe:
    guest_prefix = ''

    def __init__(self, process, stream, serial, deadline, output):
        self.process, self.stream, self.serial = process, stream, serial
        self.deadline, self.output = deadline, output
        self.log = ''

    def update(self):
        data = self.serial.read().decode('ascii', 'replace').replace('\r', '')
        if data:
            start = self.log.rfind('\n') + 1
            self.log += data
            if error := BAD.search(self.log, start):
                raise RuntimeError(error[0])
        if self.process.poll() is not None:
            raise RuntimeError('QEMU exited before the desktop exercise finished')
        return len(self.log)

    def wait(self, pattern, start=0, seconds=None):
        end = self.deadline if seconds is None else min(time.monotonic() + seconds, self.deadline)
        regex = re.compile(pattern, re.M)
        while time.monotonic() < end:
            self.update()
            if found := regex.search(self.log, start):
                print(found[0], flush=True)
                return found
            time.sleep(.1)
        raise RuntimeError(f'timed out waiting for {pattern}')

    def guest(self, pattern, *args):
        return self.wait(rf'^{self.guest_prefix}{pattern}$', *args)

    def send(self, *events):
        qmp(self.stream, 'input-send-event', events=list(events))

    def key(self, key, down):
        self.send({'type': 'key', 'data': {'key': {'type': 'qcode', 'data': key}, 'down': down}})
        time.sleep(.08)

    def command(self, text):
        start = self.update()
        for char in (*text, '\n'):
            if char == '$':
                self.key('shift', True)
            key = {' ': 'spc', '$': '4', '\n': 'ret'}.get(char, char)
            self.key(key, True)
            self.key(key, False)
            if char == '$':
                self.key('shift', False)
        return start

    def shot(self, name):
        path = self.output / (name + '.ppm')
        qmp(self.stream, 'screendump', filename=str(path))
        with Image.open(path) as image:
            return image.convert('RGB')

    def scanout(self, image, size):
        if image.size != size:
            raise RuntimeError(f'QEMU scanout is {image.size}, expected {size}')
        return image

    def reference(self, start):
        digest = self.guest(r'HV-DESKTOP-SHA256 ([a-f0-9]{64})', start, 30)
        left = self.guest(r'HV-DESKTOP-LEFT-SHA256 ([a-f0-9]{64})', digest.end(), 30)
        return digest[1], left[1]

    def compare(self, name, size, reference, color=None):
        end = min(self.deadline, time.monotonic() + 8)
        actual = None
        while time.monotonic() < end:
            self.update()
            image = self.shot(name)
            guest = self.scanout(image, size)
            rgb = guest.tobytes()
            full = sha256(rgb).hexdigest()
            if full == reference[0]:
                left = guest.crop((0, 0, 320, size[1])).tobytes()
                actual = (full, sha256(left).hexdigest())
                if actual != reference:
                    break
                if guest.getcolors(2) is not None:
                    raise RuntimeError(f'{name}: guest scanout is blank or monochrome')
                # Require a solid region, not a handful of matching pixels.
                if color is not None and rgb.count(bytes.fromhex(color) * 96) < 8:
                    raise RuntimeError(f'{name}: new xterm swatch is missing from the scanout')
                print(f'PASS: {name}: X and QEMU scanout agree at {size[0]}x{size[1]}', flush=True)
                return image
            actual = (full, None)
            time.sleep(.15)
        raise RuntimeError(f'{name}: scanout RGB hashes {actual} differ from X {reference}')

    def pointer_probe(self, size):
        w, h = size
        for x, y in ((w // 4, h // 4), (3 * w // 4, 3 * h // 4)):
            start = self.update()
            self.move_guest(size, x, y)
            # Allow pixel quantization at the QEMU/virtio/X boundaries, but
            # not coordinates from the previous mode or viewport origin.
            xs = '|'.join(map(str, range(x - 2, x + 3)))
            ys = '|'.join(map(str, range(y - 2, y + 3)))
            self.guest(rf'HV-DESKTOP-POINTER (?:{xs}) (?:{ys})', start, 15)

    def live_resize(self):
        start = self.command('term')
        self.guest('HV-DESKTOP-TERM', start, 30)
        token = token_hex(4)
        # The token is a positional parameter of this interactive shell,
        # not a file or an exported value a replacement xterm can inherit.
        self.command(f'set {token}')
        previous, shell = INITIAL, None
        for index, (name, size, color) in enumerate(STAGES, 1):
            if size != previous:
                request = self.update()
                self.resize(previous, size)
                self.guest(rf'HV-DESKTOP-SIZE {size[0]} {size[1]}', request, 30)
            self.pointer_probe(size)
            request = self.command(f'proof $1 {index}')
            caller = self.guest(rf'HV-DESKTOP-LIVE ([1-9]\d*) {token} {index}', request, 30)
            if shell is not None and caller[1] != shell:
                raise RuntimeError(f'{name}: xterm shell changed from {shell} to {caller[1]}')
            shell = caller[1]
            self.compare(f'resize-{name}', size, self.reference(caller.end()), color)
            previous = size
        self.check_modes(start)
        print(f'PASS: live resize kept xterm shell {shell}, with keyboard, pointer and new pixels in each mode',
              flush=True)
        return start

    def check_modes(self, start):
        self.update()
        records = self.log[start:]
        sizes = re.findall(rf'^{self.guest_prefix}HV-DESKTOP-SIZE (\d+) (\d+)$', records, re.M)
        expected = [size for _, size, _ in STAGES[1:]]
        if [tuple(map(int, size)) for size in sizes] != expected:
            raise RuntimeError(f'unexpected or repeated X screen size changes: {sizes}')
        terminals = re.findall(rf'^{self.guest_prefix}HV-DESKTOP-(READY|TERM)$', records, re.M)
        if terminals != ['TERM']:
            raise RuntimeError(f'desktop session restarted: {terminals}')
        replies = re.findall(rf'^{self.guest_prefix}HV-DESKTOP-LIVE \d+ [a-f0-9]+ (\d+)$', records, re.M)
        if replies != [str(i) for i in range(1, len(STAGES) + 1)]:
            raise RuntimeError(f'desktop replies were repeated or out of order: {replies}')

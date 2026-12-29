#!/usr/bin/env python3
"""Check the unmodified SDK Textures.exe (Tutorial 05) on the real scanout.

CRYSIS_DRIVER=$PWD/scripts/d3d9_textures.py TEXTURES_BMP=/abs/banana.bmp GL=0 \\
    WORKDIR=/fresh/dir OS_EFI=... ENGINE_PAGES=... \\
    WIN_GPU_WORKER=/abs/gpu-worker.elf bash scripts/crysis_vm.sh

GL=0 captures with QMP screendump; set GL=1 instead to capture the EGL scanout. The
guest must log the matching GPU backend, as for d3d9_pipeline.py.
ENGINE_PAGES must launch textures.exe, built by scripts/d3d_apps/textures.sh, on
split desktop 10 with banana.bmp in its working directory. The cylinder turns with
the guest's clock, so its angle is fitted to a sparse grid of client pixels, then
judged on other pixels. The two scanouts are saved in WORKDIR as textures-1.png and
textures-2.png before they are judged, so they also exist after a mismatch.
This free-running check is functional only. It does not show pixel parity.

For exact parity also set D3D_REFERENCE=/abs/dir. It holds stock WineD3D's 292x272
frames at 0 ms (0.bgra) and 1000 ms (1.bgra), in the format of d3d9_parity.py, which
must differ. ENGINE_PAGES must then launch a keyed textures.exe that presents each
pose exactly once, on the same surface, and advances on Space: first to the second
pose, then to exit with 0. Every client pixel must equal its reference before Space
is sent. The files saved are those of d3d9_pipeline.py, named textures-N.

D3D_FIXTURE=tut05-reference selects the keyed build with GUEST_FIXED_CLIENT=1 instead.
It presents only the 1000 ms pose, once, at 320x200, then exits with 0 on Space.
D3D_REFERENCE is then required and must hold that frame as 0.bgra and nothing else.
The check is as exact as for two poses, and is saved as textures-1. Any other
D3D_FIXTURE is an error, as is combining this one with TEXTURES_MISSING=1.

TEXTURES_MISSING=1 expects ENGINE_PAGES without banana.bmp, and ignores TEXTURES_BMP
and D3D_REFERENCE. It needs no GPU backend, as nothing is presented.
The app must report the missing file in a message box, read from the scanout with
the tesseract command and saved as textures-missing.png, and exit with 0 on Enter.
"""
import hashlib
import heapq
import io
import math
import os
from pathlib import Path
import re
import shutil
import signal
import subprocess
import sys
import time

from PIL import Image, ImageChops

sys.path.insert(0, str(Path(__file__).resolve().parent))
sys.path.append(str(Path(__file__).resolve().parent / 'd3d_apps'))
from d3d9_pipeline import DESKTOP, FAILED, PRESENT, GpuDrive, Pipeline, load_references, solid
from engine_screen import LAST, SCREEN, run_session
from textures_oracle import CLEAR, TEX, TOL, build_triangles, diff, load_bmp, shade


BMP_SHA256 = '3c0d97dbf3e31197f189be05a49ea800cb93c5c9827da10800a5f7c0324c11ae'  # As in textures.sh.
MESSAGE = 'Could not find banana.bmp'
FIXED_CLIENT = 'tut05-reference'  # The D3D_FIXTURE value for GUEST_FIXED_CLIENT=1.
EXE = rb'(?:.*\\)?(?i:textures\.exe) '
ADMITTED = re.compile(DESKTOP + rb'admitted ' + EXE + rb'root ([1-9][0-9]*)')
EXITED = re.compile(DESKTOP + EXE + rb'exited status ([0-9A-Fa-f]{8})')

# Pose search: a full turn in coarse steps, each refinement dividing the step by 4.
COARSE, REFINEMENTS, BEAM = 96, 6, 8
TURN = COARSE * 4**REFINEMENTS  # Search units per turn, about 16 microradians each.
FIT_STEP, HELD_STEP = 7, 3  # Pixel spacing of the fitted and the held-out grids.
REACH = .65  # The cylinder never extends past 0.61 of the way from center to edge.

# Direct3D 9 samples at integer pixel centers. Vertex snapping can move an edge or
# a point-sampled texel boundary slightly, so also predict this far to each side.
SNAP = 1 / 16
NEARBY = ((0, 0), (-SNAP, -SNAP), (SNAP, -SNAP), (-SNAP, SNAP), (SNAP, SNAP))
CONTRAST = 16  # Channel levels that tell two renderings of a sample apart.
MIN_SAMPLES, MIN_MATCH = 100, .98  # For each class of held-out samples.
MIN_CHANGED = .25  # Pixels changed between scanouts, relative to the cylinder's.
MIN_TURN = .01  # Radians between the poses: far above the search resolution.


def fit(bmp, pixels, size, tick):
    """Return the angle that best explains a sparse grid, its mean error and the grid."""
    width, height = size
    grid = [(x, y)
            for y in range(int(height * (1 - REACH) / 2), int(height * (1 + REACH) / 2), FIT_STEP)
            for x in range(int(width * (1 - REACH) / 2), int(width * (1 + REACH) / 2), FIT_STEP)]

    def cost(turn):
        tick()
        tris = build_triangles(2 * math.pi * turn / TURN, width, height)
        total = 0
        for x, y in grid:
            got, want = pixels[x, y], shade(tris, bmp, x, y)
            if (got == CLEAR) != (want is None):
                total += 255
            elif want is not None:
                total += min(diff(got, want), 64)  # Let the silhouette lead far from the pose.
        return total

    step = 4**REFINEMENTS
    turns = range(0, TURN, step)
    while True:
        beam = heapq.nsmallest(BEAM, turns, key=cost)
        if step == 1:
            return 2 * math.pi * beam[0] / TURN, cost(beam[0]) / len(grid), set(grid)
        step //= 4
        turns = sorted({(turn + k * step) % TURN for turn in beam for k in range(-2, 3)})


def judge(bmp, pixels, size, angle, fitted, tick):
    """Check held-out pixels over the whole client; return a summary or raise."""
    width, height = size
    tris = build_triangles(angle, width, height)
    # The same cylinder untextured, and textured with only the bitmap's mean color.
    texels = bmp[54:54 + TEX * TEX * 3]
    white = bytes([255]) * len(bmp)
    mean = bytes(54) + bytes(round(sum(texels[k::3]) / TEX**2) for k in range(3)) * TEX**2

    held = outline = exact = half = 0
    scores = {'cylinder': [0, 0], 'texture detail': [0, 0], 'modulated': [0, 0]}
    first = None  # The first wrong sample, for diagnosis.
    for y in range(1, height, HELD_STEP):
        tick()
        for x in range(1, width, HELD_STEP):
            if (x, y) in fitted:
                continue
            held += 1
            got = pixels[x, y]
            nearby = [shade(tris, bmp, x + dx, y + dy) for dx, dy in NEARBY]
            drawn = [rgb for rgb in nearby if rgb is not None]
            want = nearby[0]
            if (len(drawn) == len(nearby)) if got == CLEAR else not drawn:
                outline += 1
                first = first or f'{x},{y} is {got}, expected {want or CLEAR}'
                continue
            if got == CLEAR or want is None:
                continue  # An edge within SNAP, or plain clear.

            good = all(min(near) - TOL <= g <= max(near) + TOL for g, near in zip(got, zip(*drawn)))
            if not good:
                first = first or f'{x},{y} is {got}, expected {want}'
            exact += diff(got, want) <= TOL
            shifted = shade(tris, bmp, x + .5, y + .5)
            half += shifted is not None and diff(got, shifted) <= TOL

            gray, flat = shade(tris, white, x, y), shade(tris, mean, x, y)
            unmodulated = [c * 255 / gray[0] for c in want]
            kinds = {'cylinder': True,
                     'texture detail': min(diff(want, gray), diff(want, flat)) > CONTRAST,
                     'modulated': diff(want, unmodulated) > CONTRAST}
            for kind, applies in kinds.items():
                if applies:
                    scores[kind][0] += good
                    scores[kind][1] += 1

    summary = (f'{held} held-out samples, {outline} silhouette errors; '
               + ', '.join(f'{kind} {good}/{total}' for kind, (good, total) in scores.items())
               + f'; exact at integer centers {exact}, at half-pixel centers {half}')
    if (outline or exact <= half
            or any(total < MIN_SAMPLES or good < MIN_MATCH * total for good, total in scores.values())):
        raise RuntimeError(f'client does not show the textured cylinder at {angle:.5f} rad: '
                           f'{summary}; first mismatch: {first}')
    return summary


def coverage(client):
    """Count the pixels that are not clear."""
    width, height = client.size
    colors = {rgb: count for count, rgb in client.getcolors(width * height)}
    return width * height - colors.get(CLEAR, 0)


def changed(before, after):
    r, g, b = ImageChops.difference(before, after).split()
    worst = ImageChops.lighter(ImageChops.lighter(r, g), b)
    return sum(worst.histogram()[2 * TOL + 1:])


class KeyedTextures(Pipeline):
    NAME, SIZES, CLEAR = 'textures', ((292, 272),) * 2, CLEAR
    ADMITTED, EXITED = ADMITTED, EXITED
    SAME_SURFACE = True


class FixedClientTextures(KeyedTextures):
    """The GUEST_FIXED_CLIENT=1 build: one present, of the 1000 ms pose."""
    SIZES = ((320, 200),)


class Textures(GpuDrive):
    def __init__(self, bmp, *session):
        super().__init__(*session)
        self.bmp = bmp  # None when the guest lacks it too.
        self.parsed = 0
        self.root = None
        self.size = None
        self.presents = 0
        self.dismissed = False
        self.exited = False
        self.mismatch = None

    def update(self):
        super().update()
        end = self.log.rfind(b'\n') + 1
        lines = self.log[self.parsed:end].split(b'\n')
        self.parsed = end
        for line in lines:
            text = line.decode('ascii', 'replace')
            if FAILED.fullmatch(line):
                raise RuntimeError(f'guest failure: {text}')
            self.gpu_line(line, text)
            if match := ADMITTED.fullmatch(line):
                if self.root is not None:
                    raise RuntimeError(f'textures.exe admitted twice: {text}')
                self.root = int(match[1])
            elif match := EXITED.fullmatch(line):
                if int(match[1], 16) or not self.dismissed:
                    raise RuntimeError(f'textures.exe failed or exited early: {text}')
                self.exited = True
            elif b'[NT-GPU] presented' in line:
                self.present(line, text)

    def present(self, line, text):
        match = PRESENT.fullmatch(line)
        if match is None:
            raise RuntimeError(f'malformed present: {text}')
        if self.bmp is None:
            raise RuntimeError(f'present without banana.bmp: {text}')
        root, _, *size = map(int, match.groups())
        if root != self.root or self.size not in (None, tuple(size)):
            raise RuntimeError(f'expected root {self.root}, size {self.size or "any"}: {text}')
        self.size = tuple(size)
        self.presents += 1

    def tick(self):
        if time.monotonic() >= self.deadline:
            raise RuntimeError('session deadline passed while checking a scanout')

    def seek(self, label, check, seconds):
        """Capture scanouts until check(image) returns a result."""
        self.mismatch = None

        def observe():
            self.capture()
            with Image.open(LAST) as image:
                if image.mode != 'RGB' or image.size != SCREEN:
                    self.mismatch = f'scanout is {image.mode} {image.size}'
                    return None
                return check(image)

        try:
            return self.until(label, observe, seconds, interval=.10)
        except RuntimeError as exc:
            raise RuntimeError(f'{exc}; {self.mismatch}') from exc

    def locate(self, image):
        """Find the client by its top row, which is all clear, and check its bounds."""
        width, height = self.size
        data, row = image.tobytes(), bytes(CLEAR) * width
        offset = data.find(row)
        while offset >= 0 and offset % 3:
            offset = data.find(row, offset + 1)
        y, x = divmod(offset // 3, SCREEN[0])
        right, bottom = x + width, y + height
        if offset < 0 or right > SCREEN[0] or bottom > SCREEN[1]:
            self.mismatch = f'no {width}x{height} client found by its clear row'
            return None
        for u, v in ((x, y), (right - 5, y), (x, bottom - 5), (right - 5, bottom - 5)):
            if not solid(image, (u, v, u + 5, v + 5), CLEAR):
                self.mismatch = f'client at {x},{y}: corner at {u},{v} is not clear'
                return None
        for u, v in ((x - 1, y), (x, y - 1), (right, y), (x, bottom)):
            if 0 <= u < SCREEN[0] and 0 <= v < SCREEN[1] and image.getpixel((u, v)) == CLEAR:
                self.mismatch = f'clear extends past the {width}x{height} client at {x},{y}, to {u},{v}'
                return None
        return x, y, right, bottom

    def frame(self, name, previous=None):
        """Save and judge one scanout; previous is an earlier result to differ from."""
        def check(image):
            box = self.locate(image)
            if box is None:
                return None
            client = image.crop(box)
            if previous is not None:
                old_box, old, _ = previous
                if box != old_box:
                    self.mismatch = f'client moved from {old_box} to {box}'
                    return None
                count, needed = changed(old, client), MIN_CHANGED * min(coverage(old), coverage(client))
                if count < needed:
                    self.mismatch = f'only {count} client pixels changed, need {needed:.0f}'
                    return None
            image.save(f'{name}.png')
            return box, client

        box, client = self.seek(f'{name} client', check, 30)
        # The client is in place, so a wrong image now is a failure, not a retry.
        drawn = coverage(client)
        if not drawn:
            raise RuntimeError(f'{name}: the client at {box} is only clear')
        pixels = client.load()
        angle, error, fitted = fit(self.bmp, pixels, self.size, self.tick)
        try:
            summary = judge(self.bmp, pixels, self.size, angle, fitted, self.tick)
        except RuntimeError as exc:
            raise RuntimeError(f'{name}: {exc}; mean fit error {error:.2f}') from exc
        print(f'{name}: client {box}, angle {angle:.5f} rad, mean fit error {error:.2f} over {len(fitted)} '
              f'samples, coverage {drawn} pixels ({drawn / math.prod(self.size):.1%}); {summary}', flush=True)
        return box, client, angle

    def rotating(self):
        self.until('a textures.exe present', lambda: self.presents, math.inf)
        first = self.frame('textures-1')
        self.update()  # Count what was presented before now.
        before = self.presents
        self.until('another present', lambda: self.presents > before, 30)
        second = self.frame('textures-2', first)
        turn = abs(math.remainder(second[2] - first[2], 2 * math.pi))
        if turn < MIN_TURN:
            raise RuntimeError(f'the cylinder turned only {turn:.5f} rad between scanouts')
        self.check_backend()  # An exit by now is also a failure.
        print(f'Textures: {self.presents} presents by root {self.root} at {self.size}; '
              f'poses {turn:.5f} rad apart, {changed(first[1], second[1])} pixels changed', flush=True)

    def missing(self):
        last = None

        def check(image):
            nonlocal last
            if image.tobytes() == last:
                return None  # Already read.
            last = image.tobytes()
            large = image.convert('L').resize([3 * n for n in SCREEN], Image.Resampling.LANCZOS)
            png = io.BytesIO()
            large.save(png, 'PNG')
            ocr = subprocess.run(['tesseract', 'stdin', 'stdout', '--psm', '11'], input=png.getvalue(),
                                 capture_output=True, timeout=max(1, min(60, self.deadline - time.monotonic())))
            if ocr.returncode:
                raise RuntimeError(f'tesseract failed: {ocr.stderr.decode("utf-8", "replace").strip()}')
            text = ' '.join(ocr.stdout.decode('utf-8', 'replace').split())
            if MESSAGE.casefold() not in text.casefold():
                self.mismatch = f'scanout reads {text!r}'
                return None
            image.save('textures-missing.png')
            return True

        self.until('textures.exe admission', lambda: self.root is not None, math.inf)
        self.seek(f'message box {MESSAGE!r}', check, 90)
        self.update()  # An exit or present by now is a failure.
        self.dismissed = True  # Set it first: key() reads the log, which may show the exit.
        self.key('ret')
        print(f'Textures: read {MESSAGE!r} from the scanout; sent Enter', flush=True)
        self.until('textures.exe exit', lambda: self.exited, 30)

    def run(self):
        self.until('PS/2 mouse ready', lambda: b'[PS2] mouse ready' in self.log, 45)
        # Keep the cursor off the client, wherever the compositor places it.
        self.move((SCREEN[0] - 1, SCREEN[1] - 1))
        if self.bmp is None:
            self.missing()
        else:
            self.rotating()


def source_bitmap():
    path = os.environ.get('TEXTURES_BMP', '')
    if not os.path.isabs(path):
        raise ValueError(f'TEXTURES_BMP must be the absolute path of banana.bmp: {path!r}')
    bmp = load_bmp(path)
    if (digest := hashlib.sha256(bmp).hexdigest()) != BMP_SHA256:
        raise ValueError(f'{path} has SHA-256 {digest}, expected {BMP_SHA256}')
    return bmp


def pose_references():
    references = load_references(KeyedTextures.SIZES)
    if references[0].sha256 == references[1].sha256:
        raise ValueError(f'{references[0].path} and {references[1].path} show the same pose')
    return references


def fixed_client_reference():
    references = load_references(FixedClientTextures.SIZES)
    directory = Path(os.environ['D3D_REFERENCE'])
    # More frames would mean that this is the reference of another build.
    if extra := sorted(set(os.listdir(directory)) - {'0.bgra'}):
        raise ValueError(f'{directory} must hold only 0.bgra, but also has {", ".join(extra)}')
    return references


def fixed_client_selected(absent):
    """Return whether D3D_FIXTURE selects the fixed client; raise if it is unknown or conflicts."""
    name = os.environ.get('D3D_FIXTURE')
    if name is None:
        return False
    if name != FIXED_CLIENT:
        raise ValueError(f'unknown D3D_FIXTURE {name!r}; expected {FIXED_CLIENT} or unset')
    if absent:
        raise ValueError(f'D3D_FIXTURE={FIXED_CLIENT} conflicts with TEXTURES_MISSING=1')
    return True


if __name__ == '__main__':
    signal.signal(signal.SIGTERM, lambda signo, _: sys.exit(128 + signo))
    try:
        absent = os.environ.get('TEXTURES_MISSING', '0') == '1'
        fixed_client = fixed_client_selected(absent)
        if absent and shutil.which('tesseract') is None:
            raise RuntimeError('TEXTURES_MISSING=1 needs the tesseract command')
        source = None if absent else source_bitmap()
        # Even an empty D3D_REFERENCE asks for parity, so it fails instead of being ignored.
        if fixed_client:
            references = fixed_client_reference()
            run_session(lambda *session: FixedClientTextures(references, *session))
            result = 'fixed 320x200 client at 1000 ms equals its reference and it exited with 0'
        elif not absent and 'D3D_REFERENCE' in os.environ:
            references = pose_references()
            run_session(lambda *session: KeyedTextures(references, *session))
            result = 'poses at 0 and 1000 ms equal their references and it exited with 0'
        else:
            run_session(lambda *session: Textures(source, *session))
            result = ('reported the missing banana.bmp and exited with 0' if absent
                      else 'showed the textured cylinder in two poses; functional only, not pixel parity')
        print(f'PASS: textures.exe {result} ({Path.cwd()})')
    except (OSError, RuntimeError, subprocess.TimeoutExpired, ValueError) as exc:
        sys.exit(f'Textures: {exc} (see serial.log, qemu.out and any last.ppm/PNGs in {sys.argv[1]})')

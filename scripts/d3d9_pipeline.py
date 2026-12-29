#!/usr/bin/env python3
"""Check every frame of a user/win/d3d9/tests fixture on the real scanout.

CRYSIS_DRIVER=$PWD/scripts/d3d9_pipeline.py D3D_REFERENCE=/abs/dir GL=0 \\
    [D3D_FIXTURE=pipeline] WORKDIR=/fresh/dir OS_EFI=... ENGINE_PAGES=... \\
    WIN_GPU_WORKER=/abs/gpu-worker.elf bash scripts/crysis_vm.sh

D3D_FIXTURE names the program under test; any other value is an error:
    pipeline (default)  2 frames, 320x200 then 256x144 on a new surface
    multipass           2 frames, 320x200
    hdr                 2 frames, 320x200
    mrt                 2 frames, 320x200
    coverage            1 frame,  320x200
    texel-centres       8 frames, 320x200
    fixed-transform     1 frame,  320x200
All but pipeline must keep the same surface, and must also have logged every GPU
marker below before each Space rather than only by the end of the run.

D3D_REFERENCE holds stock WineD3D's frames of that fixture, 0.bgra, 1.bgra and so on,
in the format of d3d9_parity.py. Every client pixel must equal its reference in RGB.
multipass renders to A8R8G8B8, so only its references may have a fourth byte other
than 255. It is not compared, as a scanout has no alpha.
GL=0 captures with QMP screendump; set GL=1 instead to capture the EGL scanout.
The guest must log [WIN-GPU] backend=software for GL=0. For GL=1 it must log
backend=virgl, [GPU-V] VIRGL accepted and [GPU-IMAGE] composed.
With GL=1 on Linux, D3D_DRM_NODE=/dev/dri/renderD128 also requires QEMU's own DRM
fdinfo for that i915 node to show render engine time once a frame has matched. The
drm-* fields go to WORKDIR/gpu-drm.log, after a mismatch too. GL=0 ignores it.
ENGINE_PAGES must launch FIXTURE.exe, built with D3D9_PIPELINE_KEY_ADVANCE=1, on
split desktop 10. Space is sent only after a frame's present was logged and its
pixels matched. After the last Space the program must exit with 0.
For frame N, from 1, WORKDIR receives the full scanout as FIXTURE-N.png, or
FIXTURE-N-mismatch.png if it never matched, and the last comparison as
FIXTURE-N-client.png, FIXTURE-N-diff.png and FIXTURE-N.json.
After a failure last.ppm holds the last scanout captured, if any.
"""
import math
import os
from pathlib import Path
import re
import signal
import subprocess
import sys
import time

from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parent))
from d3d9_check import egl_scanout
from d3d9_parity import compare, load_reference
from engine_screen import Drive, LAST, SCREEN, qmp, run_session


SIZES = ((320, 200), (256, 144))
CLEAR = (0x10, 0x20, 0x30)
KEY_WAIT = 30  # Seconds the guest waits for Space: KeyTimeoutMs in pipeline.c.
# Give up on a frame while the guest still shows it, so the evidence is of that frame.
MATCH_WAIT = 20
MARKER_WAIT = 5  # Seconds for the log to catch up with a matched frame.

DESKTOP = rb'\[COMP-LOG\] 10: Desktop: '


def lifecycle(name):
    """Return the patterns of the lines that report NAME.exe's admission and exit."""
    exe = rb'(?:.*\\)?(?i:' + re.escape(name.encode()) + rb'\.exe) '
    return (re.compile(DESKTOP + rb'admitted ' + exe + rb'root ([1-9][0-9]*)'),
            re.compile(DESKTOP + exe + rb'exited status ([0-9A-Fa-f]{8})'))


FAILED = re.compile(DESKTOP + rb'(?:.* failed: |GPU unavailable for ).*')
# The guest prints surface IDs as signed int32.
PRESENT = re.compile(rb'\[NT-GPU\] presented root=([0-9]+) surface=(-?[1-9][0-9]*) w=([0-9]+) h=([0-9]+)')
VIEWPORT = re.compile(rb'\[GFX\] guest viewport (-?[0-9]+) (-?[0-9]+) ([0-9]+) ([0-9]+)')


def load_references(sizes, alpha=False):
    directory = Path(os.environ.get('D3D_REFERENCE', ''))
    if not directory.is_absolute():
        raise ValueError('set D3D_REFERENCE to the absolute path of the WineD3D reference directory')
    return tuple(load_reference(directory / f'{index}.bgra', size, alpha) for index, size in enumerate(sizes))


def solid(image, box, rgb):
    """Return whether every pixel in box is exactly rgb."""
    return image.crop(box).getextrema() == tuple((c, c) for c in rgb)


class GpuDrive(Drive):
    """Capture the scanout, compare it exactly, and check which GPU backend rendered."""

    def __init__(self, *session):
        super().__init__(*session)
        self.gl = os.environ.get('GL', '0') == '1'
        self.drm_node = os.environ.get('D3D_DRM_NODE') if self.gl else None
        if self.drm_node and not re.fullmatch(r'/dev/dri/renderD[0-9]+', self.drm_node):
            raise ValueError(f'D3D_DRM_NODE must be /dev/dri/renderDN: {self.drm_node}')
        self.markers = set()
        self.viewport = None
        self.origin = None

    def gpu_line(self, line, text):
        if b'[WIN-GPU] channel: worker fault' in line or b'[WIN-GPU] render failed' in line:
            raise RuntimeError(f'guest failure: {text}')
        if b'[WIN-GPU] backend=' in line:
            expected = b'[WIN-GPU] backend=' + (b'virgl' if self.gl else b'software')
            if line != expected:
                raise RuntimeError(f'GL={int(self.gl)} needs {expected.decode()}: {text}')
            self.markers.add('[WIN-GPU] backend')
        elif match := VIEWPORT.fullmatch(line):
            self.viewport = tuple(map(int, match.groups()))
        else:
            for marker in ('[GPU-V] VIRGL accepted', '[GPU-IMAGE] composed'):
                if marker.encode() in line:
                    self.markers.add(marker)

    def missing_markers(self):
        needed = ['[WIN-GPU] backend']
        if self.gl:
            needed += ['[GPU-V] VIRGL accepted', '[GPU-IMAGE] composed']
        return [marker for marker in needed if marker not in self.markers]

    def check_backend(self):
        """Call at the end of a run that presented."""
        self.update()
        if missing := self.missing_markers():
            raise RuntimeError(f'GL={int(self.gl)} run never logged {", ".join(missing)}')

    def capture(self):
        if self.gl:
            egl_scanout(LAST)
        else:
            qmp(self.stream, 'screendump', filename=str(LAST))

    def drm_fault(self, name):
        """Log QEMU's DRM fdinfo for drm_node; return why it proves no rendering, or None."""
        if self.proc.poll() is not None:  # Once reaped, its PID may be another process's.
            return 'QEMU exited before its DRM fdinfo was read'
        proc = Path(f'/proc/{self.proc.pid}')
        busy = False
        try:
            with open('gpu-drm.log', 'a') as out:
                print(f'[{name}] pid={self.proc.pid} node={self.drm_node}', file=out)
                for fd in os.listdir(proc / 'fd'):
                    try:
                        if os.readlink(proc / 'fd' / fd) != self.drm_node:
                            continue
                        info = (proc / 'fdinfo' / fd).read_text()
                    except FileNotFoundError:
                        continue  # Closed since it was listed.
                    fields = dict(re.findall(r'^(drm-[^:\s]+):[ \t]*(.*)$', info, re.M))
                    print(f'fd={fd}', *(f'{key}: {value}' for key, value in fields.items()), sep='\n', file=out)
                    if (fields.get('drm-driver') == 'i915' and
                            re.fullmatch(r'0*[1-9][0-9]* ns', fields.get('drm-engine-render', ''))):
                        busy = True
        except OSError as exc:
            return f'cannot record DRM fdinfo: {exc}'
        return None if busy else f'QEMU shows no i915 render engine time on {self.drm_node} (see gpu-drm.log)'

    def exact(self, name, reference, locate):
        """Wait for the client to equal the reference; save only the last comparison.

        Return None, or what was wrong after MATCH_WAIT. Guest failures still raise,
        as does a match without the DRM evidence that D3D_DRM_NODE requires.
        """
        image = parity = drm_fault = None
        status = 'no scanout captured'
        end = time.monotonic() + MATCH_WAIT

        def observe():
            nonlocal image, parity, status
            self.capture()
            with Image.open(LAST) as capture:
                image, parity = capture.copy(), None
            if image.mode != 'RGB' or image.size != SCREEN:
                status = f'scanout is {image.mode} {image.size}'
            elif (origin := locate(image)) is None:
                status = 'no {}x{} client found'.format(*reference.image.size)
            else:
                parity = compare(image, origin, reference)
                status = f'client at {origin}: {parity}'
                if parity.equal:
                    self.origin = origin
                    return True
            return time.monotonic() >= end

        try:
            self.until(f'{name} pixels', observe, math.inf, interval=.10)
        except RuntimeError as exc:
            raise RuntimeError(f'{exc}; {status}') from exc
        finally:
            matched = parity is not None and parity.equal
            if image is not None:
                image.save(f'{name}.png' if matched else f'{name}-mismatch.png')
            if parity is not None:
                parity.save(name)
                if self.drm_node:
                    drm_fault = self.drm_fault(name)
        if matched and drm_fault:
            raise RuntimeError(f'{name}: {drm_fault}')
        return None if matched else f'{name}: {status}'


class Pipeline(GpuDrive):
    """One present per frame, each acknowledged with Space once its pixels matched."""

    NAME, SIZES, CLEAR = 'pipeline', SIZES, CLEAR
    ADMITTED, EXITED = lifecycle(NAME)
    SAME_SURFACE = False  # Resizing the window keeps its origin but allocates a new surface.
    REFERENCE_ALPHA = False  # Whether the references hold rendered alpha.
    MARKERS_BEFORE_KEY = False  # Whether each Space also waits for the GPU backend's markers.

    def __init__(self, references, *session):
        super().__init__(*session)
        self.references = references
        self.parsed = 0
        self.root = None
        self.surface = None
        self.presents = 0
        self.keys = 0
        self.exited = False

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
            if match := self.ADMITTED.fullmatch(line):
                if self.root is not None:
                    raise RuntimeError(f'{self.NAME}.exe admitted twice: {text}')
                self.root = int(match[1])
            elif match := self.EXITED.fullmatch(line):
                if int(match[1], 16) or self.keys != len(self.SIZES):
                    raise RuntimeError(f'{self.NAME}.exe failed after {self.keys} matched frames: {text}')
                self.exited = True
            elif b'[NT-GPU] presented' in line:
                self.present(line, text)

    def present(self, line, text):
        # Each frame waits for Space, so no present may precede its key.
        if self.presents != self.keys or self.presents == len(self.SIZES):
            raise RuntimeError(f'unexpected present after {self.keys} keys: {text}')
        match = PRESENT.fullmatch(line)
        if match is None:
            raise RuntimeError(f'malformed present: {text}')
        root, surface, *size = map(int, match.groups())
        if root != self.root or tuple(size) != self.SIZES[self.presents]:
            raise RuntimeError(f'expected root {self.root}, size {self.SIZES[self.presents]}: {text}')
        if self.surface is not None and (surface == self.surface) != self.SAME_SURFACE:
            raise RuntimeError(f'expected {"the same" if self.SAME_SURFACE else "a new"} surface '
                               f'after {self.surface}: {text}')
        self.surface = surface
        self.presents += 1

    def locate(self, index, image):
        """Return the client's origin, or None if the first frame is not found."""
        width, height = self.SIZES[index]
        if self.viewport is not None and self.viewport[2:] == (width, height):
            origin = self.viewport[:2]
            if self.origin not in (None, origin):
                raise RuntimeError(f'client moved from {self.origin} to {origin}')
            return origin
        if index:
            return self.origin
        # No viewport was logged. The first frame's top row is all clear.
        offset = image.tobytes().find(bytes(self.CLEAR) * width)
        y, x = divmod(offset // 3, SCREEN[0])
        if offset < 0 or offset % 3 or x + width > SCREEN[0] or y + height > SCREEN[1]:
            return None
        return x, y

    def run(self):
        self.until('PS/2 mouse ready', lambda: b'[PS2] mouse ready' in self.log, 45)
        # Keep the cursor off the client, wherever the compositor places it.
        self.move((SCREEN[0] - 1, SCREEN[1] - 1))
        for index, reference in enumerate(self.references):
            self.until(f'present {index + 1}', lambda: self.presents > index, KEY_WAIT if index else math.inf)
            if fault := self.exact(f'{self.NAME}-{index + 1}', reference, lambda image: self.locate(index, image)):
                raise RuntimeError(fault)
            if self.MARKERS_BEFORE_KEY:
                self.until(f'GL={int(self.gl)} backend markers', lambda: not self.missing_markers(), MARKER_WAIT)
            self.update()  # An exit or extra present by now is a failure.
            self.keys += 1  # Count it first: key() reads the log, which may show the next present.
            self.key('spc')
            print(f'{self.NAME}.exe: frame {index + 1} matched at {self.origin}; sent Space', flush=True)
        self.until(f'{self.NAME}.exe exit', lambda: self.exited, KEY_WAIT)
        self.check_backend()


class Multipass(Pipeline):
    NAME, SIZES, CLEAR = 'multipass', ((320, 200),) * 2, (0x00, 0x14, 0x00)
    ADMITTED, EXITED = lifecycle(NAME)
    SAME_SURFACE = True  # It calls Reset, but at the same size.
    REFERENCE_ALPHA = True
    MARKERS_BEFORE_KEY = True


class Hdr(Pipeline):
    NAME, SIZES, CLEAR = 'hdr', ((320, 200),) * 2, (0x10, 0x18, 0x20)
    ADMITTED, EXITED = lifecycle(NAME)
    SAME_SURFACE = True
    MARKERS_BEFORE_KEY = True


class Mrt(Pipeline):
    NAME, SIZES, CLEAR = 'mrt', ((320, 200),) * 2, (0x18, 0x20, 0x28)
    ADMITTED, EXITED = lifecycle(NAME)
    SAME_SURFACE = True
    MARKERS_BEFORE_KEY = True


class Coverage(Pipeline):
    NAME, SIZES = 'coverage', ((320, 200),)
    ADMITTED, EXITED = lifecycle(NAME)
    SAME_SURFACE = True
    MARKERS_BEFORE_KEY = True


class TexelCentres(Pipeline):
    NAME, SIZES = 'texel-centres', ((320, 200),) * 8
    ADMITTED, EXITED = lifecycle(NAME)
    SAME_SURFACE = True
    MARKERS_BEFORE_KEY = True


class FixedTransform(Coverage):
    NAME = 'fixed-transform'
    ADMITTED, EXITED = lifecycle(NAME)


FIXTURES = {fixture.NAME: fixture for fixture in (Pipeline, Multipass, Hdr, Mrt, Coverage, TexelCentres,
                                               FixedTransform)}


def selected_fixture():
    name = os.environ.get('D3D_FIXTURE', Pipeline.NAME)
    if name not in FIXTURES:
        raise ValueError(f'unknown D3D_FIXTURE {name!r}; expected one of {", ".join(FIXTURES)}')
    return FIXTURES[name]


if __name__ == '__main__':
    signal.signal(signal.SIGTERM, lambda signo, _: sys.exit(128 + signo))
    try:
        fixture = selected_fixture()
        # Reject a bad reference before starting QEMU.
        references = load_references(fixture.SIZES, fixture.REFERENCE_ALPHA)
        run_session(lambda *session: fixture(references, *session))
        frames = 'both' if len(references) == 2 else f'all {len(references)}'
        print(f'PASS: {frames} {fixture.NAME}.exe frames equal their references and it exited with 0 ({Path.cwd()})')
    except (OSError, RuntimeError, subprocess.TimeoutExpired, ValueError) as exc:
        sys.exit(f'Pipeline: {exc} (see serial.log, qemu.out and any last.ppm/PNGs in {sys.argv[1]})')

#!/usr/bin/env python3
"""Check resident-scene.exe on split desktop 10, or time its present markers.

CRYSIS_DRIVER=$PWD/user/win/d3d9/tests/resident-scene.py D3D_REFERENCE=/abs/dir GL=0 \\
    WORKDIR=/fresh/dir OS_EFI=... ENGINE_PAGES=... \\
    WIN_GPU_WORKER=/abs/gpu-worker.elf bash scripts/crysis_vm.sh

By default ENGINE_PAGES must launch the keyed build: 3 frames, 320x200, on one surface.
Each must equal its reference (0.bgra to 2.bgra) before Space is sent, as described in
scripts/d3d9_pipeline.py, which also explains GL, D3D_DRM_NODE and the files saved.

RESIDENT_TIMING=1 needs the unkeyed build instead: 9 presents without a pause, then exit
with 0, all within the session's deadline. No input is sent, and the scanout is captured
only after the exit. No pixels are compared, so D3D_REFERENCE is ignored.
resident-scene-timing.json receives the host's time.monotonic_ns() just after the
serial.log read that completed each "[NT-GPU] presented" line. These are neither GPU
timestamps nor a frame rate.

CRYSIS_NT_METRICS=1 (default off) also requires, in either mode, the program's complete
final [NT-METRIC] app, gpu and exec lines within 5 seconds of the checks after its exit,
so that quitting QEMU does not truncate them. Their counters are not checked.
"""
import json
import math
import os
from pathlib import Path
import re
import signal
import subprocess
import sys
import time

sys.path.insert(0, str(Path(__file__).resolve().parents[4] / 'scripts'))
from d3d9_pipeline import FAILED, PRESENT, GpuDrive, Pipeline, lifecycle, load_references
from engine_screen import run_session


POLL = .0005  # Seconds to sleep between log reads, leaving room for wakeup latency.
POLL_LIMIT_NS = 1_000_000
METRICS_WAIT = 5  # Seconds for the final metrics to reach serial.log.
FINAL_METRIC = re.compile(rb'\[NT-METRIC\] (app|gpu|exec) pid=([0-9]+) id=([0-9]+) root=([0-9]+) '
                          rb'end=1 presents=([0-9]+) .+')


class FinalMetrics:
    """Collect final [NT-METRIC] lines; both update() methods pass only complete lines."""

    def __init__(self, *args):
        super().__init__(*args)
        self.final_metrics = {}  # (pid, id, root, presents) to the kinds seen.

    def gpu_line(self, line, text):
        super().gpu_line(line, text)
        if match := FINAL_METRIC.fullmatch(line):
            kind, *header = match.groups()
            self.final_metrics.setdefault(tuple(map(int, header)), set()).add(kind)

    def drain_metrics(self, expected):
        if os.environ.get('CRYSIS_NT_METRICS') != '1':
            return
        self.until(f'{self.NAME}.exe final [NT-METRIC] app, gpu and exec lines', lambda: any(
            root == self.root and presents == expected and len(kinds) == 3
            for (_, _, root, presents), kinds in self.final_metrics.items()), METRICS_WAIT)


class ResidentScene(FinalMetrics, Pipeline):
    NAME, SIZES = 'resident-scene', ((320, 200),) * 3
    ADMITTED, EXITED = lifecycle(NAME)
    SAME_SURFACE = True
    MARKERS_BEFORE_KEY = True

    def run(self):
        super().run()
        self.drain_metrics(len(self.SIZES))


class ResidentTiming(FinalMetrics, GpuDrive):
    NAME, SIZE, PRESENTS = ResidentScene.NAME, (320, 200), 9
    ADMITTED, EXITED = lifecycle(NAME)

    def __init__(self, *session):
        super().__init__(*session)
        self.root = None
        self.surface = None
        self.exited = False
        self.read_ns = self.previous_ns = time.monotonic_ns()
        self.max_gap_ns = 0  # Longest time between reads from the first present to the last.
        self.marks = []

    def update(self):
        super().update()  # Reads the log and checks it and QEMU for failures.
        self.previous_ns, self.read_ns = self.read_ns, time.monotonic_ns()
        if 0 < len(self.marks) < self.PRESENTS:
            self.max_gap_ns = max(self.max_gap_ns, self.read_ns - self.previous_ns)
        # Every update searches all of self.log, so keep only the unfinished line.
        *lines, self.log = self.log.split(b'\n')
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
                if int(match[1], 16) or len(self.marks) != self.PRESENTS:
                    raise RuntimeError(f'{self.NAME}.exe failed after {len(self.marks)} of '
                                       f'{self.PRESENTS} presents: {text}')
                self.exited = True
            elif b'[NT-GPU] presented' in line:
                self.present(line, text)

    def present(self, line, text):
        if self.exited or len(self.marks) == self.PRESENTS:
            raise RuntimeError(f'unexpected present after {len(self.marks)}: {text}')
        match = PRESENT.fullmatch(line)
        if match is None:
            raise RuntimeError(f'malformed present: {text}')
        root, surface, *size = map(int, match.groups())
        if root != self.root or tuple(size) != self.SIZE or self.surface not in (None, surface):
            raise RuntimeError(f'expected root {self.root}, surface {self.surface or "any"}, size {self.SIZE}: {text}')
        self.surface = surface
        self.marks.append({'present': len(self.marks) + 1, 'read_ns': self.read_ns,
                           'previous_read_ns': self.previous_ns, 'line': text})

    def report(self, passed):
        """Save and print what was observed, even if the run failed."""
        times = [mark['read_ns'] for mark in self.marks]
        warnings = []
        for stamp in sorted(set(times)):
            together = [str(mark['present']) for mark in self.marks if mark['read_ns'] == stamp]
            if len(together) > 1:
                warnings.append(f'presents {", ".join(together)} were read together; their spacing is unknown')
        if self.max_gap_ns > POLL_LIMIT_NS:
            warnings.append(f'log reads were up to {self.max_gap_ns} ns apart, over the {POLL_LIMIT_NS} ns limit')
        result = {
            'passed': passed,
            'clock': 'host time.monotonic_ns() after the serial.log read that completed the line; '
                     'not a GPU timestamp or a frame rate',
            'expected_presents': self.PRESENTS,
            'presents': self.marks,
            'deltas_ns': [after - before for before, after in zip(times, times[1:])],
            'first_to_last_ns': times[-1] - times[0] if len(times) > 1 else None,
            'max_read_gap_ns': self.max_gap_ns,
            'warnings': warnings,
        }
        path = Path(f'{self.NAME}-timing.json')
        path.write_text(json.dumps(result, indent=2) + '\n')
        print(f'{self.NAME}.exe: {len(times)} of {self.PRESENTS} present markers; '
              f'run {"passed" if passed else "FAILED"}; first to last {result["first_to_last_ns"]} ns (see {path})')
        for warning in warnings:
            print(f'WARNING: {warning}')
        sys.stdout.flush()

    def run(self):
        passed = False
        try:
            # Only the session's deadline limits this: 9 presents can take over 30 seconds.
            self.until(f'{self.NAME}.exe exit', lambda: self.exited, math.inf, interval=POLL)
            # The measurement is over. run_session expects a capture to remove.
            self.capture()
            self.check_backend()  # This reads the log again, so a late present also fails.
            if self.drm_node and (fault := self.drm_fault(self.NAME)):
                raise RuntimeError(fault)
            self.drain_metrics(self.PRESENTS)
            passed = True
        finally:
            self.report(passed)


if __name__ == '__main__':
    signal.signal(signal.SIGTERM, lambda signo, _: sys.exit(128 + signo))
    try:
        timing = os.environ.get('RESIDENT_TIMING', '0')
        if timing not in ('0', '1'):
            raise ValueError(f'RESIDENT_TIMING must be 0 or 1: {timing!r}')
        if timing == '1':
            run_session(ResidentTiming)
            outcome = f'{ResidentTiming.PRESENTS} unkeyed presents were logged; no pixels were compared'
        else:
            # Reject a bad reference before starting QEMU.
            references = load_references(ResidentScene.SIZES)
            run_session(lambda *session: ResidentScene(references, *session))
            outcome = f'all {len(references)} frames equal their references'
        print(f'PASS: resident-scene.exe {outcome}, and it exited with 0 ({Path.cwd()})')
    except (OSError, RuntimeError, subprocess.TimeoutExpired, ValueError) as exc:
        work = sys.argv[1] if len(sys.argv) > 1 else 'WORKDIR'
        sys.exit(f'Resident scene: {exc} (see serial.log, qemu.out and any reports or PNGs in {work})')

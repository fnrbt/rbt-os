#!/usr/bin/env python3
"""Collect launch and scanout evidence for Crysis.exe on guest desktop 10.

CRYSIS_MODE=menu|gameplay|benchmark python3 -IB scripts/crysis_guest.py WORKDIR TIMEOUT QEMU ARGS...

WORKDIR must exist and hold no artifacts of an earlier run. QEMU runs there and
its ARGS must provide `-qmp unix:qmp.sock,server=on,wait=off` and send the guest
serial port to serial.log. The guest itself starts Crysis.exe.

CRYSIS_INPUT (optional, absolute path): JSON array in nondecreasing "at" order.
"at" is the earliest submission time in seconds after the launch line was read:
    [{"at": 20, "key": "ret"},                          QEMU qcode, tapped
     {"at": 25, "move": [960, 540]},                    1920x1080 desktop pixels
     {"at": 30, "click": [700, 410], "button": "left"}] button is optional
Movement is relative PS/2 from an assumed centred pointer. If the game grabs or
warps the pointer, a target only determines the deltas sent.

CRYSIS_REFERENCE (optional, absolute path): JSON object
    {"scanout": [1920, 1080],
     "stages": {"first_frame": [{"png": "logo.png", "at": [800, 400]}],
                "menu": [...], "gameplay": [...], "benchmark": [...]}}
Stages may be omitted, except first_frame and the one named by CRYSIS_MODE, but
must keep this order. Stages after CRYSIS_MODE are validated and otherwise ignored. Each has one
or more opaque RGB/RGBA PNG crops; relative paths start at the JSON's directory,
and "at" is the crop's top left scanout pixel. Choose crops unique to the stage.

Evidence, all recorded in progress.json (times are seconds since driver start):
  process   Exact, complete desktop 10 serial lines naming Crysis.exe.
  inputs    "submitted" means QEMU accepted the events and the i8042 output
            buffer drained, not that the game acted on them.
  presentation  The root desktop 10 admitted for Crysis.exe, and the [NT-GPU]
            presents of that root seen after the admission.
  unattributed_presents  Count of all other [NT-GPU] presents.
  shots     QMP screendumps of the whole scanout, whatever it was showing.
            "wav_bytes" is the size of movie.wav (if any) at that time.
  visual_matches  Every crop of a stage equalled the live scanout, pixel for
            pixel, in one dump begun after both the launch and the first
            correlated present. Stages match in order, one per dump. Gameplay
            also needs input submitted since the previous match.
  audio     "first_submit" and "first_complete" are the device's first events by
            any process: guest clock and receipt time, for diagnosis only.
            "game" lists PCM excerpts that the launched Crysis.exe (by pid)
            submitted after its launch line and whose own completion followed.
            Completion means the guest mixer took the PCM; crysis.py looks for
            the excerpts in movie.wav. "unattributed" counts other excerpts.
Launch, input, changing pixels and presents never count as a visual stage.

Menu and gameplay runs end once their stage matched. A benchmark run goes on until
Crysis.exe exits or observation ends, shortly before TIMEOUT; "ended" says which.
A benchmark match does not say that a timedemo succeeded: the caller must check
the timedemo metrics after shutdown.

CRYSIS_REQUIRE_AUDIO=1 (default 0) keeps a menu or gameplay run going until game
audio completed, Crysis.exe exits or observation ends, and gives completed audio
time to reach movie.wav. No input is sent once the CRYSIS_MODE stage matched. It
does not affect the exit status: the caller must check the audio evidence.

CRYSIS_NT_METRICS=1 (default off) adds "nt_metrics", the summary of the [NT-METRIC]
lines in serial.log (see nt_metrics in crysis.py). It is diagnostic only.

Exit status is 0 only if the CRYSIS_MODE stage matched, no failure was seen (for a
benchmark, any nonzero Crysis.exe exit) and QEMU shut down cleanly. Without a
reference a run collects evidence and then fails.
"""
from contextlib import suppress
import json
import math
import os
from pathlib import Path
import re
import signal
import sys
import time

from PIL import Image, ImageChops

sys.path.insert(0, str(Path(__file__).resolve().parent))
from crysis import metric_record, nt_metrics, valid_excerpt
from engine_screen import BAD, Drive, LAST, SCREEN, qmp, run_session


STAGES = ('first_frame', 'menu', 'gameplay', 'benchmark')
DESKTOP = rb'\[COMP-LOG\] 10: Desktop: '
EXE = rb'(?:[A-Za-z]:\\(?:[^\\/:*?"<>|\x00-\x1f]+\\)*)?(?i:crysis\.exe) '
ADMITTED = re.compile(DESKTOP + rb'admitted ' + EXE + rb'root ([1-9][0-9]*)')
PROCESS = re.compile(
    DESKTOP + EXE +
    rb'(?:launched pid (?P<pid>[0-9]+)'
    rb'|launch failed: (?P<error>[0-9]+) status (?P<failed>[0-9A-Fa-f]{8})'
    rb'|exited status (?P<exited>[0-9A-Fa-f]{8}))')
# The guest prints these as signed int32, so a surface ID with its high bit set is negative.
PRESENT = re.compile(rb'\[NT-GPU\] presented root=([0-9]{1,10}) surface=(0|-?[1-9][0-9]{0,9})'
                     rb' w=([0-9]{1,10}) h=([0-9]{1,10})')
INT32_MAX = (1 << 31) - 1
WAVE = re.compile(rb'RBT Wave: first (submit|complete)(?: bytes=([0-9]+))? ms=([0-9]+)$')
# Evidence from wave.c on desktop 10: 32 stereo S16 frames of an accepted submission,
# then the completion of that same submission.
WAVE_ID = rb'claim=([0-9]{1,10}) pid=([0-9]{1,10}) seq=([0-9]{1,10}) bytes=([0-9]{1,4})'
WAVE_SUBMIT = re.compile(rb'\[COMP-LOG\] 10: RBT Wave: submit ' + WAVE_ID + rb' pcm=([0-9a-f]{256})')
WAVE_COMPLETE = re.compile(rb'\[COMP-LOG\] 10: RBT Wave: complete ' + WAVE_ID)
PANIC = re.compile(rb'KERNEL PANIC|\[PANIC\]|\*\*\* system halted')
MAX_LINE = 1 << 20
MIN_CROP = 16
POLL = 1.0
PERIOD = 10.0
AUDIO_SETTLE = 2.0  # Completed PCM still has to pass the HDA ring and QEMU's mixer.
SHUTDOWN_RESERVE = 10.0 # Observation ends this long before the session deadline.
METRICS_WAIT = .5  # The guest logs the exit before its final [NT-METRIC] lines.
METRICS_LOOKBACK = 1 << 16
WAV = Path('movie.wav')
# PNG limits per reason. Visual matches are always saved (at most one per stage).
SHOTS = {'launch': 1, 'periodic': 40, 'input-before': 20, 'input-after': 20, 'failure': 1}


class Progress:
    def __init__(self, path):
        self.path = path
        self.start = time.monotonic()
        self.data = {
            'status': 'running', 'error': None, 'mode': None, 'elapsed': 0, 'ended': None,
            'note': 'visual_matches are exact crop matches only; only audio.game is attributed to Crysis.exe',
            'process': {'state': 'not-observed'}, 'pending_stages': [], 'visual_matches': [],
            'inputs': [], 'shots': [],
            'presentation': {'root': None, 'admitted_at': None, 'count': 0, 'first': None},
            'unattributed_presents': {'count': 0},
            'audio': {'first_submit': None, 'first_complete': None, 'game': [], 'unattributed': 0}}

    def now(self):
        return round(time.monotonic() - self.start, 3)

    def save(self):
        self.data['elapsed'] = self.now()
        temporary = self.path.with_suffix('.tmp')
        temporary.write_text(json.dumps(self.data, indent=2) + '\n')
        os.replace(temporary, self.path)

    def finish(self, status, error=None):
        self.data.update(status=status, error=error)
        self.save()  # Before the metrics, which must not put the outcome at risk.
        if os.environ.get('CRYSIS_NT_METRICS') != '1':
            return
        try:
            with open(self.path.with_name('serial.log'), 'rb') as serial:
                metrics = nt_metrics(serial, self.data['presentation']['root'])
        except OSError as exc:  # Malformed records are counted, not raised.
            metrics = {'status': 'unavailable', 'error': f'{type(exc).__name__}: {exc}'}
        self.data['nt_metrics'] = metrics
        try:
            self.save()
        except OSError as exc:  # The report saved above stays in place.
            with suppress(OSError):  # stderr may be a log on the same full disk.
                print(f'Crysis: warning: nt_metrics not saved to {self.path}: {type(exc).__name__}: {exc}',
                      file=sys.stderr)


def load_json(name):
    path = Path(name)
    if not path.is_absolute():
        raise ValueError(f'{name}: path must be absolute')

    def unique(pairs):
        if len(dict(pairs)) != len(pairs):
            raise ValueError(f'{name}: duplicate key')
        return dict(pairs)

    return path, json.loads(path.read_text(), object_pairs_hook=unique)


def pair(value, limit=None):
    if not isinstance(value, list) or len(value) != 2 or any(type(n) is not int or n < 0 for n in value):
        raise ValueError(f'expected two nonnegative integers, got {value!r}')
    if limit and any(n >= m for n, m in zip(value, limit)):
        raise ValueError(f'{value} lies outside {limit}')
    return tuple(value)


def load_inputs(name):
    _, events = load_json(name)
    if not isinstance(events, list) or not events:
        raise ValueError('CRYSIS_INPUT must be a nonempty array')
    previous = 0
    for event in events:
        fields = set(event) if isinstance(event, dict) else set()
        if fields not in ({'at', 'key'}, {'at', 'move'}, {'at', 'click'}, {'at', 'click', 'button'}):
            raise ValueError(f'invalid input event {event!r}')
        at = event['at']
        if type(at) not in (int, float) or not math.isfinite(at) or at < previous:
            raise ValueError(f'invalid or decreasing input time {at!r}')
        previous = at
        if 'key' in event:
            if not isinstance(event['key'], str) or not re.fullmatch(r'[a-z0-9_]+', event['key']):
                raise ValueError(f'invalid key {event["key"]!r}')
        else:
            pair(event.get('move', event.get('click')), SCREEN)
        if event.get('button', 'left') not in ('left', 'middle', 'right'):
            raise ValueError(f'invalid button {event["button"]!r}')
    return events


def load_crop(root, entry, scanout):
    if not isinstance(entry, dict) or set(entry) != {'png', 'at'} or not isinstance(entry['png'], str):
        raise ValueError(f'invalid template {entry!r}')
    name, (x, y) = entry['png'], pair(entry['at'])
    with Image.open(root / name) as source:
        if source.format != 'PNG' or source.mode not in ('RGB', 'RGBA'):
            raise ValueError(f'{name}: template must be an RGB or RGBA PNG')
        if source.convert('RGBA').getchannel('A').getextrema() != (255, 255):
            raise ValueError(f'{name}: template must be opaque')
        crop = source.convert('RGB')
    width, height = crop.size
    if min(crop.size) < MIN_CROP:
        raise ValueError(f'{name}: template is smaller than {MIN_CROP}x{MIN_CROP}')
    if x + width > scanout[0] or y + height > scanout[1]:
        raise ValueError(f'{name}: template lies outside the scanout')
    area = width * height
    if max(count for count, _ in crop.getcolors(area)) > .95 * area:
        raise ValueError(f'{name}: template is blank or nearly blank')
    return (x, y, x + width, y + height), crop


def load_reference(name, mode):
    """Return the scanout size and the ordered [(stage, crops)] up to mode."""
    path, data = load_json(name)
    if not isinstance(data, dict) or set(data) != {'scanout', 'stages'} or not isinstance(data['stages'], dict):
        raise ValueError('CRYSIS_REFERENCE needs exactly "scanout" and a "stages" object')
    scanout, stages = pair(data['scanout']), data['stages']
    if list(stages) != [stage for stage in STAGES if stage in stages]:
        raise ValueError(f'unknown stage or invalid stage order: {list(stages)}')
    if mode not in stages:
        raise ValueError(f'CRYSIS_REFERENCE has no {mode} stage')
    if 'first_frame' not in stages:
        raise ValueError('CRYSIS_REFERENCE needs a first_frame stage')
    loaded = []
    for stage, entries in stages.items():
        if not isinstance(entries, list) or not entries:
            raise ValueError(f'{stage}: needs one or more templates')
        crops = [load_crop(path.parent, entry, scanout) for entry in entries]
        if any(crops == earlier for _, earlier in loaded):
            raise ValueError(f'{stage}: same templates as an earlier stage')
        loaded.append((stage, crops))
    return scanout, loaded[:list(stages).index(mode) + 1]


class Crysis(Drive):
    def __init__(self, proc, stream, serial, deadline, progress, inputs=(), scanout=None, stages=(),
                 require_audio=False):
        super().__init__(proc, stream, serial, deadline)
        self.progress = progress
        self.inputs = list(inputs)
        self.scanout = scanout
        self.pending = list(stages)
        self.has_goal = bool(stages)
        self.benchmark = self.has_goal and stages[-1][0] == 'benchmark'
        self.require_audio = require_audio
        self.observe_until = deadline - min(SHUTDOWN_RESERVE, .1 * max(0, deadline - time.monotonic()))
        self.tail = b''
        self.launched = None
        self.exited_at = None
        self.submitted = {}  # Game PCM awaiting completion, by (claim, pid, seq, bytes).
        self.audio_at = None  # When the first of it completed.
        self.sample = None
        self.input_since_match = False
        self.saved = dict.fromkeys(SHOTS, 0)

    def update(self):
        # Poll first, so lines written just before QEMU exits are still read.
        returncode = self.proc.poll()
        self.feed(self.serial.read())
        if returncode is not None:
            raise RuntimeError(f'QEMU exited early (rc={returncode})')

    def feed(self, chunk):
        """Parse only new, complete lines; keep an unfinished one for later."""
        if not chunk:
            return
        data = self.tail + chunk.replace(b'\r', b'')
        *lines, self.tail = data.split(b'\n')
        for line in lines:
            if match := PROCESS.fullmatch(line):
                self.process_event(match)
            elif match := ADMITTED.fullmatch(line):
                self.admit(int(match[1]))
            elif match := PRESENT.fullmatch(line):
                self.present(*map(int, match.groups()))
            elif match := WAVE_SUBMIT.fullmatch(line):
                self.wave_submit(tuple(map(int, match.groups()[:4])), match[5].decode())
            elif match := WAVE_COMPLETE.fullmatch(line):
                self.wave_complete(tuple(map(int, match.groups())))
            elif match := WAVE.search(line):
                self.wave(match)
        for line in (*lines, self.tail):
            if b'[PAGER]' in line and BAD.search(line):
                raise RuntimeError(f'guest pager failure: {line.decode("ascii", "replace")}')
        if panic := PANIC.search(data):
            raise RuntimeError(f'guest panic: {panic.group().decode()}')
        if len(self.tail) > MAX_LINE:
            raise RuntimeError('unterminated serial line is too long')

    def admit(self, root):
        presentation = self.progress.data['presentation']
        if presentation['root'] is not None:
            raise RuntimeError(f'Crysis.exe admitted more than once: roots {presentation["root"]} and {root}')
        presentation.update(root=root, admitted_at=self.progress.now())
        self.progress.save()

    def present(self, root, surface, width, height):
        presentation = self.progress.data['presentation']
        valid = (all(0 < n <= INT32_MAX for n in (root, width, height))
                 and surface != 0 and -INT32_MAX - 1 <= surface <= INT32_MAX)
        if root != presentation['root'] or not valid:
            self.progress.data['unattributed_presents']['count'] += 1
            return
        surface &= 0xffffffff
        presentation['count'] += 1
        if presentation['first'] is None:
            presentation['first'] = {'surface': surface, 'w': width, 'h': height, 't': self.progress.now()}
            self.progress.save()

    def wave(self, match):
        audio, name = self.progress.data['audio'], f'first_{match[1].decode()}'
        if audio[name] is None:
            audio[name] = {'bytes': int(match[2]) if match[2] else None, 'guest_ms': int(match[3]),
                           't': self.progress.now()}
            self.progress.save()

    def wave_submit(self, identity, pcm):
        # The desktop holds the process until it logs the exit, so the pid is not reused before that.
        pid = self.progress.data['process'].get('pid')
        running = self.launched is not None and self.exited_at is None
        if not running or identity[1] != pid or not valid_excerpt(bytes.fromhex(pcm)):
            self.progress.data['audio']['unattributed'] += 1
            return
        self.submitted[identity] = {'pcm': pcm, 'submitted': self.progress.now()}

    def wave_complete(self, identity):
        """Promote an excerpt only on the completion of its own submission."""
        evidence = self.submitted.pop(identity, None)
        if evidence is None:
            return
        self.progress.data['audio']['game'].append(
            {**dict(zip(('claim', 'pid', 'seq', 'bytes'), identity)), **evidence, 'completed': self.progress.now()})
        if self.audio_at is None:
            self.audio_at = time.monotonic()
        self.progress.save()

    def process_event(self, match):
        process = self.progress.data['process']
        line = match.group().decode('ascii', 'replace')
        process['line'] = line
        if match['pid']:
            if self.launched is not None:
                raise RuntimeError(f'Crysis.exe launched more than once: {line}')
            self.launched = time.monotonic()
            process.update(state='launched', pid=int(match['pid']), launched_at=self.progress.now())
            self.progress.save()
            return
        if match['failed']:
            process.update(state='launch-failed', error=int(match['error']), status=match['failed'].decode())
            raise RuntimeError(f'Crysis.exe launch failed: {line}')
        process.update(state='exited', status=match['exited'].decode(), exited_at=self.progress.now())
        if self.launched is None:
            raise RuntimeError(f'Crysis.exe exit without an observed launch: {line}')
        self.exited_at = time.monotonic()
        if not self.matched():
            raise RuntimeError(f'Crysis.exe exited before the visual goal: {line}')
        if self.benchmark and int(match['exited'], 16):
            raise RuntimeError(f'Crysis.exe benchmark exited with a failure: {line}')
        self.progress.save()

    def matched(self):
        return self.has_goal and not self.pending

    def correlated(self):
        return self.launched is not None and self.progress.data['presentation']['first'] is not None

    def audio_settled(self, now):
        """Say whether the wait for required audio is over, if there is one."""
        if not self.require_audio:
            return True
        # After an exit, audio still in flight gets the same time to complete.
        since = self.exited_at if self.audio_at is None else self.audio_at
        return since is not None and now >= since + AUDIO_SETTLE

    def finished(self, now):
        """Say whether to stop observing; raise if time ran out before the goal."""
        exited = self.exited_at is not None
        if self.matched() and (exited or not self.benchmark) and self.audio_settled(now):
            self.progress.data['ended'] = 'exit' if exited else 'goal'
            return True
        if now < self.observe_until:
            return False
        self.progress.data['ended'] = 'deadline'
        if self.matched():
            return True
        if not self.has_goal:
            raise RuntimeError('timed out; without CRYSIS_REFERENCE no visual goal can complete')
        if not self.correlated():
            raise RuntimeError('timed out before a correlated Crysis.exe presentation')
        raise RuntimeError(f'timed out before visual stage {self.pending[0][0]}')

    def stamp(self):
        try:
            size = WAV.stat().st_size
        except FileNotFoundError:
            size = None
        return {'t': self.progress.now(), 'wav_bytes': size}

    def grab(self):
        qmp(self.stream, 'screendump', filename=str(LAST))
        self.sample = self.stamp()
        with Image.open(LAST) as source:
            return source.convert('RGB')

    def match(self, image):
        """Consume and return the next stage if this dump, begun after correlation, shows it."""
        if not self.correlated() or not self.pending or image.size != self.scanout:
            return None
        stage, crops = self.pending[0]
        if stage == 'gameplay' and not self.input_since_match:
            return None
        if any(ImageChops.difference(image.crop(box), crop).getbbox() for box, crop in crops):
            return None
        self.pending.pop(0)
        self.input_since_match = False
        return stage

    def shoot(self, image, reason, stage=None):
        if stage is None:
            if reason is None or self.saved[reason] >= SHOTS[reason]:
                return
            self.saved[reason] += 1
        data = self.progress.data
        name = f'shot-{len(data["shots"]):03}-{stage or reason}.png'
        shot = {'file': name, **self.sample, 'reason': reason or 'match',
                'size': image.size, 'matched_stage': stage}
        image.save(name, compress_level=1)
        data['shots'].append(shot)
        if stage is not None:
            data['visual_matches'].append({'stage': stage, **self.sample, 'file': name})
            data['pending_stages'] = [name for name, _ in self.pending]
            print(f'Crysis: {stage} reference crops matched ({name})', flush=True)
        self.progress.save()

    def observe(self, reason=None):
        self.update()
        eligible = self.correlated()  # A present reported later may postdate the dump.
        image = self.grab()
        self.update()  # An exit reported by now disqualifies this dump.
        self.shoot(image, reason, self.match(image) if eligible else None)

    def input_due(self, now):
        # A run that only goes on for its audio must not play on.
        return (bool(self.inputs) and now >= self.launched + self.inputs[0]['at']
                and not (self.require_audio and self.matched()))

    def submit(self):
        self.observe('input-before')
        now = time.monotonic()
        if self.finished(now) or not self.input_due(now):
            return
        event = self.inputs.pop(0)
        record = {**event, 'started': self.progress.now(), 'submitted': None}
        self.progress.data['inputs'].append(record)
        self.progress.save()
        if 'key' in event:
            self.key(event['key'])
        else:
            self.move(tuple(event.get('move', event.get('click'))))
            if 'click' in event:
                button = event.get('button', 'left')
                self.button(True, button)
                time.sleep(.05)
                self.button(False, button)
        record['submitted'] = self.progress.now()
        self.input_since_match = True
        self.observe('input-after')

    def collect(self):
        self.until('Crysis.exe launch', lambda: self.launched is not None, math.inf)
        self.observe('launch')
        # Spread the bounded periodic shots over long runs.
        period = max(PERIOD, (self.deadline - time.monotonic()) / SHOTS['periodic'])
        next_shot = time.monotonic() + period
        next_poll = 0
        while not self.finished(now := time.monotonic()):
            if self.input_due(now):
                self.submit()
            elif now >= next_shot:
                self.observe('periodic')
                next_shot = time.monotonic() + period
            elif self.pending and self.correlated() and now >= next_poll:
                self.observe()
                next_poll = time.monotonic() + POLL
            else:
                self.update()
                time.sleep(.03)

    def await_metrics(self):
        """Briefly let the guest finish the game's last [NT-METRIC] line, which follows its exit line.

        Diagnostic only: what is read here is not evidence and never changes the outcome.
        """
        data = self.progress.data
        root = data['presentation']['root']
        if os.environ.get('CRYSIS_NT_METRICS') != '1' or data['process']['state'] != 'exited' or not root:
            return
        end = min(time.monotonic() + METRICS_WAIT, self.observe_until)
        with suppress(OSError):
            # The line may already have been read, in whole or in part, along with the exit.
            start = max(0, self.serial.tell() - METRICS_LOOKBACK)
            self.serial.seek(start)
            tail = b'?' if start else b''  # Keeps a first line that may be cut from matching.
            while True:
                *lines, tail = (tail + self.serial.read()).split(b'\n')
                for line in lines:
                    record = metric_record(line + b'\n')
                    if record and record[0] == 'exec' and record[1]['end'] and record[1]['root'] == root:
                        return
                left = end - time.monotonic()
                if left <= 0:
                    return
                time.sleep(min(.02, left))

    def run(self):
        try:
            self.collect()
        except (OSError, RuntimeError, ValueError):
            # Best effort: show the state at failure, never match it.
            with suppress(OSError, RuntimeError, ValueError):
                self.shoot(self.grab(), 'failure')
            self.await_metrics()
            raise
        self.await_metrics()


def main():
    if len(sys.argv) < 4:
        sys.exit('usage: crysis_guest.py WORKDIR TIMEOUT QEMU ARGS...')
    work = Path(sys.argv[1]).resolve()
    if not work.is_dir():
        sys.exit(f'Crysis: {work} is not a directory')
    stale = [name for name in ('progress.json', 'serial.log', 'qemu.out', str(WAV), str(LAST))
             if (work / name).exists()]
    stale += [path.name for path in work.glob('shot-*.png')]
    if stale:
        sys.exit(f'Crysis: {work} is not fresh: {", ".join(stale)}')

    progress = Progress(work / 'progress.json')
    try:
        mode = progress.data['mode'] = os.environ.get('CRYSIS_MODE')
        if mode not in STAGES[1:]:
            raise ValueError('CRYSIS_MODE must be menu, gameplay or benchmark')
        require_audio = os.environ.get('CRYSIS_REQUIRE_AUDIO', '0')
        if require_audio not in ('0', '1'):
            raise ValueError('CRYSIS_REQUIRE_AUDIO must be 0 or 1')
        inputs, scanout, stages = [], None, []
        if name := os.environ.get('CRYSIS_INPUT'):
            inputs = load_inputs(name)
        if name := os.environ.get('CRYSIS_REFERENCE'):
            scanout, stages = load_reference(name, mode)
        progress.data['pending_stages'] = [stage for stage, _ in stages] or [mode]
        if not inputs and any(stage == 'gameplay' for stage, _ in stages):
            raise ValueError('a gameplay match needs CRYSIS_INPUT')
        progress.save()
        run_session(lambda *session: Crysis(*session, progress, inputs, scanout, stages, require_audio == '1'))
        progress.finish('passed')
    except Exception as exc:
        progress.finish('failed', f'{type(exc).__name__}: {exc}')
        print(f'Crysis: {exc} (see {work}/progress.json)', file=sys.stderr)
        return 1
    except BaseException as exc:
        progress.finish('failed', f'interrupted: {type(exc).__name__} {exc}')
        raise
    print(f'Crysis: {mode} reference crops matched; visual evidence only ({work})')
    return 0


def terminate(signo, _):
    signal.signal(signo, signal.SIG_IGN)  # Let cleanup and the final report finish.
    sys.exit(128 + signo)


if __name__ == '__main__':
    signal.signal(signal.SIGTERM, terminate)
    sys.exit(main())

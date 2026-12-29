#!/usr/bin/env python3
"""Run waveproof.exe in a guest and recognize its pattern in QEMU's recording.

python3 -IB capture.py WORKDIR TIMEOUT QEMU ARGS...
python3 -IB capture.py --check PATH     verify an existing WAV only
python3 -IB capture.py --self-test      try the verifiers on synthetic input

QEMU runs in WORKDIR, which must hold no earlier run. ARGS must write
serial.log and movie.wav and serve QMP on qmp.sock, all relative to WORKDIR.
"""
from array import array
import json
import os
from pathlib import Path
import re
import signal
import socket
import subprocess
import sys
import tempfile
import time
import wave

# The pattern of proof.c.
RATE = 48000
BLOCK = 1024
TONE = 14 * BLOCK
GAP = 5 * BLOCK
HALF_PERIODS = ((64, 24), (40, 80), (96, 30), (20, 48))
CHANNELS = ('left', 'right')

MIN_PEAK = 64       # Below this a channel counts as silent.
MAX_SLIP = 480      # A tone may start this many frames (10 ms) off schedule.
MIN_LEVEL = .9      # Mean level of each tone, relative to its channel's peak.
MAX_BAD = .005      # A one-frame phase error in any tone exceeds this share.

FLAGS = re.IGNORECASE
SUBMIT = re.compile(rb'RBT Wave: first submit bytes=(\d+) ms=(\d+)[^\d\n]*\n', FLAGS)
COMPLETE = re.compile(rb'RBT Wave: first complete bytes=(\d+) ms=(\d+)[^\d\n]*\n', FLAGS)
EXITED = re.compile(rb'Desktop: [^\n]*waveproof\.exe exited status ([0-9a-f]{8})\b[^\n]*\n', FLAGS)
BAD = re.compile(rb'Desktop: [^\n]*waveproof\.exe launch failed[^\n]*\n|'
                 rb'(?:KERNEL PANIC|\[PANIC\]|\*\*\* system halted)[^\n]*\n', FLAGS)


class ProofError(Exception):
    pass


def first_loud(samples, start, level):
    """Return the first index from start on that reaches level, or None."""
    for at in range(start, len(samples), BLOCK):
        block = samples[at:at + BLOCK]
        if max(block) >= level or min(block) <= -level:
            return at + next(i for i, value in enumerate(block) if abs(value) >= level)
    return None


def read_wave(path):
    try:
        with wave.open(str(path), 'rb') as sound:
            shape = sound.getnchannels(), sound.getsampwidth(), sound.getframerate()
            count = sound.getnframes()
            data = sound.readframes(count)
    except (EOFError, wave.Error) as error:
        raise ProofError(f'{path}: not a PCM WAV: {error}') from None
    if shape != (2, 2, RATE):
        raise ProofError(f'{path}: expected 48 kHz stereo S16, got {shape}')
    # QEMU fills in the sizes on a clean shutdown only.
    if not count:
        raise ProofError(f'{path}: empty, or its header was never finalized')
    if len(data) != 4 * count:
        raise ProofError(f'{path}: header promises {count} frames, found {len(data) / 4:g}')
    samples = array('h')
    samples.frombytes(data)
    return samples[::2], samples[1::2]


def check_wave(path):
    """Require one whole pattern and nothing else. Return a summary."""
    channels = read_wave(path)
    peaks = [max(max(samples), -min(samples)) for samples in channels]
    for name, peak in zip(CHANNELS, peaks):
        if peak < MIN_PEAK:
            raise ProofError(f'{path}: {name} channel is silent (peak {peak})')

    def onset(start):
        found = (first_loud(samples, start, peak / 8) for samples, peak in zip(channels, peaks))
        return min((at for at in found if at is not None), default=None)

    origin = onset(0)
    cursor = 0
    slips = []
    for index, halves in enumerate(HALF_PERIODS):
        start = onset(cursor)
        if start is None:
            raise ProofError(f'{path}: tone {index} is missing')
        slip = start - origin - index * (TONE + GAP)
        if abs(slip) > MAX_SLIP:
            raise ProofError(f'{path}: sound at frame {start}, {slip:+d} frames from the start of tone {index}')
        slips.append(slip)
        cursor = start + TONE
        for name, samples, peak, half in zip(CHANNELS, channels, peaks, halves):
            tone = samples[start:cursor]
            if len(tone) != TONE:
                raise ProofError(f'{path}: recording ends within tone {index}')
            signed = [-value if n // half & 1 else value for n, value in enumerate(tone)]
            level = sum(signed) / TONE
            bad = sum(value < level / 2 for value in signed) / TONE
            if level < MIN_LEVEL * peak or bad > MAX_BAD:
                raise ProofError(f'{path}: {name} tone {index} is not a continuous {RATE / (2 * half):g} Hz square '
                                 f'wave (level {level:.0f} of peak {peak}, {bad:.1%} of samples wrong)')
    extra = onset(cursor)
    if extra is not None:
        raise ProofError(f'{path}: unexpected sound at frame {extra}, after the pattern')
    return (f'{len(HALF_PERIODS)} stereo tones in order from frame {origin}, '
            f'peaks {peaks[0]}/{peaks[1]}, slips {slips} frames')


def check_log(log):
    """Return None while evidence is outstanding, or a summary once complete."""
    log = log.replace(b'\r', b'')
    if bad := BAD.search(log):
        raise ProofError(bad[0].decode('ascii', 'replace').strip())
    exited = EXITED.search(log)
    if exited and int(exited[1], 16):
        raise ProofError(f'waveproof.exe exited with status {exited[1].decode()} (see the stages in proof.c)')
    submit = SUBMIT.search(log)
    complete = COMPLETE.search(log)
    if not (exited and submit and complete):
        return None
    if complete.start() < submit.start():
        raise ProofError('first completion was logged before the first submission')
    (sent, sent_ms), (done, done_ms) = (tuple(map(int, match.groups())) for match in (submit, complete))
    if done_ms < sent_ms:
        raise ProofError(f'first completion at {done_ms} ms precedes the submission at {sent_ms} ms')
    for label, size in (('submission', sent), ('completion', done)):
        if not size or size % 4:
            raise ProofError(f'first {label} is not whole stereo frames: {size} bytes')
    return f'first submit {sent} bytes at {sent_ms} ms, first complete {done} bytes at {done_ms} ms'


def missing(log):
    log = log.replace(b'\r', b'')
    names = (('first submit marker', SUBMIT), ('first complete marker', COMPLETE), ('waveproof.exe exit', EXITED))
    return ', '.join(name for name, pattern in names if not pattern.search(log))


class Qmp:
    def __init__(self, proc, deadline):
        self.socket = socket.socket(socket.AF_UNIX)
        self.stream = None
        try:
            while True:
                try:
                    self.socket.connect('qmp.sock')
                    break
                except (FileNotFoundError, ConnectionRefusedError):
                    if proc.poll() is not None:
                        raise ProofError(f'QEMU exited early (rc={proc.returncode}, see qemu.out)') from None
                    if time.monotonic() >= deadline:
                        raise ProofError('QEMU did not open its QMP socket') from None
                    time.sleep(.05)
            self.socket.settimeout(5)
            self.stream = self.socket.makefile('rwb')
            greeting = self.stream.readline()
            if not greeting or 'QMP' not in json.loads(greeting):
                raise ProofError('bad QMP greeting')
            self.execute('qmp_capabilities')
        except BaseException:
            self.close()
            raise

    def execute(self, command):
        self.stream.write(json.dumps({'execute': command}).encode() + b'\n')
        self.stream.flush()
        while line := self.stream.readline():
            reply = json.loads(line)
            if 'error' in reply:
                raise ProofError(f'QMP {command}: {reply["error"]}')
            if 'return' in reply:
                return
        raise ProofError(f'QMP closed during {command}')

    def close(self):
        if self.stream is not None:
            self.stream.close()
        self.socket.close()


def stop(proc):
    if proc.poll() is None:
        proc.terminate()
        try:
            proc.wait(timeout=3)
        except subprocess.TimeoutExpired:
            proc.kill()
            proc.wait()


def read_log():
    try:
        return Path('serial.log').read_bytes()
    except FileNotFoundError:
        return b''


def wait_for_guest(proc, deadline):
    while True:
        # Sample both first, so the final log is judged before giving up.
        ended = proc.poll() is not None
        expired = time.monotonic() >= deadline
        log = read_log()
        if summary := check_log(log):
            if ended:
                raise ProofError(f'QEMU exited by itself (rc={proc.returncode})')
            return summary
        if ended:
            raise ProofError(f'QEMU exited early (rc={proc.returncode}); missing: {missing(log)}')
        if expired:
            raise ProofError(f'timed out; missing: {missing(log)}')
        time.sleep(.1)


def capture(work, seconds, command):
    deadline = time.monotonic() + seconds
    if '/' in command[0]:
        command = [os.path.abspath(command[0]), *command[1:]]
    os.chdir(work)
    for name in ('serial.log', 'qmp.sock', 'movie.wav'):
        if os.path.lexists(name):
            raise ProofError(f'{work} is not fresh: {name} exists')
    with open('qemu.out', 'wb') as output:
        proc = subprocess.Popen(command, stdin=subprocess.DEVNULL, stdout=output, stderr=subprocess.STDOUT)
        try:
            qmp = Qmp(proc, deadline)
            try:
                print(f'Guest: {wait_for_guest(proc, deadline)}', flush=True)
                qmp.execute('quit')
            finally:
                qmp.close()
            # Only a clean exit finalizes the WAV header.
            if proc.wait(timeout=10):
                raise ProofError(f'QEMU shutdown failed (rc={proc.returncode})')
        finally:
            stop(proc)
    print(f'WAV: {check_wave("movie.wav")}', flush=True)


def synthesize(halves=HALF_PERIODS, amplitude=12000, lead=5000, tail=24000):
    """Return the pattern as a list of frames. A None half period is silent."""
    frames = [(0, 0)] * lead
    for index, pair in enumerate(halves):
        if index:
            frames += [(0, 0)] * GAP
        frames += [tuple(0 if half is None else -amplitude if n // half & 1 else amplitude for half in pair)
                   for n in range(TONE)]
    return frames + [(0, 0)] * tail


def self_test():
    good = synthesize()
    a, b, c, d = HALF_PERIODS
    second = 5000 + TONE + GAP  # First frame of tone 1.
    silence = [(0, 0)]
    waves = (
        ('correct', True, good),
        ('correct, quiet', True, synthesize(amplitude=300)),
        ('correct, no leading silence', True, synthesize(lead=0)),
        ('correct, long leading silence', True, synthesize(lead=5 * RATE + 17)),
        ('correct, unequal volumes', True, [(left // 2, right // 3) for left, right in good]),
        ('empty', False, []),
        ('silent', False, silence * len(good)),
        ('left channel only', False, [(left, 0) for left, _ in good]),
        ('swapped channels', False, [(right, left) for left, right in good]),
        ('left in both channels', False, [(left, left) for left, _ in good]),
        ('wrong order', False, synthesize((a, c, b, d))),
        ('reversed order', False, synthesize((d, c, b, a))),
        ('missing first tone', False, synthesize(((None, None), b, c, d))),
        ('missing middle tone', False, synthesize((a, (None, None), c, d))),
        ('missing last tone', False, synthesize((a, b, c, (None, None)))),
        ('missing tone in one channel', False, synthesize((a, b, (c[0], None), d))),
        ('unrelated tone', False, synthesize(((55, 55),) * 4)),
        ('unrelated continuous tone', False, [(9000, 9000) if n // 55 & 1 else (-9000, -9000)
                                              for n in range(len(good))]),
        ('late tone', False, good[:second] + silence * BLOCK + good[second:]),
        ('early tone', False, good[:second - BLOCK] + good[second:]),
        ('underrun within a tone', False, good[:second + 7000] + silence * 100 + good[second + 7000:]),
        ('right channel one frame late', False, [(good[n][0], good[n - 1][1]) for n in range(len(good))]),
        ('cut short', False, good[:-24000 - BLOCK]),
        ('sound after the pattern', False, good + [(8000, 8000)] * 50),
    )
    submit = b'RBT Wave: first submit bytes=4096 ms=1000\r\n'
    complete = b'RBT Wave: first complete bytes=4096 ms=1021\r\n'
    exited = b'Desktop: C:\\ReactOS\\System32\\WaveProof.exe exited status 00000000\r\n'
    logs = (
        ('complete log', True, submit + complete + exited),
        ('no markers', False, exited),
        ('no exit', False, submit + complete),
        ('truncated exit line', False, submit + complete + exited[:-5]),
        ('failure status', False, submit + complete + exited.replace(b'00000000', b'00070000')),
        ('another program', False, submit + complete + exited.replace(b'WaveProof', b'winmine')),
        ('completion logged first', False, complete + submit + exited),
        ('completion timestamp first', False, submit + complete.replace(b'1021', b'999') + exited),
        ('empty submission', False, submit.replace(b'4096', b'0') + complete + exited),
    )

    failures = 0

    def report(name, wanted, check):
        nonlocal failures
        try:
            detail = check()
            passed = detail is not None
        except ProofError as error:
            detail, passed = error, False
        failures += passed != wanted
        print(f'{"ok  " if passed == wanted else "FAIL"} {name}: '
              f'{"accepted" if passed else "rejected"}: {detail or "evidence incomplete"}')

    with tempfile.TemporaryDirectory(prefix='waveproof-') as directory:
        path = Path(directory, 'test.wav')
        for name, wanted, frames in waves:
            samples = array('h', (value for frame in frames for value in frame))
            with wave.open(str(path), 'wb') as sound:
                sound.setparams((2, 2, RATE, 0, 'NONE', 'not compressed'))
                sound.writeframes(samples.tobytes())
            report(name, wanted, lambda: check_wave(path))
        # What QEMU leaves behind if it is killed: samples, but zero sizes.
        with wave.open(str(path), 'wb') as sound:
            sound.setparams((2, 2, RATE, 0, 'NONE', 'not compressed'))
            sound.writeframes(array('h', (value for frame in good for value in frame)).tobytes())
        with path.open('r+b') as file:
            for offset in (4, 40):
                file.seek(offset)
                file.write(bytes(4))
        report('unfinalized header', False, lambda: check_wave(path))
    for name, wanted, log in logs:
        report(name, wanted, lambda: check_log(log))
    if failures:
        raise ProofError(f'self-test: {failures} cases failed')
    print(f'PASS: self-test, {len(waves) + 1 + len(logs)} cases')


def main(args):
    if args == ['--self-test']:
        self_test()
    elif len(args) == 2 and args[0] == '--check':
        print(f'PASS: {args[1]}: {check_wave(args[1])}')
    elif len(args) >= 3 and not args[0].startswith('-') and re.fullmatch(r'[1-9][0-9]*', args[1]):
        capture(args[0], int(args[1]), args[2:])
        print(f'PASS: waveOut PCM reached the recorded device output ({Path.cwd()})')
    else:
        sys.exit('usage: capture.py WORKDIR TIMEOUT QEMU ARGS... | --check PATH | --self-test')


if __name__ == '__main__':
    # Let the finally clauses reap QEMU if the slot owner is asked to stop.
    signal.signal(signal.SIGTERM, lambda signo, _: sys.exit(128 + signo))
    try:
        main(sys.argv[1:])
    except (OSError, ProofError, ValueError, subprocess.TimeoutExpired) as error:
        sys.exit(f'FAIL: {error}')

#!/usr/bin/env python3
"""Observe two real Win64 applications in separate domains of one executive.

python3 -IB scripts/nt_domains.py WORK TIMEOUT QEMU ARGS...
WORK/launches holds the image units of A and B, as two little endian uint16.
"""
from functools import partial
import math
from pathlib import Path
import re
import signal
import struct
import subprocess
import sys

sys.path.insert(0, str(Path(__file__).resolve().parent))
from engine_screen import LAST, Drive, qmp, run_session


LOG = '[COMP-LOG] 10: '
# {A} and {B} are the PIDs which the two START lines introduce.
PHASES = (
    'DOMAIN-A: START pid={A}',
    'DOMAIN-A: HELD',
    'Domain: A held pid {A}',
    'DOMAIN-B: START pid={B}',
    'DOMAIN-B: HELD',
    'Domain: both held A={A} B={B}',
    'DOMAIN-A: PASS',
    'Domain: A retired pid {A} B live pid {B}',
    'DOMAIN-B: RECHECK',
    'DOMAIN-B: PASS',
    'Domain: B retired pid {B}',
)
MARKER = re.compile('|'.join(re.sub(r'\{[AB]\}', r'\\d+', phase) for phase in PHASES))
START = re.compile(r'DOMAIN-([AB]): START pid=([1-9]\d*)')
FAILED = re.compile(r'\[COMP-LOG\] \d+: (?:(?:Domain|DOMAIN-[AB]): FAIL\b|'
                    r'(?:Desktop|Split) client fault\b|\[SPLIT\] uncaptured svc\b)')
NUMBER = r'(0|[1-9]\d*)'
GRANT = re.compile(r'\[PAGER\] grant (?:bind|revoke)\b')
BIND = re.compile(rf'\[PAGER\] grant bind unit={NUMBER} root={NUMBER} tcp={NUMBER} '
                  rf'resources={NUMBER} host={NUMBER}')
REVOKE = re.compile(rf'\[PAGER\] grant revoke unit={NUMBER} root={NUMBER} host={NUMBER}')
RESOURCES = {'A': 0, 'B': 1}
# The host prints the job of B when it revokes B: 41 from before A exits, 42 from after.
PRINT = 'PRINT-DATA 4142'


def read_units(path):
    data = path.read_bytes()
    if len(data) != 4:
        raise ValueError(f'{path}: expected exactly two uint16 units, found {len(data)} bytes')
    a, b = struct.unpack('<HH', data)
    if not a or not b or a == b:
        raise ValueError(f'{path}: units must be nonzero and distinct: {a}, {b}')
    return {a: 'A', b: 'B'}


class Domains(Drive):
    def __init__(self, units, *args):
        super().__init__(*args)
        self.units = units
        self.parsed = 0
        self.phase = 0
        self.pids = {'A': 'N', 'B': 'M'}  # Placeholders until each START.
        self.bound = {}  # Domain: (root, host).
        self.revoked = set()
        self.printed = False

    def update(self):
        super().update()
        end = self.log.rfind(b'\n') + 1
        lines = self.log[self.parsed:end].decode('ascii', 'replace').split('\n')[:-1]
        self.parsed = end
        for line in lines:
            if FAILED.match(line):
                raise RuntimeError(f'guest failure: {line}')
            if GRANT.match(line):
                self.grant(line)
            elif line.startswith('PRINT-DATA'):
                self.output(line)
            elif line.startswith(LOG) and MARKER.fullmatch(line, len(LOG)):
                self.marker(line[len(LOG):])

    def marker(self, text):
        if self.phase == len(PHASES):
            raise RuntimeError(f'unexpected marker after the last phase: {text}')
        template = PHASES[self.phase]
        start = START.fullmatch(text)
        if start and template.startswith(f'DOMAIN-{start[1]}: START'):
            name, pid = start.groups()
            if pid in self.pids.values():
                raise RuntimeError(f'both domains have the same pid: {text}')
            if name not in self.bound:
                raise RuntimeError(f'domain {name} started before its grant was bound: {text}')
            self.pids[name] = pid
        expected = template.format_map(self.pids)
        if text != expected:
            raise RuntimeError(f'expected "{expected}", found "{text}"')
        if text == 'DOMAIN-B: RECHECK' and 'A' not in self.revoked:
            raise RuntimeError('domain B rechecked before the grant of A was revoked')
        self.phase += 1

    def grant(self, line):
        bind = BIND.fullmatch(line)
        match = bind or REVOKE.fullmatch(line)
        if match is None:
            raise RuntimeError(f'malformed grant evidence: {line}')
        unit, root, *rest = map(int, match.groups())
        host = rest[-1]
        name = self.units.get(unit)
        if name is None:
            # Other units are not under test, but may not touch a tested live root.
            if any(root == self.bound[live][0] for live in self.bound.keys() - self.revoked):
                raise RuntimeError(f'foreign unit on the root of a tested domain: {line}')
        elif bind:
            if name in self.bound:
                raise RuntimeError(f'domain {name} bound twice: {line}')
            if not root or not host or rest[:2] != [0, RESOURCES[name]]:
                raise RuntimeError(f'domain {name} needs positive root and host, tcp=0, '
                                   f'resources={RESOURCES[name]}: {line}')
            for other_root, other_host in self.bound.values():
                if root == other_root or host != other_host:
                    raise RuntimeError(f'domains need distinct roots on one host, '
                                       f'peer has root={other_root} host={other_host}: {line}')
            self.bound[name] = root, host
        else:
            if name in self.revoked:
                raise RuntimeError(f'domain {name} revoked twice: {line}')
            if self.bound.get(name) != (root, host):
                raise RuntimeError(f'revoke does not match the bind of domain {name} '
                                   f'(root, host)={self.bound.get(name)}: {line}')
            if self.phase <= PHASES.index(f'DOMAIN-{name}: PASS'):
                raise RuntimeError(f'domain {name} revoked before its PASS: {line}')
            self.revoked.add(name)

    def output(self, line):
        if line != PRINT:
            raise RuntimeError(f'expected "{PRINT}", found "{line}"')
        if self.printed:
            raise RuntimeError(f'print output appeared twice: {line}')
        # The revoke marker of B may come before or after this line.
        if self.phase <= PHASES.index('DOMAIN-B: PASS'):
            raise RuntimeError(f'print output before the PASS of domain B: {line}')
        self.printed = True

    def missing(self):
        grants = [f'grant {verb} unit={unit} ({name})'
                  for verb, seen in (('bind', self.bound), ('revoke', self.revoked))
                  for unit, name in self.units.items() if name not in seen]
        output = [] if self.printed else [PRINT]
        return [phase.format_map(self.pids) for phase in PHASES[self.phase:]] + grants + output

    def run(self):
        try:
            # Only the session deadline limits this wait.
            self.until('both domains to retire', lambda: not self.missing(), math.inf)
        except RuntimeError as exc:
            raise RuntimeError(f'{exc}; still missing: {", ".join(self.missing()) or "nothing"}') from exc
        qmp(self.stream, 'screendump', filename=str(LAST))
        self.update()  # Reject anything contradictory logged meanwhile.


if __name__ == '__main__':
    signal.signal(signal.SIGTERM, lambda signo, _: sys.exit(128 + signo))
    try:
        run_session(partial(Domains, read_units(Path(sys.argv[1]) / 'launches')))
        print(f'PASS: two Win64 domains shared one executive and retired independently ({Path.cwd()})')
    except (OSError, RuntimeError, subprocess.TimeoutExpired, ValueError) as exc:
        sys.exit(f'NT domains: {exc} (see serial.log and qemu.out in {sys.argv[1]})')

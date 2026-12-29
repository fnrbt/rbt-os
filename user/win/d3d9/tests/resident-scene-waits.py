#!/usr/bin/env python3
"""Check the serial log of a finished resident-waits.exe run on split desktop 10.

    python3 -IB resident-scene-waits.py /absolute/serial.log > result.json

This only reads the log. Exit status is 0 with a JSON result if the whole guest lifecycle
is proven, 1 if it is not, and 2 for bad usage. Nothing is printed to stdout on failure.
The program is resident-scene-waits.c. Its costs are of synthetic timer and wait
operations, not frame times, and only clocks that must advance are required to.

parse_markers() checks the program's own seven lines alone, for tests outside the guest.
"""
import json
from pathlib import Path
import re
import sys

U32, U64 = (1 << 32) - 1, (1 << 64) - 1
SAMPLES = 16
# Name, operations per sample, and whether both clocks must advance.
PHASES = (('sleep1', 1, True), ('wait1', 1, True), ('poll2', 16, False),
          ('consume', 16, False), ('handoff', 1, False))

NUMBER = rb'(0|[1-9][0-9]*)'
BEGIN = re.compile(rb'RESIDENT-WAIT: BEGIN hz=' + NUMBER)
PASS = b'RESIDENT-WAIT: PASS'

LOG = rb'\[COMP-LOG\] 10: '
EXE = LOG + rb'Desktop: C:\\ReactOS\\System32\\resident-waits\.exe '
PROOFS = {
    'launch': re.compile(EXE + rb'launched pid ' + NUMBER),
    'marker': re.compile(LOG + rb'(RESIDENT-WAIT: .*)'),
    'exit': re.compile(EXE + rb'exited status (00000000)'),
    'save': re.compile(LOG + rb'RBT hive saved generation=' + NUMBER + rb' identity=10'),
    'retire': re.compile(rb'\[PAGER\] snapshots mode=10 pages=' + NUMBER + rb' held=0'),
}
# A line that contains any of these must be exactly one of the PROOFS.
CLAIM = re.compile(
    rb'RESIDENT-WAIT|resident-waits\.exe (?:launched|exited)'
    rb'|\] 10: Desktop: .*(?:launched pid|exited status)'
    rb'|\] 10: RBT hive saved|\[PAGER\] snapshots mode=10\b')
# Desktop 11, if there is one, rightly reports that it has no external program.
FATAL = re.compile(
    rb'KERNEL PANIC|\[PANIC\]|\*\*\* system halted'
    rb'|\[PAGER\].*(?:FAIL|failed|denied)'
    rb'|\] killed vector=|#(?:GP|PF|UD|DF|TS|NP|SS|MC)\b[ (]*vector\b'
    rb'|\[NT-ASYNC\]|\[SPLIT\] uncaptured svc|RBT hive .*failed'
    rb'|(?:Desktop|Split) client fault|Desktop client .*(?:ended:|failed)'
    rb'|Desktop: .* failed: |Desktop: .* exited status (?!00000000$)'
    rb'|\] 10: Desktop: no external program|RESIDENT-WAIT.*FAIL')


def require(condition, message):
    if not condition:
        raise ValueError(message)


def number(digits, limit=U64):
    require(len(digits) <= 20 and int(digits) <= limit, f'number out of range: {digits!r}')
    return int(digits)


def parse_phase(body, hz, name, batch, timed):
    match = re.fullmatch(rb'RESIDENT-WAIT: %s samples=%d batch=%d ticks=%s min=%s max=%s nt100=%s' % (
        name.encode(), SAMPLES, batch, NUMBER, NUMBER, NUMBER, NUMBER), body)
    require(match, f'expected the {name} phase: {body!r}')
    ticks, least, most, nt100 = map(number, match.groups())
    # One sample is the least and one is the most; the others lie between them.
    others = SAMPLES - 1
    require(least <= most and others * least + most <= ticks <= least + others * most,
            f'impossible total, min and max: {body!r}')
    require(not timed or (ticks and nt100), f'a clock did not advance: {body!r}')
    return {'name': name, 'samples': SAMPLES, 'batch': batch, 'ticks': ticks,
            'batch_min_ticks': least, 'batch_max_ticks': most, 'nt100': nt100,
            'mean_ns_per_op': ticks * 10**9 / (hz * SAMPLES * batch)}


def parse_markers(bodies):
    """Check the program's lines, as bytes without a log prefix or line ending."""
    bodies = list(bodies)
    require(len(bodies) == len(PHASES) + 2, f'expected {len(PHASES) + 2} markers, found {len(bodies)}')
    begin = BEGIN.fullmatch(bodies[0])
    require(begin, f'expected BEGIN: {bodies[0]!r}')
    hz = number(begin[1])
    require(hz, 'hz is zero')
    phases = [parse_phase(body, hz, *phase) for body, phase in zip(bodies[1:-1], PHASES)]
    require(bodies[-1] == PASS, f'expected PASS: {bodies[-1]!r}')
    return {'hz': hz, 'phases': phases}


def check_log(data):
    """Check a whole serial log, as bytes. Raises ValueError unless everything is proven."""
    pid = markers = generation = pages = None
    bodies = []
    lines = data.split(b'\n')
    for index, line in enumerate(lines, 1):
        line = line.removesuffix(b'\r')
        where = f'line {index}: {line!r}'
        require(not FATAL.search(line), f'guest failure, {where}')
        if not CLAIM.search(line):
            continue
        require(index < len(lines), f'unterminated proof, {where}')
        kind, match = next(((kind, match) for kind, proof in PROOFS.items()
                            if (match := proof.fullmatch(line))), (None, None))
        require(match, f'malformed proof, {where}')
        value = match[1]
        # The launch line and the program's own lines race, but all precede the exit.
        if kind == 'launch':
            require(pid is None and markers is None, f'unexpected launch, {where}')
            pid = number(value, U32)
            require(pid, f'pid is zero, {where}')
        elif kind == 'marker':
            require(markers is None, f'marker after the exit, {where}')
            bodies.append(value)
        elif kind == 'exit':
            require(pid is not None and markers is None, f'unexpected exit, {where}')
            markers = parse_markers(bodies)
        elif kind == 'save':
            if markers is not None and pages is None:
                generation = number(value, U32)  # The last one before retirement counts.
        else:
            require(generation is not None and pages is None, f'unexpected retirement, {where}')
            pages = number(value)
    for proof, seen in (('launch', pid), ('exit', markers), ('hive save after the exit', generation),
                        ('retirement', pages)):
        require(seen is not None, f'missing {proof}')
    return {'pid': pid, 'hive_generation': generation, 'snapshot_pages': pages, **markers}


def main(args):
    if len(args) != 1 or not Path(args[0]).is_absolute():
        print('usage: python3 -IB resident-scene-waits.py ABSOLUTE_SERIAL_LOG > result.json', file=sys.stderr)
        return 2
    try:
        result = check_log(Path(args[0]).read_bytes())
    except (OSError, ValueError) as error:
        print(f'FAIL: resident-waits.exe: {error}', file=sys.stderr)
        return 1
    print(json.dumps(result, indent=2))
    return 0


if __name__ == '__main__':
    sys.exit(main(sys.argv[1:]))

#!/usr/bin/env python3
"""Check the serial log of a finished resident-waits.exe control run on split desktop 10.

    python3 -IB resident-scene-control.py /absolute/serial.log > result.json

The program is resident-scene-control.c, built as resident-waits.exe. This only reads the
log. Exit status is 0 with a JSON result if the whole guest lifecycle is proven, 1 if it is
not, and 2 for bad usage. Nothing is printed to stdout on failure.

The lifecycle check began as a copy of that in resident-scene-waits.py, so that each script
stands alone. The markers differ, and neither script accepts the other program's. This one
also requires the program's one admission, on desktop 10, and then the denial of the GPU to
the same root, since the package has no GPU grant. Both are logged before the program can
run, so they must precede its markers and the launch line. The launch line itself may come
anywhere between those two and the exit, even after every marker.

parse_markers() checks the program's own 131 lines alone, for tests outside the guest.
Sample times are of synthetic operations and include the cost of measuring them: ticks about
one QPC call, cycles two. The "empty" operation shows that cost; it is not subtracted.
Percentiles are nearest-rank, so of 16 samples p50 is the 8th smallest and p95 the largest.

In the result, "samples" has all 128 samples in the order they ran. Their start_tsc and
end_tsc are the guest's TSC as read, as are those of "whole", which bracket every sample.
Their start_qpc is relative to the start of the whole section, and ticks is a QPC duration.
"""
import json
from pathlib import Path
import re
import sys

U32, U64 = (1 << 32) - 1, (1 << 64) - 1
ROUNDS = 16
# Name, and whether QPC must advance over all rounds, in the order of each round.
OPERATIONS = (('empty', False), ('systime', False), ('poll1', False), ('poll2', False),
              ('consume', False), ('handoff', False), ('sleep1', True), ('wait1', True))
MARKERS = 3 + ROUNDS * len(OPERATIONS)
MARKER_LIMIT = 128  # Every marker is shorter, with its line ending.

NUMBER = rb'(0|[1-9][0-9]*)'
BEGIN = re.compile(rb'RESIDENT-CONTROL: BEGIN hz=' + NUMBER)
END = re.compile(rb'RESIDENT-CONTROL: END s=%s e=%s ticks=%s nt100=%s' % ((NUMBER,) * 4))
PASS = b'RESIDENT-CONTROL: PASS'

LOG = rb'\[COMP-LOG\] 10: '
EXE = LOG + rb'Desktop: C:\\ReactOS\\System32\\resident-waits\.exe '
PROOFS = {
    'admission': re.compile(LOG + rb'Desktop: admitted resident-waits\.exe root ' + NUMBER),
    'gpu': re.compile(LOG + rb'Desktop: GPU unavailable for resident-waits\.exe root ' + NUMBER),
    'launch': re.compile(EXE + rb'launched pid ' + NUMBER),
    'marker': re.compile(LOG + rb'(RESIDENT-CONTROL: .*)'),
    'exit': re.compile(EXE + rb'exited status (00000000)'),
    'save': re.compile(LOG + rb'RBT hive saved generation=' + NUMBER + rb' identity=10'),
    'retire': re.compile(rb'\[PAGER\] snapshots mode=10 pages=' + NUMBER + rb' held=0'),
}
# A line that contains any of these must be exactly one of the PROOFS. That rejects the
# markers of resident-scene-waits.c too, and any admission of another program or desktop.
CLAIM = re.compile(
    rb'RESIDENT-|resident-waits\.exe (?:launched|exited|root)'
    rb'|Desktop: (?:admitted|GPU unavailable)'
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
    rb'|\] 10: Desktop: no external program|RESIDENT-.*FAIL')


def require(condition, message):
    if not condition:
        raise ValueError(message)


def number(digits, limit=U64):
    require(len(digits) <= 20 and int(digits) <= limit, f'number out of range: {digits!r}')
    return int(digits)


def summarize(values, scale=1):
    ordered = sorted(values)
    count = len(ordered)

    def rank(percent):
        return ordered[(percent * count + 99) // 100 - 1] * scale

    return {'min': ordered[0] * scale, 'p50': rank(50), 'p95': rank(95),
            'max': ordered[-1] * scale, 'mean': sum(ordered) * scale / count}


def parse_markers(bodies):
    """Check the program's lines, as bytes without a log prefix or line ending."""
    bodies = list(bodies)
    require(len(bodies) == MARKERS, f'expected {MARKERS} markers, found {len(bodies)}')
    for body in bodies:
        require(len(body) + 1 < MARKER_LIMIT, f'marker is too long: {body!r}')
    begin, end = BEGIN.fullmatch(bodies[0]), END.fullmatch(bodies[1])
    require(begin, f'expected BEGIN: {bodies[0]!r}')
    require(end, f'expected END: {bodies[1]!r}')
    require(bodies[-1] == PASS, f'expected PASS: {bodies[-1]!r}')
    hz = number(begin[1])
    require(hz, 'hz is zero')
    whole_start, whole_end, total_ticks, nt100 = map(number, end.groups())
    require(whole_start < whole_end and total_ticks and nt100, f'a clock did not advance: {bodies[1]!r}')
    total_cycles = whole_end - whole_start

    samples = []
    durations = {name: {'ticks': [], 'cycles': []} for name, _ in OPERATIONS}
    expected = ((index, name) for index in range(ROUNDS) for name, _ in OPERATIONS)
    previous_qpc = sampled_ticks = sampled_cycles = 0
    previous_tsc = whole_start
    for body, (index, name) in zip(bodies[2:-1], expected):
        match = re.fullmatch(rb'RESIDENT-CONTROL: %d %s s=%s e=%s q=%s t=%s' % (
            index, name.encode(), *(NUMBER,) * 4), body)
        require(match, f'expected {name} of round {index}: {body!r}')
        start_tsc, end_tsc, start_qpc, ticks = map(number, match.groups())
        require(start_tsc >= whole_start, f'TSC starts before the whole section: {body!r}')
        require(start_tsc >= previous_tsc, f'TSC overlaps the sample before: {body!r}')
        require(end_tsc > start_tsc, f'TSC did not advance during the sample: {body!r}')
        require(end_tsc <= whole_end, f'TSC ends after the whole section: {body!r}')
        require(start_qpc >= previous_qpc, f'sample overlaps the one before: {body!r}')
        previous_tsc, previous_qpc = end_tsc, start_qpc + ticks
        require(previous_qpc <= total_ticks, f'sample ends after the whole section: {body!r}')
        cycles = end_tsc - start_tsc
        sampled_ticks += ticks
        sampled_cycles += cycles
        durations[name]['ticks'].append(ticks)
        durations[name]['cycles'].append(cycles)
        samples.append({'round': index, 'name': name, 'start_tsc': start_tsc, 'end_tsc': end_tsc,
                        'start_qpc': start_qpc, 'ticks': ticks})
    require(len(samples) == ROUNDS * len(OPERATIONS), f'found {len(samples)} samples')
    require(sampled_cycles <= total_cycles, 'samples have more cycles than the whole section')
    for name, timed in OPERATIONS:
        require(not timed or any(durations[name]['ticks']), f'QPC did not advance during {name}')

    ns_per_tick = 10**9 / hz
    qpc_ns, nt_ns = total_ticks * ns_per_tick, nt100 * 100
    return {
        'hz': hz, 'rounds': ROUNDS,
        # The clocks' frequencies are independent: the ratios are reported, not checked.
        'whole': {'start_tsc': whole_start, 'end_tsc': whole_end, 'ticks': total_ticks, 'cycles': total_cycles, 'nt100': nt100,
                  'qpc_ns': qpc_ns, 'nt_ns': nt_ns, 'nt_minus_qpc_ns': nt_ns - qpc_ns,
                  'nt_per_qpc': nt_ns / qpc_ns, 'cycles_per_qpc_second': total_cycles / total_ticks * hz,
                  'sampled_ticks': sampled_ticks, 'sampled_cycles': sampled_cycles},
        'operations': [{'name': name, 'ns': summarize(durations[name]['ticks'], ns_per_tick),
                        'cycle_stats': summarize(durations[name]['cycles'])} for name, _ in OPERATIONS],
        'samples': samples,
    }


def check_log(data):
    """Check a whole serial log, as bytes. Raises ValueError unless everything is proven."""
    root = gpu_root = pid = markers = generation = pages = None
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
        # The admission and then the GPU denial are logged before the program can run. After
        # them the launch line and the program's own lines race, but all precede the exit.
        if kind == 'admission':
            require(root is None, f'duplicate admission, {where}')
            root = number(value, U32)
            require(root, f'root is zero, {where}')
        elif kind == 'gpu':
            require(root is not None and gpu_root is None, f'unexpected GPU denial, {where}')
            gpu_root = number(value, U32)
            require(gpu_root == root, f'GPU denial is not for root {root}, {where}')
        elif kind == 'launch':
            require(gpu_root is not None, f'launch before the admission and GPU denial, {where}')
            require(pid is None and markers is None, f'unexpected launch, {where}')
            pid = number(value, U32)
            require(pid, f'pid is zero, {where}')
        elif kind == 'marker':
            require(gpu_root is not None, f'marker before the admission and GPU denial, {where}')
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
    for proof, seen in (('admission', root), ('GPU denial', gpu_root), ('launch', pid), ('exit', markers),
                        ('hive save after the exit', generation), ('retirement', pages)):
        require(seen is not None, f'missing {proof}')
    return {'pid': pid, 'hive_generation': generation, 'snapshot_pages': pages, **markers}


def main(args):
    if len(args) != 1 or not Path(args[0]).is_absolute():
        print('usage: python3 -IB resident-scene-control.py ABSOLUTE_SERIAL_LOG > result.json', file=sys.stderr)
        return 2
    try:
        result = check_log(Path(args[0]).read_bytes())
    except (OSError, ValueError) as error:
        print(f'FAIL: resident-waits.exe: {error}', file=sys.stderr)
        return 1
    print(json.dumps(result, indent=2, allow_nan=False))
    return 0


if __name__ == '__main__':
    sys.exit(main(sys.argv[1:]))

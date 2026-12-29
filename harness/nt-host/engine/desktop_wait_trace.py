#!/usr/bin/env python3
"""Attribute the time of resident-waits.exe operations to its engine host's [NT-WAIT] spans.

    python3 -IB harness/nt-host/engine/desktop_wait_trace.py /absolute/serial.log > result.json

The log is read once. Its guest section is checked by user/win/d3d9/tests/
resident-scene-control.py, and its host streams here, from the same bytes. Exit status is 0
with JSON, 1 if the evidence is unusable, and 2 for bad usage. Nothing is printed to stdout
on failure. This is a diagnostic: it proves no more about the guest than that checker does.
"""
import json
from pathlib import Path
import re
import runpy
import statistics
import sys

CONTROL = Path(__file__).resolve().parents[3] / 'user/win/d3d9/tests/resident-scene-control.py'
LOG_LIMIT = 256 << 20
I64 = (1 << 63) - 1
KEPT_LIMIT = 512
HZ = 1_000_000

# How many host spans each guest operation must contain, at least.
NEEDED = {'empty': 0, 'systime': 0, 'poll1': 1, 'poll2': 1,
          'consume': 2, 'handoff': 1, 'sleep1': 1, 'wait1': 1}

TAG = b'[NT-WAIT]'
LOST = b'[UART] dropped output'  # The console's marker for a gap in the log.
# The fields of each record, in order, from waitReport in os/usermode.fs. begin and end have
# name=value items. A span has only the values: start and end are raw TSC values, run and *_t
# are TSC ticks, and the others are counts, except pid and seq.
FIELDS = {
    'begin': 'pid per_us kept dropped unfinished'.split(),
    'span': ('pid seq start end switches run yield_n yield_t exec_n exec_t timers '
             'probe_n probe_t prep_n prep_t rpc_n rpc_t poll_n poll_t qpc_n').split(),
    'end': 'pid kept dropped'.split(),
}
RECORDS = {
    kind: re.compile(rb'\[NT-WAIT\] ' + kind.encode() + b''.join(
        b' %s(0|[1-9][0-9]{0,18})' % (b'' if kind == 'span' else field.encode() + b'=') for field in fields))
    for kind, fields in FIELDS.items()}

BUCKETS = ('yield', 'exec', 'probe', 'prep', 'rpc')  # Disjoint. poll is a part of rpc.
COUNTS = {'switches': 'switches', 'yield_count': 'yield_n', 'exec_count': 'exec_n',
          'timer_subset_of_exec_count': 'timers', 'probe_count': 'probe_n',
          'alias_prep_count': 'prep_n', 'rpc_count': 'rpc_n',
          'poll_subset_of_rpc_count': 'poll_n', 'qpc_count': 'qpc_n'}
TIMES = {'scheduled_us': 'run', 'yield_us': 'yield_t', 'exec_us': 'exec_t', 'probe_us': 'probe_t',
         'alias_prep_us': 'prep_t', 'rpc_us': 'rpc_t', 'poll_subset_of_rpc_us': 'poll_t'}

CAVEATS = [
    'Spans are matched to guest operations by raw TSC containment only: this is temporal '
    'correlation, not proof of cause. Log lines are not authenticated.',
    'All times are elapsed, not active CPU time. scheduled_us is the time that the host proc was '
    'scheduled, includes preemption of the VM, and overlaps the other categories.',
    'yield, exec, probe, alias_prep and rpc are disjoint; poll is a part of rpc, and residual is '
    'the rest of host_wall_us. outside_host_spans_us is the rest of tsc_elapsed_us.',
    'QPC durations have 1 us resolution. They and the TSC intervals include measurement cost, '
    'which is not subtracted. p95 is nearest-rank, so of 16 samples it is the maximum.',
    'unfinished=1 means that one last span was open when the host exited, and is not included.',
]


def require(condition, message):
    if not condition:
        raise ValueError(message)


def check_span(span, host):
    wall = span['end'] - span['start']
    require(wall > 0, 'span does not advance')
    require(not host['spans'] or span['start'] >= host['spans'][-1]['end'], 'span overlaps the one before')
    require(sum(span[f'{name}_t'] for name in BUCKETS) <= wall, 'categories exceed the span')
    for name in (*BUCKETS, 'poll'):
        require(span[f'{name}_n'] or not span[f'{name}_t'], f'{name} has time but no count')
    require(span['timers'] <= span['exec_n'], 'more timers than exec')
    require(span['poll_n'] <= span['rpc_n'] and span['poll_t'] <= span['rpc_t'], 'poll exceeds rpc')
    require(span['poll_n'] < span['rpc_n'] or span['poll_t'] == span['rpc_t'], 'every rpc is a poll, but times differ')
    # The host samples the scheduler inside the span, at both ends.
    require(span['run'] <= wall, 'scheduled time exceeds the span')


def parse_trace(data):
    """The complete host streams in a log, as bytes. Rejects any other line that has the tag,
    and a log with a gap anywhere: what is missing may be evidence."""
    require(LOST not in data, 'the serial console dropped output, so the evidence is incomplete')
    hosts, host = {}, None
    lines = data.split(b'\n')
    for index, line in enumerate(lines, 1):
        if TAG not in line:
            continue
        try:
            require(index < len(lines), 'unterminated record')
            line = line.removesuffix(b'\r')
            kind, match = next(((kind, match) for kind, record in RECORDS.items()
                                if (match := record.fullmatch(line))), (None, None))
            require(match, 'malformed record')
            values = dict(zip(FIELDS[kind], map(int, match.groups())))
            require(max(values.values()) <= I64, 'number out of range')
            if kind == 'begin':
                require(host is None, 'begin inside a stream')
                require(values['pid'] not in hosts, 'second stream of one pid')
                require(values['per_us'], 'per_us is zero')
                require(values['kept'] <= KEPT_LIMIT, 'too many spans kept')
                require(not values['dropped'] or values['kept'] == KEPT_LIMIT, 'dropped spans without a full ring')
                require(values['unfinished'] <= 1, 'more than one unfinished span')
                host = {**values, 'spans': []}
                continue
            require(host is not None, f'{kind} outside a stream')
            require(values['pid'] == host['pid'], 'pid differs from the open stream')
            if kind == 'span':
                require(len(host['spans']) < host['kept'], 'more spans than kept')
                require(values['seq'] == host['dropped'] + len(host['spans']) + 1, 'span out of sequence')
                check_span(values, host)
                host['spans'].append(values)
            else:
                require(all(values[name] == host[name] for name in ('kept', 'dropped')), 'end differs from begin')
                require(len(host['spans']) == host['kept'], 'fewer spans than kept')
                hosts[host['pid']], host = host, None
        except ValueError as error:
            # The line itself may hold unrelated guest text, so it is not printed.
            raise ValueError(f'[NT-WAIT] line {index}: {error}') from None
    require(host is None, 'the last [NT-WAIT] stream has no end')
    require(hosts, 'no [NT-WAIT] stream')
    return list(hosts.values())


def attribute(host, samples):
    """The host's spans inside each sample. Raises ValueError unless it covers all of them."""
    spans, position, result = host['spans'], 0, []
    require(spans, 'has no spans')
    require(not host['dropped'] or spans[0]['start'] < samples[0]['start_tsc'],
            'evicted spans that may belong to the guest section')
    for sample in samples:
        start, end = sample['start_tsc'], sample['end_tsc']
        where = f"{sample['name']} of round {sample['round']}"
        while position < len(spans) and spans[position]['end'] <= start:
            position += 1
        inside = []
        while position < len(spans) and spans[position]['start'] < end:
            span = spans[position]
            require(start <= span['start'] and span['end'] <= end,
                    f"span {span['seq']} is only partly inside {where}")
            inside.append(span)
            position += 1
        needed = NEEDED[sample['name']]
        require(len(inside) >= needed, f'{where} contains {len(inside)} spans, needs {needed}')
        result.append(inside)
    return result


def match_host(hosts, samples):
    """The one host that covers the samples, its spans by sample, and why the others do not."""
    matches, others = [], []
    for host in hosts:
        try:
            matches.append((host, attribute(host, samples)))
        except ValueError as error:
            others.append({'pid': host['pid'], 'reason': str(error)})
    reasons = '; '.join(f"pid {other['pid']} {other['reason']}" for other in others)
    require(matches, f'no host matches the guest section: {reasons}')
    require(len(matches) == 1, 'ambiguous hosts: pids ' + ', '.join(str(host['pid']) for host, _ in matches))
    return *matches[0], others


def check_clock(samples, per_us):
    """Require one raw TSC origin that explains every QPC reading, each rounded down to 1 us."""
    above = max(sample['start_tsc'] - (sample['start_qpc'] + 1) * per_us for sample in samples)
    limit = min(sample['end_tsc'] - (sample['start_qpc'] + sample['ticks']) * per_us for sample in samples)
    require(above < limit, f'guest QPC and TSC disagree at {per_us} ticks per us, by {above - limit + 1} ticks')


def measure(samples, spans, per_us):
    def us(ticks):
        return round(ticks / per_us, 3)

    total = {name: sum(span[name] for span in spans) for name in (*COUNTS.values(), *TIMES.values())}
    wall = sum(span['end'] - span['start'] for span in spans)
    elapsed = sum(sample['end_tsc'] - sample['start_tsc'] for sample in samples)
    return {
        'tsc_elapsed_us': us(elapsed), 'outside_host_spans_us': us(elapsed - wall),
        'host_span_count': len(spans), 'host_wall_us': us(wall),
        **{name: us(total[field]) for name, field in TIMES.items()},
        'residual_us': us(wall - sum(total[f'{name}_t'] for name in BUCKETS)),
        **{name: total[field] for name, field in COUNTS.items()},
    }


def summarize(ticks):
    ordered = sorted(ticks)
    return {'total_us': sum(ordered), 'min_us': ordered[0], 'median_us': statistics.median(ordered),
            'p95_us': ordered[(95 * len(ordered) + 99) // 100 - 1], 'max_us': ordered[-1]}


def analyze(hosts, guest):
    require(guest['hz'] == HZ, f"guest QPC runs at {guest['hz']} Hz, not {HZ}")
    samples = guest['samples']
    host, attributed, others = match_host(hosts, samples)
    per_us = host['per_us']
    check_clock(samples, per_us)

    operations = {}
    for name in NEEDED:
        chosen = [(sample, spans) for sample, spans in zip(samples, attributed) if sample['name'] == name]
        operations[name] = {
            'count': len(chosen),
            'qpc_elapsed': summarize([sample['ticks'] for sample, _ in chosen]),
            'totals': measure([sample for sample, _ in chosen],
                              [span for _, spans in chosen for span in spans], per_us),
            'samples': [{'round': sample['round'], 'qpc_elapsed_us': sample['ticks'],
                         **measure([sample], spans, per_us)} for sample, spans in chosen],
        }
    return {
        'host': {'pid': host['pid'], 'tsc_ticks_per_us': per_us, 'kept': host['kept'],
                 'dropped': host['dropped'], 'unfinished': host['unfinished'],
                 'attributed': sum(map(len, attributed))},
        'other_hosts': others,
        'operations': operations,
        'caveats': CAVEATS,
    }


def read_log(path):
    with open(path, 'rb') as log:
        data = log.read(LOG_LIMIT + 1)
    require(len(data) <= LOG_LIMIT, f'log is larger than {LOG_LIMIT} bytes')
    return data


def check_guest(data):
    check_log = runpy.run_path(str(CONTROL))['check_log']
    try:
        return check_log(data)
    except ValueError:
        # Its message quotes the log.
        raise ValueError(f'guest section rejected; run {CONTROL.name} on this log for the reason') from None


def main(args):
    if len(args) != 1 or not Path(args[0]).is_absolute():
        print('usage: python3 -IB desktop_wait_trace.py ABSOLUTE_SERIAL_LOG > result.json', file=sys.stderr)
        return 2
    try:
        data = read_log(args[0])
        output = json.dumps(analyze(parse_trace(data), check_guest(data)), indent=2, allow_nan=False)
    except (OSError, ValueError) as error:
        print(f'FAIL: desktop wait trace: {error}', file=sys.stderr)
        return 1
    print(output)
    return 0


if __name__ == '__main__':
    sys.exit(main(sys.argv[1:]))

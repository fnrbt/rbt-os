#!/usr/bin/env python3
"""Test desktop_wait_trace.py without a guest.

    python3 -IB harness/nt-host/engine/desktop_wait_trace_test.py
    python3 -IB harness/nt-host/engine/desktop_wait_trace_test.py --host-trace FILE

The second form instead checks the output of `desktop_wait_test.sh --trace`, which runs the
real host emitter, with the parser alone.
"""
import contextlib
import importlib.util
import io
import json
from pathlib import Path
import sys
import tempfile
import unittest
from unittest import mock

SPEC = importlib.util.spec_from_file_location('desktop_wait_trace', Path(__file__).with_name('desktop_wait_trace.py'))
trace = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(trace)

NAMES = 'empty systime poll1 poll2 consume handoff sleep1 wait1'.split()
PER_US = 3
ORIGIN = 1000  # Raw TSC at QPC zero.
SPAN = ('[NT-WAIT] span {pid} {seq} {start} {end} {switches} {run} {yield_n} {yield_t} {exec_n} {exec_t} {timers} '
        '{probe_n} {probe_t} {prep_n} {prep_t} {rpc_n} {rpc_t} {poll_n} {poll_t} {qpc_n}\n')
IDLE = dict.fromkeys(('switches run yield_n yield_t exec_n exec_t timers probe_n probe_t prep_n prep_t '
                      'rpc_n rpc_t poll_n poll_t qpc_n').split(), 0)
BUSY = dict(switches=1, run=27, yield_n=1, yield_t=3, exec_n=2, exec_t=6, timers=1, probe_n=1, probe_t=3,
            prep_n=1, prep_t=3, rpc_n=2, rpc_t=9, poll_n=1, poll_t=6, qpc_n=4)


def span(start, end, base=BUSY, **fields):
    return {**base, 'start': start, 'end': end, **fields}


def stream(spans, pid=5, dropped=0, unfinished=0):
    return (f'[NT-WAIT] begin pid={pid} per_us={PER_US} kept={len(spans)} dropped={dropped} unfinished={unfinished}\n'
            + ''.join(SPAN.format(pid=pid, seq=dropped + index, **item) for index, item in enumerate(spans, 1))
            + f'[NT-WAIT] end pid={pid} kept={len(spans)} dropped={dropped}\n').encode()


def guest():
    """Samples of 40 us, 100 us apart: sample i covers TSC 1030 + 300 * i, for 120 ticks."""
    return {'hz': 1000000, 'samples': [
        {'round': index // 8, 'name': NAMES[index % 8], 'start_qpc': 10 + 100 * index, 'ticks': 40,
         'start_tsc': ORIGIN + PER_US * (10 + 100 * index),
         'end_tsc': ORIGIN + PER_US * (50 + 100 * index)} for index in range(128)]}


def host_spans(samples):
    result = []
    for sample in samples:
        start = sample['start_tsc']
        if sample['name'] not in ('empty', 'systime'):
            result.append(span(start + 10, start + 40))
        if sample['name'] == 'consume':
            result.append(span(start + 50, start + 110))
    return result


class Case(unittest.TestCase):
    def setUp(self):
        self.guest = guest()
        self.samples = self.guest['samples']
        self.spans = host_spans(self.samples)

    def rejects(self, message, function, *args):
        with self.assertRaisesRegex(ValueError, message):
            function(*args)

    def analyze(self, *streams):
        return trace.analyze(trace.parse_trace(b''.join(streams)), self.guest)


class Parse(Case):
    def setUp(self):
        super().setUp()
        self.data = stream([span(1100, 1250), span(1400, 1600)])

    def changed(self, old, new, message):
        self.assertIn(old, self.data)
        self.rejects(message, trace.parse_trace, self.data.replace(old, new, 1))

    def test_complete_streams(self):
        for data in (self.data, self.data.replace(b'\n', b'\r\n')):
            data = b'boot\n' + data.replace(b'[NT-WAIT] end', b'unrelated\n[NT-WAIT] end') + stream([], pid=6, unfinished=1)
            first, second = trace.parse_trace(data)
            self.assertEqual([(item['start'], item['end']) for item in first['spans']], [(1100, 1250), (1400, 1600)])
            self.assertEqual((second['pid'], second['spans'], second['unfinished']), (6, [], 1))

    def test_every_truncation(self):
        for size in range(len(self.data)):
            with self.subTest(size=size):
                self.rejects('no .NT-WAIT|unterminated|has no end', trace.parse_trace, self.data[:size])

    def test_malformed_lines(self):
        for old, new in ((b'pid=5', b'pid=05'), (b'pid=5', b'pid=-5'), (b'pid=5', b'pid=+5'), (b'pid=5', b'pid='),
                         (b'pid=5 ', b'pid=5  '), (b'span 5 ', b'span 05 '), (b'span 5 ', b'span -5 '),
                         (b'span 5 ', b'span +5 '), (b'span 5 ', b'span  5 '), (b'span 5 ', b'span 5\t'),
                         (b'span 5 ', b'span pid=5 '), (b'span 5 1 ', b'span 5 0x1 '), (b' 6 4\n', b' 6 4 \n'),
                         (b' 6 4\n', b' 6 4 1\n'), (b' 6 4\n', b' 6\n'), (b' 6 4\n', b' 6 4\r\r\n'),
                         (b'[NT-WAIT] span', b'[NT-WAIT] Span'), (b'[NT-WAIT] end', b'[COMP-LOG] 10: [NT-WAIT] end')):
            with self.subTest(new=new):
                self.changed(old, new, 'malformed')
        self.rejects('malformed', trace.parse_trace, self.data + b'[COMP-LOG] 10: [NT-WAIT] forged\n')

    def test_number_range(self):
        largest = self.data.replace(b' 6 4\n', b' 6 %d\n' % (2**63 - 1), 1)
        self.assertEqual(trace.parse_trace(largest)[0]['spans'][0]['qpc_n'], 2**63 - 1)
        self.changed(b' 6 4\n', b' 6 %d\n' % 2**63, 'out of range')
        self.changed(b' 6 4\n', b' 6 ' + b'9' * 100 + b'\n', 'malformed')
        full = [span(index, index + 1, IDLE) for index in range(512)]
        self.rejects('out of range', trace.parse_trace, stream(full, dropped=2**63 - 1))

    def test_stream_structure(self):
        begin, first, second, end = self.data.splitlines(keepends=True)
        for lines, message in (
                ([begin, second, first, end], 'sequence'), ([begin, first, first, second, end], 'sequence'),
                ([begin, first, end], 'fewer spans'), ([begin, first, second, second, end], 'more spans'),
                ([first, second, end], 'outside'), ([begin, begin, first, second, end], 'inside a stream'),
                ([begin, first, second, end, end], 'outside'), ([self.data, self.data], 'second stream'),
                ([begin, first, stream([], pid=6), second, end], 'inside a stream')):
            with self.subTest(message=message):
                self.rejects(message, trace.parse_trace, b''.join(lines))
        self.changed(b'span 5 ', b'span 6 ', 'pid differs')
        self.changed(b'end pid=5', b'end pid=6', 'pid differs')
        self.changed(b'end pid=5 kept=2', b'end pid=5 kept=1', 'end differs')
        self.changed(b'dropped=0\n', b'dropped=1\n', 'end differs')

    def test_dropped_output(self):
        # Even if every record is there, wherever the gap is.
        lines = self.data.splitlines(keepends=True)
        for index in range(len(lines) + 1):
            with self.subTest(index=index):
                data = b''.join([*lines[:index], b'\r\n[UART] dropped output\r\n', *lines[index:]])
                self.rejects('dropped output', trace.parse_trace, data)

    def test_representative_row(self):
        times = {f'{name}_t': 19_999_999 for name in ('yield', 'exec', 'probe', 'prep', 'rpc', 'poll')}
        counts = {f'{name}_n': 999 for name in ('yield', 'exec', 'probe', 'prep', 'rpc', 'poll', 'qpc')}
        start = 9 * 10**15
        data = stream([span(start, start + 99_999_999, switches=999, run=99_999_999, timers=999, **times, **counts)], pid=127)
        trace.parse_trace(data)
        # With CRLF, below the 248 bytes of a process's console line.
        self.assertLess(max(len(line) + 2 for line in data.splitlines()), 248)

    def test_header_limits(self):
        self.changed(b'per_us=3', b'per_us=0', 'per_us')
        self.changed(b'unfinished=0', b'unfinished=2', 'unfinished')
        self.changed(b'dropped=0', b'dropped=1', 'full ring')
        self.changed(b'kept=2', b'kept=513', 'too many')

    def test_span_contradictions(self):
        for fields, message in (
                ({'end': 1100}, 'advance'), ({'end': 1099}, 'advance'),
                ({'rpc_t': 136}, 'categories exceed'), ({'yield_n': 0}, 'yield has time'),
                ({'poll_n': 0}, 'poll has time'), ({'timers': 3}, 'timers'),
                ({'poll_n': 3}, 'poll exceeds'), ({'poll_t': 10}, 'poll exceeds'),
                ({'poll_n': 2}, 'every rpc is a poll'), ({'run': 151}, 'scheduled')):
            with self.subTest(fields=fields):
                self.rejects(message, trace.parse_trace, stream([{**span(1100, 1250), **fields}]))
        # Exactly at the limits: the categories fill the span, and so does the scheduled time.
        trace.parse_trace(stream([span(1100, 1250, rpc_t=135, run=150)]))
        trace.parse_trace(stream([span(1100, 1250, poll_n=2, poll_t=9)]))

    def test_chronology(self):
        trace.parse_trace(stream([span(100, 200), span(200, 300)]))
        self.rejects('overlaps', trace.parse_trace, stream([span(100, 200), span(199, 300)]))


class Analyze(Case):
    def test_attribution(self):
        for index, sample in enumerate(self.samples[7::8]):
            sample['ticks'] = 40 - index
        outside = [span(100, 900), *self.spans, span(50000, 90000)]
        result = self.analyze(stream(outside, unfinished=1))
        self.assertEqual(result['host'], {'pid': 5, 'tsc_ticks_per_us': 3, 'kept': 114, 'dropped': 0,
                                          'unfinished': 1, 'attributed': 112})
        self.assertEqual(list(result['operations']), NAMES)
        wait = result['operations']['wait1']
        self.assertEqual(wait['count'], 16)
        self.assertEqual(wait['qpc_elapsed'],
                         {'total_us': 520, 'min_us': 25, 'median_us': 32.5, 'p95_us': 40, 'max_us': 40})
        one = {'tsc_elapsed_us': 40, 'outside_host_spans_us': 30, 'host_span_count': 1, 'host_wall_us': 10,
               'scheduled_us': 9, 'yield_us': 1, 'exec_us': 2, 'probe_us': 1, 'alias_prep_us': 1, 'rpc_us': 3,
               'poll_subset_of_rpc_us': 2, 'residual_us': 2, 'switches': 1, 'yield_count': 1, 'exec_count': 2,
               'timer_subset_of_exec_count': 1, 'probe_count': 1, 'alias_prep_count': 1, 'rpc_count': 2,
               'poll_subset_of_rpc_count': 1, 'qpc_count': 4}
        self.assertEqual(wait['totals'], {name: 16 * value for name, value in one.items()})
        self.assertEqual(wait['samples'][3], {'round': 3, 'qpc_elapsed_us': 37, **one})

        consume = result['operations']['consume']['samples'][0]
        self.assertEqual([consume[name] for name in ('host_span_count', 'host_wall_us', 'residual_us', 'rpc_count')],
                         [2, 30, 14, 4])
        empty = result['operations']['empty']['totals']
        self.assertEqual((empty['host_span_count'], empty['host_wall_us'], empty['outside_host_spans_us']), (0, 0, 640))

    def test_missing_spans(self):
        for name in NAMES[2:]:
            sample = next(sample for sample in self.samples if sample['name'] == name)
            spans = list(self.spans)
            spans.remove(span(sample['start_tsc'] + 10, sample['start_tsc'] + 40))
            with self.subTest(name=name):
                self.rejects(f'{name} of round 0 contains', self.analyze, stream(spans))
        self.rejects('has no spans', self.analyze, stream([]))

    def test_partial_overlap(self):
        first, last = self.samples[0], self.samples[-1]
        start, end = first['start_tsc'], first['end_tsc']
        for extra in ((start - 1, start + 1), (end - 1, end + 1), (start - 1, end + 1)):
            with self.subTest(extra=extra):
                self.rejects('partly inside empty', self.analyze, stream([span(*extra, IDLE), *self.spans]))
        self.rejects('partly inside wait1', self.analyze,
                     stream([*self.spans, span(last['end_tsc'] - 1, last['end_tsc'] + 1, IDLE)]))
        # Spans that only touch a sample are outside it, and one may fill it.
        result = self.analyze(stream([span(start - 1, start, IDLE), span(start, end, IDLE),
                                      span(end, end + 1, IDLE), *self.spans]))
        self.assertEqual(result['host']['attributed'], 113)

    def test_evicted_spans(self):
        before = [span(100 + 2 * index, 101 + 2 * index, IDLE) for index in range(400)]
        after = [span(50000 + 2 * index, 50001 + 2 * index, IDLE) for index in range(400)]
        self.assertEqual(self.analyze(stream(before + self.spans, dropped=7))['host']['dropped'], 7)
        self.rejects('evicted', self.analyze, stream(self.spans + after, dropped=7))
        # The guest section may have used the time up to the oldest span that is left.
        at_start = [span(1030, 1031, IDLE), *self.spans, *after[1:]]
        self.rejects('evicted', self.analyze, stream(at_start, dropped=1))

    def test_host_choice(self):
        other = stream([span(100, 900)], pid=6)
        result = self.analyze(other, stream(self.spans))
        self.assertEqual(result['host']['pid'], 5)
        self.assertEqual([host['pid'] for host in result['other_hosts']], [6])
        # A host that kept nothing is reported, and does not prevent the match.
        for streams in ((stream([], pid=6), stream(self.spans)), (stream(self.spans), stream([], pid=6))):
            result = self.analyze(*streams)
            self.assertEqual((result['host']['pid'], result['other_hosts']), (5, [{'pid': 6, 'reason': 'has no spans'}]))
        self.rejects('ambiguous.*5, 6', self.analyze, stream(self.spans), stream(self.spans, pid=6))
        # Two halves in different hosts are not one match.
        self.rejects('no host', self.analyze, stream(self.spans[:56]), stream(self.spans[56:], pid=6))

    def test_clock(self):
        self.samples[0]['start_tsc'] += 2  # Exactly one origin is left.
        trace.check_clock(self.samples, PER_US)
        self.samples[0]['start_tsc'] += 1
        self.rejects('disagree', trace.check_clock, self.samples, PER_US)
        self.rejects('disagree', self.analyze, stream(self.spans))
        for rate in (PER_US - 1, PER_US + 1):
            self.rejects('disagree', trace.check_clock, guest()['samples'], rate)
        self.guest['hz'] = 10000000
        self.rejects('Hz', self.analyze, stream(self.spans))


def guest_log(samples, gpu_root=7):
    """The guest section of a serial log that has these samples, for the real checker."""
    desktop = '[COMP-LOG] 10: Desktop: '
    program = desktop + 'C:\\ReactOS\\System32\\resident-waits.exe '
    marker = '[COMP-LOG] 10: RESIDENT-CONTROL: '
    return ''.join(line + '\r\n' for line in (
        desktop + 'admitted resident-waits.exe root 7',
        desktop + f'GPU unavailable for resident-waits.exe root {gpu_root}',
        program + 'launched pid 9',
        marker + 'BEGIN hz=1000000',
        marker + f'END s={ORIGIN} e={ORIGIN + PER_US * 12800} ticks=12800 nt100=128000',
        *(marker + '{round} {name} s={start_tsc} e={end_tsc} q={start_qpc} t={ticks}'.format(**sample)
          for sample in samples),
        marker + 'PASS',
        program + 'exited status 00000000',
        '[COMP-LOG] 10: RBT hive saved generation=3 identity=10',
        '[PAGER] snapshots mode=10 pages=4 held=0')).encode()


class Command(Case):
    def run_main(self, data):
        output, errors = io.StringIO(), io.StringIO()
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory, 'serial.log')
            path.write_bytes(data)
            with contextlib.redirect_stdout(output), contextlib.redirect_stderr(errors):
                status = trace.main([str(path)])
        return status, output.getvalue(), errors.getvalue()

    def test_success_is_json(self):
        data = stream(self.spans)
        with mock.patch.object(trace, 'check_guest', return_value=self.guest) as check:
            status, output, errors = self.run_main(data)
        check.assert_called_once_with(data)
        self.assertEqual((status, errors, json.loads(output)['host']['pid']), (0, '', 5))

    def test_real_guest_checker_rejects_a_host_trace_alone(self):
        status, output, errors = self.run_main(stream(self.spans))
        self.assertEqual((status, output), (1, ''))
        self.assertIn('guest section rejected', errors)

    def test_real_guest_checker_validates_the_root(self):
        host = stream(self.spans)
        status, output, errors = self.run_main(guest_log(self.samples) + host)
        self.assertEqual((status, errors), (0, ''))
        self.assertEqual(json.loads(output)['host']['attributed'], 112)
        status, output, errors = self.run_main(guest_log(self.samples, gpu_root=8) + host)
        self.assertEqual((status, output), (1, ''))
        self.assertIn('guest section rejected', errors)

    def test_dropped_output_is_unusable(self):
        data = guest_log(self.samples) + stream(self.spans) + b'\r\n[UART] dropped output\r\n'
        status, output, errors = self.run_main(data)
        self.assertEqual((status, output), (1, ''))
        self.assertIn('dropped output', errors)

    def test_failures_do_not_quote_the_log(self):
        for data in (b'[NT-WAIT] private\n', stream(self.spans) + b'RESIDENT-CONTROL: private\n'):
            status, output, errors = self.run_main(data)
            self.assertEqual((status, output), (1, ''))
            self.assertNotIn('private', errors)

    def test_log_limit(self):
        with mock.patch.object(trace, 'LOG_LIMIT', 10):
            self.assertIn('larger', self.run_main(b'x' * 11)[2])

    def test_usage(self):
        for args in ([], ['serial.log'], ['/a', '/b']):
            with contextlib.redirect_stderr(io.StringIO()):
                self.assertEqual(trace.main(args), 2)


# What example() in desktop_wait_test.fsx did. Spans have no labels, so check every field.
HOST_TRACE = [
    dict(pid=5, seq=1, start=1100, end=1250, switches=1, run=120, yield_n=1, yield_t=20, exec_n=2, exec_t=50, timers=1,
         probe_n=1, probe_t=5, prep_n=2, prep_t=15, rpc_n=1, rpc_t=50, poll_n=1, poll_t=50, qpc_n=1),
    dict(pid=5, seq=2, start=1400, end=1600, switches=0, run=170, yield_n=0, yield_t=0, exec_n=1, exec_t=60, timers=0,
         probe_n=0, probe_t=0, prep_n=1, prep_t=10, rpc_n=2, rpc_t=100, poll_n=1, poll_t=70, qpc_n=0)]


def check_host_trace(path):
    try:
        host, = trace.parse_trace(trace.read_log(path))
        actual = (host['pid'], host['per_us'], host['dropped'], host['spans'])
        trace.require(actual == (5, 3, 0, HOST_TRACE), f'unexpected stream: {actual}')
    except (OSError, ValueError) as error:
        raise SystemExit(f'FAIL: host trace: {error}')
    print('PASS: host trace')


if __name__ == '__main__':
    if sys.argv[1:2] == ['--host-trace'] and len(sys.argv) == 3:
        check_host_trace(sys.argv[2])
    else:
        unittest.main()

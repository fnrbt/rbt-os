#!/usr/bin/env python3
"""Validate the serial.log of one sxsprobe.exe run. This launches nothing.

    python3 -IB harness/nt-host/engine/sxs_probe.py [--expect-missing] SERIAL_LOG

By default the log must hold the positive evidence, and exit status 0. With
--expect-missing it must hold the missing-assembly control, and exit status 2:
that is valid evidence, but only of the control, so it is not "positive".

The number in "[COMP-LOG] 10: " is the desktop instance, not a process ID. The
probe runs on desktop 10 alone, so its evidence may come from no other instance.

Prints one JSON object. Exits with 0 if the log is the expected evidence, 1 if
not, and 2 for an unreadable log or bad arguments. Unrelated lines are ignored,
but any that mentions the probe must be a known line in its proper place.
"""
import argparse
import hashlib
import io
import json
from pathlib import Path
import re
import sys

APP = 'C:\\ReactOS\\System32\\sxsprobe.exe'
START = ('[SXS] BEGIN', '[SXS] 7.0 rejected 14001')
MARKERS = {
    'positive': (*START, '[SXS] 5.82.2600.2982 SysListView32 comctl32.dll policy=none',
                 '[SXS] 6.0.2600.2982 6.0.2600.2982!SysListView32 comctl32.dll policy=none', '[SXS] PASS'),
    'missing-control': (*START, '[SXS] 5.82 missing 14001', '[SXS] 6.0 missing 14001', '[SXS] MISSING'),
}
STATUS = {'positive': '00000000', 'missing-control': '00000002'}
PROVES = {
    'positive': 'In one run on desktop 10, sxsprobe.exe reported that assembly version 7.0 was rejected with 14001, '
                'that assembly version 5.82.2600.2982 maps class SysListView32 to SysListView32 in comctl32.dll, and '
                'that assembly version 6.0.2600.2982 maps it to 6.0.2600.2982!SysListView32 in comctl32.dll, both '
                'with policy=none. It then exited with status 0.',
    'missing-control': 'In one run on desktop 10, sxsprobe.exe reported that assembly versions 7.0, 5.82 and 6.0 all '
                       'failed with 14001, then exited with status 2. This is only the negative control: it does not '
                       'show that any side-by-side assembly works.',
}
NOT_PROVEN = (
    'This is evidence, not an approval of the feature or the system.',
    'The versions are assembly versions. The file version of comctl32.dll itself differs, and is not shown.',
    'The log is text: it does not authenticate itself, the probe binary, its AMD64 architecture or the engine build.',
    'The versions, classes and policy are what the probe reported, not independently observed.',
    'Nothing is shown about rendering, interactive programs, other classes, assemblies or manifests.',
)

NUMBER = '([1-9][0-9]*)'
LINE = re.compile(r'\[COMP-LOG\] ([0-9]+): (.*)')
# Whatever may be probe evidence, however damaged.
RELATED = re.compile(r'\[SXS|SXS\]|\[SX?$|sxsprobe\.exe|COMP-LOG.*sxsprobe', re.IGNORECASE)
# Each event, the one that must precede it, and its text. The launch may be
# logged anywhere between the admission and the exit, even among the markers.
EVENTS = {
    'launch request': (None, re.compile(re.escape(f'Desktop: {APP} noninteractive, launching without a console'))),
    'admission': ('launch request', re.compile(rf'Desktop: admitted sxsprobe\.exe root {NUMBER}')),
    'GPU line': ('admission', re.compile(rf'Desktop: GPU unavailable for sxsprobe\.exe root {NUMBER}')),
    'launch': ('admission', re.compile(re.escape(f'Desktop: {APP} launched pid ') + NUMBER)),
    'exit': ('launch', re.compile(re.escape(f'Desktop: {APP} exited status ') + '([0-9a-f]{8})')),
}
BOOT = '[COMP-LOG] 10: Desktop: Win32 client started'
FAILED = re.compile(r'KERNEL PANIC|\[PANIC\]|\*\*\* system halted|\[PAGER\].*(?:FAIL|failed)|RBT hive .*failed'
                    r'|(?:Desktop|Split) client fault|Desktop client .* ended: fault|\[SPLIT\] uncaptured svc'
                    r'|\] 1[01]: Desktop: .* failed: [0-9]|\] 10: Desktop: no external program')
OTHER = re.compile(r'\] 1[01]: Desktop: .* (?:launched pid|exited status)')


class Invalid(Exception):
    """The log is not the expected evidence."""


def validate(data, mode='positive'):
    """The facts of the one run in data. Raises Invalid with the first problem."""
    expected = MARKERS[mode]
    seen = {}  # The boot and each event, to its number if it has one.
    markers = 0

    def reject(problem):
        raise Invalid(f'line {number}: {problem}: {line[:200]!r}')

    # Only a line feed ends a line, and Latin-1 accepts any byte.
    for number, raw in enumerate(io.BytesIO(data), 1):
        line = raw.decode('latin-1').removesuffix('\n').removesuffix('\r')
        related = RELATED.search(line)
        if not raw.endswith(b'\n'):
            if related or line == BOOT or FAILED.search(line) or OTHER.search(line):
                reject('the last line is cut off')
            break
        if line == BOOT:
            if seen:
                reject('desktop 10 started again, or after probe evidence, so the log mixes runs')
            seen['boot'] = None
            continue
        if FAILED.search(line):
            reject('guest failure')
        if not related:
            if OTHER.search(line):
                reject('another program ran, so the log mixes runs')
            continue
        match = LINE.fullmatch(line)
        if not match:
            reject('malformed probe evidence')
        instance, text = match.groups()
        if instance != '10':
            reject('probe evidence from another instance than desktop 10')

        if text.startswith('[SXS]'):
            if text.startswith('[SXS] FAIL'):
                reject('the probe reported a failure')
            if 'admission' not in seen:
                reject('probe marker before the admission')
            if 'exit' in seen:
                reject('probe marker after the exit')
            if markers == len(expected) or text != expected[markers]:
                if text in expected:
                    reject('missing, repeated or reordered probe marker')
                for other, known in MARKERS.items():
                    if text in known:
                        reject(f'this is {other} evidence, but {mode} evidence was expected')
                reject('unknown probe marker')
            markers += 1
            continue

        for event, (needs, pattern) in EVENTS.items():
            found = pattern.fullmatch(text)
            if found:
                break
        else:
            reject('malformed or unknown probe evidence')
        if event in seen:
            reject(f'repeated {event}')
        if 'exit' in seen:
            reject(f'{event} after the exit')
        if needs and needs not in seen:
            reject(f'{event} before the {needs}')
        value = found[1] if pattern.groups else None
        if event == 'GPU line' and value != seen['admission']:
            reject(f'the admitted root is {seen["admission"]}')
        if event == 'exit':
            if value != STATUS[mode]:
                reject(f'{mode} evidence needs exit status {STATUS[mode]}')
            if markers != len(expected):
                reject(f'exit before {expected[markers]!r}')
        seen[event] = value

    # The exit needs every other required line.
    if 'exit' not in seen:
        raise Invalid('no exit of sxsprobe.exe: the run is absent or incomplete')
    return {'root': int(seen['admission']), 'pid': int(seen['launch']), 'exit_status': seen['exit'],
            'markers': expected}


class Parser(argparse.ArgumentParser):
    def error(self, message):
        raise ValueError(message)


def main():
    parser = Parser(add_help=False, allow_abbrev=False)
    parser.add_argument('--expect-missing', action='store_true')
    parser.add_argument('log', metavar='SERIAL_LOG', type=Path)
    result = {'valid': False, 'positive': False}
    try:
        args = parser.parse_args()
        mode = 'missing-control' if args.expect_missing else 'positive'
        result['expected'] = mode
        data = args.log.read_bytes()
        result['log_sha256'] = hashlib.sha256(data).hexdigest()
        result['evidence'] = validate(data, mode)
        result.update(valid=True, positive=mode == 'positive', proves=PROVES[mode], not_proven=NOT_PROVEN)
        code = 0
    except Invalid as error:
        result['reason'] = str(error)
        code = 1
    except (OSError, ValueError) as error:
        result['reason'] = f'cannot validate: {error}'
        code = 2
    print(json.dumps(result, indent=2))
    return code


if __name__ == '__main__':
    sys.exit(main())

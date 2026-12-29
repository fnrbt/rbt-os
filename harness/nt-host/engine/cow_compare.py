#!/usr/bin/env python3
"""Compare coworacle.exe on CowFs with its genuine NTFS reference.

    python3 cow_compare.py reference.txt cowfs-serial.log coworacle.exe

reference.txt comes from cow_reference.ps1 (format 2), and coworacle.exe is the
program that both runs used. The log is the engine's serial output, where the
lines follow "[COMP-LOG] <mode>: ", or the program's own output. Other lines in
the log are ignored, but any that mentions COWDIFF, COWINFO or COWMETA must be
a well-formed line of one transcript.

Exits with 0 only if a complete CowFs transcript equals the reference, 1 if not,
and 2 for an unusable reference, program or argument. Differences are listed
even if the log is incomplete. The log does not say which program ran: a changed
one is noticed only by its keys and results.
"""
import argparse
import hashlib
from pathlib import Path
import re
import sys

CATEGORIES = ('disposition', 'win32', 'eof', 'metadata', 'sharing', 'deletion',
              'link', 'stream', 'lock', 'notify', 'sparse', 'mapping')

HEX = r'(?:0|[1-9a-f][0-9a-f]{0,15})'
LINE = re.compile(r'(?:\[COMP-LOG\] ([0-9]+): )?(COW(?:DIFF|INFO) .*)')
OBSERVATION = re.compile(rf'COWDIFF ([A-Za-z0-9_]+(?:\.[A-Za-z0-9_]+)+)((?: {HEX}){{1,16}})')
VOLUME = re.compile(rf'COWINFO volume((?: {HEX}){{1,8}})')
MARKER = re.compile(r'COW(?:DIFF|INFO|META)')
META = re.compile(r'COWMETA format=2\n'
                  r'COWMETA windows_version=[0-9]+\.[0-9]+\.[0-9]+\n'
                  r'COWMETA process_arch=x64\n'
                  r'COWMETA filesystem=NTFS\n'
                  r'COWMETA root=local\n'
                  r'COWMETA exe_sha256=([0-9a-f]{64})\n'
                  r'COWMETA transcript_sha256=([0-9a-f]{64})\n'
                  r'COWMETA transcript_lines=([1-9][0-9]*)\n'
                  r'COWMETA genuine_windows=operator-attested\n')


class Invalid(Exception):
    """The reference or the program cannot be used."""


def utf16(name):
    """The fields that the program prints for a file system's name."""
    return ' '.join(f'{ord(c):x}' for c in name)


class Transcript:
    """The observations in some text, and everything wrong with its form."""

    def __init__(self, data, filesystem, noise):
        self.values = {}  # Key to fields, in order. The first of a repeated key.
        self.problems = []
        volumes, sources, records, ended = [], set(), 0, False
        # Latin-1 accepts any byte, and only a line feed ends a line.
        *lines, tail = data.decode('latin-1').split('\n')
        if tail and (not noise or MARKER.search(tail)):
            self.problems.append(f'the last line is cut off: {tail[:200]!r}')
        for number, line in enumerate(lines, 1):
            if noise:
                if not MARKER.search(line):
                    continue
                line = line.rstrip('\r')
            match = LINE.fullmatch(line)
            text = match[2] if match else ''
            observation, volume = OBSERVATION.fullmatch(text), VOLUME.fullmatch(text)
            if not (observation or volume or text == 'COWDIFF END'):
                self.problems.append(f'line {number} is malformed: {line[:200]!r}')
                continue
            records += 1
            sources.add(match[1])
            if ended:
                self.problems.append(f'line {number} is after COWDIFF END: {text!r}')
            if observation:
                key, fields = observation[1], observation[2][1:]
                if (records == 1) != (key == 'root.create'):
                    self.problems.append(f'line {number}: root.create must be first, and only there')
                if key in self.values:
                    self.problems.append(f'line {number} repeats {key}: {fields}')
                else:
                    self.values[key] = fields
            elif volume:
                volumes.append(volume[1][1:])
                if records != 2:
                    self.problems.append(f'line {number}: COWINFO volume must follow root.create')
            else:
                ended = True
        if not ended:
            self.problems.append('no COWDIFF END: the transcript is incomplete')
        if len(sources) > 1:
            self.problems.append('the lines come from more than one source')
        if volumes != [utf16(filesystem)]:
            names = [''.join(chr(int(c, 16) & 0xffff) for c in v.split()) for v in volumes]
            self.problems.append(f'the volume must be {filesystem!r} once, not {names!a}')
        if not noise and sources - {None}:
            self.problems.append('these are lines of an engine log')


def read_reference(data, exe):
    """The transcript in a reference that cow_reference.ps1 could have written."""
    match = META.match(data.decode('latin-1'))
    if not match:
        raise Invalid('it does not start with the metadata of an attested format 2 reference')
    body = data[match.end():]
    if hashlib.sha256(exe).hexdigest() != match[1]:
        raise Invalid('it was recorded with another coworacle.exe')
    if hashlib.sha256(body).hexdigest() != match[2]:
        raise Invalid('transcript_sha256 does not match')
    if body.count(b'\n') != int(match[3]):
        raise Invalid('transcript_lines does not match')
    transcript = Transcript(body, 'NTFS', noise=False)
    if transcript.problems:
        raise Invalid('; '.join(transcript.problems))
    if transcript.values['root.create'] != '0 0 2':
        raise Invalid('root.create did not make a new directory')
    done = {key: fields for key, fields in transcript.values.items() if key.endswith('.done')}
    if done != {f'{category}.done': '1' for category in CATEGORIES}:
        raise Invalid(f'not exactly the {len(CATEGORIES)} known categories finished')
    return transcript


def compare(reference, cowfs):
    """One line for each difference, in the reference's order, then the extra keys."""
    lines = []
    for key, fields in reference.values.items():
        other = cowfs.values.get(key)
        if other is None:
            lines.append(f'MISSING {key}: NTFS {fields}')
        elif other != fields:
            lines.append(f'DIFFERS {key}: NTFS {fields} | CowFs {other}')
    lines += [f'EXTRA {key}: CowFs {fields}' for key, fields in cowfs.values.items()
              if key not in reference.values]
    if not lines and list(reference.values) != list(cowfs.values):
        lines.append('ORDER: the same keys and fields, but in another order')
    return lines


def main():
    parser = argparse.ArgumentParser(description='Compare coworacle.exe on CowFs with its NTFS reference.')
    parser.add_argument('reference', type=Path, help='reference.txt of cow_reference.ps1')
    parser.add_argument('log', type=Path, help="the engine's serial log, or the program's output")
    parser.add_argument('exe', type=Path, help='the coworacle.exe that both runs used')
    args = parser.parse_args()
    try:
        data, log, exe = (path.read_bytes() for path in (args.reference, args.log, args.exe))
        reference = read_reference(data, exe)
    except OSError as error:
        print(f'cow_compare.py: {error}', file=sys.stderr)
        return 2
    except Invalid as error:
        print(f'cow_compare.py: bad reference {args.reference}: {error}', file=sys.stderr)
        return 2

    cowfs = Transcript(log, 'CowFs', noise=True)
    differences = compare(reference, cowfs)
    for problem in cowfs.problems:
        print(f'INVALID log: {problem}')
    for line in differences:
        print(line)
    if cowfs.problems or differences:
        print(f'FAIL: {len(differences)} differences and {len(cowfs.problems)} problems with the log, '
              f'for {len(reference.values)} reference keys')
        return 1
    print(f'PASS: CowFs equals NTFS for all {len(reference.values)} keys')
    return 0


if __name__ == '__main__':
    sys.exit(main())

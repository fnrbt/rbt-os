#!/usr/bin/env python3
"""Heuristic OS architecture ratchet; compare explicit paths in two source trees.

Example: python3 scripts/check_architecture.py --base ../base --work . lib/protocols/fwclient.fs
Use --report ROOT FILE... to inventory all matches. Findings are candidates, not
proof of a violation: bootstrap/kernel mechanisms and scoped discovery can be
legitimate. No source suppression or file allowlist is supported. This is not
an F# parser or a type/authority/taint checker; review the entire changed path.
"""
import argparse
from collections import Counter
from pathlib import Path, PurePosixPath
import re
import sys

# Known ambient entry points, not every operation whose name happens to contain Find.
LOOKUP_WORD = re.compile(r'\b(?:fwsvcRing|partFind(?:Name)?|pciFind(?:Id|Class)|procBlockOf|ipcProcOf)\b')
GLOBAL = re.compile(r'^(?:let|and)\s+(?:(?:private|internal|public|rec)\s+)*(?:mutable\s+\w+|\w+\s*(?::[^=]+)?=\s*(?:Array\.(?:create|zeroCreate|init)|ResizeArray\b|Dictionary\b|ref\b))')
ADDRESS = re.compile(r'\b\w*(?:addr(?:ess)?|phys|iova|dma|ptr)\w*\s*:\s*(?:u?int(?:32|64)?|nativeint|unativeint)\b(?!\s*<)', re.I)
RAW_IPC = re.compile(r'\b(?:ringTryWriteWake|ringWrite|ringSendBuf|msgPayloadK|kWrPtr|kRdPtr)\b')


def code_lines(text):
    """Mask nested F# comments and ordinary strings, preserving offsets/newlines."""
    out = []
    i = depth = 0
    string = False
    while i < len(text):
        c = text[i]
        pair = text[i:i+2]
        if depth:
            if pair == '(*': depth += 1; out.extend('  '); i += 2; continue
            if pair == '*)': depth -= 1; out.extend('  '); i += 2; continue
            out.append('\n' if c == '\n' else ' '); i += 1; continue
        if string:
            if c == '\n': out.append('\n'); string = False; i += 1; continue
            if c == '\\' and i + 1 < len(text): out.extend('  '); i += 2; continue
            if c == '"': string = False
            out.append(' '); i += 1; continue
        if pair == '//':
            end = text.find('\n', i)
            if end < 0: out.extend(' ' * (len(text) - i)); break
            out.extend(' ' * (end - i)); i = end; continue
        if pair == '(*': depth = 1; out.extend('  '); i += 2; continue
        if c == '"': string = True; out.append(' '); i += 1; continue
        out.append(c); i += 1
    return ''.join(out).splitlines()


def scan(text):
    findings = []
    for line_no, line in enumerate(code_lines(text), 1):
        stripped = line.strip()
        # F# modules in this tree use top-level column zero. Nested modules and
        # object mutation through an immutable global need manual review.
        rules = []
        if line and not line[0].isspace() and GLOBAL.search(line): rules.append('global-state')
        # Definitions are not lookup calls.
        if LOOKUP_WORD.search(line) and not re.match(r'^\s*let\s+(?:private\s+)?(?:fwsvcRing|partFind(?:Name)?|pciFind(?:Id|Class)|procBlockOf|ipcProcOf)\b', line): rules.append('ambient-lookup')
        if ADDRESS.search(line): rules.append('untyped-address')
        if RAW_IPC.search(line) and not re.match(r'^\s*let\s+(?:private\s+)?(?:ringTryWriteWake|ringWrite|ringSendBuf|msgPayloadK|kWrPtr|kRdPtr)\b', line): rules.append('raw-ipc-review')
        # Normalized source, rather than line numbers, survives inserted lines;
        # duplicates are counted so repeated additions are not hidden.
        for rule in rules:
            findings.append((rule, ' '.join(stripped.split()), line_no))
    return findings


def checked_path(root, name, missing_ok):
    path = PurePosixPath(name)
    if path.is_absolute() or not path.parts or any(p in ('.', '..') for p in path.parts) or path.suffix != '.fs':
        raise ValueError(f'expected a relative .fs path: {name}')
    target = root.joinpath(*path.parts)
    if not target.resolve().is_relative_to(root.resolve()):
        raise ValueError(f'path escapes root: {name}')
    if not target.is_file():
        if missing_ok and not target.exists(): return ''
        raise ValueError(f'missing file: {target}')
    return target.read_text(encoding='utf-8')


def main(argv=None):
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    group = p.add_mutually_exclusive_group(required=True)
    group.add_argument('--base', type=Path, help='baseline source tree')
    group.add_argument('--report', type=Path, help='inventory source tree')
    p.add_argument('--work', type=Path, help='work source tree (required with --base)')
    p.add_argument('files', nargs='+', help='explicit paths relative to both roots')
    a = p.parse_args(argv)
    if (a.base is None) != (a.work is None): p.error('--base and --work must be supplied together')
    if len(set(a.files)) != len(a.files): p.error('duplicate file path')
    root = a.report if a.report is not None else a.work
    if not root.is_dir() or (a.base is not None and not a.base.is_dir()): p.error('roots must be directories')
    total = 0
    try:
        for name in a.files:
            if a.base is not None:
                before = checked_path(a.base, name, True)
                after = checked_path(root, name, True)
                if not (a.base / name).is_file() and not (root / name).is_file():
                    raise ValueError(f'missing from both roots: {name}')
            else:
                before = ''
                after = checked_path(root, name, False)
            work = scan(after)
            old = Counter((rule, text) for rule, text, _ in scan(before))
            added = Counter((rule, text) for rule, text, _ in work) - old
            for rule, text, line in work:
                key = (rule, text)
                if added[key]:
                    print(f'{name}:{line}: {rule}: {text}')
                    added[key] -= 1
                    total += 1
    except (OSError, UnicodeError, ValueError) as e:
        print(f'architecture lint: {e}', file=sys.stderr)
        return 2
    print(f'architecture lint: {len(a.files)} explicit files, {total} ' + ('candidates' if a.report else 'new candidates'))
    return int(a.report is None and total != 0)


if __name__ == '__main__':
    sys.exit(main())

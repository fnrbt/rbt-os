#!/usr/bin/env python3
"""Deadline opacity lint (track RC; OS layer v1 README "OPAQUE VALUE TYPES").
Outside os/time.fs a Deadline (int64<deadline>) may only be passed to, stored, or returned from
time.fs functions: never unwrapped, forged, used in arithmetic or compared directly.
Rules, per non-comment line of each file given (time.fs is skipped):
  D1  the token <deadline> appears (forging or annotating with the raw measure; use the Deadline alias);
  D2  a deadline-valued name is unwrapped: int64 X / int X / float X / uint64 X / X * ... etc.;
  D3  a deadline-valued name is an operand of + - * / % < > <= >= = <> or compare/max/min.
Deadline-valued names: bound by let/let mutable/<- from deadlineInUs/deadlineInMs/deadlineNext/deadlineNever
(or a field/param annotated `: Deadline`). Heuristic by design; exceptions go through RC."""
import re, sys
SRC = r'deadline(InUs|InMs|Next|Never)\b'
OPS = r'(\+|-(?!>)|\*|/|%|<=|>=|<>|(?<![<-])<(?![-<])|(?<![-<>])>(?!>)|(?<![<>!:=])=(?!=))'
fails = []
for path in sys.argv[1:]:
    if path.endswith('/time.fs') or path == 'os/time.fs':
        continue
    try:
        lines = open(path, encoding='utf-8', errors='replace').read().split('\n')
    except OSError:
        continue
    code = [re.sub(r'//.*$', '', l) for l in lines]
    code = [re.sub(r'"(\\.|[^"\\])*"', '""', l) for l in code]
    names = set()
    for l in code:
        for m in re.finditer(r'\blet\s+(?:mutable\s+)?([A-Za-z_][A-Za-z0-9_\']*)\s*(?::\s*Deadline\s*)?=\s*' + SRC, l):
            names.add(m.group(1))
        for m in re.finditer(r'\b([A-Za-z_][A-Za-z0-9_\']*)\s*<-\s*' + SRC, l):
            names.add(m.group(1))
        for m in re.finditer(r'\b([A-Za-z_][A-Za-z0-9_\']*)\s*:\s*Deadline\b', l):
            names.add(m.group(1))
    for i, l in enumerate(code, 1):
        if '<deadline>' in l:
            fails.append(f'{path}:{i}: D1 raw <deadline> measure outside time.fs')
        for n in names:
            q = re.escape(n)
            if re.search(r'\b(int64|int|float|uint64|uint32|decimal)\s+\(?\s*' + q + r'\b', l):
                fails.append(f'{path}:{i}: D2 unwraps deadline {n}')
            elif re.search(r'\b(compare|max|min)\b[^\n]*\b' + q + r'\b', l):
                fails.append(f'{path}:{i}: D3 compares deadline {n}')
            else:
                # operand: NAME followed by an operator, or an operator followed by NAME (ignoring `let NAME =`, `NAME <-`)
                after = re.search(r'(?<![.\w])' + q + r'\s*' + OPS + r'\s*\S', l)
                before = re.search(OPS + r'\s*' + q + r'\b', l)
                if after and re.search(r'\blet\s+(mutable\s+)?' + q + r'\s*(:\s*\w+\s*)?=', l):
                    after = None
                if before and re.search(r'(<-|\blet\s+(mutable\s+)?\w+\s*(:\s*\w+\s*)?=)\s*' + q + r'\s*$', l):
                    before = None  # plain copy: x <- d / let e = d
                if after or before:
                    fails.append(f'{path}:{i}: D3 arithmetic/comparison on deadline {n}')
for f in fails:
    print('FAIL ' + f)
sys.exit(1 if fails else 0)

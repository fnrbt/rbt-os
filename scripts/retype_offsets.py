#!/usr/bin/env python3
"""retype_offsets.py (track RC, RC.22): mechanical rewrite of KPtr byte offsets to int<bytes>.
Since RC.22 the addr.fs accessors take typed offsets (the user's units rule; one API, no plain-int twins):
  kRd8/16/32/64, kWr8/16/32/64, kRdPtr, kWrPtr, kAdd, kXchg64   offset : int<bytes>    (2nd argument)
  kAddL                                                          offset : int64<bytes>  (2nd argument)
  kZero k n / kCopy dst src n                                    n      : int<bytes>    (last argument)
Usage: scripts/retype_offsets.py [--check|--lint] FILE...
  --lint (used by check_hw_abstraction.sh): report only certain cases, untyped integer LITERAL offsets (PLAIN).
  An expression may already carry <bytes> (the script can't see types), so it is never a lint finding; FCS checks it.
  rewrites in place (--check: only report). A literal becomes 12<bytes>; an expression E becomes (E * 1<bytes>)
  and is LISTED for review: if E already carries <bytes>, the compiler rejects it (int<bytes^2>) -- drop the
  "* 1<bytes>" then; better still, give E's variables the <bytes> unit at their source.
  Negative literals are parenthesised: (-4<bytes>). kDiff now returns int64<bytes>: compare it with 0L<bytes>
  (FCS reports the mismatch; the script does not rewrite comparisons). Calls whose arguments
  span lines, or partial applications, are listed as MANUAL. Exit 1 when anything is listed."""
import re, sys

FN2 = {'kRd8','kRd16','kRd32','kRd64','kWr8','kWr16','kWr32','kWr64','kRdPtr','kWrPtr','kAdd','kXchg64'}
FN2L = {'kAddL'}
FNLAST = {'kZero': 2, 'kCopy': 3}
LINT = False
ALL = FN2 | FN2L | set(FNLAST)
CALL = re.compile(r'(?<![\w.])(' + '|'.join(sorted(ALL, key=len, reverse=True)) + r')(?![\w\'])')
INTLIT = re.compile(r'^-?(0x[0-9A-Fa-f_]+|0b[01_]+|[0-9][0-9_]*)$')
LONGLIT = re.compile(r'^-?(0x[0-9A-Fa-f_]+|0b[01_]+|[0-9][0-9_]*)L$')

def atom(s, i):
    """Return (start, end) of the next argument atom at/after i, or None. Atoms: (...)-balanced, [...]-balanced,
    string, char, identifier/literal with .field / .[...] suffixes."""
    n = len(s)
    while i < n and s[i] in ' \t':
        i += 1
    if i >= n or s[i] in ')]}|;,=' or s[i:i+2] in ('//', '<-', '->', '&&', '||', '|>', '<|') :
        return None
    st = i
    def balanced(j, o, c):
        d = 0
        while j < n:
            ch = s[j]
            if ch == '"':
                j += 1
                while j < n and s[j] != '"':
                    j += 2 if s[j] == '\\' else 1
            elif ch == o: d += 1
            elif ch == c:
                d -= 1
                if d == 0: return j + 1
            j += 1
        return -1
    if s[i] == '(':
        e = balanced(i, '(', ')')
    elif s[i] == '[':
        e = balanced(i, '[', ']')
    elif s[i] == '"':
        j = i + 1
        while j < n and s[j] != '"':
            j += 2 if s[j] == '\\' else 1
        e = j + 1 if j < n else -1
    else:
        m = re.match(r"-?[A-Za-z0-9_'][A-Za-z0-9_'.]*(<[A-Za-z0-9_/^*]+>)?", s[i:])
        if not m: return None
        e = i + m.end()
        while e < n and s[e:e+2] == '.[':
            e2 = balanced(e + 1, '[', ']')
            if e2 < 0: return None
            e = e2
    if e < 0: return None
    return (st, e)

def retag(arg, long_):
    a = arg.strip()
    m = re.fullmatch(r'\(\s*(-[0-9A-Fa-fx_]+L?)\s*\)', a)
    if m:
        a = m.group(1)   # (-4) -> -4, re-parenthesised below
    if a.startswith('-') and (INTLIT.match(a) or LONGLIT.match(a)):
        r, f = retag(a[1:], long_)
        return '(-' + r + ')', f
    if '<bytes>' in a:
        return arg, False   # already typed (or re-tagged): the compiler checks it
    if (not long_) and INTLIT.match(a):
        return a + '<bytes>', False
    if long_ and LONGLIT.match(a):
        return a + '<bytes>', False
    if long_ and INTLIT.match(a):
        return a + 'L<bytes>', False
    return '(' + a + (' * 1L<bytes>)' if long_ else ' * 1<bytes>)'), True

def process(text, path, report):
    out = []
    for ln, line in enumerate(text.split('\n'), 1):
        code_end = line.find('//')
        pos = 0
        new = ''
        for m in CALL.finditer(line):
            if code_end >= 0 and m.start() >= code_end:
                break
            if m.start() < pos:
                continue
            fn = m.group(1)
            # skip definitions: `let kRd32 ...`
            if re.search(r'\blet\s+(inline\s+)?$', line[:m.start()]):
                continue
            idx = FNLAST.get(fn, 2)
            spans, j = [], m.end()
            for _ in range(idx):
                a = atom(line, j)
                if a is None: break
                spans.append(a); j = a[1]
            if len(spans) < idx:
                if not LINT:
                    report.append(f'{path}:{ln}: MANUAL {fn}: arguments not on this line / partial application')
                continue
            st, en = spans[idx - 1]
            arg = line[st:en]
            # an argument that is itself a k* call etc. is rewritten later by recursion on the result
            rep, flag = retag(arg, fn in FN2L)
            if rep != arg:
                new += line[pos:st] + rep
                pos = en
                if flag:
                    if not LINT:
                        report.append(f'{path}:{ln}: REVIEW {fn}: {arg.strip()} -> {rep}')
                elif LINT:
                    report.append(f'{path}:{ln}: PLAIN {fn}: {arg.strip()} -> {rep}')
        new += line[pos:]
        out.append(new)
    return '\n'.join(out)

def main():
    args = sys.argv[1:]
    global LINT
    check = '--check' in args or '--lint' in args
    LINT = '--lint' in args
    files = [a for a in args if a not in ('--check', '--lint')]
    rep_all = []
    for p in files:
        src = open(p, encoding='utf-8').read()
        report = []
        res = process(src, p, report)
        # nested calls (a k* call inside another's argument): run to a fixed point
        for _ in range(4):
            r2 = []
            res2 = process(res, p, r2)
            if res2 == res: break
            res = res2; report += r2
        rep_all += report
        if not check and res != src:
            open(p, 'w', encoding='utf-8').write(res)
    for r in rep_all: print(r)
    sys.exit(1 if rep_all else 0)

if __name__ == '__main__':
    main()

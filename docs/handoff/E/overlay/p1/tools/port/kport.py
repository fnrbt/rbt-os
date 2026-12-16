#!/usr/bin/env python3
# Mechanical int32 port helper (track E): rewrites ptrReadN/ptrWriteN/memCopy
# address expressions "BASE + OFF" into the KPtr forms of os/addr.fs.
# 64-bit slots holding ints use local twins kRdI/kWrI (int in, int out).
import re, sys

def bal(s, i):
    # s[i] == '(' ; return index after the matching ')'
    d = 0
    for j in range(i, len(s)):
        if s[j] == '(': d += 1
        elif s[j] == ')':
            d -= 1
            if d == 0: return j + 1
    raise ValueError('unbalanced at %d' % i)

def atom(s, i):
    # one argument at s[i:] (after spaces): (...) or identifier/number; returns (text, end)
    while s[i] == ' ': i += 1
    if s[i] == '(':
        j = bal(s, i); return s[i:j], j
    m = re.match(r'[A-Za-z_0-9.\[\]]+', s[i:])
    return m.group(0), i + m.end()

def split_base(expr):
    # expr without outer parens; split at the first top-level + or -
    d = 0
    for j, ch in enumerate(expr):
        if ch in '([': d += 1
        elif ch in ')]': d -= 1
        elif d == 0 and ch in '+-' and j > 0 and expr[j - 1] == ' ' and expr[j + 1] == ' ':
            base = expr[:j].strip(); off = expr[j + 1:].strip()
            if ch == '-': off = '0 - (' + off + ')' if ' ' in off else '0 - ' + off
            return base, off
    return expr.strip(), '0'

def paren(x):
    x = x.strip()
    if re.fullmatch(r'[A-Za-z_0-9.]+', x) or (x.startswith('(') and bal(x, 0) == len(x)): return x
    return '(' + x + ')'

def addr_parts(a):
    a = a.strip()
    if a.startswith('(') and bal(a, 0) == len(a): a = a[1:-1]
    b, o = split_base(a)
    return paren(b), paren(o) if o != '0' else '0'

NAMES = {'ptrRead8': 'kRd8', 'ptrRead16': 'kRd16', 'ptrRead32': 'kRd32', 'ptrRead64': 'kRdI',
         'ptrWrite8': 'kWr8', 'ptrWrite16': 'kWr16', 'ptrWrite32': 'kWr32', 'ptrWrite64': 'kWrI'}

def rewrite(s):
    out = []; i = 0
    pat = re.compile(r'\b(ptrRead(?:8|16|32|64)|ptrWrite(?:8|16|32|64)|memCopy)\b ')
    while True:
        m = pat.search(s, i)
        if not m: out.append(s[i:]); break
        out.append(s[i:m.start()])
        fn = m.group(1); j = m.end()
        a, j = atom(s, j)
        a = rewrite(a)
        if fn == 'memCopy':
            b2, j = atom(s, j); b2 = rewrite(b2)
            db, do = addr_parts(a); sb, so = addr_parts(b2)
            d = db if do == '0' else '(kAdd %s %s)' % (db, do)
            sr = sb if so == '0' else '(kAdd %s %s)' % (sb, so)
            out.append('kCopy %s %s ' % (d, sr))
        else:
            b, o = addr_parts(a)
            out.append('%s %s %s' % (NAMES[fn], b, o))
        i = j
    return ''.join(out)

if __name__ == '__main__':
    src = open(sys.argv[1]).read()
    ptrslots = sys.argv[3].split(',') if len(sys.argv) > 3 else []
    for p in ptrslots:
        src = re.sub(r'\beGet e %s\b' % p, '(ePtr e %s)' % p, src)
        src = re.sub(r'\beSet e %s\b' % p, 'ePtrSet e %s' % p, src)
    open(sys.argv[2], 'w').write(rewrite(src))

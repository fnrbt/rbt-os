# Mechanical first pass of the int32 port: ptrReadN/ptrWriteN (P + off) -> kRdN/kWrN P off
# for known pointer variables; annotations of pointer params -> KPtr.
import re, sys
PTRS = sys.argv[2].split(',')
src = open(sys.argv[1]).read()

def match_paren(s, i):
    # s[i] == '(' ; return index of matching ')'
    d = 0
    for j in range(i, len(s)):
        if s[j] == '(': d += 1
        elif s[j] == ')':
            d -= 1
            if d == 0: return j
    return -1

def conv(s):
    out = []; i = 0
    pat = re.compile(r'ptr(Read|Write)(8|16|32|64) \(')
    while True:
        m = pat.search(s, i)
        if not m: out.append(s[i:]); break
        out.append(s[i:m.start()])
        p0 = m.end() - 1
        p1 = match_paren(s, p0)
        inner = s[p0+1:p1]
        mm = re.match(r'\s*([A-Za-z_][A-Za-z0-9_]*)\s*\+\s*(.*)$', inner, re.S)
        rw = 'Rd' if m.group(1) == 'Read' else 'Wr'
        if mm and mm.group(1) in PTRS and '+' not in mm.group(2).replace(' + ', '+', 0) or (mm and mm.group(1) in PTRS):
            base, off = mm.group(1), mm.group(2).strip()
            if re.fullmatch(r'[A-Za-z0-9_]+', off): offs = off
            else: offs = '(' + off + ')'
            out.append('k%s%s %s %s' % (rw, m.group(2), base, conv(offs)))
        else:
            out.append(m.group(0)[:-1] + '(' + conv(inner) + ')')
        i = p1 + 1
    return ''.join(out)

src = conv(src)
# bare variable reads/writes: ptrRead64 v -> kRd64 v 0
for p in PTRS:
    src = re.sub(r'ptrRead(8|16|32|64) %s\b' % p, r'kRd\1 %s 0' % p, src)
    src = re.sub(r'ptrWrite(8|16|32|64) %s\b' % p, r'kWr\1 %s 0' % p, src)
    src = re.sub(r'\(%s: int\)' % p, '(%s: KPtr)' % p, src)
open(sys.argv[1], 'w').write(src)

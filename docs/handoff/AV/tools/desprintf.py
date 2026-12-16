"""Rewrite F# `sprintf "fmt" a b c` into $\"\"\"...{a}...\"\"\" interpolation
(.NET formatting; F# printf breaks under NativeAOT)."""
import re, sys

SPEC = re.compile(r"%(0?)(\d*)([sdxXAiu])")

def parse_args(s, i, n):
    """Parse n juxtaposed argument atoms starting at s[i]; return (args, end)."""
    args = []
    for _ in range(n):
        while i < len(s) and s[i] in ' \n':
            i += 1
        j = i
        if s[i] == '(':
            depth = 0
            while True:
                c = s[j]
                if c == '(':
                    depth += 1
                elif c == ')':
                    depth -= 1
                    if depth == 0:
                        j += 1
                        break
                elif c == '"':
                    j = s.index('"', j + 1)
                j += 1
            a = s[i + 1:j - 1]
        elif s[i] == '"':
            j = s.index('"', i + 1) + 1
            a = s[i:j]
        else:
            m = re.match(r"[A-Za-z_][\w']*(\.[A-Za-z_][\w']*)*(\.\[[^\]]*\])?|-?\d+[uUL]*", s[i:])
            if not m:
                raise ValueError("cannot parse arg at: " + s[i:i + 40])
            j = i + m.end()
            a = s[i:j]
        args.append(a)
        i = j
    return args, i

def convert(line):
    out = ""
    pos = 0
    while True:
        k = line.find("sprintf \"", pos)
        if k < 0:
            return out + line[pos:]
        q0 = k + len("sprintf ")
        q1 = line.index('"', q0 + 1)
        fmt = line[q0 + 1:q1]
        specs = list(SPEC.finditer(fmt))
        args, end = parse_args(line, q1 + 1, len(specs))
        res, last = "", 0
        for m, a in zip(specs, args):
            res += fmt[last:m.start()].replace("{", "{{").replace("}", "}}")
            zero, width, conv = m.groups()
            if conv in "xX":
                f = conv + (width if zero else "")
                res += "{" + a + ":" + f + "}"
            else:
                res += "{" + a + "}"
            last = m.end()
        res += fmt[last:].replace("{", "{{").replace("}", "}}")
        out += line[pos:k] + '$"""' + res + '"""'
        pos = end

for p in sys.argv[1:]:
    src = open(p).read()
    new = convert(src)
    if new != src:
        open(p, "w").write(new)
        print("rewrote", p)

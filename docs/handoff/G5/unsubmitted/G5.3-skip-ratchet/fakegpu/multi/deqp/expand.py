#!/usr/bin/env python3
"""Expand deqp case globs against deqp's own case lists.

usage: expand.py GLOBS FRACTION[N:K] SKIPLIST SKIPPED_OUT CASES.txt... > cases
       expand.py --ratchet SKIPLIST SKIPCASES [CASES.txt...]
GLOBS: one case name or fnmatch glob per line.  FRACTION N:K keeps every Nth
case starting at K (like deqp-runner --fraction).  SKIPLIST (may be absent):
globs with '#' comments; matching cases go to SKIPPED_OUT instead of stdout.
"""
import sys, fnmatch, re, os

# lists/skip.txt is a ratchet: it may only shrink.  Lower these (never raise
# them) when a model gap is fixed and its entries go.  lists/skip.cases is the
# expansion of skip.txt against deqp's case lists, committed so the gate can
# check the case count without deqp; every run re-expands and refuses a skip
# that is not in skip.cases, so widening a glob cannot skip more.
SKIP_MAX_ENTRIES = 5
SKIP_MAX_CASES = 262

def globs_of(path):
    out = []
    if os.path.exists(path):
        for l in open(path):
            l = l.split('#', 1)[0].strip()
            if l: out.append(l.split()[0])
    return out

if len(sys.argv) > 1 and sys.argv[1] == '--ratchet':
    # expand.py --ratchet SKIPLIST SKIPCASES [CASES.txt...]
    ent = globs_of(sys.argv[2])
    snap = [l.strip() for l in open(sys.argv[3]) if l.strip()]
    bad = []
    if len(ent) > SKIP_MAX_ENTRIES: bad.append(f"{len(ent)} entries > max {SKIP_MAX_ENTRIES}")
    if len(snap) > SKIP_MAX_CASES: bad.append(f"skip.cases has {len(snap)} cases > max {SKIP_MAX_CASES}")
    msg = f"skip ratchet: {len(ent)} entries (max {SKIP_MAX_ENTRIES}), {len(snap)} cases (max {SKIP_MAX_CASES})"
    if len(sys.argv) > 4:
        rxs = [re.compile(fnmatch.translate(g)) for g in ent]
        allc = []
        for f in sys.argv[4:]:
            allc += [l.split(None, 1)[1].strip() for l in open(f) if l.startswith('TEST:')]
        hit = [c for c in allc if any(r.match(c) for r in rxs)]
        extra = sorted(set(hit) - set(snap))
        msg += f"; skip.txt expands to {len(hit)} case(s)"
        if extra: bad.append(f"{len(extra)} skipped case(s) not in skip.cases, e.g. {extra[0]}")
    print(msg)
    for b in bad: print("skip ratchet FAIL: " + b)
    sys.exit(1 if bad else 0)
globs = [g.strip() for g in open(sys.argv[1]) if g.strip()]
frac, start = (int(x) for x in sys.argv[2].split(':'))
skips = [re.compile(fnmatch.translate(g)) for g in globs_of(sys.argv[3])]
cases = []
for f in sys.argv[5:]:
    cases += [l.split(None, 1)[1].strip() for l in open(f) if l.startswith('TEST:')]
known = set(cases)
seen = []; have = set()
for g in globs:
    if not any(ch in g for ch in '*?['):
        if g not in known: print("deqp: no case " + g, file=sys.stderr); sys.exit(1)
        hit = [g]
    else:
        rx = re.compile(fnmatch.translate(g))
        hit = [c for c in cases if rx.match(c)]
        if not hit: print("deqp: no case matches " + g, file=sys.stderr); sys.exit(1)
    for c in hit:
        if c not in have: have.add(c); seen.append(c)
with open(sys.argv[4], 'w') as sf:
    for i, c in enumerate(seen):
        if i % frac != start: continue
        if any(r.match(c) for r in skips): sf.write(c + '\n')
        else: print(c)

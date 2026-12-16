#!/usr/bin/env python3
"""Print commands of a Vdbox trace (FAKEGPU_MEDIA_TRACE) with nonzero DW indices.
usage: trdump.py TRACE [ENGINE] [FROM_LINE] [TO_LINE]"""
import sys
lines = open(sys.argv[1]).read().splitlines()
eng = sys.argv[2] if len(sys.argv) > 2 else None
a = int(sys.argv[3]) if len(sys.argv) > 3 else 1
b = int(sys.argv[4]) if len(sys.argv) > 4 else len(lines)
for n, l in enumerate(lines[a-1:b], a):
    if l.startswith("media:") or l.lstrip().startswith("->"):
        print(f"{n}: {l}"); continue
    p = l.split()
    if eng and p[0] != eng: continue
    i = p.index(next(x for x in p if x.startswith("len=")))
    name, dws = p[3], p[i+1:]
    nz = " ".join(f"{k}:{v}" for k, v in enumerate(dws) if k == 0 or v != "00000000")
    print(f"{n}: {p[1]} {name:28s} {nz}")

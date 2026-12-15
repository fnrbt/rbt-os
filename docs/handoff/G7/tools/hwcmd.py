#!/usr/bin/env python3
"""Extract (dw, lo, hi, name) layouts of *_CMD structs from media-driver hwcmd headers."""
import re, sys
def parse(path):
    cmds = {}
    cur = None; dwfields = []
    for line in open(path, errors="replace"):
        m = re.match(r"\s*struct (\w+_CMD)\s*$", line)
        if m: cur = m.group(1); cmds[cur] = []; dwfields = []; continue
        if cur is None: continue
        m = re.search(r"uint32_t\s+(\w+)\s*:\s*__CODEGEN_BITFIELD\(\s*(\d+),\s*(\d+)\)", line)
        if m: dwfields.append((m.group(1), int(m.group(2)), int(m.group(3)))); continue
        m = re.search(r"\}\s*DW(\d+)(?:_(\d+))?\s*;", line)
        if m:
            dw = int(m.group(1))
            for (n, lo, hi) in dwfields:
                # 64-bit fields spanning DWn_n+1 have hi > 31
                cmds[cur].append((dw, lo, hi, n))
            dwfields = []
            continue
        if re.match(r"\s*static const size_t dwSize", line) or "//! \\brief Explicit member initialization" in line:
            pass
    return cmds
if __name__ == "__main__":
    want = sys.argv[2:]
    cmds = parse(sys.argv[1])
    for c, fs in cmds.items():
        if want and c not in want: continue
        print(f"== {c}")
        for dw, lo, hi, n in fs:
            if n.startswith("Reserved"): continue
            print(f"  DW{dw:<3} {lo:2}..{hi:2}  {n}")

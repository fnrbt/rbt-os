#!/usr/bin/env python3
"""Prove both guest colors reach native scanout, then only the survivor."""
import sys
from pathlib import Path


def rectangles(path):
    data = Path(path).read_bytes()
    lines = data.split(b'\n', 3)
    if len(lines) != 4 or lines[0] != b'P6' or lines[2] != b'255':
        raise SystemExit(f'FAIL: invalid QMP PPM {path}')
    width, height = map(int, lines[1].split())
    pixels = lines[3]
    if len(pixels) != width * height * 3:
        raise SystemExit(f'FAIL: truncated QMP PPM {path}')
    colors = (bytes.fromhex('e94327'), bytes.fromhex('4dc27a'))
    found = []
    for color in colors:
        rows = []
        for y in range(height):
            row = pixels[y * width * 3:(y + 1) * width * 3]
            runs = []
            start = None
            for x in range(width):
                match = row[x * 3:x * 3 + 3] == color
                if match and start is None:
                    start = x
                elif not match and start is not None:
                    if x - start >= 100:
                        runs.append((start, x))
                    start = None
            if start is not None and width - start >= 100:
                runs.append((start, width))
            rows.append(runs)
        # An overlapping run on 100 consecutive rows excludes incidental UI
        # colors and proves a substantial visible part of the guest surface.
        active = []
        for runs in rows:
            next_active = [(a, b, 1) for a, b in runs]
            for a, b in runs:
                for x, z, count in active:
                    lo, hi = max(a, x), min(b, z)
                    if hi - lo >= 100:
                        next_active.append((lo, hi, count + 1))
            if any(count >= 100 for _, _, count in next_active):
                break
            active = next_active
        else:
            found.append(False)
            continue
        found.append(True)
    return found

both = rectangles(sys.argv[1])
survivor = rectangles(sys.argv[2])
if both != [True, True] or survivor != [False, True]:
    raise SystemExit(f'FAIL: native scanout colors both={both}, survivor={survivor}')
print('Native scanout: both guest surfaces visible; only guest 1 remains after destruction')

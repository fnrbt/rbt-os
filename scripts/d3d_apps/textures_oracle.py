#!/usr/bin/env python3
"""Independent geometric golden for the D3D9 textured-cylinder app.

Usage: python3 scripts/d3d_apps/textures_oracle.py banana.bmp \\
           [WIDTH HEIGHT TIMES] > manifest.json
TIMES is comma-separated milliseconds, one frame each (angle = ms/1000 radians),
e.g. 292 272 0,1000. The default is 320 200 1000.
Derived only from source geometry and the texture; never reads a capture.
"""
import json, math, struct, sys

W, H, SEG, TEX = 320, 200, 49, 256
CLEAR, TOL, SLACK = (0, 0, 255), 3, 30
MIN_SAMPLES, MAX_SAMPLES, MIN_DIST = 4, 8, 12

def load_bmp(path):
    with open(path, "rb") as f:
        data = f.read()
    if len(data) < 54 + TEX * TEX * 3 or data[:2] != b"BM":
        sys.exit("textures_oracle: not a complete 256x256 BGR24 BMP")
    offset = struct.unpack_from("<I", data, 10)[0]
    w, h, _, bpp, comp = struct.unpack_from("<iiHHI", data, 18)
    if (offset, w, h, bpp, comp) != (54, TEX, TEX, 24, 0):
        sys.exit("textures_oracle: need offset 54, 256x256, bottom-up, BGR24")
    return data

def project(i, y, angle=1, width=W, height=H):
    """Vertex -> (screen x, screen y, 1/z, u/z, v/z, modulation/z)."""
    t = 2 * math.pi * i / SEG
    x, z = math.sin(t), math.cos(t)
    # World: left-handed rotation about X by +angle radians (row vectors).
    y2 = math.cos(angle) * y - math.sin(angle) * z
    z2 = math.sin(angle) * y + math.cos(angle) * z
    # View: LookAtLH, eye (0,3,-5), forward (0,-3,5)/s, up (0,5,3)/s.
    s = math.sqrt(34)
    vy, vz = (5 * y2 + 3 * z2) / s, s + (5 * z2 - 3 * y2) / s
    # Projection: aspect 1, so both axes scale by cot(fov/2) = cot(pi/8).
    k = 1 / math.tan(math.pi / 8)
    # D3D9 viewport: pixel centers lie on integers, so no half-pixel term.
    sx, sy = (1 + k * x / vz) * width / 2, (1 - k * vy / vz) * height / 2
    mod = (255 if y < 0 else 128) / 255
    # Attributes divided by z are affine in screen space.
    return sx, sy, 1 / vz, i / SEG / vz, (1 - y) / 2 / vz, mod / vz

def build_triangles(angle=1, width=W, height=H):
    v = [project(i, y, angle, width, height) for i in range(SEG + 1) for y in (-1, 1)]
    tris = []
    for a, b, c in zip(v, v[1:], v[2:]):  # strip: 100 vertices, 98 triangles
        area = (b[0] - a[0]) * (c[1] - a[1]) - (b[1] - a[1]) * (c[0] - a[0])
        if abs(area) > 1e-12:  # signed area; either winding (no culling)
            xs, ys = zip(a[:2], b[:2], c[:2])
            tris.append((min(xs), max(xs), min(ys), max(ys), a, b, c, area))
    return tris

def modulated_texel(bmp, tx, ty, mod):
    """Modulated RGB of one texel, with wrap addressing on both axes."""
    p = 54 + ((TEX - 1 - ty % TEX) * TEX + tx % TEX) * 3  # v=0 is the last row
    return tuple(int(bmp[p + k] * mod + 0.5) for k in (2, 1, 0))

def nearest_pair(bmp, s, t, mod):
    """Both RGBs where exactly one texel coordinate is on a boundary, else None."""
    ns, nt = round(s), round(t)
    on_s, on_t = abs(s - ns) <= 1e-10, abs(t - nt) <= 1e-10  # roundoff only
    if on_s == on_t:
        return None
    if on_s:
        sides = (ns - 1, math.floor(t)), (ns, math.floor(t))
    else:
        sides = (math.floor(s), nt - 1), (math.floor(s), nt)
    lo, hi = (modulated_texel(bmp, *side, mod) for side in sides)
    return (lo, hi) if lo != hi else None

def shade(tris, bmp, x, y, pairs=None):
    """Predicted RGB at a screen point, or None where nothing is drawn.

    If given, pairs collects [x, y, *rgba1, *rgba2] at exact texel boundaries.
    """
    best = None
    for x0, x1, y0, y1, a, b, c, area in tris:
        if x < x0 or x > x1 or y < y0 or y > y1:
            continue
        # Barycentrics: sub-triangle areas over the full signed area.
        wb = ((x - a[0]) * (c[1] - a[1]) - (y - a[1]) * (c[0] - a[0])) / area
        wc = ((b[0] - a[0]) * (y - a[1]) - (b[1] - a[1]) * (x - a[0])) / area
        wa = 1 - wb - wc
        if min(wa, wb, wc) < -1e-9:
            continue
        attr = [wa * a[k] + wb * b[k] + wc * c[k] for k in range(2, 6)]
        if best is None or attr[0] > best[0]:  # greatest 1/z is nearest
            best = attr
    if best is None:
        return None
    # Dividing by interpolated 1/z recovers perspective-correct attributes.
    u, v, mod = (p / best[0] for p in best[1:])
    s, t = u * TEX, v * TEX
    if pairs is not None and (pair := nearest_pair(bmp, s, t, mod)):
        pairs.append([x, y, *pair[0], 255, *pair[1], 255])
    return modulated_texel(bmp, math.floor(s), math.floor(t), mod)

def diff(a, b):
    return max(abs(p - q) for p, q in zip(a, b))

def build_frame(bmp, angle=1, width=W, height=H, name="textures"):
    """Complete manifest entry for one pose, independent of any other pose."""
    tris, pairs = build_triangles(angle, width, height), []
    drawn = {(x, y): c for y in range(height) for x in range(width)
             if (c := shade(tris, bmp, x, y, pairs)) is not None}
    paired = {(r[0], r[1]) for r in pairs}
    corners = [(0, 0), (width - 1, 0), (0, height - 1), (width - 1, height - 1)]
    if any(p in drawn for p in corners):
        sys.exit(f"textures_oracle: {name}: geometry unexpectedly covers a corner")

    def stable(x, y, c):
        near = [drawn.get(p) for p in ((x + 1, y), (x, y + 1), (x + 1, y + 1))]
        if any(n is None or diff(n, c) > TOL for n in near):
            return False
        # Also probe half-pixel shifts in every diagonal direction.
        half = (shade(tris, bmp, x + dx, y + dy)
                for dx in (-.5, .5) for dy in (-.5, .5))
        return all(n is not None and diff(n, c) <= TOL for n in half)

    pool = [(p, c) for p, c in drawn.items()
            if p not in paired and max(c) >= 32 and diff(c, CLEAR) > 32
            and stable(*p, c)]
    total, chosen = len(pool), []
    while pool and len(chosen) < MAX_SAMPLES:
        # Farthest-point selection spreads samples; first is the topmost.
        pick = max(pool, key=lambda q: min(
            (math.dist(q[0], r[0]) for r in chosen), default=0))
        chosen.append(pick)
        pool = [q for q in pool if math.dist(q[0], pick[0]) >= MIN_DIST
                and diff(q[1], pick[1]) > 2 * TOL]
    if len(chosen) < MIN_SAMPLES:
        sys.exit(f"textures_oracle: {name}: only {len(chosen)} varied robust "
                 f"samples from {total} stable pixels; need {MIN_SAMPLES}")
    samples = [[*p, *CLEAR, 255] for p in corners]
    samples += [[*p, *c, 255] for p, c in chosen]
    return {
        "name": name, "width": width, "height": height, "clear": [*CLEAR, 255],
        "coverage": [len(drawn) - SLACK, len(drawn) + SLACK],
        "samples": samples, "nearest_pairs": pairs,
        "tolerance": TOL, "edge_budget": 0,
        "ignore_alpha": True}

def main():
    usage = ("usage: textures_oracle.py /path/to/banana.bmp "
             "[WIDTH HEIGHT TIME_MS[,TIME_MS...]]")
    if len(sys.argv) not in (2, 5):
        sys.exit(usage)
    width, height, times = W, H, [1000]
    if len(sys.argv) == 5:
        try:
            width, height = int(sys.argv[2]), int(sys.argv[3])
            times = [int(ms) for ms in sys.argv[4].split(",")]
        except ValueError:
            sys.exit(usage)
        if width <= 0 or height <= 0 or min(times) < 0:
            sys.exit(usage)
    bmp = load_bmp(sys.argv[1])
    # A lone pose keeps the original name; several are told apart by time.
    print(json.dumps({"frames": [
        build_frame(bmp, ms / 1000, width, height,
                    "textures" if len(times) == 1 else f"textures-{ms}ms")
        for ms in times]}))

if __name__ == "__main__":
    main()

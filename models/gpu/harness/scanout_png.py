#!/usr/bin/env python3
"""Convert a raw XRGB8888 scanout dump (--dma-snapshot-dir scanout_*.bin) or a
P6 PPM to PNG, and optionally compare it with a golden PNG.  Stdlib only.

Usage:
  scanout_png.py RAW_OR_PPM OUT.png [--width W --height H --stride S]
                 [--tiling linear|x|y] [--golden GOLDEN.png] [--diff DIFF.png]
                 [--tolerance N] [--mask X,Y,W,H ...]
Exit 0 on success / match, 1 on golden mismatch, 2 on bad input.
Width/height/stride/tiling default to the plane in snapshot.json next to the
.bin.  X-tiled and legacy Y-tiled dumps are de-tiled.  --mask regions are left
out of the golden comparison (and grey in the diff).
"""
import argparse
import json
import os
import struct
import sys
import zlib


def png_write(path, w, h, rgb):
    raw = bytearray()
    row = w * 3
    for y in range(h):
        raw.append(0)
        raw += rgb[y * row:(y + 1) * row]

    def chunk(tag, data):
        c = struct.pack(">I", len(data)) + tag + data
        return c + struct.pack(">I", zlib.crc32(tag + data) & 0xFFFFFFFF)

    with open(path, "wb") as f:
        f.write(b"\x89PNG\r\n\x1a\n")
        f.write(chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, 2, 0, 0, 0)))
        f.write(chunk(b"IDAT", zlib.compress(bytes(raw), 9)))
        f.write(chunk(b"IEND", b""))


def png_read(path):
    """Reads the 8-bit RGB / RGBA non-interlaced PNGs this tool writes."""
    data = open(path, "rb").read()
    assert data[:8] == b"\x89PNG\r\n\x1a\n", "not a PNG"
    pos, idat, w = 8, b"", 0
    while pos < len(data):
        n, tag = struct.unpack(">I4s", data[pos:pos + 8])
        body = data[pos + 8:pos + 8 + n]
        if tag == b"IHDR":
            w, h, depth, ctype = struct.unpack(">IIBB", body[:10])
            assert depth == 8 and ctype in (2, 6), "unsupported PNG"
            bpp = 3 if ctype == 2 else 4
        elif tag == b"IDAT":
            idat += body
        pos += 12 + n
    raw = zlib.decompress(idat)
    stride = w * bpp
    out = bytearray()
    prev = bytearray(stride)
    p = 0
    for _ in range(h):
        ft, line = raw[p], bytearray(raw[p + 1:p + 1 + stride])
        p += 1 + stride
        for i in range(stride):
            a = line[i - bpp] if i >= bpp else 0
            b = prev[i]
            c = prev[i - bpp] if i >= bpp else 0
            if ft == 1:
                line[i] = (line[i] + a) & 255
            elif ft == 2:
                line[i] = (line[i] + b) & 255
            elif ft == 3:
                line[i] = (line[i] + ((a + b) >> 1)) & 255
            elif ft == 4:
                pa, pb, pc = abs(b - c), abs(a - c), abs(a + b - 2 * c)
                pr = a if pa <= pb and pa <= pc else (b if pb <= pc else c)
                line[i] = (line[i] + pr) & 255
        prev = line
        if bpp == 3:
            out += line
        else:
            for i in range(0, stride, 4):
                out += line[i:i + 3]
    return w, h, out


def tiled_row(d, tiling, stride, y, nbytes):
    """Linear bytes [0, nbytes) of row y of an X / legacy-Y tiled surface."""
    out = bytearray()
    if tiling == "x":       # 512 B x 8 rows per 4 KiB tile, row-major
        tpr = stride // 512
        for xb in range(0, nbytes, 512):
            o = ((y // 8) * tpr + xb // 512) * 4096 + (y % 8) * 512
            out += d[o:o + 512]
    else:                   # 16 B x 32-row columns, 8 per 4 KiB tile
        tpr = stride // 128
        for xb in range(0, nbytes, 16):
            o = ((y // 32) * tpr + xb // 128) * 4096 + ((xb % 128) // 16) * 512 + (y % 32) * 16
            out += d[o:o + 16]
    return bytes(out[:nbytes])


def load_raw(path, w, h, stride, tiling="linear"):
    d = open(path, "rb").read()
    if len(d) < stride * (h - 1) + w * 4:
        raise SystemExit(f"{path}: {len(d)} bytes, too short for {w}x{h} stride {stride}")
    if tiling != "linear":
        # The model dumps stride * height bytes; a partial last tile row (Y:
        # height not a multiple of 32) is then cut short.  Pad it with zeros:
        # those pixels come out black.
        band = 8 if tiling == "x" else 32
        need = stride * (-(-h // band) * band)
        if len(d) < need:
            first = (len(d) // (stride * band)) * band
            print(f"note: dump ends inside the last tile row; rows {first}..{h - 1} partly missing (black)")
            d = d + bytes(need - len(d))
    rgb = bytearray(w * h * 3)
    o = 0
    for y in range(h):
        if tiling == "linear":
            row = d[y * stride:y * stride + w * 4]
        else:
            row = tiled_row(d, tiling, stride, y, w * 4)
        for x in range(w):
            b, g, r = row[x * 4], row[x * 4 + 1], row[x * 4 + 2]
            rgb[o], rgb[o + 1], rgb[o + 2] = r, g, b
            o += 3
    return rgb


def load_ppm(path):
    d = open(path, "rb").read()
    parts, pos = [], 0
    while len(parts) < 4:
        while d[pos:pos + 1].isspace():
            pos += 1
        if d[pos:pos + 1] == b"#":
            pos = d.index(b"\n", pos) + 1
            continue
        end = pos
        while not d[end:end + 1].isspace():
            end += 1
        parts.append(d[pos:end])
        pos = end
    assert parts[0] == b"P6"
    w, h = int(parts[1]), int(parts[2])
    return w, h, bytearray(d[pos + 1:pos + 1 + w * h * 3])


def plane_geometry(bin_path):
    snap = os.path.join(os.path.dirname(bin_path), "snapshot.json")
    if not os.path.exists(snap):
        return None
    s = json.load(open(snap))
    name = os.path.basename(bin_path)
    for p in s.get("planes", []):
        if p.get("scanout_file", name) == name:
            size = p.get("size", 0)
            size = int(size, 16) if isinstance(size, str) else size
            stride = p.get("stride", 0)
            stride = int(stride, 16) if isinstance(stride, str) else stride
            ctl = p.get("ctl", 0)
            ctl = int(ctl, 16) if isinstance(ctl, str) else ctl
            tile = (ctl >> 10) & 7
            tiling, unit = {0: ("linear", 64), 1: ("x", 512), 4: ("y", 128)}.get(tile, (None, 64))
            if tiling is None:
                raise SystemExit(f"plane tiling {tile} not supported")
            w, h = (size & 0xFFFF) + 1, ((size >> 16) & 0xFFFF) + 1
            return w, h, (stride & 0xFFF) * unit, tiling
    return None


def in_masks(masks, x, y):
    for mx, my, mw, mh in masks:
        if mx <= x < mx + mw and my <= y < my + mh:
            return True
    return False


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("src")
    ap.add_argument("out")
    ap.add_argument("--width", type=int)
    ap.add_argument("--height", type=int)
    ap.add_argument("--stride", type=int)
    ap.add_argument("--golden")
    ap.add_argument("--diff")
    ap.add_argument("--tolerance", type=int, default=0, help="max differing pixels")
    ap.add_argument("--tiling", choices=["linear", "x", "y"])
    ap.add_argument("--mask", action="append", default=[], help="X,Y,W,H region to ignore")
    a = ap.parse_args()

    if a.src.endswith(".ppm"):
        w, h, rgb = load_ppm(a.src)
    else:
        geo = plane_geometry(a.src) if not a.width else None
        w = a.width or (geo[0] if geo else 1024)
        h = a.height or (geo[1] if geo else 768)
        stride = a.stride or (geo[2] if geo else w * 4)
        tiling = a.tiling or (geo[3] if geo else "linear")
        rgb = load_raw(a.src, w, h, stride, tiling)
        if tiling != "linear":
            print(f"de-tiled {tiling}-tiled scanout (stride {stride})")
    png_write(a.out, w, h, rgb)
    print(f"png={a.out} {w}x{h}")
    if not a.golden:
        return 0
    gw, gh, grgb = png_read(a.golden)
    if (gw, gh) != (w, h):
        print(f"MISMATCH size {w}x{h} vs golden {gw}x{gh}")
        return 1
    masks = [tuple(int(v) for v in m.split(",")) for m in a.mask]
    bad, first = 0, None
    diff = bytearray(len(rgb)) if a.diff else None
    for i in range(0, len(rgb), 3):
        if masks and in_masks(masks, i // 3 % w, i // 3 // w):
            if diff is not None:
                diff[i] = diff[i + 1] = diff[i + 2] = 96
        elif rgb[i:i + 3] != grgb[i:i + 3]:
            bad += 1
            if first is None:
                first = (i // 3 % w, i // 3 // w)
            if diff is not None:
                diff[i] = 255
        elif diff is not None:
            v = (rgb[i] + rgb[i + 1] + rgb[i + 2]) // 12
            diff[i] = diff[i + 1] = diff[i + 2] = v
    if diff is not None and bad:
        png_write(a.diff, w, h, diff)
    if bad > a.tolerance:
        print(f"MISMATCH {bad} pixels differ from {a.golden} (first at {first}, tolerance {a.tolerance})")
        return 1
    mtxt = f" masked={';'.join(a.mask)}" if masks else ""
    print(f"MATCH golden={a.golden} differing={bad} tolerance={a.tolerance}{mtxt}")
    return 0


if __name__ == "__main__":
    sys.exit(main())

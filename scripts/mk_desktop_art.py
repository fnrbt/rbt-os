#!/usr/bin/env python3
"""Rasterize the public-domain desktop art for the Prism, Sumi and Solstice themes.

  python3 scripts/mk_desktop_art.py [--source DIR] OUTPUT_DIR

DIR must hold prism.jpg, sumi.jpg, solstice.jpg and CREDITS.txt. It defaults to
../rbt-composit/assets/wallpapers beside this checkout, and is only read.

OUTPUT_DIR is created if needed. It gets prism.rbta, sumi.rbta, solstice.rbta and
art-credits.txt, a copy of CREDITS.txt. None of them may exist yet: nothing is overwritten.

An .rbta file is 1280x800 pixels of B, G, R, A bytes with A = 255, top row first, with no
header or row padding: exactly 4096000 bytes. The picture is scaled to cover that size with
its aspect ratio kept, and the excess is cropped equally from both sides.

Requires ffmpeg, which reads and writes only pipes. The same ffmpeg build gives the same bytes.
"""
import argparse
from pathlib import Path
import subprocess
import sys

ROOT = Path(__file__).resolve().parents[1]
SOURCE = ROOT.parent / 'rbt-composit/assets/wallpapers'
NAMES = 'prism', 'sumi', 'solstice'
WIDTH, HEIGHT = 1280, 800
PIXELS = WIDTH * HEIGHT
# The input range and matrix come from the decoded JPEG (normally full-range BT.601).
FILTER = (f'scale={WIDTH}:{HEIGHT}:force_original_aspect_ratio=increase:out_range=full'
          ':flags=lanczos+accurate_rnd+full_chroma_int+full_chroma_inp+bitexact,'
          f'crop={WIDTH}:{HEIGHT},format=bgra')


def rasterize(path):
    jpeg = path.read_bytes()
    if not jpeg.startswith(b'\xff\xd8\xff'):
        raise ValueError(f'{path}: not a JPEG file')
    pixels = subprocess.run(
        ['ffmpeg', '-nostdin', '-hide_banner', '-loglevel', 'error', '-xerror',
         '-protocol_whitelist', 'pipe', '-threads', '1', '-flags', '+bitexact', '-f', 'jpeg_pipe', '-i', 'pipe:0',
         '-map', '0:v:0', '-frames:v', '1', '-vf', FILTER,
         '-c:v', 'rawvideo', '-pix_fmt', 'bgra', '-f', 'rawvideo', 'pipe:1'],
        input=jpeg, stdout=subprocess.PIPE, check=True, timeout=120).stdout
    if len(pixels) != PIXELS * 4:
        raise ValueError(f'{path}: ffmpeg returned {len(pixels)} bytes, not {PIXELS * 4}')
    if pixels[3::4] != b'\xff' * PIXELS:
        raise ValueError(f'{path}: the converted picture is not opaque')
    return pixels


def build(source, output):
    targets = [output / f'{name}.rbta' for name in NAMES] + [output / 'art-credits.txt']
    for target in targets:
        if target.exists() or target.is_symlink():
            raise FileExistsError(f'{target}: already exists')
    credits = (source / 'CREDITS.txt').read_bytes()
    if not credits.strip():
        raise ValueError(f'{source / "CREDITS.txt"}: empty')
    # Convert everything before writing anything.
    contents = [rasterize(source / f'{name}.jpg') for name in NAMES] + [credits]
    output.mkdir(parents=True, exist_ok=True)
    created = []
    try:
        for target, data in zip(targets, contents):
            with open(target, 'xb') as file:  # Never replaces a file, even one that just appeared.
                created.append(target)
                file.write(data)
            if target.stat().st_size != len(data):
                raise OSError(f'{target}: incomplete')
    except BaseException:
        for target in created:
            target.unlink(missing_ok=True)
        raise
    for target, data in zip(targets, contents):
        print(f'wrote {target}: {len(data)} bytes')


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('output', type=Path, metavar='OUTPUT_DIR', help='where to create the four files')
    parser.add_argument('--source', type=Path, default=SOURCE, metavar='DIR',
                        help='the directory of the JPEG files and CREDITS.txt (default: %(default)s)')
    args = parser.parse_args()
    try:
        build(args.source, args.output)
    except (OSError, ValueError, subprocess.SubprocessError) as error:
        sys.exit(f'Cannot build the desktop art: {error}')


if __name__ == '__main__':
    main()

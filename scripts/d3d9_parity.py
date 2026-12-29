#!/usr/bin/env python3
"""Compare every RGB pixel of a client in a scanout with a reference frame.

python3 scripts/d3d9_parity.py SCANOUT.png REFERENCE.bgra X Y WIDTH HEIGHT PREFIX

The reference is tightly packed, top-down B,G,R,255. Its fourth byte is only
validated: a scanout has no alpha to compare. There is no tolerance or mask.
Writes PREFIX-client.png, PREFIX-diff.png (absolute RGB delta) and PREFIX.json.
Exits with 0 if all pixels are equal, 1 if any differs, 2 if the input is invalid.
"""
import argparse
import hashlib
import json
from pathlib import Path
import sys
from typing import NamedTuple

from PIL import Image, ImageChops


class Reference(NamedTuple):
    path: Path
    sha256: str
    image: Image.Image


class Parity(NamedTuple):
    metrics: dict
    client: Image.Image
    diff: Image.Image

    @property
    def equal(self):
        return self.metrics['equal']

    def __str__(self):
        m = self.metrics
        if self.equal:
            return f'all {m["pixels"]} pixels equal'
        first = m['first_mismatch']
        return (f'{m["mismatched_pixels"]} of {m["pixels"]} pixels differ, '
                f'max channel delta {m["max_channel_delta"]}, first at client {first["x"]},{first["y"]}: '
                f'{first["actual"]}, expected {first["reference"]}')

    def save(self, prefix):
        self.client.save(f'{prefix}-client.png')
        self.diff.save(f'{prefix}-diff.png')
        Path(f'{prefix}.json').write_text(json.dumps(self.metrics, indent=2) + '\n')


def load_reference(path, size, alpha=False):
    """Load a reference. With alpha, its fourth byte is rendered alpha and may be anything."""
    width, height = size
    if width <= 0 or height <= 0:
        raise ValueError(f'invalid client size {width}x{height}')
    data = Path(path).read_bytes()
    pixels = width * height
    if len(data) != pixels * 4:
        raise ValueError(f'{path}: {len(data)} bytes, expected {pixels * 4} for {width}x{height} BGRA')
    if not alpha and (bad := pixels - data[3::4].count(255)):
        raise ValueError(f'{path}: {bad} pixels have a fourth byte other than 255')
    return Reference(Path(path), hashlib.sha256(data).hexdigest(),
                     Image.frombytes('RGB', (width, height), data, 'raw', 'BGRX'))


def compare(scanout, origin, reference):
    """Compare the client at origin, with the reference's size, to the reference."""
    x, y = origin
    width, height = reference.image.size
    if scanout.mode != 'RGB':
        raise ValueError(f'scanout is {scanout.mode}, expected RGB')
    # crop() would silently pad an out-of-bounds box with black.
    if x < 0 or y < 0 or x + width > scanout.width or y + height > scanout.height:
        raise ValueError(f'client {width}x{height} at {x},{y} is outside the '
                         f'{scanout.width}x{scanout.height} scanout')
    client = scanout.crop((x, y, x + width, y + height))
    diff = ImageChops.difference(client, reference.image)
    red, green, blue = diff.split()
    worst = ImageChops.lighter(ImageChops.lighter(red, green), blue)
    count = width * height - worst.histogram()[0]
    first = None
    if count:
        v = worst.getbbox()[1]
        u = worst.crop((0, v, width, v + 1)).getbbox()[0]
        first = {'x': u, 'y': v, 'actual': client.getpixel((u, v)),
                 'reference': reference.image.getpixel((u, v))}
    metrics = {
        'equal': count == 0,
        'x': x, 'y': y, 'width': width, 'height': height,
        'pixels': width * height,
        'mismatched_pixels': count,
        'max_channel_delta': worst.getextrema()[1],
        'first_mismatch': first,  # In client coordinates, scanning rows from the top.
        'reference': str(reference.path),
        'reference_sha256': reference.sha256,
    }
    return Parity(metrics, client, diff)


def main():
    parser = argparse.ArgumentParser(description='Compare a scanout client exactly with a BGRA reference.')
    parser.add_argument('scanout', type=Path, help='full scanout PNG')
    parser.add_argument('reference', type=Path, help='tightly packed top-down B,G,R,255')
    for name in ('x', 'y', 'width', 'height'):
        parser.add_argument(name, type=int)
    parser.add_argument('prefix', help='output path prefix')
    args = parser.parse_args()
    try:
        reference = load_reference(args.reference, (args.width, args.height))
        with Image.open(args.scanout) as scanout:
            parity = compare(scanout, (args.x, args.y), reference)
        parity.save(args.prefix)
    except (OSError, ValueError) as exc:
        print(f'Parity: {exc}', file=sys.stderr)
        return 2
    print(f'{"PASS" if parity.equal else "FAIL"}: {parity}')
    return 0 if parity.equal else 1


if __name__ == '__main__':
    sys.exit(main())

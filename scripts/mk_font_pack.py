#!/usr/bin/env python3
"""Build an RBTF v1 TrueType font pack for rbt-os `opt/fsc/fonts`.

Format (little-endian):
  Header (12 bytes):
    magic:      4s  b"RBTF"
    version:    u32 1
    count:      u32 number of font entries
  Per entry:
    generic:    u8  (0=SansSerif, 1=Serif, 2=Monospace, 3=Other)
    italic:     u8  (0=normal, 1=italic)
    weight:     u16 (e.g. 400, 700)
    familyLen:  u16 UTF-8 byte length of family name
    pad:        u16 0
    dataLen:    u32 byte length of TTF payload
    familyUtf8: familyLen bytes
    ttfBytes:   dataLen bytes
"""
import argparse
import gzip
import struct
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent

GENERIC = {
    "sans": 0,
    "sans-serif": 0,
    "serif": 1,
    "mono": 2,
    "monospace": 2,
    "other": 3,
}


def find_lucida(name: str) -> Path | None:
    for candidate in (
        Path(f"/usr/share/fonts/X11/75dpi/{name}.pcf.gz"),
        Path(f"/usr/share/fonts/X11/100dpi/{name}.pcf.gz"),
        ROOT / "assets" / "fonts" / f"{name}.pcf",
    ):
        if candidate.is_file():
            return candidate
    return None


DEFAULT_FACES = [
    ("Liberation Sans", "sans-serif", 400, 0, "/usr/share/fonts/truetype/liberation/LiberationSans-Regular.ttf"),
    ("Liberation Sans", "sans-serif", 700, 0, "/usr/share/fonts/truetype/liberation/LiberationSans-Bold.ttf"),
    ("Liberation Sans", "sans-serif", 400, 1, "/usr/share/fonts/truetype/liberation/LiberationSans-Italic.ttf"),
    ("Liberation Serif", "serif", 400, 0, "/usr/share/fonts/truetype/liberation/LiberationSerif-Regular.ttf"),
    ("Liberation Serif", "serif", 700, 0, "/usr/share/fonts/truetype/liberation/LiberationSerif-Bold.ttf"),
    ("Liberation Mono", "monospace", 400, 0, "/usr/share/fonts/truetype/liberation/LiberationMono-Regular.ttf"),
]

for _w, _stem in ((400, "luRS14"), (700, "luBS14")):
    _p = find_lucida(_stem)
    if _p is not None:
        DEFAULT_FACES.append(("Lucida", "other", _w, 0, str(_p)))


def parse_spec(spec: str):
    parts = spec.split(":", 4)
    if len(parts) != 5:
        raise ValueError(f"Expected family:generic:weight:italic:path, got {spec!r}")
    family, gen_s, weight_s, italic_s, path = parts
    gen = GENERIC[gen_s.lower()]
    weight = int(weight_s)
    italic = 1 if italic_s.lower() in ("1", "true", "yes", "italic") else 0
    return family, gen, weight, italic, Path(path)


def read_font_payload(path: Path) -> bytes:
    data = path.read_bytes()
    if len(data) >= 2 and data[:2] == b"\x1f\x8b":
        data = gzip.decompress(data)
    return data


def validate_font(data: bytes, path: Path):
    if len(data) < 12:
        raise ValueError(f"{path}: truncated font")
    sfnt_be = struct.unpack_from(">I", data, 0)[0]
    magic_le = struct.unpack_from("<I", data, 0)[0]
    if sfnt_be not in (0x00010000, 0x74727565) and magic_le != 0x70636601:
        raise ValueError(f"{path}: unsupported font magic be=0x{sfnt_be:08x} le=0x{magic_le:08x} (expected TrueType or PCF)")


def build_pack(entries, out_path: Path):
    buf = bytearray()
    buf += struct.pack("<4sII", b"RBTF", 1, len(entries))
    for family, gen, weight, italic, path in entries:
        data = read_font_payload(path)
        validate_font(data, path)
        fam = family.encode("utf-8")
        buf += struct.pack("<BBHHHI", gen, italic, weight, len(fam), 0, len(data))
        buf += fam
        buf += data
    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.write_bytes(buf)
    print(f"wrote {out_path}: {len(entries)} faces, {len(buf)} bytes")


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("output", type=Path)
    p.add_argument("--add", action="append", default=[], metavar="FAMILY:GENERIC:WEIGHT:ITALIC:PATH")
    args = p.parse_args()
    if args.add:
        entries = [parse_spec(s) for s in args.add]
    else:
        entries = [(f, GENERIC[g], w, it, Path(path)) for (f, g, w, it, path) in DEFAULT_FACES]
    build_pack(entries, args.output)


if __name__ == "__main__":
    main()

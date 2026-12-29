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

Distribute a pack only together with the licenses of its fonts. For --desktop these are
Inter-LICENSE.txt, JetBrainsMono-OFL.txt and Lucida-LICENSE.txt in assets/fonts/.

Notices to the end user, as Lucida-LICENSE.txt requires:

  (c) Copyright 1989 Sun Microsystems, Inc. Sun design patents pending in the U.S. and
  foreign countries. OPEN LOOK is a trademark of AT&T. Used by written permission of the
  owners.

  (c) Copyright Bigelow & Holmes 1986, 1985. Lucida is a registered trademark of Bigelow &
  Holmes. Permission to use the Lucida trademark is hereby granted only in association with
  the images and fonts described in this file.
"""
import argparse
import gzip
import struct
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


LIBERATION_DIRS = (
    Path("/usr/share/fonts/truetype/liberation"),
    Path("/usr/share/fonts/truetype/liberation2"),
    Path("/usr/share/fonts/liberation"),
)


def find_liberation(name: str) -> str:
    for directory in LIBERATION_DIRS:
        if (directory / name).is_file():
            return str(directory / name)
    return str(LIBERATION_DIRS[0] / name)  # Reported as missing when packed.


DEFAULT_FACES = [
    ("Liberation Sans", "sans-serif", 400, 0, find_liberation("LiberationSans-Regular.ttf")),
    ("Liberation Sans", "sans-serif", 700, 0, find_liberation("LiberationSans-Bold.ttf")),
    ("Liberation Sans", "sans-serif", 400, 1, find_liberation("LiberationSans-Italic.ttf")),
    ("Liberation Serif", "serif", 400, 0, find_liberation("LiberationSerif-Regular.ttf")),
    ("Liberation Serif", "serif", 700, 0, find_liberation("LiberationSerif-Bold.ttf")),
    ("Liberation Mono", "monospace", 400, 0, find_liberation("LiberationMono-Regular.ttf")),
]

# Vendored, see assets/fonts/PROVENANCE.json. Appended last by default:
# the guest breaks score ties by pack order, so earlier faces stay preferred.
DESKTOP_FACES = [
    ("Inter", "sans-serif", 400, 0, str(ROOT / "assets/fonts/Inter-Regular.ttf")),
    ("Inter", "sans-serif", 600, 0, str(ROOT / "assets/fonts/Inter-SemiBold.ttf")),
    ("JetBrains Mono", "monospace", 400, 0, str(ROOT / "assets/fonts/JetBrainsMono-Regular.ttf")),
]

# For wm2, in --desktop packs. Never the host's copies, so that these packs are the same everywhere.
VENDORED_LUCIDA_FACES = [
    ("Lucida", "other", 400, 0, str(ROOT / "assets/fonts/luRS14.pcf")),
    ("Lucida", "other", 700, 0, str(ROOT / "assets/fonts/luBS14.pcf")),
]

# Guest limits (lib/graphics/fonts.fs); exceeding any rejects the whole pack.
MAX_FACES = 64
MAX_FACE_BYTES = 2 * 1024 * 1024
MAX_PACK_BYTES = 8 * 1024 * 1024
MAX_FAMILY_BYTES = 256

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


def pack_bytes(entries) -> bytes:
    if not 1 <= len(entries) <= MAX_FACES:
        raise ValueError(f"pack has {len(entries)} faces (expected 1..{MAX_FACES})")
    buf = bytearray()
    buf += struct.pack("<4sII", b"RBTF", 1, len(entries))
    for family, gen, weight, italic, path in entries:
        data = read_font_payload(path)
        validate_font(data, path)
        if len(data) > MAX_FACE_BYTES:
            raise ValueError(f"{path}: {len(data)} bytes exceeds {MAX_FACE_BYTES} per face")
        fam = family.encode("utf-8")
        if not 1 <= len(fam) <= MAX_FAMILY_BYTES:
            raise ValueError(f"{path}: family name must be 1..{MAX_FAMILY_BYTES} bytes")
        buf += struct.pack("<BBHHHI", gen, italic, weight, len(fam), 0, len(data))
        buf += fam
        buf += data
    if len(buf) > MAX_PACK_BYTES:
        raise ValueError(f"pack is {len(buf)} bytes, exceeds {MAX_PACK_BYTES}")
    return bytes(buf)


def build_pack(entries, out_path: Path):
    buf = pack_bytes(entries)
    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.write_bytes(buf)
    print(f"wrote {out_path}: {len(entries)} faces, {len(buf)} bytes")


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("output", type=Path)
    mode = p.add_mutually_exclusive_group()
    mode.add_argument("--add", action="append", default=[], metavar="FAMILY:GENERIC:WEIGHT:ITALIC:PATH",
                      help="pack only the given faces, in order (repeatable)")
    mode.add_argument("--desktop", action="store_true",
                      help="pack only the vendored Inter, JetBrains Mono and Lucida faces; needs no system fonts")
    args = p.parse_args()
    if args.add:
        entries = [parse_spec(s) for s in args.add]
    else:
        faces = DESKTOP_FACES + VENDORED_LUCIDA_FACES if args.desktop else DEFAULT_FACES + DESKTOP_FACES
        entries = [(f, GENERIC[g], w, it, Path(path)) for (f, g, w, it, path) in faces]
    build_pack(entries, args.output)


if __name__ == "__main__":
    main()

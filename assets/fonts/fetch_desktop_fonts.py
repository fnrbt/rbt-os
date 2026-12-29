#!/usr/bin/env python3
"""Vendor the desktop typefaces, unmodified, from official upstream releases.

  --pin     download, inspect, vendor, and record SHA-256 pins in PROVENANCE.json
  (none)    download again and require every byte to match PROVENANCE.json
  --check   offline: verify the vendored files against PROVENANCE.json

Review the PROVENANCE.json diff whenever --pin is used.
"""
import argparse
import hashlib
import io
import json
import struct
import sys
import urllib.request
import zipfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
PROVENANCE = HERE / "PROVENANCE.json"
MAX_FACE_BYTES = 2 * 1024 * 1024

# files: vendored name -> (archive member, expected OS/2 weight; None = license)
RELEASES = [
    {
        "url": "https://github.com/rsms/inter/releases/download/v4.1/Inter-4.1.zip",
        "files": {
            "Inter-Regular.ttf": ("extras/ttf/Inter-Regular.ttf", 400),
            "Inter-SemiBold.ttf": ("extras/ttf/Inter-SemiBold.ttf", 600),
            "Inter-LICENSE.txt": ("LICENSE.txt", None),
        },
    },
    {
        "url": "https://github.com/JetBrains/JetBrainsMono/releases/download/v2.304/JetBrainsMono-2.304.zip",
        "files": {
            "JetBrainsMono-Regular.ttf": ("fonts/ttf/JetBrainsMono-Regular.ttf", 400),
            "JetBrainsMono-OFL.txt": ("OFL.txt", None),
        },
    },
]


def sha256(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def inspect(name: str, data: bytes, weight):
    if weight is None:
        if b"SIL OPEN FONT LICENSE" not in data.upper():
            raise ValueError(f"{name}: not the SIL Open Font License")
        return
    if len(data) > MAX_FACE_BYTES:
        raise ValueError(f"{name}: {len(data)} bytes exceeds {MAX_FACE_BYTES}")
    magic, count = struct.unpack_from(">IH", data, 0)
    if magic != 0x00010000:
        raise ValueError(f"{name}: not TrueType")
    tables = {}
    for i in range(count):
        tag, _, offset, length = struct.unpack_from(">4sIII", data, 12 + 16 * i)
        if offset + length > len(data):
            raise ValueError(f"{name}: table {tag!r} out of bounds")
        tables[tag] = offset
    missing = {b"glyf", b"loca", b"cmap", b"head", b"hhea", b"hmtx", b"maxp", b"OS/2"} - tables.keys()
    if missing:
        raise ValueError(f"{name}: missing tables {sorted(missing)}")
    if b"fvar" in tables:
        raise ValueError(f"{name}: variable font, expected static")
    actual = struct.unpack_from(">H", data, tables[b"OS/2"] + 4)[0]
    if actual != weight:
        raise ValueError(f"{name}: weight {actual}, expected {weight}")


def fetch():
    record, contents = [], {}
    for release in RELEASES:
        with urllib.request.urlopen(release["url"], timeout=120) as response:
            archive = response.read()
        files = {}
        with zipfile.ZipFile(io.BytesIO(archive)) as z:
            for name, (member, weight) in release["files"].items():
                data = z.read(member)
                inspect(name, data, weight)
                contents[name] = data
                files[name] = {"member": member, "bytes": len(data), "sha256": sha256(data)}
        record.append({"url": release["url"], "archive_sha256": sha256(archive), "files": files})
    return record, contents


def check(record):
    if [r["url"] for r in record] != [r["url"] for r in RELEASES]:
        raise ValueError("PROVENANCE.json does not match the configured releases")
    for release, pinned in zip(RELEASES, record):
        for name, (_, weight) in release["files"].items():
            data = (HERE / name).read_bytes()
            if sha256(data) != pinned["files"][name]["sha256"]:
                raise ValueError(f"{name}: SHA-256 mismatch")
            inspect(name, data, weight)
            print(f"ok {name}: {len(data)} bytes")


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    mode = p.add_mutually_exclusive_group()
    mode.add_argument("--pin", action="store_true")
    mode.add_argument("--check", action="store_true")
    args = p.parse_args()
    if not args.pin and not PROVENANCE.is_file():
        sys.exit("PROVENANCE.json missing: run with --pin first")
    if not args.check:
        record, contents = fetch()
        if not args.pin and record != json.loads(PROVENANCE.read_text()):
            sys.exit("upstream does not match PROVENANCE.json; nothing written")
        for name, data in contents.items():
            (HERE / name).write_bytes(data)
        if args.pin:
            PROVENANCE.write_text(json.dumps(record, indent=2) + "\n")
    check(json.loads(PROVENANCE.read_text()))


if __name__ == "__main__":
    main()

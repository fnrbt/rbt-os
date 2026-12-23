#!/usr/bin/env python3
"""Pack native .so libraries and managed .dll assemblies into an RPK1 bundle.

Wire format (matches user/libc/PalHost.fs provisionRuntimePackage):
  magic:   b"RPK1" (4 bytes)
  count:   uint32 LE
  entries: count times:
    nameLen: uint32 LE
    name:    ASCII relative VFS path (no leading '/', no '.', no '..', no '//')
    dataLen: uint32 LE
    data:    raw asset bytes
"""
from __future__ import annotations

import argparse
import os
import struct
import sys


def validate_rel_path(rel: str) -> bytes:
    if not rel or rel.startswith("/") or rel.endswith("/") or "\\" in rel:
        raise ValueError(f"invalid RPK1 asset path: {rel!r}")
    parts = rel.split("/")
    for part in parts:
        if not part or part in (".", ".."):
            raise ValueError(f"invalid RPK1 path segment in: {rel!r}")
    encoded = rel.encode("ascii")
    for b in encoded:
        if b < 0x20 or b == 0x7F:
            raise ValueError(f"control character in RPK1 asset path: {rel!r}")
    return encoded


def pack_rpk1(items: list[tuple[str, str]], out_path: str) -> int:
    seen: set[str] = set()
    chunks: list[bytes] = [b"RPK1", struct.pack("<I", len(items))]
    total_payload = 0
    for rel, src in items:
        name_bytes = validate_rel_path(rel)
        if rel in seen:
            raise ValueError(f"duplicate RPK1 asset path: {rel!r}")
        seen.add(rel)
        with open(src, "rb") as f:
            data = f.read()
        chunks.append(struct.pack("<I", len(name_bytes)))
        chunks.append(name_bytes)
        chunks.append(struct.pack("<I", len(data)))
        chunks.append(data)
        total_payload += len(data)

    os.makedirs(os.path.dirname(os.path.abspath(out_path)), exist_ok=True)
    blob = b"".join(chunks)
    with open(out_path, "wb") as f:
        f.write(blob)
    return len(blob)


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description="Pack assets into an RPK1 bundle.")
    parser.add_argument("-o", "--output", required=True, help="Output .rpk1 file path")
    parser.add_argument(
        "entries",
        nargs="+",
        help="Asset specs formatted as REL_PATH=SRC_FILE (or SRC_FILE to use basename)",
    )
    args = parser.parse_args(argv)

    items: list[tuple[str, str]] = []
    for spec in args.entries:
        if "=" in spec:
            rel, src = spec.split("=", 1)
        else:
            src = spec
            rel = os.path.basename(src)
        if not os.path.isfile(src):
            print(f"error: asset file not found: {src}", file=sys.stderr)
            return 1
        items.append((rel, src))

    try:
        total = pack_rpk1(items, args.output)
    except ValueError as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 1

    print(f"wrote {args.output}: {len(items)} assets, {total} bytes")
    return 0


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))

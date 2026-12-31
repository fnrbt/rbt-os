#!/usr/bin/env python3
"""Seed and check a disposable raw virtio-blk fixture; the caller owns the media."""

import argparse
import os
from pathlib import Path
import re
import secrets
import stat
import struct
import sys

SECTOR_SIZE = 512
SECTORS = 2048
IMAGE_SIZE = SECTORS * SECTOR_SIZE
SEED_SECTOR = 3
WRITE_SECTOR = 7
SEED_TAG = 0x5345454400000000  # "SEED" in the high word
WRITE_TAG = 0x5752495400000000  # "WRIT" in the high word
TOKEN_PREFIX = "rbt.blk_fixture="


def _guard(sector: int) -> bytes:
    """Every sector's pattern is distinct, as are the two halves of each sector."""
    return bytes(
        (sector * (i | 1) + (sector >> 8) * 29 + i * 7 + (i >> 8) * 0x53 + 0xA5) & 0xFF
        for i in range(SECTOR_SIZE)
    )


def _words(nonce: int, tag: int) -> bytes:
    return struct.pack("<64Q", *(nonce ^ (tag + i) for i in range(64)))


def _image(nonce: int, written: bool) -> bytes:
    sectors = [_guard(sector) for sector in range(SECTORS)]
    sectors[SEED_SECTOR] = _words(nonce, SEED_TAG)
    if written:
        sectors[WRITE_SECTOR] = _words(nonce, WRITE_TAG)
    return b"".join(sectors)


def seed(path: Path) -> str:
    """Exclusively create the private image and return its challenge token."""
    nonce = secrets.randbelow(2**64 - 1) + 1
    fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_CLOEXEC, 0o600)
    with os.fdopen(fd, "wb") as image:
        os.fchmod(image.fileno(), 0o600)  # exact mode regardless of umask
        image.write(_image(nonce, written=False))
    return f"{TOKEN_PREFIX}{nonce:016x}"


def check(path: Path, token: str) -> None:
    """Raise ValueError unless the guest changed exactly the expected sector."""
    match = re.fullmatch(re.escape(TOKEN_PREFIX) + r"([0-9a-f]{16})", token)
    nonce = int(match[1], 16) if match else 0
    if not nonce:
        raise ValueError("invalid fixture token")

    # O_NONBLOCK keeps a stray FIFO from hanging the open.
    fd = os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK | os.O_CLOEXEC)
    with os.fdopen(fd, "rb") as image:
        info = os.fstat(image.fileno())
        if not stat.S_ISREG(info.st_mode):
            raise ValueError("fixture is not a regular file")
        if info.st_size != IMAGE_SIZE:
            raise ValueError(f"fixture is {info.st_size} bytes, expected {IMAGE_SIZE}")
        actual = image.read(IMAGE_SIZE + 1)
    if len(actual) != IMAGE_SIZE:
        raise ValueError("fixture length changed while reading")

    expected = _image(nonce, written=True)
    if actual != expected:
        at = next(i for i in range(IMAGE_SIZE) if actual[i] != expected[i])
        sector, offset = divmod(at, SECTOR_SIZE)
        raise ValueError(
            f"fixture mismatch at sector {sector} offset {offset}: "
            f"got 0x{actual[at]:02x}, expected 0x{expected[at]:02x}"
        )


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("seed", help="create PATH and print its token").add_argument(
        "path", type=Path
    )
    checker = commands.add_parser("check", help="verify PATH after the guest flush")
    checker.add_argument("path", type=Path)
    checker.add_argument("token")
    args = parser.parse_args()
    try:
        if args.command == "seed":
            print(seed(args.path))
        else:
            check(args.path, args.token)
    except (OSError, ValueError) as error:
        sys.exit(f"arm64_blk: {error}")


if __name__ == "__main__":
    main()

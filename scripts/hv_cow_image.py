#!/usr/bin/env python3
"""Pack a raw guest disk and two private COW stores in separate GPT images."""
import argparse
import secrets
import struct
import subprocess
import sys
from pathlib import Path

SECTOR = 512
GPT_START = 2048
START = GPT_START * SECTOR
CLUSTER = 8
RECORDS = SECTOR // 8
MAX_SECTORS = 1_048_576
BASE_MAGIC = b"FSCBASE1"
OVERLAY_MAGIC = b"FSCCOW01"


def transfer_raw(source, target):
    # Preserve the holes in a fresh ext4 image rather than allocating zeros.
    while data := source.read(1 << 20):
        if data.count(0) == len(data):
            target.seek(len(data), 1)
        else:
            target.write(data)


def create(raw, directory, slots):
    with raw.open("rb") as source:
        size = source.seek(0, 2)
        source.seek(0)
        sectors, remainder = divmod(size, SECTOR)
        if remainder or not 0 < sectors <= MAX_SECTORS:
            raise ValueError("base must contain 1 to 1048576 complete 512-byte sectors")
        clusters = (sectors + CLUSTER - 1) // CLUSTER
        slots = clusters if slots is None else slots
        if not 0 < slots <= clusters:
            raise ValueError("slots must be between 1 and the base's number of 4 KiB clusters")
        data = 1 + (slots + RECORDS - 1) // RECORDS
        cookie = secrets.token_bytes(16)
        directory.mkdir(parents=True, exist_ok=True)
        created = []
        try:
            for file, label, blocks in (
                ("cow-base.img", "FSCVM-cow-base", 1 + sectors),
                ("disk0.img", "FSCVM-managed0", data + slots * CLUSTER),
                ("disk1.img", "FSCVM-managed1", data + slots * CLUSTER),
            ):
                path = directory / file
                with path.open("xb") as disk:
                    created.append(path)
                    disk.truncate((GPT_START + blocks + GPT_START) * SECTOR)
                subprocess.run(
                    ["sgdisk", "-n", f"1:{GPT_START}:{GPT_START + blocks - 1}",
                     "-t", "1:8300", "-c", f"1:{label}", "--", str(path.resolve())],
                    check=True, stdout=subprocess.DEVNULL,
                )
                with path.open("r+b") as disk:
                    disk.seek(START)
                    if file == "cow-base.img":
                        header = struct.pack("<8s16sI", BASE_MAGIC, cookie, sectors)
                        disk.write(header.ljust(SECTOR, b"\0"))
                        transfer_raw(source, disk)
                    else:
                        header = struct.pack("<8s16sIIII", OVERLAY_MAGIC, cookie, sectors,
                                             slots, 1, 0x7FFFFFFE)
                        disk.write(header.ljust(SECTOR, b"\0"))
        except (OSError, subprocess.CalledProcessError):
            for path in created:
                path.unlink()
            raise


def read_sector(base, overlay, lba):
    """Inspect one guest sector offline, after both providers have retired."""
    with base.open("rb") as source, overlay.open("rb") as disk:
        source.seek(START)
        disk.seek(START)
        magic, cookie, sectors = struct.unpack("<8s16sI", source.read(28))
        omagic, ocookie, osectors, slots, generation, check = struct.unpack(
            "<8s16sIIII", disk.read(40)
        )
        if (magic != BASE_MAGIC or omagic != OVERLAY_MAGIC or cookie != ocookie
                or sectors != osectors or not 0 <= lba < sectors <= MAX_SECTORS
                or not 0 < slots <= (sectors + CLUSTER - 1) // CLUSTER
                or not 0 < generation <= 0x7FFFFFFF or check != 0x7FFFFFFF ^ generation):
            raise ValueError("bad backing header or out-of-bounds sector")
        disk.seek(START + SECTOR)
        cluster, offset = divmod(lba, CLUSTER)
        target = None
        used = set()
        ended = False
        for slot, (epoch, logical) in enumerate(struct.iter_unpack("<II", disk.read(slots * 8))):
            if epoch > generation:
                raise ValueError("future COW record")
            if epoch != generation:
                ended = True
            else:
                if ended or not 0 < logical <= (sectors + CLUSTER - 1) // CLUSTER or logical in used:
                    raise ValueError("invalid live COW record")
                used.add(logical)
                if logical == cluster + 1:
                    target = slot
        if target is None:
            source.seek(START + (1 + lba) * SECTOR)
            data = source.read(SECTOR)
        else:
            data_lba = 1 + (slots + RECORDS - 1) // RECORDS + target * CLUSTER + offset
            disk.seek(START + data_lba * SECTOR)
            data = disk.read(SECTOR)
        if len(data) != SECTOR:
            raise ValueError("truncated backing")
        return data


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    actions = parser.add_subparsers(dest="action", required=True)
    make = actions.add_parser("create")
    make.add_argument("raw", type=Path)
    make.add_argument("directory", type=Path)
    make.add_argument("--slots", type=int)
    inspect = actions.add_parser("sector")
    inspect.add_argument("base", type=Path)
    inspect.add_argument("overlay", type=Path)
    inspect.add_argument("lba", type=int)
    args = parser.parse_args()
    try:
        if args.action == "create":
            create(args.raw, args.directory, args.slots)
        else:
            sys.stdout.buffer.write(read_sector(args.base, args.overlay, args.lba))
    except (OSError, ValueError, struct.error, subprocess.CalledProcessError) as exc:
        parser.exit(1, f"{parser.prog}: {exc}\n")


if __name__ == "__main__":
    main()

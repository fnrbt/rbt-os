#!/usr/bin/env python3
"""Boot the production selector under OVMF and check its A/B fallback.

Usage: python3 tools/boot-selector/test_ovmf.py [--legacy-app-pool] SELECTOR.efi

By default this tests the 963 MiB disk, and that the selector refuses one with
the legacy app and package extents. --legacy-app-pool tests the 723 MiB disk.

Required environment: OVMF_CODE, OVMF_VARS (raw pflash images).
Optional environment: QEMU_BIN (default qemu-system-x86_64), QEMU_DATA (-L).

Supplied files are only read. Everything written, including the disk, lives in
a private temporary directory.
"""

import argparse
import contextlib
import hashlib
import os
from pathlib import Path
import re
import shutil
import signal
import stat
import struct
import subprocess
import sys
import tempfile
import time
from typing import NamedTuple
import zlib

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
INSTALLER = REPO / "scripts/storage/installed_disk.py"

MIB = 1024 * 1024
SECTOR = 512
ESP_START, ESP_END = 1 * MIB, 65 * MIB
RECORDS = 65 * MIB
ODD_RECORD, EVEN_RECORD = RECORDS, RECORDS + 8 * SECTOR
SLOT_B = 322 * MIB
BACKUP_GPT_BYTES = 33 * SECTOR
DISK_BYTES, LEGACY_DISK_BYTES = 963 * MIB, 723 * MIB
# GPT entry index: (start, end) in MiB, now and on legacy disks.
MOVED_EXTENTS = {5: ((642, 898), (642, 658)), 6: ((898, 962), (658, 722))}

STABLE, PENDING, TRIED = 0, 1, 2
SLOT_A_GOOD = 0
EXIT_A, EXIT_B = 3, 5  # isa-debug-exit: (value << 1) | 1

BUILD_TIMEOUT = 120
BOOT_TIMEOUT = 180
LOG_TAIL = 16 * 1024

HEADER = struct.Struct("<8sQQBB6x")
DESCRIPTOR = struct.Struct("<QQ32s32s")
MAGIC = b"RBTBOOT1"


class TestFailure(Exception):
    pass


def check(condition, message):
    if not condition:
        raise TestFailure(message)


class Descriptor(NamedTuple):
    generation: int
    length: int
    digest: bytes
    closure: bytes


ABSENT = Descriptor(0, 0, bytes(32), bytes(32))


class Record(NamedTuple):
    seq: int
    highwater: int
    good: int
    phase: int
    a: Descriptor
    b: Descriptor

    def encode(self):
        body = (
            HEADER.pack(MAGIC, self.seq, self.highwater, self.good, self.phase)
            + DESCRIPTOR.pack(*self.a)
            + DESCRIPTOR.pack(*self.b)
        ).ljust(480, b"\0")
        return body + hashlib.sha256(body).digest()


def decode_record(raw, where):
    """Decode one record sector; an all-zero sector is None."""
    check(len(raw) == SECTOR, f"{where}: short record")
    if not any(raw):
        return None
    check(raw[480:] == hashlib.sha256(raw[:480]).digest(),
          f"{where}: record digest mismatch: {raw.hex()}")
    magic, seq, highwater, good, phase = HEADER.unpack_from(raw)
    check(magic == MAGIC, f"{where}: bad magic {magic!r}")
    check(good in (0, 1), f"{where}: bad good slot {good}")
    check(phase in (STABLE, PENDING, TRIED), f"{where}: bad phase {phase}")
    record = Record(seq, highwater, good, phase,
                    Descriptor(*DESCRIPTOR.unpack_from(raw, 32)),
                    Descriptor(*DESCRIPTOR.unpack_from(raw, 112)))
    check(record.encode() == raw, f"{where}: nonzero padding: {raw.hex()}")
    return record


# Files and disk access

def read_input(path):
    """Read a supplied regular file without ever opening it for writing."""
    fd = os.open(path, os.O_RDONLY | os.O_NONBLOCK | os.O_CLOEXEC)
    with os.fdopen(fd, "rb") as source:
        check(stat.S_ISREG(os.fstat(fd).st_mode), f"not a regular file: {path}")
        return source.read()


def write_new(path, data):
    with open(path, "xb") as output:
        output.write(data)


@contextlib.contextmanager
def open_disk(path, writable=False):
    flags = os.O_RDWR if writable else os.O_RDONLY
    fd = os.open(path, flags | os.O_NOFOLLOW | os.O_NONBLOCK | os.O_CLOEXEC)
    try:
        info = os.fstat(fd)
        check(stat.S_ISREG(info.st_mode), "private disk is not a regular file")
        check(info.st_nlink == 1, "private disk has more than one link")
        check(info.st_size > SLOT_B, "private disk is too small for slot B")
        yield fd
    finally:
        os.close(fd)


def read_exact(fd, offset, length):
    data = bytearray()
    while len(data) < length:
        chunk = os.pread(fd, min(4 * MIB, length - len(data)), offset + len(data))
        check(chunk, f"short disk read at {offset + len(data)}")
        data += chunk
    return bytes(data)


def write_exact(fd, offset, data):
    view = memoryview(data)
    while view:
        written = os.pwrite(fd, view, offset)
        offset += written
        view = view[written:]


def hash_range(fd, start, end):
    digest = hashlib.sha256()
    while start < end:
        chunk = read_exact(fd, start, min(4 * MIB, end - start))
        digest.update(chunk)
        start += len(chunk)
    return digest.hexdigest()


def snapshot(disk):
    """Hash everything the selector must preserve, apart from slot B."""
    with open_disk(disk) as fd:
        size = os.fstat(fd).st_size
        ranges = {
            "primary GPT": (0, ESP_START),
            "ESP": (ESP_START, ESP_END),
            "space between records": (ODD_RECORD + SECTOR, EVEN_RECORD),
            # Slot A occupies this range; no assumption about its exact start.
            "slot A": (EVEN_RECORD + SECTOR, SLOT_B),
            "backup GPT": (size - BACKUP_GPT_BYTES, size),
        }
        return {name: hash_range(fd, *span) for name, span in ranges.items()}


def read_records(disk):
    """Return (latest, previous), checking sequence placement."""
    with open_disk(disk) as fd:
        odd = decode_record(read_exact(fd, ODD_RECORD, SECTOR), "odd record")
        even = decode_record(read_exact(fd, EVEN_RECORD, SECTOR), "even record")
    check(odd is None or odd.seq % 2 == 1, f"even seq in odd sector: {odd}")
    check(even is None or (even.seq and even.seq % 2 == 0),
          f"bad seq in even sector: {even}")
    present = sorted((r for r in (odd, even) if r), key=lambda r: r.seq,
                     reverse=True)
    check(present, "no boot record on disk")
    return present[0], present[1] if len(present) == 2 else None


def expect_records(disk, latest, previous, where):
    actual = read_records(disk)
    check(actual == (latest, previous),
          f"{where}: unexpected records\n  expected latest:   {latest}"
          f"\n  actual latest:     {actual[0]}"
          f"\n  expected previous: {previous}"
          f"\n  actual previous:   {actual[1]}")


def stage_b(disk, current, payload, corrupt=False):
    """Write B, then its pending record. Returns (record, bytes on disk)."""
    generation = current.highwater + 1
    stored = bytearray(payload)
    if corrupt:
        # Damage only the DOS stub: the image still loads and would report B,
        # so only a digest check can reject it.
        pe_offset = struct.unpack_from("<I", payload, 0x3c)[0]
        check(pe_offset > 0x50, "probe has no DOS stub to corrupt")
        stored[0x50] ^= 0xff
    record = current._replace(
        seq=current.seq + 1,
        highwater=generation,
        phase=PENDING,
        b=Descriptor(generation, len(payload),
                     hashlib.sha256(payload).digest(),
                     hashlib.sha256(b"test closure %d" % generation).digest()),
    )
    padded = bytes(stored) + bytes(-len(stored) % SECTOR)
    with open_disk(disk, writable=True) as fd:
        check(SLOT_B + len(padded) + BACKUP_GPT_BYTES <= os.fstat(fd).st_size,
              "slot B payload does not fit on disk")
        write_exact(fd, SLOT_B, padded)
        os.fsync(fd)
        write_exact(fd, ODD_RECORD if record.seq % 2 else EVEN_RECORD,
                    record.encode())
        os.fsync(fd)
    expect_records(disk, record, current, "staging B")
    return record, padded


def check_preserved(disk, baseline, stored_b, where):
    for name, digest in snapshot(disk).items():
        check(digest == baseline[name], f"{where}: {name} changed")
    with open_disk(disk) as fd:
        check(read_exact(fd, SLOT_B, len(stored_b)) == stored_b,
              f"{where}: slot B payload changed")


def use_legacy_extents(disk):
    """Put the legacy #6 and #7 in both GPT copies, keeping their CRCs valid."""
    def lbas(extent):
        start, end = extent
        return start * MIB // SECTOR, end * MIB // SECTOR - 1

    with open_disk(disk, writable=True) as fd:
        for header_at in (SECTOR, os.fstat(fd).st_size - SECTOR):
            header = bytearray(read_exact(fd, header_at, SECTOR))
            check(header[:8] == b"EFI PART", f"no GPT header at {header_at}")
            entries_at = struct.unpack_from("<Q", header, 72)[0] * SECTOR
            entries = bytearray(read_exact(fd, entries_at, 128 * 128))
            for index, (new, legacy) in MOVED_EXTENTS.items():
                offset = index * 128 + 32
                check(struct.unpack_from("<QQ", entries, offset) == lbas(new),
                      f"GPT partition {index + 1} is not at MiB {new}")
                struct.pack_into("<QQ", entries, offset, *lbas(legacy))
            struct.pack_into("<I", header, 88, zlib.crc32(entries))
            struct.pack_into("<I", header, 16, 0)
            struct.pack_into("<I", header, 16, zlib.crc32(header[:92]))
            write_exact(fd, entries_at, entries)
            write_exact(fd, header_at, header)
        os.fsync(fd)


def hash_disk(disk):
    with open_disk(disk) as fd:
        return hash_range(fd, 0, os.fstat(fd).st_size)


# Building and running

def run_tool(argv, cwd):
    try:
        result = subprocess.run(argv, cwd=cwd, stdin=subprocess.DEVNULL,
                                stdout=subprocess.PIPE,
                                stderr=subprocess.STDOUT,
                                timeout=BUILD_TIMEOUT)
    except subprocess.TimeoutExpired as error:
        output = (error.stdout or b"").decode(errors="replace")
        raise TestFailure(f"timed out: {argv}\n{output}") from error
    check(result.returncode == 0,
          f"exit {result.returncode}: {argv}\n"
          f"{result.stdout.decode(errors='replace')}")


def check_relocatable(image, name):
    check(image[:2] == b"MZ", f"{name}: not a PE image")
    pe = struct.unpack_from("<I", image, 0x3c)[0]
    check(image[pe:pe + 4] == b"PE\0\0", f"{name}: bad PE signature")
    machine = struct.unpack_from("<H", image, pe + 4)[0]
    characteristics = struct.unpack_from("<H", image, pe + 22)[0]
    optional = pe + 24
    magic = struct.unpack_from("<H", image, optional)[0]
    subsystem = struct.unpack_from("<H", image, optional + 68)[0]
    # Data directory 5 is the base relocation table.
    reloc_rva, reloc_size = struct.unpack_from("<II", image, optional + 112 + 40)
    check(machine == 0x8664 and magic == 0x20b, f"{name}: not x86-64 PE32+")
    check(subsystem == 10, f"{name}: not an EFI application")
    check(not characteristics & 1 and reloc_rva and reloc_size,
          f"{name}: no base relocations")


def build_probe(work, name, exit_value):
    # Relative names in cwd: lld-link can mistake "/tmp/..." for an option.
    run_tool(["clang", "--target=x86_64-pc-windows-msvc", "-std=c11", "-O2",
              "-ffreestanding", "-fno-stack-protector", "-mno-red-zone",
              "-Wall", "-Wextra", "-Werror", f"-DPROBE_EXIT={exit_value}",
              "-c", str(HERE / "probe.c"), "-o", f"{name}.obj"], work)
    run_tool(["lld-link", "/subsystem:efi_application", "/entry:efi_main",
              "/nodefaultlib", "/dynamicbase", "/fixed:no",
              f"/out:{name}.efi", f"{name}.obj"], work)
    image = read_input(work / f"{name}.efi")
    check_relocatable(image, name)
    return image


class Machine:
    def __init__(self, work, qemu, data, variables):
        self.work = work
        self.qemu = qemu
        self.data = data
        self.variables = variables
        self.boots = 0

    @contextlib.contextmanager
    def start(self):
        """Cold boot with fresh firmware variables; QEMU never outlives this."""
        self.boots += 1
        vars_name = f"vars-{self.boots}.fd"
        log_path = self.work / f"boot-{self.boots}.log"
        write_new(self.work / vars_name, self.variables)
        # Fixed names relative to cwd keep caller paths, and any commas in
        # them, out of QEMU's option parser.
        argv = [
            self.qemu, *(["-L", self.data] if self.data else []),
            "-machine", "q35,accel=tcg", "-m", "512M",
            "-no-reboot", "-nic", "none", "-display", "none",
            "-serial", "stdio",
            "-device", "isa-debug-exit,iobase=0xf4,iosize=0x04",
            "-drive", "if=pflash,unit=0,format=raw,readonly=on,file=code.fd",
            "-drive", f"if=pflash,unit=1,format=raw,file={vars_name}",
            "-drive", "if=none,id=disk,format=raw,file=disk.raw",
            "-device", "virtio-blk-pci,drive=disk,romfile=,bootindex=0",
        ]
        with open(log_path, "xb") as log:
            process = subprocess.Popen(argv, cwd=self.work,
                                       stdin=subprocess.DEVNULL, stdout=log,
                                       stderr=subprocess.STDOUT)
            try:
                yield process, log_path
            finally:
                process.kill()  # Does nothing if QEMU has already exited.
                process.wait()

    @staticmethod
    def fail(message, log_path):
        tail = log_path.read_bytes()[-LOG_TAIL:].decode(errors="replace")
        raise TestFailure(f"{message}\n--- serial/QEMU output ---\n{tail}")

    def boot(self, expected, where):
        """Boot until a probe exits QEMU with the expected status."""
        with self.start() as (process, log_path):
            try:
                status = process.wait(BOOT_TIMEOUT)
            except subprocess.TimeoutExpired:
                status = f"timeout after {BOOT_TIMEOUT}s"
        if status != expected:
            self.fail(f"{where}: QEMU status {status}, expected "
                      f"{expected} (3 = A, 5 = B)", log_path)

    def boot_rejected(self, reason, where):
        """Boot until the selector reports `reason`, then stop QEMU."""
        rejection = b"FAIL " + reason
        rejection_line = b"RBT-SELECTOR: " + rejection + b"\r\n"
        deadline = time.monotonic() + BOOT_TIMEOUT
        with self.start() as (process, log_path):
            while (process.poll() is None and time.monotonic() < deadline
                   and rejection_line not in log_path.read_bytes()):
                time.sleep(0.05)
        # Firmware may retry the selector before QEMU stops, so allow repeats.
        said = re.findall(rb"RBT-SELECTOR: ([^\r\n]*)\r\n", log_path.read_bytes())
        if process.returncode != -signal.SIGKILL or set(said) != {b"start", rejection}:
            self.fail(f"{where}: QEMU status {process.returncode}, expected only "
                      f"{rejection!r} from the selector, got {said}", log_path)


def run_test(work, selector, code, variables, qemu, data, legacy):
    write_new(work / "selector.efi", selector)
    write_new(work / "code.fd", code)
    probe_a = build_probe(work, "probe-a", 1)
    probe_b = build_probe(work, "probe-b", 2)

    disk = work / "disk.raw"
    run_tool([sys.executable, str(INSTALLER),
              *(["--legacy-app-pool"] if legacy else []), "--trusted-bootstrap",
              str(work / "selector.efi"), str(work / "probe-a.efi"),
              str(disk)], REPO)
    size, expected_size = disk.stat().st_size, LEGACY_DISK_BYTES if legacy else DISK_BYTES
    check(size == expected_size, f"disk is {size} bytes, expected {expected_size}")

    installed, previous = read_records(disk)
    check(previous is None, f"fresh disk has two records: {previous}")
    check(installed.seq == 1 and installed.phase == STABLE
          and installed.good == SLOT_A_GOOD and installed.b == ABSENT,
          f"unexpected installed record: {installed}")
    check(installed.a.generation > 0
          and installed.highwater >= installed.a.generation
          and installed.a.length == len(probe_a)
          and installed.a.digest == hashlib.sha256(probe_a).digest(),
          f"installed record does not describe probe A: {installed}")
    baseline = snapshot(disk)
    machine = Machine(work, qemu, data, variables)

    where = "pending B"
    pending, stored = stage_b(disk, installed, probe_b)
    machine.boot(EXIT_B, where)
    tried = pending._replace(seq=pending.seq + 1, phase=TRIED)
    expect_records(disk, tried, pending, where)
    check_preserved(disk, baseline, stored, where)
    print(f"ok: {where} boots B and is marked tried")

    where = "tried B, cold reboot"
    machine.boot(EXIT_A, where)
    stable = tried._replace(seq=tried.seq + 1, phase=STABLE, b=ABSENT)
    expect_records(disk, stable, tried, where)
    check_preserved(disk, baseline, stored, where)
    print(f"ok: {where} falls back to A")

    where = "corrupt pending B"
    pending, stored = stage_b(disk, stable, probe_b, corrupt=True)
    machine.boot(EXIT_A, where)
    # The selector may reject B before or after recording the attempt. Both
    # are safe, and the surviving older record shows which one happened.
    latest, _ = read_records(disk)
    before = pending
    if latest.seq == pending.seq + 2:
        before = pending._replace(seq=pending.seq + 1, phase=TRIED)
    rejected = before._replace(seq=before.seq + 1, phase=STABLE, b=ABSENT)
    expect_records(disk, rejected, before, where)
    check_preserved(disk, baseline, stored, where)
    print(f"ok: {where} falls back to A in the same boot")

    if legacy:
        return
    where = "legacy extents on a new disk"
    # With B pending, a selector that got past the GPT would write a record.
    stage_b(disk, rejected, probe_b)
    use_legacy_extents(disk)
    before = hash_disk(disk)
    machine.boot_rejected(b"GPT partition geometry", where)
    check(hash_disk(disk) == before, f"{where}: disk changed")
    print(f"ok: {where} are refused without a launch or a write")


def required_env(name):
    value = os.environ.get(name)
    check(value, f"{name} must be set")
    return value


def main():
    parser = argparse.ArgumentParser(
        description="Test the boot selector's A/B fallback under OVMF.")
    parser.add_argument("selector", help="newly built selector EFI image")
    parser.add_argument("--legacy-app-pool", action="store_true",
                        help="test the legacy 723 MiB disk layout")
    args = parser.parse_args()
    try:
        selector = read_input(args.selector)
        check(selector[:2] == b"MZ", "selector is not a PE image")
        code = read_input(required_env("OVMF_CODE"))
        variables = read_input(required_env("OVMF_VARS"))
        qemu_name = os.environ.get("QEMU_BIN") or "qemu-system-x86_64"
        qemu = shutil.which(qemu_name)
        check(qemu, f"QEMU not found: {qemu_name}")
        data = os.environ.get("QEMU_DATA")
        with tempfile.TemporaryDirectory(prefix="rbt-boot-selector-") as work:
            # QEMU runs in the private directory, so make its paths absolute.
            run_test(Path(work).resolve(), selector, code, variables,
                     os.path.abspath(qemu), os.path.abspath(data) if data else None,
                     args.legacy_app_pool)
    except (TestFailure, OSError) as error:
        print(f"FAIL: {error}", file=sys.stderr)
        return 1
    print("PASS")
    return 0


if __name__ == "__main__":
    sys.exit(main())

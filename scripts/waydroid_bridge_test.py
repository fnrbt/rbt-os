#!/usr/bin/env python3
"""Offline integration test of the waydroid_bridge.py command line.

    python3 -I scripts/waydroid_bridge_test.py --inputs DIR

DIR holds the already downloaded, trusted files listed in INPUTS. Scratch space
is a temporary directory under DIR. Needs the `zstd` command, but no network.
"""

import argparse
from contextlib import contextmanager
from pathlib import Path
import stat
import subprocess
import sys
import tempfile

BRIDGE = Path(__file__).resolve().with_name("waydroid_bridge.py")
ARCHIVE = "18e25b04619a-android17-15885347.tar.zst"
INPUTS = (ARCHIVE, "aosp-libc++.so", "aosp-NOTICE")
TRANSLATOR = "system/lib64/libberberis_arm64.so"
TIMEOUT = 180


def check(condition, message):
    if not condition:
        sys.exit(f"FAIL: {message}")


def run(command, tree, *options, arch="x86_64"):
    return subprocess.run(
        [sys.executable, "-I", str(BRIDGE), command, "--arch", arch,
         "--bridge-dir", str(tree), *options],
        stdin=subprocess.DEVNULL, capture_output=True, text=True, timeout=TIMEOUT)


def accepted(result, label):
    check(result.returncode == 0,
          f"{label}: expected success, got {result.returncode}\n{result.stderr}")


def rejected(result, label, code=1):
    # An uncaught exception also exits with 1, but is not a deliberate rejection.
    check(result.returncode == code and "Traceback" not in result.stderr,
          f"{label}: expected a clean exit {code}, got {result.returncode}\n{result.stderr}")
    print(f"ok: {label}")


@contextmanager
def content(path, change):
    original = path.read_bytes()
    changed = change(original)
    check(changed != original, f"test did not change {path}")
    path.write_bytes(changed)  # Keeps the mode.
    try:
        yield
    finally:
        path.write_bytes(original)


@contextmanager
def parked(path, parking, link=False):
    """Move path out of the tree, optionally leaving a symlink to it."""
    path.rename(parking)
    try:
        if link:
            path.symlink_to(parking)
        yield
    finally:
        if link:
            path.unlink(missing_ok=True)
        parking.rename(path)


@contextmanager
def mode(path, bits):
    original = stat.S_IMODE(path.stat().st_mode)
    path.chmod(bits)
    try:
        yield
    finally:
        path.chmod(original)


@contextmanager
def extra_file(path):
    path.write_bytes(b"extra\n")
    try:
        path.chmod(0o644)
        yield
    finally:
        path.unlink()


@contextmanager
def extra_dir(path):
    path.mkdir()
    try:
        path.chmod(0o755)
        yield
    finally:
        path.rmdir()


def flip_middle_byte(data):
    middle = len(data) // 2
    return data[:middle] + bytes([data[middle] ^ 0xFF]) + data[middle + 1:]


def arm_first(data):
    return data.replace(b"=x86_64,arm64-v8a", b"=arm64-v8a,x86_64")


def test_verify(scratch, inputs):
    tree, parking = scratch / "bridge", scratch / "parked"
    accepted(run("prepare", tree, "--inputs", str(inputs)), "prepare")
    accepted(run("verify", tree), "verify pristine tree")
    print("ok: prepare and verify pristine tree")

    rejected(run("verify", tree, arch="aarch64"), "wrong architecture", code=2)

    translator = tree / TRANSLATOR
    cases = [
        ("tampered translator", content(translator, flip_middle_byte)),
        ("missing file", parked(translator, parking)),
        ("symlink to identical file", parked(translator, parking, link=True)),
        ("extra file", extra_file(tree / "system/lib64/libextra.so")),
        ("extra directory", extra_dir(tree / "system/extra")),
        ("world-writable file", mode(translator, 0o666)),
        ("setuid file", mode(tree / "system/bin/arm64/app_process64", 0o4755)),
        ("world-writable directory", mode(tree / "system/lib64", 0o777)),
        ("ARM-first bridge.prop", content(tree / "bridge.prop", arm_first)),
    ]
    for label, mutation in cases:
        with mutation:
            rejected(run("verify", tree), label)
        # Shows that the mutation alone caused the rejection.
        accepted(run("verify", tree), f"restored after {label}")


def test_bad_archive(scratch, inputs):
    bad_inputs, output = scratch / "bad-inputs", scratch / "output"
    bad_inputs.mkdir()
    output.mkdir()
    (bad_inputs / ARCHIVE).write_bytes(b"not the pinned archive\n")
    for name in INPUTS:
        if name != ARCHIVE:
            (bad_inputs / name).symlink_to(inputs / name)

    rejected(run("prepare", output / "bridge", "--inputs", str(bad_inputs)),
             "archive with wrong hash")
    check(not any(output.iterdir()), "failed prepare left files behind")


def main():
    parser = argparse.ArgumentParser(
        description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--inputs", required=True, type=Path, metavar="DIR")
    inputs = parser.parse_args().inputs.resolve()
    for name in INPUTS:
        check((inputs / name).is_file(), f"missing input file: {inputs / name}")

    with tempfile.TemporaryDirectory(prefix="bridge-test-", dir=inputs) as scratch:
        test_bad_archive(Path(scratch), inputs)
        test_verify(Path(scratch), inputs)
    print("PASS")


if __name__ == "__main__":
    main()

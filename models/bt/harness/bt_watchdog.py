#!/usr/bin/env python3
"""Run QEMU from the run directory, recording serial and enforcing deadlines."""
import os
from pathlib import Path
import re
import selectors
import socket
import subprocess
import sys
import time

STEP = re.compile(rb"\[bt\] STEP ([a-z0-9-]+) ([1-9][0-9]*)\r?")


def watch(vm, serial, total, boot):
    start = time.monotonic()
    end = start + total
    name, limit, deadline = "boot", boot, start + boot
    partial = b""
    with selectors.DefaultSelector() as sel:
        sel.register(vm.stdout, selectors.EVENT_READ)
        while True:
            left = min(end, deadline) - time.monotonic()
            if left <= 0 or not sel.select(left):
                if end < deadline:
                    return f"DEADLINE total after {total}s (step={name})"
                return f"DEADLINE step={name} after {limit}s"
            chunk = os.read(vm.stdout.fileno(), 65536)
            if not chunk:
                # Serial closed; no more progress is possible. Still bound exit.
                try:
                    vm.wait(timeout=max(0, min(end, deadline) - time.monotonic()))
                except subprocess.TimeoutExpired:
                    return f"DEADLINE step={name}: QEMU did not exit"
                return None
            serial.write(chunk)
            *lines, partial = (partial + chunk).split(b"\n")
            for line in lines:
                if m := STEP.fullmatch(line):
                    name = m[1].decode("ascii")
                    limit = int(m[2])
                    deadline = time.monotonic() + limit


def stop(vm):
    try:
        with socket.socket(socket.AF_UNIX) as mon:
            mon.settimeout(1)
            mon.connect("mon.sock")
            mon.sendall(b"quit\n")
        vm.wait(timeout=5)
        return
    except (OSError, subprocess.TimeoutExpired):
        pass
    vm.terminate()
    try:
        vm.wait(timeout=5)
    except subprocess.TimeoutExpired:
        vm.kill()
        vm.wait()


def main():
    total, boot = map(int, sys.argv[1:3])
    with open("serial.log", "wb", buffering=0) as serial, open("qemu.stderr", "wb") as err:
        with subprocess.Popen(sys.argv[3:], stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=err) as vm:
            try:
                failure = watch(vm, serial, total, boot)
                if failure:
                    Path("watchdog.txt").write_text(failure + "\n")
                    return 124
                return vm.returncode
            finally:
                if vm.poll() is None:
                    stop(vm)


if __name__ == "__main__":
    sys.exit(main())

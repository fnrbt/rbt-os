"""Stop the outer VM once the VMM has retired, not at an arbitrary delay."""
import os
import selectors
import subprocess
import sys
import time

serial, seconds, *qemu = sys.argv[1:]
stop = time.monotonic() + int(seconds)
with open(serial, "wb") as log, subprocess.Popen(qemu, stdout=subprocess.PIPE) as vm, selectors.DefaultSelector() as events:
    events.register(vm.stdout, selectors.EVENT_READ)
    pending = b""
    result = None
    try:
        while time.monotonic() < stop:
            if not events.select(max(0, stop - time.monotonic())):
                break
            chunk = os.read(vm.stdout.fileno(), 65536)
            if not chunk:
                raise SystemExit(f"QEMU exited before nested teardown: {vm.wait()}")
            log.write(chunk)
            pending += chunk
            lines = pending.split(b"\n")
            pending = lines.pop()
            result = next((line.strip() for line in lines if b"[HV] teardown: free pages" in line), None)
            if result is not None:
                if not result.endswith(b" OK"):
                    raise SystemExit("nested audio teardown did not reclaim its resources")
                break
        if result is None:
            raise SystemExit("nested audio timeout")
    finally:
        vm.terminate()
        try:
            vm.wait(timeout=5)
        except subprocess.TimeoutExpired:
            vm.kill()
            vm.wait()

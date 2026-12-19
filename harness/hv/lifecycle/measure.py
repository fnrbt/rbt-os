#!/usr/bin/env python3
"""Managed crash/recovery checker and stock-Linux workload oracle."""
import os
import re
import socket
import subprocess
import sys
import time
from pathlib import Path


RECORD = r"HV-SMP id=(\d+) boot=(\d+) cpu=(\d+) batches=(\d+) check=(\d+)$"
PANIC = r"Kernel panic - not syncing: sysrq triggered crash"
MOD = 65521
A = pow(33, 32768, MOD)
B = 0
for i in range(32768):
    B = (33 * B + i) % MOD


def require(ok, why):
    if not ok:
        raise SystemExit(f"FAIL: {why}")


def checksum(batches):
    a, b, x = A, B, 1
    while batches:
        if batches & 1:
            x = (a * x + b) % MOD
        a, b = a * a % MOD, ((a + 1) * b) % MOD
        batches >>= 1
    return x


def work(label, elapsed_ms, text, guests, nested=False):
    measurements = []
    for guest, boot in guests:
        prefix = rf"\[G{guest}\] " if nested else ""
        by_cpu = [[], []]
        for g, b, c, batches, check in re.findall(rf"(?m)^{prefix}.*?{RECORD}", text[guest]):
            g, b, c, batches, check = map(int, (g, b, c, batches, check))
            require(g == guest and b == boot and c in (0, 1), f"{label}: wrong SMP record identity")
            require(batches > 0 and check == checksum(batches), f"{label}: wrong CPU work checksum")
            by_cpu[c].append(batches)
        for cpu, history in enumerate(by_cpu):
            require(len(history) >= 2 and all(a < b for a, b in zip(history, history[1:])),
                    f"{label}: guest {guest} CPU {cpu} did not make monotonic progress: {history}")
            measurements.append(f"guest{guest}.cpu{cpu}={history[-1] - history[0]}")
    print(f"{label}: {elapsed_ms} ms; observed 32768-iteration batches {' '.join(measurements)}", flush=True)


def disk_sector(path, guest):
    with path.open("rb") as f:
        f.seek((2048 + 8) * 512)
        match = re.fullmatch(rb"FSC-MANAGED %d ([0-9]+)\n\x00*" % guest, f.read(512))
    require(match is not None, f"guest {guest}: wrong durable signature")
    return int(match[1])


def nested(path):
    log = path.read_text(errors="replace")
    marker = r"(?m)^\[MANAGER-LIFECYCLE\] "
    pos = 0

    def next_record(pattern):
        nonlocal pos
        match = re.search(marker + pattern + "$", log[pos:])
        require(match is not None, f"missing lifecycle record: {pattern}")
        start = pos + match.start()
        pos += match.end()
        return start, match

    def window(label, guests):
        next_record(f"begin {label}")
        start = pos
        end, m = next_record(rf"end {label} elapsed-ms=(\d+) guest0=(\d+) guest1=(\d+)")
        elapsed_ms, beat0, beat1 = map(int, m.groups())
        require(elapsed_ms >= 8000 and beat1 >= 2 and (beat0 >= 2 if len(guests) == 2 else beat0 == 0),
                f"{label}: incomplete timed heartbeat proof")
        work(label, elapsed_ms, [log[start:end]] * 2, guests, nested=True)
        return log[start:end]

    # Two vCPUs from each VM share exactly the same two host CPUs.
    placements = re.findall(r"(?m)^\[HV\] vcpu ([01]) pid=\d+ host-cpu=(\d+)$", log)
    require(len(placements) == 4 and placements[:2] == placements[2:] and
            placements[0][1] != placements[1][1], f"wrong contended host placement: {placements}")
    window("contended", [(0, 1), (1, 1)])
    next_record("request crash 0")
    start = pos
    end, _ = next_record("crashed 0")
    fault = log[start:end]
    require(re.search(r"(?m)^\[G0\] .*HV-LIFECYCLE-PANIC id=0 boot=1$", fault) and
            re.search(r"(?m)^\[G0\] .*" + PANIC, fault) and "[HV] stop: triple fault" in fault,
            "guest 0 did not actually enter the expected triple-fault path")
    during_crash = window("survivor", [(1, 1)])
    require(not re.search(r"(?m)^\[G0\].*(?:HV-HEARTBEAT|HV-SMP)", during_crash),
            "crashed guest continued running")
    _, m = next_record(r"recovered 0 elapsed-ms=(\d+) peer-heartbeats=(\d+)")
    downtime, beats = map(int, m.groups())
    require(downtime > 0 and beats >= 2, "no observed survivor progress through recovery")
    print(f"recovery request to two new disk heartbeats: {downtime} ms; survivor heartbeats={beats}")
    window("recovered", [(0, 2), (1, 1)])
    print("PASS: managed SMP contention and isolated guest crash/recovery")


def oracle(workdir, qemu, sockets):
    vms = {}

    def start(guest, boot):
        log = workdir / f"oracle-{guest}-{boot}.log"
        serial = sockets / f"serial-{guest}-{boot}.sock"
        image = workdir / f"disk{guest}.img"
        log.write_text("")
        serial.unlink(missing_ok=True)
        cmd = [qemu,
               "-machine", "q35,accel=kvm", "-cpu", "host", "-m", "512", "-smp", "2", "-display", "none",
               "-nodefaults", "-monitor", "none", "-no-reboot", "-kernel", os.environ["VMLINUZ"],
               "-initrd", str(workdir / "initrd.gz"), "-append",
               f"console=ttyS0 rdinit=/init printk.time=0 loglevel=7 panic=1 reboot=triple hvboot={boot}",
               "-chardev", f"socket,id=uart,path={serial},server=on,wait=off,logfile={log}",
               "-serial", "chardev:uart", "-blockdev", f"driver=file,node-name=dfile,filename={image}",
               "-blockdev", "driver=raw,file=dfile,offset=1048576,size=8388608,node-name=guestdisk",
               "-device", "virtio-blk-pci,drive=guestdisk", "-netdev", "user,id=net,restrict=on",
               "-device", f"virtio-net-pci,netdev=net,mac=52:54:00:12:34:{56 + guest}"]
        with (workdir / f"oracle-{guest}-{boot}.out").open("w") as stderr:
            proc = subprocess.Popen(cmd, stdout=stderr, stderr=subprocess.STDOUT)
        vms[guest] = (proc, log, serial)

    def wait_ready(guest, boot):
        proc, log, _ = vms[guest]
        limit = time.monotonic() + 40
        while proc.poll() is None and time.monotonic() < limit:
            text = log.read_text(errors="replace")
            require("HV-MANAGED-FAIL" not in text and "Kernel panic" not in text, f"unexpected guest failure: {log}")
            ready = re.search(rf"HV-MANAGED-READY id={guest} cpus=2 counter=(\d+)", text)
            if ready and all(re.search(rf"HV-SMP id={guest} boot={boot} cpu={cpu} batches=", text) for cpu in (0, 1)):
                return int(ready[1])
            time.sleep(0.05)
        raise SystemExit(f"FAIL: Linux guest {guest} boot {boot} did not become ready: {log}")

    def window(label, guests):
        files = [vms[guest][1] for guest in (0, 1)]
        offsets = [p.stat().st_size for p in files]
        started = time.monotonic_ns()
        time.sleep(8)
        elapsed_ms = (time.monotonic_ns() - started) // 1_000_000
        text = [p.read_bytes()[off:].decode(errors="replace").replace("\r", "") for p, off in zip(files, offsets)]
        for guest, _ in guests:
            require(vms[guest][0].poll() is None, f"{label}: unexpected guest exit")
            require(len(re.findall(r"(?m)HV-HEARTBEAT \d+$", text[guest])) >= 2,
                    f"{label}: guest {guest} disk liveness stalled")
        work(label, elapsed_ms, text, guests)

    try:
        start(0, 1)
        wait_ready(0, 1)
        start(1, 1)
        wait_ready(1, 1)
        window("oracle-contended", [(0, 1), (1, 1)])
        proc, log, serial = vms[0]
        with socket.socket(socket.AF_UNIX) as uart:
            uart.settimeout(0.25)
            uart.connect(str(serial))
            uart.sendall(b"\n")
            limit = time.monotonic() + 15
            # Drain the panic dump; leaving a connected serial socket unread
            # can stall the emulated UART before Linux reaches reboot.
            while proc.poll() is None and time.monotonic() < limit:
                try:
                    if not uart.recv(16384):
                        break
                except TimeoutError:
                    pass
            require(proc.poll() is not None or time.monotonic() < limit, f"crash guest did not exit: {log}")
            require(proc.wait(timeout=2) == 0, "unexpected crash-guest QEMU exit status")
        text = log.read_text(errors="replace")
        require(re.search(PANIC, text) and "HV-LIFECYCLE-PANIC id=0 boot=1" in text and
                text.count("Kernel panic") == 1 and "HV-MANAGED-FAIL" not in text,
                f"stock Linux did not panic through SysRq: {log}")
        persisted = disk_sector(workdir / "disk0.img", 0)
        require(persisted > 0, "crashed guest did not retain its writes")
        window("oracle-survivor", [(1, 1)])
        start(0, 2)
        require(wait_ready(0, 2) == persisted, "restarted guest did not read its last durable write")
        window("oracle-recovered", [(0, 2), (1, 1)])
        for guest in (0, 1):
            text = vms[guest][1].read_text(errors="replace")
            require("Kernel panic" not in text and "HV-MANAGED-FAIL" not in text, f"guest {guest} failed after recovery")
        print("PASS: stock Linux dual SMP, isolated SysRq panic, and durable restart")
    finally:
        for proc, _, _ in vms.values():
            if proc.poll() is None:
                proc.terminate()
        for proc, _, _ in vms.values():
            try:
                proc.wait(timeout=5)
            except subprocess.TimeoutExpired:
                proc.kill()
                proc.wait()


if sys.argv[1] == "nested":
    nested(Path(sys.argv[2]))
elif sys.argv[1] == "oracle":
    oracle(Path(sys.argv[2]), sys.argv[3], Path(sys.argv[4]))
else:
    raise SystemExit("usage: measure.py nested LOG | oracle WORKDIR QEMU SOCKDIR")

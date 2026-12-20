#!/usr/bin/env python3
"""Run the managed disk workload on two live stock Linux/QEMU guests."""
import json
import signal
import socket
import subprocess
import sys
import time
from contextlib import ExitStack
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from managed_check import (MARKER_OFFSET, STRESS, check_persisted, check_records, check_resets, check_trace,
                           disk_counter, disk_trace, no_guest_failure, require)

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts/storage"))
from qemu_session import qmp, stop_process


class Guest:
    def __init__(self, stack, qemu, kernel, work, guest, image, cow, phase, managed_io):
        self.guest = guest
        self.log = work / f"oracle-{guest}-{phase}.log"
        self.log.write_bytes(b"")
        cmdline = "console=ttyS0 rdinit=/init printk.time=0 loglevel=7"
        network = "user,id=net,restrict=on"
        if managed_io:
            cmdline += " hvmanagedio=1"
            network += f",net=10.0.{100 + guest}.0/24,host=10.0.{100 + guest}.1"
        if cow:
            cmdline += " hvcow=1"
            block = ["-drive", f"file={image},format=qcow2,if=none,id=guestdisk"]
        else:
            block = ["-blockdev", f"driver=file,node-name=dfile,filename={image}",
                     "-blockdev", "driver=raw,file=dfile,offset=1048576,size=8388608,node-name=guestdisk"]
        if STRESS:
            # QEMU only advertises FLR downstream of a PCIe root port.
            block += ["-device", "pcie-root-port,id=rp,addr=02.0,chassis=1",
                      "-device", "virtio-blk-pci,drive=guestdisk,bus=rp,disable-legacy=on"]
        else:
            block += ["-device", "virtio-blk-pci,drive=guestdisk"]
        # Pass only this monitor connection to this QEMU. No discovery or
        # shared listener is needed to control either VM.
        output = stack.enter_context(self.log.with_suffix(".qemu").open("wb"))
        monitor, child = socket.socketpair()
        self.monitor = stack.enter_context(monitor)
        with child:
            fd = child.fileno()
            self.proc = subprocess.Popen([
                qemu, "-machine", "q35,accel=kvm", "-cpu", "host", "-m", "512", "-smp", "2",
                "-display", "none", "-nodefaults", "-monitor", "none", "-serial", f"file:{self.log}",
                "-chardev", f"socket,id=qmp,fd={fd}", "-mon", "chardev=qmp,mode=control",
                "-kernel", kernel, "-initrd", str(work / "initrd.gz"), "-append", cmdline, *block,
                "-netdev", network,
                "-device", f"virtio-net-pci,netdev=net,mac=52:54:00:12:34:{56 + guest}",
            ], stdin=subprocess.DEVNULL, stdout=output, stderr=subprocess.STDOUT, pass_fds=(fd,))
        stack.callback(stop_process, self.proc)
        monitor.settimeout(5)
        self.stream = stack.enter_context(monitor.makefile("rwb"))
        greeting = self.stream.readline()
        require(greeting and "QMP" in json.loads(greeting), f"QEMU did not start: {self.log.with_suffix('.qemu')}")
        self.command("qmp_capabilities")

    def command(self, op):
        return qmp(self.stream, op)

    def trace(self):
        log = self.log.read_text(errors="replace").replace("\r", "")
        no_guest_failure(log)
        return disk_trace(log, self.guest)

    def wait(self, deadline, *, boots, beats):
        while self.proc.poll() is None and time.monotonic() < deadline:
            ready, entries = self.trace()
            require(len(ready) <= boots, f"unexpected boot: {self.log}")
            if len(ready) == boots and len(entries) >= beats:
                return ready, entries
            time.sleep(0.05)
        require(False, f"guest did not reach {boots} boot(s) and {beats} durable heartbeat(s): {self.log}")

    def quit(self):
        self.command("quit")
        require(self.proc.wait(timeout=5) == 0, f"QEMU did not exit cleanly: {self.log}")

    def force_off(self):
        require(self.proc.poll() is None, f"QEMU exited before forced power-off: {self.log}")
        self.proc.kill()
        require(self.proc.wait(timeout=5) == -signal.SIGKILL, f"QEMU did not lose power: {self.log}")

    def expect_stale_monitor(self):
        # Keep the old monitor open on our side. A stale command must fail
        # at the transport, not be interpreted by the replacement QEMU.
        try:
            self.monitor.sendall(b'{"execute":"system_reset","id":"stale"}\n')
            for line in self.stream:
                require(json.loads(line).get("id") != "stale", f"dead QEMU answered stale reset: {self.log}")
        except (BrokenPipeError, ConnectionResetError):
            return


def create_overlay(image, base):
    require(not image.exists(), f"refusing to replace {image}")
    subprocess.run(["qemu-img", "create", "-q", "-f", "qcow2", "-F", "raw", "-b", base, image], check=True)


def offline_counter(work, guest, image, cow):
    if not cow:
        return disk_counter(guest, image, MARKER_OFFSET)
    # Have QEMU's qcow2 driver read back the first nine guest sectors after
    # closing the live view, rather than trying to decode qcow2 ourselves.
    sample = work / f"oracle-{guest}.sector"
    subprocess.run(["qemu-img", "dd", "-f", "qcow2", "bs=512", "count=9", f"if={image}", f"of={sample}"], check=True)
    try:
        return disk_counter(guest, sample, 8 * 512)
    finally:
        sample.unlink()


def exercise(qemu, kernel, work, cow, deadline, images, phase, initial, forced=False):
    managed_io = forced and not cow
    with ExitStack() as stack:
        def start(guest, label):
            return Guest(stack, qemu, kernel, work, guest, images[guest], cow, label, managed_io)

        left, right = start(0, phase), start(1, phase)
        if STRESS:
            from managed_cost import measure
            measure(work, deadline, (left, right))
        left_boots, left_initial = 1, initial[0]
        for vm in (left, right):
            vm.wait(deadline, boots=1, beats=2)
        if phase == "reset":
            left.command("stop")
            require(left.command("query-status")["status"] == "paused", "QEMU did not pause guest 0")
            _, frozen = left.trace()
            _, active = right.trace()
            right.wait(deadline, boots=1, beats=len(active) + 3)
            ready, paused = left.trace()
            require(len(ready) == 1 and len(frozen) == len(paused), "paused guest 0 made disk progress")
            left.command("cont")
            left.wait(deadline, boots=1, beats=len(paused) + 2)

            _, before_reset = left.trace()
            _, active = right.trace()
            left.command("system_reset")
            # Count two heartbeats after the second READY, not a possible
            # final heartbeat emitted by the first boot during reset.
            ready, all_beats = left.wait(deadline, boots=2, beats=len(before_reset))
            first_boot = sum(beat.start() < ready[1].start() for beat in all_beats)
            left.wait(deadline, boots=2, beats=first_boot + 2)
            right.wait(deadline, boots=1, beats=len(active) + 2)
            left_boots = 2
        if forced:
            left.force_off()
            if STRESS:
                check_resets(left.log.read_text(errors="replace"), 0, images[0], left_boots)
            _, active = right.trace()
            old_ready, old_beats = left.trace()
            last = check_trace(0, old_ready, old_beats, left_boots, left_initial)
            left_initial = offline_counter(work, 0, images[0], cow)
            check_persisted(0, last, left_initial)
            right.wait(deadline, boots=1, beats=len(active) + 3)
            require(right.command("query-status")["status"] == "running", "sibling stopped during power loss")

            _, active = right.trace()
            recovered = start(0, "power-cycle")
            left.expect_stale_monitor()
            ready, _ = recovered.wait(deadline, boots=1, beats=2)
            require(all(ready[0][3] != old[3] for old in old_ready), "power cycle reused a Linux boot identity")
            require(int(ready[0][2]) == left_initial, "power cycle did not reopen the exact offline disk counter")
            right.wait(deadline, boots=1, beats=len(active) + 2)
            require(right.command("query-status")["status"] == "running", "sibling stopped during restart")
            print(f"stock Linux forced power cycle: guest 0 reopened offline counter {left_initial}; stale reset rejected",
                  flush=True)
            left, left_boots = recovered, 1
        left.quit()
        if phase == "reset":
            _, active = right.trace()
            right.wait(deadline, boots=1, beats=len(active) + 2)
        right.quit()

    persisted = []
    boot_ids = set()
    for vm, image, boots, prior in zip((left, right), images, (left_boots, 1), (left_initial, initial[1])):
        guest = vm.guest
        ready, beats = vm.trace()
        last = check_trace(guest, ready, beats, boots, prior)
        counter = offline_counter(work, guest, image, cow)
        check_persisted(guest, last, counter)
        if forced and guest == 0:
            ready = old_ready + ready
            beats = old_beats + beats
        require(boot_ids.isdisjoint(entry[3] for entry in ready), "guests shared a Linux boot identity")
        boot_ids.update(entry[3] for entry in ready)
        if managed_io:
            check_records(guest, image, ready, beats, counter)
            if STRESS:
                check_resets(vm.log.read_text(errors="replace"), guest, image, boots)
        print(f"stock Linux {phase}: guest {guest}, {len(ready)} boot(s), offline counter {counter}", flush=True)
        persisted.append(counter)
    return persisted


def main(qemu, kernel, directory, mode, seconds, boots):
    work = Path(directory)
    cow = mode == "fresh"
    deadline = time.monotonic() + int(seconds)
    if cow:
        base = work / "cow.raw"
        images = [work / f"oracle{guest}.qcow2" for guest in (0, 1)]
        for image in images:
            create_overlay(image, base)
    else:
        images = [work / f"disk{guest}.img" for guest in (0, 1)]
    persisted = exercise(qemu, kernel, work, cow, deadline, images, "reset", (0, 0), forced=boots == "3")
    if cow:
        images[0].unlink()
        create_overlay(images[0], base)
        exercise(qemu, kernel, work, cow, deadline, images, "rollback", (0, persisted[1]))


if __name__ == "__main__":
    try:
        main(*sys.argv[1:])
    except (OSError, RuntimeError, subprocess.SubprocessError) as error:
        sys.exit(f"FAIL: managed Linux disk oracle: {error}")

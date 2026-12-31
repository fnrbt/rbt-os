#!/usr/bin/env python3
"""Boot the images built by arm64_linux_oracle.sh and check Linux's report against its FDT.

Raw serial logs and runtime DTBs stay in .cache/arm64-linux/linux-{ram}-{cpus}.{log,dtb}.
Environment: QEMU_SYSTEM_AARCH64.
"""
import base64
import binascii
import ctypes
import gzip
import os
import re
import socket
import struct
import subprocess
import sys
import zlib
from collections import defaultdict
from collections.abc import Iterator
from pathlib import Path
from tempfile import TemporaryDirectory

from arm64_devices import PROFILES, qemu_args, vm_lock

OUT = Path(__file__).resolve().parent.parent / ".cache/arm64-linux"
TIMEOUT = 35
DISK_BYTES = 1 << 20
NET, BLOCK, GPU = 1, 2, 16
BLK_F_FLUSH = 9
F_VERSION_1 = 32
FDT_ERR_NOTFOUND = 1

libfdt = ctypes.CDLL("libfdt.so.1")
libfdt.fdt_getprop.restype = ctypes.c_void_p
libfdt.fdt_get_name.restype = ctypes.c_char_p


class ProbeError(Exception):
    pass


def check(condition: object, message: str) -> None:
    if not condition:
        raise ProbeError(message)


class Fdt:
    """Just enough libfdt for QEMU virt's own, trusted DTB."""

    def __init__(self, blob: bytes) -> None:
        self.blob = blob
        error = libfdt.fdt_check_full(blob, ctypes.c_size_t(len(blob)))
        check(error == 0, f"fdt_check_full: {error}")

    def node(self, path: str) -> int | None:
        offset = libfdt.fdt_path_offset(self.blob, path.encode())
        check(offset >= 0 or offset == -FDT_ERR_NOTFOUND, f"FDT {path}: error {offset}")
        return offset if offset >= 0 else None

    def required(self, path: str) -> int:
        offset = self.node(path)
        check(offset is not None, f"FDT has no {path}")
        return offset

    def children(self, node: int) -> Iterator[int]:
        child = libfdt.fdt_first_subnode(self.blob, node)
        while child >= 0:
            yield child
            child = libfdt.fdt_next_subnode(self.blob, child)
        check(child == -FDT_ERR_NOTFOUND, f"FDT subnodes: error {child}")

    def name(self, node: int) -> str:
        return libfdt.fdt_get_name(self.blob, node, None).decode()

    def prop(self, node: int, name: str) -> bytes:
        """The raw value; empty if absent."""
        length = ctypes.c_int()
        value = libfdt.fdt_getprop(self.blob, node, name.encode(), ctypes.byref(length))
        return ctypes.string_at(value, length.value) if value else b""

    def strings(self, node: int, name: str) -> list[str]:
        return self.prop(node, name).decode().split("\0")[:-1]

    def cells(self, node: int, name: str) -> tuple[int, ...]:
        value = self.prop(node, name)
        return struct.unpack(f">{len(value) // 4}I", value)

    def regs(self, node: int) -> list[tuple[int, int]]:
        """(base, size) pairs; the caller has checked that both take two cells."""
        value = self.prop(node, "reg")
        return list(struct.iter_unpack(">QQ", value))

    def compatible(self, name: str) -> list[int]:
        """The root's children compatible with name."""
        return [n for n in self.children(0) if name in self.strings(n, "compatible")]

    def reservations(self) -> list[tuple[int, int]]:
        result = []
        for index in range(libfdt.fdt_num_mem_rsv(self.blob)):
            base, size = ctypes.c_uint64(), ctypes.c_uint64()
            error = libfdt.fdt_get_mem_rsv(self.blob, index, ctypes.byref(base), ctypes.byref(size))
            check(error == 0, f"FDT reserve map: error {error}")
            result.append((base.value, size.value))
        return result


def spans(regions: list[tuple[int, int]]) -> str:
    return " ".join(f"{base:#x}+{size:#x}" for base, size in regions) or "none"


def within(regions: list[tuple[int, int]], start: int, end: int) -> bool:
    return any(base <= start < end <= base + size for base, size in regions)


def show(label: str, value: object) -> None:
    print(f"  {label:<20} {value}")


def boot(ram: str, cpus: int, log: Path) -> None:
    with TemporaryDirectory(dir=OUT) as tmp, log.open("wb") as output:
        disk = Path(tmp) / "blank.raw"
        with disk.open("wb") as image:
            image.truncate(DISK_BYTES)
        peer, child = socket.socketpair()
        with peer, child:
            command = [
                os.environ.get("QEMU_SYSTEM_AARCH64", "qemu-system-aarch64"),
                *qemu_args(disk, child, ram, cpus),
                "-monitor", "none",
                "-serial", "stdio",
                "-kernel", str(OUT / "Image"),
                "-initrd", str(OUT / "initrd.gz"),
                "-append", "console=ttyAMA0 loglevel=3 nokaslr panic=-1",
                "-no-reboot",
            ]
            with vm_lock():
                try:
                    status = subprocess.run(
                        command, stdin=subprocess.DEVNULL, stdout=output, stderr=subprocess.STDOUT,
                        pass_fds=(child.fileno(),), timeout=TIMEOUT,
                    ).returncode
                except subprocess.TimeoutExpired:
                    raise ProbeError(f"QEMU still running after {TIMEOUT} s") from None
    check(status == 0, f"QEMU exit status {status}")


def read_report(log: Path) -> tuple[dict[str, list[str]], bytes]:
    """The ORACLE key=value lines and the runtime FDT."""
    lines = log.read_bytes().decode("utf-8", "replace").replace("\r", "").split("\n")
    errors = [line for line in lines if "ORACLE ERROR" in line]
    check(not errors, "; ".join(errors))
    for marker in ("FDT_BEGIN", "FDT_END", "DONE"):
        check(lines.count(f"ORACLE {marker}") == 1, f"not exactly one ORACLE {marker}")
    begin, end = lines.index("ORACLE FDT_BEGIN"), lines.index("ORACLE FDT_END")
    try:
        blob = gzip.decompress(base64.b64decode("".join(lines[begin + 1:end]), validate=True))
    except (binascii.Error, EOFError, OSError, zlib.error) as error:
        raise ProbeError(f"damaged FDT dump: {error}") from error
    facts = defaultdict(list)
    for line in lines:
        if match := re.fullmatch(r"ORACLE (\w+)=(.*)", line):
            facts[match[1]].append(match[2])
    return facts, blob


def only(facts: dict[str, list[str]], key: str) -> str:
    values = facts.get(key, [])
    check(len(values) == 1, f"expected one {key}, got {values}")
    return values[0]


def parse(pattern: str, text: str) -> re.Match[str]:
    match = re.match(pattern, text)
    check(match, f"cannot parse {text!r}")
    return match


def check_memory(facts: dict[str, list[str]], fdt: Fdt, ram: str) -> None:
    ram_bytes = int(ram.removesuffix("M")) << 20
    banks = [reg for node in fdt.children(0) if fdt.strings(node, "device_type") == ["memory"]
             for reg in fdt.regs(node)]
    show("FDT memory", spans(banks))
    check(sum(size for _, size in banks) == ram_bytes, f"FDT memory is not {ram}")

    iomem = [(int(m[1], 16), int(m[2], 16) + 1) for line in facts["iomem"]
             if (m := re.fullmatch(r"([0-9a-f]+)-([0-9a-f]+) : System RAM", line))]
    system_ram = [(start, end - start) for start, end in iomem]
    show("Linux System RAM", spans(system_ram))
    check(sum(size for _, size in system_ram) == ram_bytes, f"Linux System RAM is not {ram}")
    check(all(within(banks, start, end) for start, end in iomem), "System RAM outside FDT memory")

    show("FDT reserve map", spans(fdt.reservations()))
    reserved = fdt.node("/reserved-memory")
    if reserved is None:
        show("/reserved-memory", "absent")
    else:
        show("/reserved-memory", ", ".join(
            f"{fdt.name(node)} {spans(fdt.regs(node))}" for node in fdt.children(reserved)) or "empty")

    memblock = [parse(r"\s*\d+: 0x([0-9a-f]+)\.\.0x([0-9a-f]+)", line)
                for line in facts["memblock_reserved"]]
    check(memblock, "no memblock reservations")
    regions = [(int(m[1], 16), int(m[2], 16) - int(m[1], 16) + 1) for m in memblock]
    show("memblock reserved", f"{len(regions)} regions, {sum(s for _, s in regions) // 1024} KiB, "
         f"largest {spans([max(regions, key=lambda region: region[1])])}")

    chosen = fdt.required("/chosen")
    start, end = (int.from_bytes(fdt.prop(chosen, f"linux,initrd-{edge}"), "big")
                  for edge in ("start", "end"))
    show("/chosen initrd", f"{start:#x}..{end:#x}")
    check(within(banks, start, end), "initrd outside FDT memory")
    check(end - start == (OUT / "initrd.gz").stat().st_size, "initrd size differs from initrd.gz")


def check_cpus(facts: dict[str, list[str]], fdt: Fdt, cpus: int) -> None:
    online = only(facts, "cpu_online")
    show("CPUs online", online)
    check(online == f"0-{cpus - 1}", f"expected {cpus} CPUs online")

    nodes = [node for node in fdt.children(fdt.required("/cpus"))
             if fdt.strings(node, "device_type") == ["cpu"]
             and fdt.strings(node, "status") in ([], ["okay"], ["ok"])]
    mpidrs = [int.from_bytes(fdt.prop(node, "reg"), "big") for node in nodes]
    show("FDT MPIDRs", " ".join(map(hex, mpidrs)))
    check(len(set(mpidrs)) == len(mpidrs) == cpus, f"expected {cpus} enabled FDT CPUs")
    check(all(fdt.strings(node, "enable-method") == ["psci"] for node in nodes),
          "a CPU's enable-method is not psci")
    psci = fdt.required("/psci")
    method = fdt.strings(psci, "method")
    show("PSCI", f"{' '.join(method)} ({' '.join(fdt.strings(psci, 'compatible'))})")
    check(method in (["hvc"], ["smc"]), "no PSCI method")

    gics = fdt.compatible("arm,gic-v3")
    check(len(gics) == 1, "expected one FDT GICv3")
    distributor, *rest = fdt.regs(gics[0])
    redistributors = rest[:(fdt.cells(gics[0], "#redistributor-regions") or (1,))[0]]
    show("GICv3 distributor", spans([distributor]))
    show("GICv3 redistributor", spans(redistributors))
    dmesg = [re.sub(r"^\[[ \d.]+\] ", "", line) for line in facts["dmesg"]]
    for line in dmesg:
        show("dmesg", line)
    found = {int(m[1], 16): int(m[2], 16) for line in dmesg
             if (m := re.search(r"GICv3: CPU\d+: found redistributor ([0-9a-f]+) region \d+:0x([0-9a-f]+)",
                                line))}
    check(found.keys() == set(mpidrs), "Linux's redistributors do not match the FDT MPIDRs")
    check(all(within(redistributors, base, base + 1) for base in found.values()),
          "a redistributor is outside the FDT regions")

    timers = fdt.compatible("arm,armv8-timer")
    check(len(timers) == 1, "expected one FDT armv8 timer")
    interrupts = list(zip(*[iter(fdt.cells(timers[0], "interrupts"))] * 3))
    check(len(interrupts) >= 3 and all(kind == 1 for kind, _, _ in interrupts),
          "FDT timer interrupts are not PPIs")
    intids = {"phys": interrupts[1][1] + 16, "virt": interrupts[2][1] + 16}
    show("FDT timer INTIDs", f"EL1 non-secure physical {intids['phys']}, virtual {intids['virt']}")

    clocksource = only(facts, "clocksource")
    show("clocksource", clocksource)
    check(clocksource == "arch_sys_counter", "clocksource is not the architected counter")
    modes = [m[1] for line in dmesg
             if (m := re.search(r"arch_timer: cp15 timer\(s\) running at \S+ \((\w+)\)", line))]
    check(len(modes) == 1 and modes[0] in intids, f"unexpected arch_timer mode {modes}")
    line = parse(r"\s*\d+:((?:\s+\d+)+)\s+GICv3\s+(\d+)\s+Level\s+arch_timer$",
                 only(facts, "interrupt"))
    counts, intid = [int(count) for count in line[1].split()], int(line[2])
    show("arch_timer", f"{modes[0]} INTID {intid}, counts {' '.join(map(str, counts))}")
    check(len(counts) == cpus and min(counts) > 0, "a CPU took no timer interrupts")
    check(intid == intids[modes[0]], f"Linux's {modes[0]} timer INTID differs from the FDT")


def check_devices(facts: dict[str, list[str]], fdt: Fdt) -> None:
    slots = {fdt.regs(node)[0][0]: node for node in fdt.compatible("virtio,mmio")}
    features = {}
    for line in facts["virtio"]:
        name, base, device, driver, bits = parse(
            r"(\S+) base=(0x[0-9a-f]+) device=(0x[0-9a-f]+) driver=(\S+) features=([01]+)$",
            line).groups()
        base, device = int(base, 16), int(device, 16)
        check(base in slots, f"{name} at {base:#x} has no FDT slot")
        kind, spi, _ = fdt.cells(slots[base], "interrupts")
        check(kind == 0, f"{name}'s FDT interrupt is not an SPI")
        check(device not in features, f"more than one virtio device {device}")
        features[device] = int(bits[::-1], 2)  # sysfs puts bit 0 first
        show(name, f"id {device} {driver} FDT {spans(fdt.regs(slots[base]))} INTID {spi + 32} "
             f"features {features[device]:#x}")
        check(driver != "none", f"{name} has no driver")
        check(features[device] >> F_VERSION_1 & 1, f"{name} is not modern")
    check(features.keys() == {NET, BLOCK, GPU}, f"unexpected virtio devices {sorted(features)}")

    sectors, sector_size = int(only(facts, "vda_size")), int(only(facts, "vda_logical_block_size"))
    cache, flush = only(facts, "vda_write_cache"), features[BLOCK] >> BLK_F_FLUSH & 1
    show("vda", f"{sectors} sectors x {sector_size}, {cache}, FLUSH {flush}")
    check(sector_size == 512 and sectors * 512 == DISK_BYTES, "unexpected vda geometry")
    check(flush and cache == "write back", "vda has no flushable write cache")

    mtu = int(only(facts, "eth0_mtu"))
    show("eth0 MTU", mtu)
    check(mtu == 1500, "unexpected eth0 MTU")

    for connector in facts["drm"]:
        show("DRM", connector)
    size = only(facts, "fb0_virtual_size")
    show("fb0", size)
    check(size == "640,480", "fb0 is not 640x480")
    check(any(connector.endswith(" status=connected mode=640x480") for connector in facts["drm"]),
          "no connected 640x480 DRM connector")


def probe(ram: str, cpus: int) -> None:
    stem = f"linux-{ram}-{cpus}"
    log, dtb = OUT / f"{stem}.log", OUT / f"{stem}.dtb"
    dtb.unlink(missing_ok=True)
    print(f"{stem}: {log}", flush=True)
    try:
        boot(ram, cpus, log)
        facts, blob = read_report(log)
        dtb.write_bytes(blob)
        fdt = Fdt(blob)
        show("runtime FDT", f"{dtb} ({len(blob)} bytes)")
        check(fdt.cells(0, "#address-cells") == fdt.cells(0, "#size-cells") == (2,),
              "FDT root does not use two address and two size cells")
        show("kernel", only(facts, "kernel"))
        check_memory(facts, fdt, ram)
        check_cpus(facts, fdt, cpus)
        check_devices(facts, fdt)
    except ProbeError as error:
        sys.exit(f"FAIL: {stem}: {error}; see {log}")
    print(f"PASS: {stem}", flush=True)


if __name__ == "__main__":
    for ram, cpus in PROFILES.items():
        probe(ram, cpus)

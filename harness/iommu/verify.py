#!/usr/bin/env python3
"""Correlate storage data transfers with Linux and QEMU IOMMU traces."""
import hashlib
from pathlib import Path
import re
import sys


def require(ok, why):
    if not ok:
        sys.exit(f"IOMMU FAIL: {why}")


def data_commands(storage, lba, trace):
    if storage == "ahci":
        requests = re.finditer(
            r"^.*\bexecute_ncq_command_(write|read)\b.*: NCQ (?:writing|reading) 8 sectors (?:to|from) LBA 2048$",
            trace, re.M,
        )
        for request in requests:
            dma = re.search(
                r"dma_blk_io dbs=(0x[0-9a-f]+) bs=\S+ offset=1048576 to_dev=([01])\b",
                trace[request.end():],
            )
            require(dma and (dma[2] == "1") == (request[1] == "write"),
                    f"no matching block DMA for {request[0]}")
            start = request.end() + dma.end()
            done = re.search(rf"dma_complete dbs={dma[1]} ret=(-?\d+)\b", trace[start:])
            require(done and done[1] == "0", f"no successful DMA completion for {request[0]}")
            yield request[1], None, trace[start:start + done.start()]
    else:
        requests = list(re.finditer(r"^.*\bpci_nvme_(write|read)\b.*$", trace, re.M))
        for index, request in enumerate(requests):
            if not re.search(rf"\bcount 4096 lba {lba:#x}\b", request[0]):
                continue
            end = requests[index + 1].start() if index + 1 < len(requests) else len(trace)
            body = trace[request.end():end]
            prp = re.search(r"^.*\bpci_nvme_map_prp\b.*\blen 4096 prp1 (0x[0-9a-f]+)\b.*$", body, re.M)
            require(prp, f"no 4096-byte data PRP after {request[0]}")
            yield request[1], int(prp[1], 16), body[prp.end():]


def verify(model, kernel, out, storage):
    bdf, disk, seed, lba = {
        "nvme": ("00:06.0", "nvme0n1", 0, 2048),
        "ahci": ("00:1f.2", "sda", 128, 2048),
        "nvme-peer": ("00:07.0", "nvme1n1", 256, 4096),
    }[storage]
    requester = re.escape(bdf)
    # VT-d traces the PCI function as two hex digits; AMD-Vi uses one.
    trace_requester = re.escape(bdf[:-1]) + "0?" + bdf[-1]
    serial = (out / "serial.log").read_text(errors="replace")
    trace = (out / "qemu.trace").read_text(errors="replace")
    amd = model.startswith("amd")
    table = "IVRS" if amd else "DMAR"
    if model.endswith("-ir"):
        require("IOMMU-IRQ-REMAPPING enabled" in serial.splitlines(), "missing IRQ remapping evidence")
        counts = re.search(r"^IOMMU-IRQ-NVME (\d+) (\d+)$", serial, re.M)
        require(counts and int(counts[2]) > int(counts[1]), "missing NVMe IRQ delivery evidence")
        print(counts[0])
    if model == "amd-ir":
        # QEMU's requester tracer prints only the low byte (devfn for bus 0).
        requests = re.split(r"^.*\bamdvi_ir_remap_msi_req addr (0x[0-9a-f]+)"
                            r" data (0x[0-9a-f]+) devid (0x[0-9a-f]+)$", trace, flags=re.M)
        for addr, data, rid, body in zip(*(iter(requests[1:]),) * 4):
            if rid != "0x30":
                continue
            require(not re.search(r"\bamdvi_ir_(?:target_abort|err)\b", body),
                    "QEMU rejected an NVMe interrupt")
            remap = re.search(rf"\bamdvi_ir_remap_msi \(addr {addr}, data {data}\)"
                              r" -> \(addr (0x[0-9a-f]+), data (0x[0-9a-f]+)\)", body)
            if remap and (remap[1], remap[2]) != (addr, data):
                print(f"IOMMU-IRQ-QEMU NVMe {addr}/{data} -> {remap[1]}/{remap[2]}")
                break
        else:
            require(False, "QEMU did not translate an NVMe MSI")
    for marker in (f"IOMMU-ACPI {table}", f"IOMMU-KERNEL {kernel}", "IOMMU-GUEST-EXIT 0"):
        require(marker in serial.splitlines(), f"missing guest evidence: {marker}")
    for pattern in (
        rf"ACPI: {table}\s+0x",
        r"AMD-Vi: Extended features" if amd else r"DMAR: Intel\(R\) Virtualization Technology for Directed I/O",
        r"iommu: Default domain type: Translated",
        r"iommu: DMA domain TLB invalidation policy: strict mode",
        rf"IOMMU-GROUP 0000:{requester} \d+ DMA",
    ):
        match = re.search(rf"^.*{pattern}.*$", serial, re.M)
        require(match, f"missing kernel evidence: {pattern}")
        print(match[0])

    kernel_fault = re.search(
        r"^.*(?:io_page_fault:|DMAR:.*(?:handling fault|fault reason|fault status)|"
        r"AMD-Vi:.*(?:IO_PAGE_FAULT|ILLEGAL_DEV_TABLE_ENTRY|PAGE_TAB_HARDWARE_ERROR)).*$",
        serial, re.M | re.I,
    )
    require(not kernel_fault, f"Linux IOMMU fault: {kernel_fault and kernel_fault[0]}")
    qemu_fault = re.search(
        r"^.*\b(?:vtd_dmar_fault|vtd_fault_disabled|amdvi_(?:page_fault|invalid_dte|dte_get_fail|"
        r"get_pte_hwerror|mode_invalid))\b.*$", trace, re.M,
    )
    require(not qemu_fault, f"QEMU IOMMU fault: {qemu_fault and qemu_fault[0]}")
    maps = [tuple(int(v, 0) for v in row) for row in re.findall(
        r"\bmap: IOMMU: iova=(0x[0-9a-f]+) - 0x[0-9a-f]+ paddr=(0x[0-9a-f]+) size=(\d+)",
        serial,
    )]
    require(maps, "no Linux DMA map events")

    if not amd:
        result = rf"vtd_dmar_translate dev {trace_requester} iova (0x[0-9a-f]+) -> gpa (0x[0-9a-f]+)"
    else:
        result = (r"amdvi_(?:translation_result devid:|iotlb_hit hit iotlb devid) "
                  rf"{trace_requester} gpa (0x[0-9a-f]+) hpa (0x[0-9a-f]+)")
    operations = []
    map_cursor = 0
    for op, prp, body in data_commands(storage, lba, trace):
        for translated in re.finditer(result, body):
            iova, phys = (int(v, 16) for v in translated.groups())
            if iova % 4096 or iova == phys or (prp is not None and iova != prp):
                continue
            for index in range(map_cursor, len(maps)):
                base, pa, size = maps[index]
                if base <= iova and iova + 4096 <= base + size and phys == pa + iova - base:
                    map_cursor = index + 1
                    break
            else:
                continue
            break
        else:
            sys.exit(f"IOMMU FAIL: no non-identity {storage} data translation matching a Linux DMA map for {op}")
        operations.append(op)
        print(f"IOMMU-DMA {op} BDF=0000:{bdf} LBA={lba} bytes=4096 IOVA={iova:#x} GPA={phys:#x}")
    require(operations == ["write", "read"], f"expected one translated write and read, got {operations}")

    expected = b"".join(f"IOMMU-oracle-LBA-2048.{i:09d}\n".encode() for i in range(seed, seed + 128))
    digest = hashlib.sha256(expected).hexdigest()
    require(f"IOMMU-IO {disk} 4096 {digest}" in serial.splitlines(), "guest byte comparison missing or payload mismatch")
    with (out / f"scratch-{storage}.raw").open("rb") as disk:
        disk.seek(lba * 512)
        require(disk.read(4096) == expected, "host raw disk bytes differ from expected payload")
    print(f"IOMMU PASS {model} {storage}: byte-exact 4096-byte write/read SHA256={digest}; zero Linux/QEMU translation faults")


if __name__ == "__main__":
    model, kernel, out, storage = sys.argv[1:]
    out = Path(out)
    controllers = {"dual": ("nvme", "ahci"), "triple": ("nvme", "ahci", "nvme-peer")}.get(storage, (storage,))
    if len(controllers) > 1:
        serial = (out / "serial.log").read_text(errors="replace")
        groups = re.findall(r"^IOMMU-GROUP 0000:00:(?:06\.0|07\.0|1f\.2) (\d+) DMA$", serial, re.M)
        require(len(groups) == len(controllers) == len(set(groups)), "storage requesters do not have distinct DMA groups")
    for controller in controllers:
        verify(model, kernel, out, controller)

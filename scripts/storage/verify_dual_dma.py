"""Verify isolated fault containment, repair, and real block DMA."""
import hashlib
from pathlib import Path
import re
import struct
import sys


def require(ok, detail):
    if not ok:
        sys.exit(f"IOMMU DMA FAIL: {detail}")


model, root, profile = sys.argv[1:]
triple = profile == "triple"
root = Path(root)
trace = (root / "trace").read_text(errors="replace")
serial = (root / "serial.txt").read_text(errors="replace").splitlines()
label = {"vtd": "VT-d", "amdvi": "AMD-Vi"}[model]
require(serial.count(f"[IOMMU] {label} translated NVMe") == (2 if triple else 1),
        "wrong number of translated NVMe owners")
markers = [
    f"[IOMMU] {label} translated AHCI",
    "[IOMMU] stale and missing domain grants rejected",
    "[IOMMU] NVMe and AHCI block write/flush/read verified",
    "[STOR] DONE",
]
if triple:
    markers += [f"[IOMMU] fault contained and repaired; both peers progressed phase={i}" for i in (1, 2, 3)]
    markers.append("[IOMMU] Secondary NVMe block write/flush/read verified")
else:
    markers += ["[IOMMU] NVMe peer access blocked; AHCI still translated",
                "[IOMMU] AHCI peer access blocked; NVMe still translated"]
for marker in markers:
    require(serial.count(marker) == 1, f"missing or repeated {marker}")

nvme, ahci, extra = 0x30, 0xFA, 0x38
controllers = [("nvme", nvme, 0x33), ("ahci", ahci, 0x77)]
if triple:
    controllers.append(("nvme-peer", extra, 0xB9))
requesters = [rid for _, rid, _ in controllers]
domain_of = {nvme: 1, ahci: 3 if triple else 2, extra: 2}
ident = 0x400002000
payload = 0x400003000
write_only_table = 0x400800000
shared = 0x400BFF000
if model == "vtd":
    translation = r"vtd_dmar_translate dev ([0-9a-f]+):([0-9a-f]+)\.([0-9a-f]+) iova (0x\w+) -> gpa (0x\w+)"
    dma_fault = r"vtd_dmar_fault sid (0x\w+) fault (\d+) addr (0x\w+) write ([01])\b"
    unexpected = r"\bvtd_fault_disabled\b"
    invalidate = r"vtd_inv_desc_iotlb_domain iotlb invalidate whole domain (0x\w+)"
else:
    translation = (r"amdvi_(?:translation_result devid:|iotlb_hit hit iotlb devid) "
                   r"([0-9a-f]+):([0-9a-f]+)\.([0-9a-f]+) gpa (0x\w+) hpa (0x\w+)")
    dma_fault = r"amdvi_page_fault error: page fault accessing guest physical address (0x\w+)"
    unexpected = r"\bamdvi_(?:invalid_dte|mode_invalid|dte_get_fail|get_pte_hwerror)\b"
    invalidate = r"amdvi_pages_inval AMD-Vi pages for domain (0x\w+) invalidated"
invalidations = [(m.start(), int(m[1], 16)) for m in re.finditer(invalidate, trace)]
require({d for _, d in invalidations} == {domain_of[r] for r in requesters}, "missing independent domain invalidations")
require(not re.search(unexpected, trace), "unexpected remapper error")


def decoded(match):
    bus, dev, fn, iova, phys = (int(v, 16) for v in match.groups())
    return (bus << 8) | (dev << 3) | fn, iova, phys


# AMD's page fault trace omits the requester. The failed translation
# immediately reports HPA=0 and its requester; R/W is checked in the guest.
# VT-d gives direction, requester and reason in the fault trace itself.
phases = []
translations = []
pending = None
for line in re.finditer(r"^.*$", trace, re.M):
    if m := re.search(translation, line[0]):
        rid, iova, phys = decoded(m)
        if phys != 0:
            translations.append((line.start(), rid, iova, phys))
    else:
        iova = phys = None
    fault = re.search(dma_fault, line[0])
    if model == "amdvi":
        if pending is not None:
            fault_pos, fault_addr = pending
            require(phys == 0 and iova == fault_addr, f"AMD fault IOVA {fault_addr:#x} lacks a failed translation")
            rw = None
            pending = None
        elif fault:
            pending = line.start(), int(fault[1], 16)
            continue
        else:
            continue
    elif fault:
        rid = int(fault[1], 16)
        reason = int(fault[2])
        fault_addr = int(fault[3], 16)
        rw = int(fault[4])
        fault_pos = line.start()
        require(reason == 6 - rw, f"invalid VT-d permission fault: {line[0]}")
    else:
        continue
    key = rid, fault_addr & ~4095, rw
    if phases and phases[-1][0] == key:
        phases[-1][2] = fault_pos
    else:
        require(fault_addr == key[1], f"first fault is not at start of {key[1]:#x}")
        phases.append([key, fault_pos, fault_pos])
require(pending is None, "missing failed AMD translation")
# The guest separately checks the adjacent AHCI read-only and revoked
# payload tests. They use the same requester, IOVA, and fault direction.
expected = [(nvme, ident, 1)]
if triple:
    expected.append((extra, ident, 1))
expected += [(ahci, payload, 1), (ahci, write_only_table, 0)]
expected += [(rid, shared, 1) for rid in requesters]
if model == "amdvi":
    expected = [(rid, addr, None) for rid, addr, _ in expected]
require([key for key, _, _ in phases] == expected, f"wrong fault phases: {phases}")

faults = phases[-len(requesters):]
backings = {}
for rid in requesters:
    before = {p for pos, r, iova, p in translations if r == rid and iova == shared and pos < faults[0][1]}
    require(len(before) == 1, f"requester {rid:#x} did not map the shared IOVA exactly once")
    backings[rid] = before.pop()
require(len(set(backings.values())) == len(requesters), f"shared physical backing: {backings}")
used_backings = set(backings.values())
for i, ((rid, _, _), start, finish) in enumerate(faults):
    end = faults[i + 1][1] if i + 1 < len(faults) else len(trace)
    require(next((d for pos, d in reversed(invalidations) if pos < start), None) == domain_of[rid],
            f"revocation invalidated the wrong domain for {rid:#x}")
    window = [(pos, r, iova, p) for pos, r, iova, p in translations
              if start <= pos < end and shared <= iova < shared + 4096]
    require(not any(pos <= finish and r == rid for pos, r, _, _ in window),
            f"faulting requester {rid:#x} still translated")
    repairs = [(pos, p) for pos, r, iova, p in window if r == rid and iova == shared]
    require(repairs and all(p == repairs[0][1] for _, p in repairs), f"missing stable repair for {rid:#x}")
    repair_pos, replacement = repairs[0]
    require(replacement not in used_backings, f"{rid:#x} repaired using an old or peer page")
    recovery_flushes = [d for pos, d in invalidations if finish < pos < repair_pos]
    require(recovery_flushes == [domain_of[rid]], f"unexpected invalidations before repairing {rid:#x}: {recovery_flushes}")
    for peer in requesters:
        if peer != rid:
            require(any(finish < pos < repair_pos and r == peer and iova == shared and p == backings[peer]
                        for pos, r, iova, p in window), f"peer {peer:#x} did not progress before {rid:#x} repaired")
    used_backings.add(replacement)
    backings[rid] = replacement

proof = []
for controller, rid, seed in controllers:
    layout = (root / f"{controller}.layout").read_text()
    offset = int(re.search(r"^FSCTEST-RAW=(\d+):", layout, re.M)[1])
    expected_data = b"".join(struct.pack("<Q", (block << 20) | (seed << 8) | word)
                             for block in range(8) for word in range(64))
    path = root / f"{controller}.raw"
    digest = hashlib.sha256()
    with path.open("rb") as disk:
        for _ in range(offset // (1 << 20)):
            digest.update(disk.read(1 << 20))
        require(disk.read(4096) == expected_data, f"{controller}: raw block bytes differ")
        digest.update(bytes(4096))
        for block in iter(lambda: disk.read(1 << 20), b""):
            digest.update(block)
    before = next(line.split()[0] for line in (root / "before.sha256").read_text().splitlines()
                  if line.endswith(f"/{controller}.raw"))
    require(digest.hexdigest() == before, f"{controller}: changed bytes outside test page")

    if controller != "ahci":
        commands = list(re.finditer(rf"\bpci_nvme_(write|read) [^\n]*count 4096 lba {offset // 512:#x}\b", trace))
        for cmd in commands:
            prp = re.search(r"\bpci_nvme_map_prp [^\n]*len 4096 prp1 (0x\w+)", trace[cmd.end():])
            require(prp, "missing NVMe test data PRP")
            iova = int(prp[1], 16)
            require(0x400200000 <= iova < 0x400A00000, "NVMe test PRP outside its DMA windows")
            start = cmd.end() + prp.end()
            next_cmd = re.search(r"\bpci_nvme_(?:map_prp|write|read)\b", trace[start:])
            end = start + next_cmd.start() if next_cmd else len(trace)
            require(any(start < pos < end and r == rid and addr == iova and 0 < p < 512 << 20
                        for pos, r, addr, p in translations), "NVMe test data PRP not translated")
            proof.append((controller, cmd[1]))
    else:
        commands = re.finditer(rf"\bdma_blk_io dbs=(\S+) bs=\S+ offset={offset} to_dev=([01])\b", trace)
        for cmd in commands:
            done = re.search(rf"\bdma_complete dbs={re.escape(cmd[1])} ret=0\b", trace[cmd.end():])
            require(done, "AHCI test block DMA did not complete")
            require(any(cmd.end() < pos < cmd.end() + done.start() and r == rid and addr == payload and 0 < p < 512 << 20
                        for pos, r, addr, p in translations), "AHCI test data page not translated")
            proof.append((controller, "write" if cmd[2] == "1" else "read"))

require(proof == [(controller, op) for controller, _, _ in controllers for op in ("write", "read")],
        f"missing or repeated translated block operations: {proof}")
print(f"{model}: {len(controllers)} domains at IOVA {shared:#x}; faults isolated, peers progressed during repair, disks byte-exact")

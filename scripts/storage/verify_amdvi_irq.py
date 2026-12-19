"""Check the requester-local AMD-Vi MSI-X revocation and recovery trace."""
from pathlib import Path
import re
import sys


def require(ok, why):
    if not ok:
        sys.exit(f"AMD-Vi interrupt remapping: {why}")


def verify(trace):
    # This profile puts the only controller at 00:06.0 (requester 0x30).
    # Cut at every MSI request, including other requesters, so a different
    # device's abort or delivery cannot satisfy the NVMe assertions.
    requests = re.split(r"^.*\bamdvi_ir_remap_msi_req addr (0x[0-9a-f]+)"
                        r" data (0x[0-9a-f]+) devid (0x[0-9a-f]+)$", trace, flags=re.M)
    warm = blocked = recovered = False
    invalidated = False
    root = vector = None
    for addr, data, rid, body in zip(*(iter(requests[1:]),) * 4):
        if rid == "0x30":
            lookup = re.search(r"\bamdvi_ir_irte addr (0x[0-9a-f]+) offset (0x[0-9a-f]+)", body)
            if data == "0x1" or (data == "0x0" and blocked and not recovered):
                index = int(data, 16)
                require(addr == "0xfee00000" and lookup and int(lookup[2], 16) == index * 4,
                        f"missing lookup for NVMe index {index}")
                entry = re.search(r"\bamdvi_ir_irte_val data (0x[0-9a-f]+)", body)
                require(entry, f"missing IRTE at index {index}")
                bits = int(entry[1], 16)
                delivered = re.search(r"\bamdvi_mem_ir_write addr (0x[0-9a-f]+) data (0x[0-9a-f]+)", body)
                rejected = "amdvi_ir_target_abort RemapEn is disabled" in body
                require("amdvi_ir_err " not in body, "unexpected remapper error")
                if index == 1 and warm:
                    require(not blocked and invalidated and lookup[1] == root and not (bits & 1)
                            and rejected and not delivered and "amdvi_ir_remap_msi (" not in body,
                            "revoked NVMe entry did not abort without delivery after invalidation")
                    blocked = True
                else:
                    require(bits & 1 and delivered and not rejected,
                            f"valid NVMe entry {index} did not deliver")
                    destination = 0xFEE00000 | ((bits >> 8 & 0xFF) << 12)
                    actual_vector = bits >> 16 & 0xFF
                    require(int(delivered[1], 16) == destination and int(delivered[2], 16) & 0xFF == actual_vector,
                            "MSI destination or vector disagrees with the IRTE")
                    if index == 1:
                        root, vector = lookup[1], actual_vector
                        warm = True
                        invalidated = False
                    else:
                        require(lookup[1] == root and actual_vector == vector,
                                "recovery did not route to the original NVMe IRQ")
                        recovered = True
        if warm and "amdvi_intr_inval Interrupt table invalidated" in body:
            invalidated = True
    require(warm and blocked and recovered, "missing delivered → invalidated/denied → recovered sequence")
    print(f"AMD-Vi MSI-X: NVMe 00:06.0 index 1 delivered then revoked; index 0 restored vector {vector:#x}")


if __name__ == "__main__":
    verify(Path(sys.argv[1]).read_text(errors="replace"))

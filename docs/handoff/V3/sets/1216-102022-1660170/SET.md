# Wave set V3/1216-102022-1660170

- status: PENDING (queued); never gated
- submitted: 2026-12-16 10:20:22
- base baseline: d1116dc685c87232
- --after: (none)
- files: 4 changed

## Description

Track V: (1) restore V2's os/files.txt entries (bdev/nvme/ahci after xhci, storage after vfs) and the kernel.fs storageInit hook, both reverted by J3b's stale overlay in wave 1215-005724 (storage stack was not compiled; caused V3's earlier claim failure). (2) edge-triggered MSI ack races: NVMe re-reaps after every CQ-head doorbell write until phase says empty; AHCI second port pass after acks re-reads PxCI/PxIS.
 Resubmitted with a fresh selftest on the current base (queue prune; same content).

## Claims (tests)

    bash scripts/storage/test_storage.sh

## Selftest of this exact set

PASS 2026-12-16 10:19:27 in selftest-V3-1216-084559

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

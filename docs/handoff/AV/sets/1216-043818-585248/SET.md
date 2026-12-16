# Wave set AV/1216-043818-585248

- status: PENDING (queued); never gated
- submitted: 2026-12-16 04:38:18
- base baseline: ad9f53c5ce699508
- --after: (none)
- files: 38 changed

## Description

AV set 1: fakeamd, an emulated AMD Raven/Picasso APU (GC 9.1.0, 1002:15dd/15d8), excluding display, as a new self-contained dir. It uses the same F# Core + NativeAOT .so + fsc-pci-model architecture as fakegpu/.
- One file per IP block: NBIO 7.0, GMC 9 (GART, 4-level VM, invalidation engines), IH 4.0, PSP 10 HLE (ring, TMR, LOAD_IP_FW, TAs), SMU 10 HLE, GFX 9 CP/KIQ/MEC PM4 subset with HQD banking and MAP_QUEUES, SDMA 4.1, VCN 1.0 and JPEG ring stubs.
- Register map generated from the Linux asic_reg headers (regs/gen_regs.py).
- Per-chip table in Chip.fs.
- VBIOS via an ACPI VFCT kept at 56 KiB (QEMU caps -acpitable at 64 KiB).
- Model-side HWLINT.
- DERIVED.md lists the sources and the unverified behaviour.
- multi/vega hook boots Linux amdgpu, judged by harness/amd_verdict.py.
Current state (not claimed yet): amdgpu loads the VBIOS from VFCT, runs PSP and SMU and sets up the KIQ, and all 8 KCQs are mapped. It then stops in the KIQ VM flush (fixed in my scratch tree and being verified next).
harness/multi/multi.sh change: new optional hook function dev_fw_filter (MODULE ERE) limits which firmware files of a module get shipped to the guest. amdgpu otherwise ships every chip's firmware. Absent means unchanged behaviour.
Claim: scripts/test_fakeamd_model.sh, a model self-test without a VM, a few seconds: NBIO identity, SMU10 mailbox, PSP10 ring + TMR firmware loads, SDMA and CP ring tests through doorbells, GMC invalidate ACK, zero HWLINT, for raven and picasso.

## Claims (tests)

    scripts/test_fakeamd_model.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

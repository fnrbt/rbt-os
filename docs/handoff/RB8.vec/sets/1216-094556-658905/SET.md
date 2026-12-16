# Wave set RB8.vec/1216-094556-658905

- status: PENDING (queued); never gated
- submitted: 2026-12-16 09:45:56
- base baseline: 5a57776ae0c8ccc6
- --after: RC.22
- files: 2 changed

## Description

RB8.vec (layer v1 dev.fs, after RC.22; RC-approved design): vectorAlloc () : int<vector> and msiProgram. vectorAlloc bumps over 0x50..0xEF under lyrDevLock, cursor in slot 0 (+8) of the DMA table page (multi-CPU safe now; kStaticBlock is not available yet), skipping lyrVectorReserved: every vector still fixed in code, one line per owner (exceptions, 0x20 vmx guest reuse, LAPIC timer 0x30, virtio-net 0x31/0x32, xHCI 0x34, Intel GPU 0x35, host build 0x40, PS/2 0x41, i2c-hid 0x46, EC 0x47, SCI 0x4B, igc 0x58/0x59, HDA 0x5A, rtl8125 0x5C/0x5D, bdev pool 0x60-0x7F, iwl 0x78 and mt7922 0x79 (both INSIDE the bdev pool: a latent collision, WF and V told; they move to vectorAlloc/irqWaitAlloc), sched IPI 0xF0, spurious 0xFF). Owners drop their line when they move. Panics when exhausted; no vectorFree (no user yet). msiProgram b vector apicId : bool programs a single-message MSI capability (32/64-bit address forms, data = vector, MME = 0, enable); apicId like msixSetVector (dev.fs cannot map a cpu index; hw.fsi says cpu). First users: rt.fs irqWaitAlloc (next set, after RB3's stubs.fs), WF's iwl/mt7922 port. No caller yet: behaviour-neutral. Claim test_vector_alloc.sh (fsc JIT, test_dev.sh harness): 123 vectors, in order, none reserved, first 12 = 0x50..0x57,0x5B,0x5E,0x5F,0x80, last 0xEF; msiProgram type-checks.

## Claims (tests)

    bash scripts/test_vector_alloc.sh
    bash scripts/check_hw_abstraction.sh --report

## Selftest of this exact set

PASS 2026-12-16 09:45:44 in selftest-RB8.vec-1216-090102

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

# Wave set RB7.11/1216-103247-2060579

- status: PENDING (queued); never gated
- submitted: 2026-12-16 10:32:47
- base baseline: 20e2554d13eead74
- --after: RB7.9
- files: 3 changed

## Description

RB7.11 (RB7/RB8, after RB7.9): no direct UEFI memory-map reads from the boot ctx outside rt_boot.fs. ap.fs apUefiTypeAt/apPickTrampoline and pci.fs acpiScanMap iterate the map through rt_boot's scalar accessors bootMemDescCount/Type/Phys/Pages (RC: replaces ctxMemoryMapBase/Count/DescSize reads). Same entries, same order, same trampoline choice. Claims: no ctxMemoryMap left in ap.fs/pci.fs; scripts/test_boot_memmap.sh (KVM boot smp1 and SMP=4: trampoline page and ACPI RSDP via the map unchanged, APs online). Selftest PASSed 09:53 (selftest-RB7.11-1216-081433) but the --after chain moved during its 95 min VM wait, hence a re-run. [w: tested with since-landed dep(s) ]

## Claims (tests)

    bash -c '! grep -n ctxMemoryMap os/ap.fs os/pci.fs'
    bash scripts/test_boot_memmap.sh
    SMP=4 bash scripts/test_boot_memmap.sh

## Selftest of this exact set

PASS 2026-12-16 10:31:52 in selftest-RB7.11-1216-101319 (note: tested with since-landed dep(s) )

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

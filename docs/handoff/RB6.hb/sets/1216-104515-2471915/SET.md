# Wave set RB6.hb/1216-104515-2471915

- status: PENDING (queued); never gated
- submitted: 2026-12-16 10:45:15
- base baseline: 9e90d4d7d41553a1
- --after: (none)
- files: 36 changed

## Description

tools/hostbuild (RB6, layer v1 host build, steps 1-4 + meter + fakenic I226 on the host bus): simulated machine (HostMem: distinct kva/phys/dma bases, guard pages, MMIO windows behind BARs, ports; VirtualClock; HostIrq LAPIC/MSI; COM1; HostPci bus for fakegpu IPciDeviceModel with BAR sizing, MSI/MSI-X+PBA at model-chosen cap offsets, bus-master-gated DMA, ECAM + 0xCF8; HostPage; HostBoot), devices/IgcModel.fs (fakenic Core compiled from its own files behind IPciDeviceModel), internal host Raw (RawProbe), lyr* internals unreachable (lyr probe), opaque-type probes, overlay generator (rbt RawOverlay layout), stand-ins on the .fsi shape incl. rt/rt_boot fakes and V6's pciFindClass cls sub progif nth; the tree's partial layer must compile on the host (RC.13/19/20 verbatim); 168 host checks; meter.sh = host-clean N/M per os file (master: 14/55). Nothing in os/ changes. Tree layer gate only for layer-v1 trees (os/raw.fs present). rt.fs/rt_boot.fs are runtime-specific: the host always uses its own. Tests switch to the tree's layer only once it defines every stand-in public name (else the tree files are compile-gated). meter.sh refuses without a passing build.sh run (OUT/OK) or with errors outside os/*.fs; follows check_hw_abstraction.sh's allowlist (dev/rt_boot not compiled twice; rt_str/page/rt_heap/pci_compat compiled, not counted). HostPage: pageTlbFlushAll (M7a), pageMapIdentityRangeWbP/pageUnmapRangeP/pageAnyMappedP (RC.29). Host Raw: scratch (RC.28); build.sh warns when os/raw.fs defines a name host Raw lacks.

## Claims (tests)

    tools/hostbuild/build.sh . .cache/hostbuild-claim

## Selftest of this exact set

PASS 2026-12-16 10:45:15 in selftest-RB6.hb-1216-104424

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

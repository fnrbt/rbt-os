# Wave set H/1215-022617-1571547

- status: PENDING (queued); never gated
- submitted: 2026-12-15 02:26:17
- base baseline: c8747ce786037d98
- --after: L
- files: 13 changed

## Description

Hypervisor: VMM proc per guest (SVM; VMX symmetric, untested), platform devices (x2APIC LAPIC, IOAPIC, PIT, 16550, CMOS, MP table, kvmclock), virtio-mmio transport with console/blk/net backend procs on rings, Linux 64-bit boot to busybox shell, guest SMP, guest reboot. Off by default (fw_cfg opt/fsc/hv). REMOVES base:hvInit call in kernel.fs (replaced by hvBoot (): the old boot-time global VMX/SVM init is now a VMM proc started only with fw_cfg opt/fsc/hv). vmx.fs is track H's own rewrite (old intrinsic-based VMX/SVM code replaced by raw stubs + vendor-neutral vCPU layer). Needs L's AMD SYSRET STAR fix for mdai runs.

## Claims (tests)

    bash harness/hv/hv_claim.sh test
    bash harness/hv/hv_claim.sh linux
    GUEST_SMP=2 NOREBOOT=1 bash harness/hv/hv_claim.sh linux

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

# Wave set H/1216-103345-2081766

- status: PENDING (queued); never gated
- submitted: 2026-12-16 10:33:45
- base baseline: 9ad69848288674e9
- --after: L
- files: 13 changed

## Description

Hypervisor (track H, sets 1+2 combined; replaces the pending H set): a VMM proc per guest plus a proc per vCPU. VM exits travel as ring messages to the VMM (writes posted, reads round-trip, and reads wait behind posted writes). SVM; VMX built symmetric but untested. Platform devices: x2APIC LAPIC, IOAPIC, PIT, 16550 (a vCPU-side shadow answers LSR/IIR), CMOS, MP table, kvmclock. Constant ports (i8042 status, POST, PIC, PCI config) are answered locally. virtio-mmio console/blk/net backend procs on rings. Linux 64-bit boots to a busybox shell; guest reboot works. Off by default (fw_cfg opt/fsc/hv).
Results on mdai (nested SVM), 1 vCPU: test mode, Linux and reboot PASS; soak PASS (21 boots, 600 s of blk/net/console I/O, free pages steady, teardown leak check OK).
Not claimed: 2-vCPU guests boot, but under heavy ttyS0 output one vCPU stops taking interrupts (RCU stall); see HYPERVISOR.md Gaps.
REMOVES base: the hvInit call in kernel.fs, replaced by hvBoot (): the old boot-time global VMX/SVM init is now a VMM proc, started only with fw_cfg opt/fsc/hv. vmx.fs is track H's own rewrite: the old intrinsic-based VMX/SVM code is replaced by raw stubs and a vendor-neutral vCPU layer. mdai runs need L's AMD SYSRET STAR fix.
 Claims run on local KVM (devt, nested SVM) by default since the mdai pool closed (HV_REMOTE=mdai still selects the pool).

## Claims (tests)

    bash harness/hv/hv_claim.sh test
    bash harness/hv/hv_claim.sh linux

## Selftest of this exact set

PASS 2026-12-16 10:33:13 in selftest-H-1216-103201

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

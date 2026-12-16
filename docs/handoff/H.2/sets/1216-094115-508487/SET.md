# Wave set H.2/1216-094115-508487

- status: PENDING (queued); never gated
- submitted: 2026-12-16 09:41:15
- base baseline: 0cfb2eb16bd6a46b
- --after: H
- files: 2 changed

## Description

Hypervisor int32 bug fixes (track H). These are minimal, in today's fsc style, with no new helpers, and behaviour is unchanged under fsc. The full port follows on RC's v1 layer.
(1) hvFwcfgFile sel|size<<16 is now int64, so files of 32 KiB or more work.
(2) Boot PDEs and the GDT are written as 32-bit halves.
(3) VM_TSCHZ = tscPerUs*1e6 is computed in int64.
(4) CPUID reads the leaf as u32 and writes results as zero-extended halves, so bit 31 never sign-extends; the 0x8000xxxx leaf compare is correct at both widths.
(5) MSR numbers are masked after >>> (hvMsrHarmless, MSR-permission bitmap).
(6) The I/O "not local" sentinel is -2 instead of -1, which collided with an all-ones read; x2APIC RDMSR validity is decided by register number.
(7) initrd_addr_max is read as unsigned.
(8) The MMIO decode failure test is d = -1, not d < 0: a valid movzx/REX.W decode sets bit 31 at int32.
(9) hvVmmProc no longer reads VM_TSCHZ after vmTeardown (use-after-free).
REMOVES H: H's own lines at these sites, rewritten.

## Claims (tests)

    HV_REMOTE=local bash harness/hv/hv_claim.sh test
    HV_REMOTE=local bash harness/hv/hv_claim.sh linux

## Selftest of this exact set

PASS 2026-12-16 09:40:52 in selftest-H.2-1216-084740

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

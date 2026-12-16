# Wave set AP/1216-025725-3398332

- status: PENDING (queued); never gated
- submitted: 2026-12-16 02:57:25
- base baseline: 9e90d4d7d41553a1
- --after: (none)
- files: 6 changed

## Description

AP: (1) docs/amd/vega-apu-inventory.md - Raven/Picasso + Renoir/Cezanne IP block versions and firmware inventory (verified against Linux v7.0 amdgpu and host linux-firmware), per-blob HLE recommendation. (2) OS CPU side on AMD: new os/cpuinfo.fs (after proc.fs) identifies vendor (AMD/Intel/Hygon), family/model/stepping, brand string, AMD features (SVM, MWAITX, HwPstate, CPB, CPPC; P0 MHz from MSR C001_0064 only when CPUID says HwPstate) and Intel HWP/APERF; [CPU] boot lines from kernel.fs. proc.fs tscCpuidProbe uses CPUID 0x15/0x16 only on GenuineIntel (AMD reserves those leaves). Audit of os/: the other MSR/CPUID uses are vendor-neutral or already split (vmx.fs SVM/VMX); the KVM/AMD #GP(0x18) is L's pending STAR fix (baseline fails the same way). Claim scripts/test_os_cpuinfo.sh: TCG EPYC-v4, Opteron_G5, Skylake-Client-v4 and KVM -cpu host decode vendor/family/model + brand; AMD never calibrates from CPUID.15/16.

## Claims (tests)

    bash scripts/test_os_cpuinfo.sh
    grep -q "Renoir / Cezanne" docs/amd/vega-apu-inventory.md

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

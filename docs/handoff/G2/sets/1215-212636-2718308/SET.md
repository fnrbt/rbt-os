# Wave set G2/1215-212636-2718308

- status: PENDING (queued); never gated
- submitted: 2026-12-15 21:26:36
- base baseline: 6165b0b6d9453c4d
- --after: (none)
- files: 6 changed

## Description

G2: system suspend IGT gates (s2idle on ADL-P, S3 on ADL-S) + libkmod driver reload in the multi initrd. (1) igt hook key sleep=s2idle|deep: mem_sleep_default=<v>; s2idle also adds -rtc clock=vm (the rtcwake alarm counts guest time under icount sleep=off). Not for deep: in S3 every vCPU is parked, virtual time stops and a clock=vm alarm never fires. (2) harness/multi/multi.sh: the initrd also gets the modules as a kmod tree (/lib/modules/$KVER/kernel/multi hardlinks, modules.builtin*/order, depmod -b indexes, modprobe.d options = the insmod args), so IGT igt_i915_driver_load can reload i915 by name (i915_suspend@basic-s{2idle,3}-without-i915 failed with ENOENT). (3) igt/guest.sh: drop IGT_NO_FORCEWAKE=1 (Intel CI does not set it; i915_suspend@forcewake could not open debugfs i915_forcewake_user). Only intel_mmio/forcewake-handle users are affected; selftest igt:kms on ADL-S and ADL-P PASS with it. (4) New lists pm_s2idle_adlp (12 entries incl. forcewake, kms_flip@flip-vs-suspend, kms_pipe_crc_basic@suspend-read-crc, kms_psr@psr2-dpms, basic-s2idle-without-i915) and pm_s3_adls (5 entries incl. basic-s3-without-i915); check_all full-tier items igt-pm-adlp and igt-pm-adls. kms_flip@flip-vs-suspend under deep needs ~30 S3 cycles on host-clock alarms and outruns the QEMU timeout, so it is gated under s2idle only. Tell R: new igt key sleep=.

## Claims (tests)

    harness/multi/multi.sh --mode linux --machine q35 "igt:pm_s2idle_adlp,platform=adl-p,seed=laptop_edp_1920x1080,sleep=s2idle,timeout=240"
    harness/multi/multi.sh --mode linux --machine q35 "igt:pm_s3_adls,sleep=deep,timeout=240"

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

selftest-G2-1215-001803:
    00:18:03 +    0s  selftest: some builds failed (see /home/dave/Dev/fsc/.cache/wave/waves/selftest-G2-1215-001803/selftest/build.log); the gate reports them per item

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

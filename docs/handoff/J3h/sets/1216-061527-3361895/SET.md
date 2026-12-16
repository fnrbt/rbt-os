# Wave set J3h/1216-061527-3361895

- status: PENDING (queued); never gated
- submitted: 2026-12-16 06:15:27
- base baseline: 91467e7163e16095
- --after: J3f V7b
- files: 9 changed

## Description

J3h: GuC submission backend on ADL-P (i915 default; after J3f, V7b). New os/gt_guc.fs + os/gt_fw.fs (files.txt +2 after gt_intel.fs, as a hunk). Firmware i915/adlp_guc_70.bin + i915/tgl_huc.bin through V's fwLoad (bufs, released after upload); host side tools/fw/fetch.sh (linux-firmware 20250109, sha256-pinned, cached in .cache/fw, never in git) and the gt hook puts them on a FAT32 disk (mkfs.fat image on ICH9 ide.4; vvfat fat:32 asserts in QEMU). Sequence per i915 v70: WOPCM (intel_wopcm.c, write-once lock, HuC agent bit), GDRST GuC reset, HuC + GuC DMA (UOS_MOVE), SHIM_CONTROL / GT_PM_CONFIG, boot params SOFT_SCRATCH 1..14 (WA POLLCS|PRE_PARSER|TSC_CHECK, log disabled, ADS GGTT), RSA to UOS_RSA_SCRATCH, wait ukernel 0xF0; CT buffers (H2G 4K, G2H 16K) via MMIO SELF_CFG + CONTROL_CTB; HuC auth (0x4000). Submission: REGISTER_CONTEXT (KMD flag, lrca), POLICIES KLVs (quantum 1 ms, preempt timeout 100 ms, prio normal), MODE_SET enable, then SCHED per new tail; ban/close = MODE_SET disable -> MODE_DONE -> DEREGISTER -> DEREGISTER_DONE; CONTEXT_RESET G2H counts a GuC engine reset and bans. G2H interrupt on (GUC_SG_INTR_ENABLE GUC2HOST, gen11_enable_guc_interrupts; GT ISR acks it via the identity register, no new stub). Faults under GuC: context from EXECLIST_STATUS_HI (SW id) else oldest job; ban without engine reset. Hang check per context (no breadcrumb progress 200 ms; clock restarts when an idle context gets new work). Execlists stay for ADL-S and as fallback when firmware is missing / bring-up fails. Self-test hang case is now a non-preemptible spinner (BB_START to itself, no ARB_CHECK; i915 preempt-timeout selftest), so under GuC the GuC's preemption timeout resets bcs0 (model: "bcs0: engine reset (preemption timeout)"). Claims: gt:adlp (31/31, GuC running, model sees GuC submission + page fault + bcs0 engine reset, HWLINT 0) and gt (ADL-S, 31/31, HWLINT 0). No new closures/stubs (freeze f). Selftest PASS selftest-J3h-1216-060948 (both claims).

## Claims (tests)

    harness/multi/multi.sh --mode os gt:adlp
    harness/multi/multi.sh --mode os gt

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

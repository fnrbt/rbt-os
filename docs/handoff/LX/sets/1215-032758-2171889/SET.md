# Wave set LX/1215-032758-2171889

- status: PENDING (queued); never gated
- submitted: 2026-12-15 03:27:58
- base baseline: 6b58ddfab54042f9
- --after: L
- files: 4 changed

## Description

LX (after L): ring-3 x87/SSE state saved across preemption and syscalls. Before: the timer-preempt and SYSCALL paths saved only GPRs, so a ring-3 C program's XMM registers were trashed by kernel code run meanwhile (fsc float ops use XMM0/1; other native procs/crypto may use more). Now: per-isolated-proc state area (page-aligned, out of heap; FXSAVE64 512 B, or XSAVE64 sized from CPUID.(0xD,0).EBX when CR4.OSXSAVE is on, init FCW=0x37F/MXCSR=0x1F80), saved in the timer ISR ring-3 path and at SYSCALL entry, restored in the dispatch trampoline and before SYSRET. Eager (no CR0.TS lazy switch); umFxInit clears CR0.EM/TS and ensures CR4.OSFXSR/OSXMMEXCPT. Stub slot overflow now panics at build time. Test: fw_cfg opt/fsc/xmmtest loads a hand-assembled ring-3 checker (scripts/gen_xmm_test_elf.py -> user_blobs.fs xmmTestElf) that fills XMM0-15 with distinct 128-bit patterns and re-checks forever, plus a native proc that overwrites XMM0-15 and yields in a loop. Claim scripts/test_os_xmm_preempt.sh: >=64 preemptions, smasher ran, no mismatch (local: 16.7k preemptions, 203 checker rounds, clean). Negative control xmmtest=2 (save off) fails within the first preemption (X n = XMM13). Only one isolated proc exists today, so the area is per isolated proc; multiple ring-3 procs each get their own when that lands. Resubmitted on bb5b678 with L's wave-7 usermode changes.

## Claims (tests)

    bash scripts/test_os_xmm_preempt.sh

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

# Wave set RB3.5/1216-104456-2486264

- status: PENDING (queued); never gated
- submitted: 2026-12-16 10:44:56
- base baseline: 7505832afda3fa82
- --after: RB3.4
- files: 4 changed

## Description

RB3.5: CPU exception path (RB2 finding, main's ruling). stubs.fs: excStubInstall vector entry with two templates (error-code / push 0): push r14, vector in edi, frame in rsi, call entry; no EOI, never returns (hlt). rt.fs: excStubsInstall (vectors 0..31), procOfContext ctx (0 = kernel/unknown), onCpuException vector err frame(KPtr) ctx -> [PANIC] #UD (vector 6) err rip in proc NAME (pid N) through its own NoAlloc panic writer (polled COM1 via hw.fs io*, no lock/hook/strings, so a fault inside putc can't deadlock); proc record name at +80. Tests: template slot checks, rt probe.

## Claims (tests)

    bash scripts/test_rt_rbt.sh
    bash scripts/test_stubs_rbt.sh
    bash -c "tools/build/b path efi"

## Selftest of this exact set

PASS 2026-12-16 10:44:55 in selftest-RB3.5-1216-104415

## Latest selftest of this track (may be for an earlier version of the set)

selftest-RB3.5-1216-103857:
    10:41:39 +  162s  selftest: BUILD FAILED: efi (b79d810b5779fd5189ea) -- see /home/dave/Dev/fsc/.cache/wave/waves/selftest-RB3.5-1216-103857/selftest/build.log; every claim/item that pins a failed or different build FAILS
    10:41:42 +  164s  claim:RB3.5:2: FAIL (build failed: efi)
    10:41:42 +  164s  claim:RB3.5:1: FAIL (build failed: efi)
    10:41:42 +  164s  claim:RB3.5:0: FAIL (build failed: efi)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

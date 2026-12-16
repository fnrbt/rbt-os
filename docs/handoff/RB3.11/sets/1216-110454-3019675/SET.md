# Wave set RB3.11/1216-110454-3019675

- status: PENDING (queued); never gated
- submitted: 2026-12-16 11:04:54
- base baseline: ea557cab4088cfdf
- --after: RB3.8
- files: 1 changed

## Description

RB3.11: rt.fs exception panic: rtPanicPutDec prints with literal divisors only. Under rbt #54 (pin RC.27), a variable divisor has a DivideByZeroException path, an allocation that onCpuException's NoAlloc check rejects (RB2's div-trap kernel hit it). REMOVES RB3.5: the variable-divisor digit loop.

## Claims (tests)

    bash scripts/test_rt_rbt.sh
    bash -c "tools/build/b path efi"

## Selftest of this exact set

PASS 2026-12-16 11:04:53 in selftest-RB3.11-1216-110415

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

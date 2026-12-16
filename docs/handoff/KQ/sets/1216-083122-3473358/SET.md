# Wave set KQ/1216-083122-3473358

- status: PENDING (queued); never gated
- submitted: 2026-12-16 08:31:22
- base baseline: 8e223d312baefc46
- --after: KP KV
- files: 5 changed

## Description

KQ (P2a, compiler, after KP,KV): fsc --int32 (or FSC_INT32=1) switches to the int32 prelude: new compiler/Int32Prelude.fs = os/rbt_prelude.fs (RB7) minus its header and rbt-only stubs, and defines ADDR64 (only) for the checked sources. No codegen change yet (P2b). Claim harness/fsc/int32_prelude.sh: parity with os/rbt_prelude.fs (rbt-only names skipped; skipped while absent), compiler/tests/test_int32_prelude.fsx runs under --int32 and fails to type-check without it.

## Claims (tests)

    bash harness/fsc/int32_prelude.sh

## Selftest of this exact set

PASS 2026-12-16 08:31:20 in selftest-KQ-1216-082837

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

# Wave set RB7.12/1216-085953-4068880

- status: PENDING (queued); never gated
- submitted: 2026-12-16 08:59:53
- base baseline: 539bbeecf63b8cae
- --after: KS RB7.10 RC.24
- files: 2 changed

## Description

RB7.12 (RB7/RB8 for main/RC; after KS, RB7.10): overlay field sign/width PARITY claim. One source, compiler/tests/struct_signed_parity.fs (K's test_struct_signed.fsx cases as a scalar program plus a signed/unsigned Bits 32 pair), runs under fsc (JIT driver) and rbt (rbtc --run, rbt fsc-os 351d98a0+; via RBTC_RUN or a pinned RBTC that has --run, else SKIP until RC's rbt.pin bump). Both must print result 0 and the same 30 words: readbacks (int/int16/sbyte/int<sid> sign-extend, byte/uint16/uint32/narrow bitfields zero-extend, signed Bits 32 sign-extends) and the raw layout words (int<sid> is 4 bytes: this is how fsc's width-8 bug was found). rbt half verified locally (result 0, 30 words). UPDATE (RB8): --after RC.24 too (rbt.pin -> fsc-os 61177bf7 with rbtc --run), so the rbt half runs in the gate instead of SKIP.

## Claims (tests)

    bash scripts/test_struct_sign_parity.sh

## Selftest of this exact set

PASS 2026-12-16 08:59:26 in selftest-RB7.12-1216-085557

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

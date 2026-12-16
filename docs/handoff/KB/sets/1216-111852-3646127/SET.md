# Wave set KB/1216-111852-3646127

- status: PENDING (queued); never gated
- submitted: 2026-12-16 11:18:52
- base baseline: 57ea37a775fdf1c4
- --after: KS KQ
- files: 10 changed

## Description

KB (P2b, compiler, after KS,KQ; RC-approved design): fsc --int32 gives standard F# int32 semantics. Narrow integer values stay normalized in 64-bit registers (int/int16/sbyte sign-extended, uint32/uint16/byte/char zero-extended): + - * neg <<< >>> / % and integer conversions on those types are wrapped in new sx32/sx16/sx8/zx32/zx16/zx8 builtins (movsxd/movsx/movzx); shift counts are masked & 31; int MIN / -1 and MIN % -1 throw (.NET OverflowException); intrinsics returning int (ptrRead32, portIn32 ...) sign-extend (ptrRead8/16 stay zero-extended). Without --int32 nothing changes (all new paths gated on FSC_INT32). Gate item: differential corpus compiler/tests/int32/*.fsx (wrap, shifts by 0/1/31/32/33/63/64, conversions incl. char/float, int16/sbyte/byte/uint16 wrap, div/rem signs, MIN/-1, array index) must print exactly what dotnet fsi prints (harness/fsc/int32_corpus.sh; with RBTC set it also diffs rbt, skipping lines tagged rbt-known-diff). (Replaced: rebased on the current baseline; the old overlay no longer composed with K4's type_id_of in Lower.fs.)

## Claims (tests)

    bash harness/fsc/int32_corpus.sh && o=$(timeout 600 bin/Debug/net10.0/fsc --int32 compiler/tests/test_int32_prelude.fsx 2>&1) && echo "$o" | grep -aq "^int32 prelude ok$"

## Selftest of this exact set

PASS 2026-12-16 11:18:51 in selftest-KB-1216-111724

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

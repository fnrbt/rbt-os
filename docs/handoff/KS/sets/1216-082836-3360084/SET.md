# Wave set KS/1216-082836-3360084

- status: PENDING (queued); never gated
- submitted: 2026-12-16 08:28:36
- base baseline: f056da22fbd480c5
- --after: KV
- files: 2 changed

## Description

KS (compiler, after KV): [<Struct>] overlay field reads sign-extend int/int32, int16 and sbyte fields (also with units of measure), and a [<Bits 32>] field of type int (an int32 can't hold 0xFFFFFFFF; same as rbt); byte/uint16/uint32 fields, narrower bitfields and the raw ptrRead8/16/32 intrinsics stay zero-extending. Before, an int field holding -4 read back as 4294967292 (E: CompReply.Rc; J comp_proto). Test compiler/tests/test_struct_signed.fsx also checks the raw layout (an int<sid> field is 4 bytes; RB7's parity claim compares raw words) and fails on the pre-fix compiler.

## Claims (tests)

    o=$(timeout 600 bin/Debug/net10.0/fsc compiler/tests/test_struct_signed.fsx 2>&1) && echo "$o" | grep -aq "^struct signed ok$"

## Selftest of this exact set

PASS 2026-12-16 08:28:34 in selftest-KS-1216-082559

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

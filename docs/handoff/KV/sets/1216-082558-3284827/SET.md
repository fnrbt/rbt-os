# Wave set KV/1216-082558-3284827

- status: NOT QUEUED; last wave result: REJECTED in wave 1216-111229:culprit: unattributable together: claim:N2:3 claim:RB3:0 claim:RB7.6:0 host-paths keep:R2:0 keep:RB7:0
- submitted: 2026-12-16 08:25:58
- base baseline: f056da22fbd480c5
- --after: KU
- files: 3 changed

## Description

KV (compiler, after KU; layer v1, approved exception): overlaySizeOf<'T> () intrinsic (overlay_size_of) in fsc's prelude: compile-time byte span of a [<Struct>] layout record = max field offset + width from structLayouts (Bits containers 4 bytes, no tail padding; non-struct 'T is a compile error). Semantics agreed with RC; RB7's rbt twin uses the same rule. New compiler/tests/test_overlay_size_of.fsx. (Replaced: hunks moved next to struct_at so it merges cleanly with K4's typeIdOf.)

## Claims (tests)

    o=$(timeout 600 bin/Debug/net10.0/fsc compiler/tests/test_overlay_size_of.fsx 2>&1) && echo "$o" | grep -aq "^overlaySizeOf ok$"

## Selftest of this exact set

PASS 2026-12-16 08:25:57 in selftest-KV-1216-082321

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

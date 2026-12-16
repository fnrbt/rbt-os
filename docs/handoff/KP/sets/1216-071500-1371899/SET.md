# Wave set KP/1216-071500-1371899

- status: NOT QUEUED; last wave result: REJECTED in wave 1216-111229:culprit: unattributable together: claim:N2:3 claim:RB3:0 claim:RB7.6:0 host-paths keep:R2:0 keep:RB7:0
- submitted: 2026-12-16 07:15:00
- base baseline: be133f2f8354dccb
- --after: (none)
- files: 5 changed

## Description

fsc --int32-report <tsv> [--int32-report-files a.fs,..] (FSC_INT32_REPORT/_FILES): int32 porting worklist from the FCS tree (ARITH SHIFT32 PTR RING32 CONV HEX DIV GLOBAL; certain/likely/possible; producer origin incl. one call level, ended by explicit int (...); stable key column). GLOBAL = module-level heap values only (units-of-measure/abbreviated scalars like KPtr are scalars); int64 (producer) widening is the ported form, not listed; rawWord/kRaw (os/addr.fs) arguments are ported, not listed; bit-31 constant masks are possible. Analysis only, image unchanged (claim cmp's it).

## Claims (tests)

    bash harness/fsc/int32_report.sh

## Selftest of this exact set

PASS 2026-12-16 07:14:59 in selftest-KP-1216-071155

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

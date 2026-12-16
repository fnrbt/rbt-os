# Wave set RC.22/1216-103716-2168102

- status: NOT QUEUED; last wave result: REJECTED in wave 1216-111229:culprit: unattributable together: claim:N2:3 claim:RB3:0 claim:RB7.6:0 host-paths keep:R2:0 keep:RB7:0
- submitted: 2026-12-16 10:37:16
- base baseline: 7505832afda3fa82
- --after: RC.21 RB5 RB7.4 RB7.7 RB7.9
- files: 14 changed

## Description

RC.22 (OS layer v1: KPtr offsets typed, the int<bytes> flag day approved by main; after KU, RC.21, RB5, RB7.4, RB7.7, RB7.9). addr.fs: kRd8/16/32/64, kWr8/16/32/64, kRdPtr/kWrPtr, kAdd, kXchg64 take off: int<bytes>; kAddL off: int64<bytes>; kDiff returns int64<bytes>; kCopy/kZero n: int<bytes>. Plain int only inside layer bodies (lyrKAt). Layer callers retyped: dev.fs, page.fs, rt.fs, rt_boot.fs, rt_str.fs (mem.fs was already typed). New scripts/retype_offsets.py: the mechanical rewriter for driver tracks (a literal becomes 12<bytes>, an expression becomes (E * 1<bytes>) listed as REVIEW; --lint mode). check_hw_abstraction.sh fails plain-int k* offsets outside the layer (FCS also rejects them). test_page_int32.sh (RB7.4's claim) now loads units.fs/raw.fs: since RC.13 it failed with 'Raw is not defined'; its host prelude shadows rbt_prelude. REMOVES RC: the 'fsc note' comment on unit arithmetic (bodies strip units in lyrKAt; KU makes it obsolete) and the plain-int k* signatures. REMOVES RC.13/RC.2/RC.4: plain-int k* signatures. REMOVES RB7.4/RB7.7/RB7.9/RC.19/RC.20: plain-int call sites. REMOVES RB7.4: the test_page_int32 load lines. DRIVER TRACKS with pending k* users (A5, A6, C.3, I3.2, J2f.5, Ji, T.2, W.3, WFk, Z.3, Z.5, Z.7) rebase with scripts/retype_offsets.py --after RC.22. RESUBMIT 12-16 10:45: re-chained after RB7.4/1216-103130-2042982 (KU has landed, dropped from --after); scripts/test_page_int32.sh is now RB7.4's file plus only the two <bytes> edits (pageTestBuf 16<bytes>, kZero bitmapBytes * 1<bytes>); now submitted as a patch on baseline + the --after chain. REMOVES RB5: plain-int k* call sites in test_mem.sh (retyped). REMOVES RB7: plain-int k* call sites (retyped).

## Claims (tests)

    bash scripts/test_addr.sh
    bash scripts/test_dev.sh
    bash scripts/test_mem.sh
    bash scripts/test_page_int32.sh
    bash scripts/test_rt_str.sh
    bash scripts/test_retype_offsets.sh
    bash scripts/check_hw_abstraction.sh --report

## Selftest of this exact set

PASS 2026-12-16 10:37:15 in selftest-RC.22-1216-103622

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

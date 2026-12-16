# Wave set RB6.hb.3/1216-104919-2624833

- status: PENDING (queued); never gated
- submitted: 2026-12-16 10:49:19
- base baseline: 7505832afda3fa82
- --after: RC.23 RB6.hb.2
- files: 3 changed

## Description

RB6 (main 12-16): host-Raw parity is a failing check. New tools/hostbuild/check_raw_parity.sh: every public top-level name in os/raw.fs (any #if branch) must also be defined in tools/hostbuild/layer/Raw.fs, else FAIL with the names and the fix. scripts/check_hw_abstraction.sh runs it, enforced even with --report (like the RC-HOOK ratchet), so a set adding a raw.fs function without its host stub fails its own lint claim. Host Raw gains the 12 rbt-runtime names RC.28's raw.fs defines (closureEntryAddr, closureThunkWrite, callRaw2/3, rootSet/Clear/Get, cleanerAdd, gcCollect, heapWindowInit, copyGraph, heapEntrySlots) as HostFault stubs: only rt.fs/stubs.fs use them, which the host replaces.

## Claims (tests)

    bash scripts/check_hw_abstraction.sh --report
    tools/hostbuild/build.sh . .cache/hostbuild-claim

## Selftest of this exact set

PASS 2026-12-16 10:49:17 in selftest-RB6.hb.3-1216-104828

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

# Wave set RC.12/1216-071840-1488613

- status: PENDING (queued); last wave result: DEFERRED in wave 1216-111229:stays queued for the next wave: depends on rejected RC.7 (unattributable together: claim:N2:3 claim:RB3:0 claim:RB7.6:0 host-paths keep:R2:0 keep:RB7:0)
- submitted: 2026-12-16 07:18:40
- base baseline: bb8fcfe27453b9a0
- --after: RC.7
- files: 1 changed

## Description

RC.12 (after RC.7): rbt.pin 51b01f63 -> 5c512101, fsc-os rebased onto rbt master f4c09c08 (linear; same content as pre-rebase 4c555033 plus f4c09c08's ProjectResolve change, which the AOT front door/rbtc do not use). REMOVES RC.7:old pin 51b01f63 (kept reachable as tag pre-rebase-1216/pin-RC.7). Claim: test_rbtc_pin.sh builds the pinned rbtc and links a --kernel program with nothing undefined.

## Claims (tests)

    bash scripts/test_rbtc_pin.sh

## Selftest of this exact set

PASS 2026-12-16 07:18:38 in selftest-RC.12-1216-071448

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

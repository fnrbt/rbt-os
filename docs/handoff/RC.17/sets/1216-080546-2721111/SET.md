# Wave set RC.17/1216-080546-2721111

- status: NOT QUEUED; last wave result: REJECTED in wave 1216-111229:culprit: unattributable together: claim:N2:3 claim:RB3:0 claim:RB7.6:0 host-paths keep:R2:0 keep:RB7:0
- submitted: 2026-12-16 08:05:46
- base baseline: a8fc7cfc0a418488
- --after: RC.11
- files: 1 changed

## Description

RC.17 (docs only, after RC.11): docs/handoff/RBT/OS_TRACKS.txt gains, at the top, the port's governing rules (the user's three principles and the no-future-refactors rule, verbatim) as permanent OS architecture; THE LAYER (module list and order, Raw only in layer files, runtime knowledge only in rt/rt_str/stubs, TSC only in time.fs, units, OPAQUE value types, missing helpers go to the layer, enforcement by lint + host build + review, the DONE definition); and the TEMPORARY RUNTIME HOOKS removal schedule for RB7.9's 13 fsc-only hooks (which M/L/J set each moves after, owners) plus the open ipc.fs gcSafePoint/gcPolicy shadowing. Additive.

## Claims (tests)

    bash scripts/test_rbt_handoff_docs.sh

## Selftest of this exact set

PASS 2026-12-16 08:05:44 in selftest-RC.17-1216-080536

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

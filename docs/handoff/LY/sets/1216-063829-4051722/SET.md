# Wave set LY/1216-063829-4051722

- status: PENDING (queued); never gated
- submitted: 2026-12-16 06:38:29
- base baseline: 130b821f4ce6beec
- --after: L
- files: 3 changed

## Description

LY (after L): sync fairness. Native procs are cooperative and sync returned at once without yielding whenever its event was already ready, so a proc whose source stays ready (un-acked level IRQ, flooding ring) starved every other proc on its CPU (suspected in LU's 1-CPU stall with P+T). Now: after 64 immediate returns in a row a proc yield_s once (result still returned); a blocking sync resets the count. PID 0 excluded; separate int[maxProcs], no descriptor layout change. Claim: fw_cfg opt/fsc/synchog (ap.fs, hooked from irqStormStart) = always-ready hog + 10 ms sleeper on -smp 1; selftest PASS selftest-LY-1216-063148 (hog syncs=319, victim 3 rounds).

## Claims (tests)

    bash scripts/test_os_sync_fair.sh

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

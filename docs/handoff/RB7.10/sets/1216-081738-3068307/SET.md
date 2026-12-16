# Wave set RB7.10/1216-081738-3068307

- status: PENDING (queued); never gated
- submitted: 2026-12-16 08:17:38
- base baseline: 3834595f9ad448ed
- --after: RB7.6 KV
- files: 2 changed

## Description

RB7.10 (after RB7.6, KV): (1) os/rbt_prelude.fs: overlaySizeOf is now in both preludes (K's KV adds the fsc twin to compiler/Main.fs userPrelude), so its stub loses the rbt-only marker and the parity check counts it. REMOVES RB7.6: the 'drop this marker when fsc gains it' note, now done. (2) scripts/test_rbt_prelude.sh: the rbtc part runs only with RBTC_LAYER (an rbtc at rbt fsc-os 4af7dac5+); b now exports the pinned RBTC to every claim, which ran 'dotnet <apphost>' and failed, and the pinned rbtc predates the UTF-8 and overlay_size_of builtins. This also un-breaks RB7/RB7.5/RB7.6's claim in a composed gate.

## Claims (tests)

    bash scripts/test_rbt_prelude.sh

## Selftest of this exact set

PASS 2026-12-16 08:17:37 in selftest-RB7.10-1216-081730

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

# Wave set J3f/1216-031701-3593974

- status: PENDING (queued); never gated
- submitted: 2026-12-16 03:17:01
- base baseline: ead7d38209578260
- --after: J3c JB
- files: 1 changed

## Description

J3f (ISR switch, agreed with J; after J3c and JB): gtStart assembles the GT interrupt handshake into its own page and hands it to J's stub builder as data (intelIsrExtraAddr/Len); no closure. Selftest: gt 31/31, irq=1, irqs=37, HWLINT 0. REMOVES J3c:gtStart intelIsrEmitExtra closure set/reset (own lines, replaced).

## Claims (tests)

    harness/multi/multi.sh --mode os gt

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

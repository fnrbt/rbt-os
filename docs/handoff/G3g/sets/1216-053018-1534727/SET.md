# Wave set G3g/1216-053018-1534727

- status: PENDING (queued); never gated
- submitted: 2026-12-16 05:30:18
- base baseline: 9e90d4d7d41553a1
- --after: (none)
- files: 2 changed

## Description

G3g (WOPCM): core test testWopcm checks the write-once semantics of GUC_WOPCM_SIZE (0xC050) and DMA_GUC_WOPCM_OFFSET (0xC340) on ADL-S, ADL-P and the laptop seed state (the seed case runs only if the seed file is present). The first write latches and sets the lock/valid bit, and later writes are ignored. Guc.fs logs each WOPCM write (old -> new). Behaviour is unchanged.

## Claims (tests)

    tools/build/dn run -c Release --project fakegpu/Core/Tests/FakeGpu.Core.Tests.fsproj > "$TMPDIR/ct.out" 2>&1; rc=$?; tail -3 "$TMPDIR/ct.out"; [ $rc = 0 ] && tail -3 "$TMPDIR/ct.out" | grep -q " 0 failed"

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

# Wave set B4.2/1216-052525-1195524

- status: PENDING (queued); never gated
- submitted: 2026-12-16 05:25:25
- base baseline: a79ebd0604b576c9
- --after: B4
- files: 2 changed

## Description

B4.2 (coordinator request): the GOP seed in Core tests is found without a compile-time path, and a missing seed is an error. testStolenSeed read __SOURCE_DIRECTORY__/../../harness/reference/seed_gop_1024x768.json; in staged or remote builds that path does not exist, so the seed was silently ignored and the test failed in a confusing way (this blocked 3 waves; R worked around it with a symlink). New referenceFile helper in Tests.fs: $FAKEGPU_REF, then fakegpu/harness/reference under every ancestor of the cwd and of the test binary, then the source dir. A miss fails with the name and every path tried. Options.fs: --seed-state with a missing file fails with its path; the seed helpers no longer fall back quietly to a cold boot (new test). This was the only __SOURCE_DIRECTORY__ use in fakegpu/Core and fakegpu/Native. Z's earlier version of this fix (Z/1216-023633) was superseded by Z's later sets and never landed. Core 758/0 on the shared tree. REMOVES Z: the __SOURCE_DIRECTORY__ seed path line in testStolenSeed (replaced by referenceFile).

## Claims (tests)

    P=$(tools/build/b path coretests | tail -1); dotnet "$P" 2>&1 | tail -3 | tee /dev/stderr | grep -q " 0 failed"

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

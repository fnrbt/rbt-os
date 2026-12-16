# Wave set G4b/1216-084602-3710738

- status: PENDING (queued); never gated
- submitted: 2026-12-16 08:46:02
- base baseline: c321783e960a1588
- --after: G4
- files: 1 changed

## Description

G4b (after G4): scripts/gkpgen/regen.sh compares the regenerated kernels, not the gpu/ fingerprint. A gpu/ change that leaves the kernels identical (other backends such as AG's AMD gfx9, docs, tests) no longer fails G4's regen claim; the pin mismatch is only reported, and a real kernel change still fails with a --write hint. REMOVES G4: regen.sh hard-fail on fingerprint mismatch (own lines). Verified: selftest PASS on the pinned gpu/; regen PASS against a gpu/ copy with an unrelated added file (fingerprint d0ab02f3.. != pin).

## Claims (tests)

    scripts/gkpgen/regen.sh

## Selftest of this exact set

PASS 2026-12-16 08:03:56 in selftest-G4b-1216-073343

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

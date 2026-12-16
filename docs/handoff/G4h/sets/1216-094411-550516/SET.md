# Wave set G4h/1216-094411-550516

- status: PENDING (queued); never gated
- submitted: 2026-12-16 09:44:11
- base baseline: 5a57776ae0c8ccc6
- --after: G4b
- files: 136 changed

## Description

gpu/: Gfx12.5 (DG2) ISA decode/print/encode: genx125 compaction tables (gen_tables.py), per-pipe SWSB RegDist (F@/I@/L@/A@), ExBSO + src1 len, LSC message printing; Mesa DG2 corpus tests/intel/corpus/gen125 (14 shaders x SIMD8/16/32): disasm byte-identical to gentool -p dg2 and bit-exact re-encode; build_corpus.sh dg2; tools/intel/test_intel.sh

## Claims (tests)

    gpu/tools/intel/test_intel.sh
    scripts/gkpgen/regen.sh

## Selftest of this exact set

PASS 2026-12-16 09:44:10 in selftest-G4h-1216-084751

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

Includes 42 gpu/tests/intel/corpus/gen125/*.bin test fixtures (Mesa-compiled DG2 kernels; coordinator ruling 12-16).

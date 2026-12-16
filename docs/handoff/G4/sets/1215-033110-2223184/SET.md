# Wave set G4/1215-033110-2223184

- status: PENDING (queued); never gated
- submitted: 2026-12-15 03:31:10
- base baseline: 6b58ddfab54042f9
- --after: J3c
- files: 12 changed

## Description

G4 (after J3c): compositor GPU kernels for our OS. scripts/gkpgen (host generator, F# DSL over in-repo gpu/'s IR, compiled by its Gen12 backend; each kernel checked on its EU emulator with strict SWSB against an independent CPU reference over random formats/tilings/rects, bit-exact) emits os/gkp_comp.fs: 7 GKP v1 packages as int64[] constants (fill, copy, premultiplied BGRA over with global alpha, bilinear scale 16.16 with 8-bit weights, convert XRGB/ARGB/RGB565/R8->XRGB/ARGB, over_mask, over_solid), SIMD16, no spills; ABI agreed with J3/J (BTI 0..3 RAW surfaces, BTI 4 params, 2D walker from LOCAL_X/Y, linear + X tiling). Pinned to gpu/ by a git-free fingerprint (scripts/gpu_pin.sh, same definition as b's gpu-pin); regen.sh rebuilds with --artifacts-path, checks gpu/ unchanged, diffs. os/gk_ref.fs = CPU reference in fsc (exact div255 math for J's sw path); os/gk_test.fs = OS self-test proc (fw_cfg opt/fsc/gktest), GT client of J3's GT proc by message only (GT_KERNEL_LOAD + GT_BATCH), whole-BO compare. kernel.fs: gkTestBoot () after gtBoot () (L approved; no-op without the knob, allocates only in the spawned proc). os/files.txt: gkp_comp/gk_ref/gk_test after gt_test.fs. Claims: regen reproducible (local-only, needs gpu/), test_os_gk.sh adl-s/adl-p = accept_os.sh + gktest: 84/84 kernel cases bit-exact, golden MATCH, HWLINT 0, Linux reverse strict PASS (selftest-G4-1215-032429 3/3 PASS).

## Claims (tests)

    scripts/gkpgen/regen.sh
    scripts/test_os_gk.sh adl-s
    scripts/test_os_gk.sh adl-p

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

selftest-G4-1215-022618:
    02:42:23 +  964s  selftest: BUILD FAILED: efi (7126272c50a5f70c6068) -- see /home/dave/Dev/fsc/.cache/wave/waves/selftest-G4-1215-022618/selftest/build.log; every claim/item that pins a failed or different build FAILS
    02:42:23 +  965s  claim:G4:0: FAIL (build failed: efi)
    02:42:23 +  965s  claim:G4:1: FAIL (build failed: efi)
    02:42:23 +  965s  claim:G4:2: FAIL (build failed: efi)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

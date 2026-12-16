# Wave set B7.3/1216-080605-2727673

- status: PENDING (queued); never gated
- submitted: 2026-12-16 08:06:05
- base baseline: a8fc7cfc0a418488
- --after: B7.2
- files: 7 changed

## Description

B7.3 (MTL stage 1, after B7.2): (1) GuC WOPCM pre-locked per GT from a new Platform.GucWopcm list (mtl: primary [1024K,1024K), media GT GSI 0x380000 [3072K,1024K); MTL has GuC deprivilege so i915 cannot rewrite it). Fixes 'Unlocked WOPCM regs with media GT' / 'Unsuccessful WOPCM partitioning' / GuC init -E2BIG. (2) MTL_STEER_SEMAPHORE 0xFD0 + 0x380FD0 (graphics 12.70+): a read takes it (1), reads 0 while held, writing 1 releases it. Fixes 'hardware MCR steering semaphore timed out' (G3 asked B to take this). (3) Reset-domain set per platform: 12.70 adds CCS0 RING_RESET_CTL 0x1A0D0 and the media GSC 0x11A0D0 (fixes 'ccs0 / other6 reset request timed out'). (4) HW lint: GGTT PTE bits 53:52 are PAT on 12.70+ (2629 false ggtt_pte_reserved_bits on MTL). (5) Tests.fs: every absolute trackB scratch path (proof, state, frames, snapshot dumps) now goes under testScratch ($FAKEGPU_TEST_TMP, or test-scratch/ next to the test dll), so the suite also runs when offloaded to mdai (reported by G3). REMOVES B: the six absolute scratchpad/trackB paths in Tests.fs (intended). Core tests 908/0. Pre-MTL platforms unchanged: every new path is gated on GraphicsVer >= 1270 or an empty GucWopcm.

## Claims (tests)

    tools/build/b path coretests >/dev/null && dotnet $(tools/build/b path coretests)

## Selftest of this exact set

PASS 2026-12-16 08:06:03 in selftest-B7.3-1216-080507

## Latest selftest of this track (may be for an earlier version of the set)

selftest-B7.3-1216-070549:
    08:04:29 + 3520s  selftest: BUILD FAILED: coretests (5c6191601c2fdb80ee89), so (13d897540c08b446d819) -- see /home/dave/Dev/fsc/.cache/wave/waves/selftest-B7.3-1216-070549/selftest/build.log; every claim/item that pins a failed or different build FAI
    08:04:31 + 3522s  claim:B7.3:0: FAIL (build failed: so)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

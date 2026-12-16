# Wave set G3d/1216-052613-1215223

- status: PENDING (queued); never gated
- submitted: 2026-12-16 05:26:13
- base baseline: 9e90d4d7d41553a1
- --after: (none)
- files: 4 changed

## Description

G3d (execlists): a preempted context's save no longer writes RING_TAIL into its image (fixes the i915_pm_rps@waitboost hang on ADL-S execlists).

Root cause: at a timeslice, i915 resubmits [H (FORCE_RESTORE), L] with a later request S2 merged into L's port. It writes S2's tail into L's image (execlists_update_context, before the ELSP write) while L is still running. The model then preempted L at MI_ARB_CHECK, and its context save wrote the stale live RING_TAIL over the driver's value. Port1 L was restored with the old tail, completed, and S2 was never executed. The guest saw i915 engine_info "E 15:4-" with timeline current 2/last 4, an idle engine and CSB read == write, so gem_sync never returned.

Fidelity evidence:
- i915 (drivers/gpu/drm/i915/gt/intel_execlists_submission.c: execlists_update_context) writes regs[CTX_RING_TAIL] = ring->tail before every ELSP. It relies on the image tail staying driver-owned while the context is live: the same function asserts GEM_BUG_ON(ce->lrc_reg_state[CTX_RING_TAIL] != rq->ring->tail) on the lite-restore path, and intel_lrc.c: lrc_update_regs rewrites CTX_RING_TAIL on pin/reset. The assertion is compiled out in our guest kernel (7.0.0-48-generic: CONFIG_DRM_I915_DEBUG not set; REQUEST_TIMEOUT=20000, PREEMPT_TIMEOUT=640, TIMESLICE_DURATION=1). The reliance is not: dequeue merges requests into the in-flight context without re-reading the image, which is the hang reproduced here.
- PRM (Intel Graphics PRM, LKF / Gen11 Vol 8 "Command Stream Programming", "Logical Ring Context" and "ExecList Scheduling"): "Logical ring context is saved to memory with the latest up to date state when a context is switched out." On resubmission, hardware resumes the preempted context from its LRCA. Source: https://cdrdv2-public.intel.com/682647/intel-gfx-prm-osrc-lkf-vol08-command-stream-programmin.pdf. The PRM does not list RING_TAIL as written back. The model takes the driver-owned tail as the resubmission source, as i915's merge path requires.
- RING_HEAD (and every other context register, including CTX_TIMESTAMP) is still saved. Only RING_TAIL is skipped.

Tests:
- New core test 5b (testGt, "merge: ..."): A spins, the driver appends a request and writes the new tail into A's image, then submits [B, A]. Checks that B runs, the image tail survives the preemption save, and A's merged request runs. It fails without the fix.
- New IGT lists: fakegpu/multi/gem/igt_waitboost_x16.txt (16x i915_pm_rps@waitboost) and fakegpu/multi/gem/igt_sched.txt (waitboost plus 17 two-context gem_exec_schedule subtests: fifo, in-order, out-order, promotion, timeslicing, thriceslice, lateslice, submit-*-slice, fairslice, preempt, preempt-self/other/queue/contexts, semaphore-user).
- With the fix: waitboost x16 16/16 PASS, strict PASS. Without it (control): 0 PASS, the first iteration hangs, verdict FAIL. igt_sched: all gem_exec_schedule entries PASS with the fix.
- i915_hangman@engine-engine-hang is not claimed. It fails ("background spinner not busy") with and without this fix (G3-pre-sched / G3-fix-sched), and it freezes intermittently inside igt_gem_bat on the baseline as well (G2 selftest 1215-205440). Root cause still open.

## Claims (tests)

    tools/build/dn run -c Release --project fakegpu/Core/Tests/FakeGpu.Core.Tests.fsproj > "$TMPDIR/ct.out" 2>&1; rc=$?; tail -3 "$TMPDIR/ct.out"; [ $rc = 0 ] && tail -3 "$TMPDIR/ct.out" | grep -q " 0 failed"
    bash harness/multi/multi.sh --mode linux igt:fakegpu/multi/gem/igt_waitboost_x16.txt,platform=adl-s,timeout=150
    env TIMEOUT=1500 GUEST_TIMEOUT=1400 bash harness/multi/multi.sh --mode linux igt:fakegpu/multi/gem/igt_sched.txt,platform=adl-s,timeout=150

## Selftest of this exact set

(no PASS record for this set's edits + claims + --after chain)

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

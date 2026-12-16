# Wave set G3h/1216-070457-1152643

- status: PENDING (queued); never gated
- submitted: 2026-12-16 07:04:57
- base baseline: 9e90d4d7d41553a1
- --after: (none)
- files: 3 changed

## Description

G3h (CS pure-loop fast-forward): igt_gem_bat's intermittent "freeze" in i915_hangman@engine-engine-hang is the 900 s wall-clock timeout, not a guest hang and not an IRQ storm. A storm diagnostic in the model shows a normal bat prefix already raises over 1.1M IRQs (the failed runs had 1.17M). Both failed runs ran out of time in that test, the last in bat, while 5 engines run IGT spinners; the passing gate run used 750 s of the 900. Each spinning engine executes about 1M loop iterations per guest second (ARB_CHECK, 960 NOOPs at ~1 ns each, which matches real CS NOOP throughput, COND_BBE, BB_START).

Fix: Cs.run detects a pure loop: between two BB_STARTs to the same batch VA at the same frame depth, only NOOPs, an ARB_CHECK that does not arbitrate, a COND_BATCH_BUFFER_END that does not end, and the BB_START itself, with no predication. It then skips whole iterations up to the run's deadline, advancing e.Time and e.Cmds exactly as if each had executed. Within one run call guest memory and the engine's inputs (pending ELSP, MI_MODE) do not change: under icount TCG the vCPU is stopped while the device runs, and a concurrent KVM store would be seen at the same iteration either way. So every skipped iteration would have done the same thing. Model timing is unchanged (NOOP 1 ns, other commands 20 ns + length).

New core test testSpinnerFastForward: an IGT-style spinner for 2 s of engine time gives the per-iteration command count (2 s / 84 ns iterations, within 1%), keeps spinning, finishes in well under 20 s wall, and ends when the CPU writes MI_BATCH_BUFFER_END. Core 761/0.

## Claims (tests)

    B_REMOTE_BUILD=off tools/build/dn run -c Release --project fakegpu/Core/Tests/FakeGpu.Core.Tests.fsproj > "$TMPDIR/ct.out" 2>&1; rc=$?; tail -3 "$TMPDIR/ct.out"; [ $rc = 0 ] && tail -3 "$TMPDIR/ct.out" | grep -q " 0 failed"
    bash harness/multi/multi.sh --mode linux gem
    bash harness/multi/multi.sh --mode linux igt:fakegpu/multi/gem/igt_hangman.txt,platform=adl-s,timeout=150

## Selftest of this exact set

PASS 2026-12-16 07:04:35 in selftest-G3h-1216-065846

## Latest selftest of this track (may be for an earlier version of the set)

(none found)

## Layout

- files/: the set's version of every changed file at its repo-relative path
- changes.diff: the set's diff against its base baseline (apply with patch -p1 or re-submit the files/ dir as an overlay)

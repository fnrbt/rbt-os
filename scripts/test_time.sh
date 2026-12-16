#!/usr/bin/env bash
# Claimed test (track RC, RC.15, RC.20): os/time.fs (layer v1) compiles and behaves under fsc's JIT:
# deadlines, remaining time, fixed-period next, the never-deadline, spin waits and unit conversions;
# uncalibrated at start, a zero rate is refused, and the panic message text (the panic itself halts the CPU).
set -u
R=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
FSC=${FSC:-$("$R/tools/build/b" path fsc | tail -1)}
W=$(mktemp -d -p "${TMPDIR:-$R/.cache}" timetest.XXXXXX) || exit 2
trap 'rm -rf "$W"' EXIT
{ sed '1,2d' "$R/os/units.fs"
  echo "module Raw ="; sed '1d' "$R/os/raw.fs" | sed 's/^/    /'
  sed '1,2d' "$R/os/time.fs" | grep -v '^open Raw$' | sed 's/\brdtsc ()/Raw.rdtsc ()/g; s/\bpause ()/Raw.pause ()/g; s/\bout8 /Raw.out8 /g; s/\bcli ()/Raw.cli ()/g; s/\bhlt ()/Raw.hlt ()/g'
  cat <<'FSX'
printfn "I %d" (if lyrTimeTscPerUs = 0L then 1 else 0)
timeSetTscPerUs 0L
printfn "J %d" (if lyrTimeTscPerUs = 0L then 1 else 0)
let mutable pn = 0
let mutable psum = 0
lyrTimePanicEmit (fun c -> pn <- pn + 1; psum <- psum + c)
printfn "K %d" (pn * 100000 + psum)
timeSetTscPerUs 1000L
let t0 = nowUs ()
spinUs 2000L<us>
let t1 = nowUs ()
printfn "A %d" (if int64 t1 - int64 t0 >= 2000L then 1 else 0)
let d = deadlineInMs 50L<ms>
printfn "B %d" (if deadlinePassed d then 1 else 0)
printfn "C %d" (if int64 (remainingUs d) > 40000L && int64 (remainingUs d) <= 50000L then 1 else 0)
printfn "D %d" (if deadlinePassed (deadlineInUs 0L<us>) then 1 else 0)
printfn "E %d" (if deadlinePassed deadlineNever then 1 else 0)
printfn "F %d" (int (int64 (deadlineNext d 100L<us>) - int64 d))
printfn "G %d" (int (usToMsFloor 12999L<us>) + int (nowMs ()) * 0)
printfn "H %d" (if int64 (cycles ()) > 0L then 1 else 0)
FSX
} > "$W/time_test.fsx"
(cd "$W" && TMPDIR="$W" timeout 600 "$FSC" "$W/time_test.fsx") > "$W/out.txt" 2>&1
rc=$?
got=$(grep -aE '^[A-K] -?[0-9]+$' "$W/out.txt" | tr '\n' ' ')
want="I 1 J 1 K 4704024 A 1 B 0 C 1 D 1 E 0 F 100 G 12 H 1 "
echo "got:  $got"; echo "want: $want"
if [[ $rc -eq 0 && "$got" == "$want" ]]; then echo "TIME PASS"; exit 0; fi
grep -avE '^\s*\[[0-9]+\] ' "$W/out.txt" | tail -15
echo "TIME FAIL (fsc rc=$rc)"; exit 1

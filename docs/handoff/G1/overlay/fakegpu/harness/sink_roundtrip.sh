#!/usr/bin/env bash
# Sink-state round trip: boot Linux on an external sink, --dump-state at the
# end, then boot again seeded with that dump (a firmware handoff of a running
# link).  Both boots must pass the strict i915 verdict with no HWLINT; the
# seeded boot must show the sink's picture from the start (SCDC / DP lock
# restored with the registers, as a real monitor keeps them).
#
#   fakegpu/harness/sink_roundtrip.sh [CASE...]
#     hdmi4k   --ext-sink hdmi:3840x2160 (4K60, scrambled, TMDS ratio 1/40)
#     dpfb     --ext-sink dp:3840x2160 --sink-knobs fail-rate=0x14 (HBR2 fails,
#              i915 falls back to 4 x HBR: a non-default link in the seed)
#     mst      --ext-sink mst:2560x1440+1920x1080: a laptop booting docked.
#              Firmware drives the dock as plain SST (MST_EN=0: the branch
#              forwards the stream to its first monitor), so the dump boot runs
#              i915 with enable_dp_mst=0; the seeded boot takes that SST pipe
#              over and switches the dock to MST (every monitor lit).
#     mstn     --ext-sink mst:2560x1440+[1920x1080+1920x1080]: the same with
#              a hub daisy-chained behind dock port 2
# Default: both.  Work dirs: fakegpu/runs/roundtrip-<tag>-<case>-{dump,seed},
# <tag> = $RT_TAG or <time>-<pid> (unique per invocation; concurrent runs never share).
set -u
ROOT=$(cd "$(dirname "$0")/../.." && pwd)
RUNS=$ROOT/fakegpu/runs
TAG=${RT_TAG:-$(date +%m%d-%H%M%S)-$$}
export BACKEND_MODE=inqemu   # the in-QEMU model (accept_linux.sh needs a backend)
cases=("$@"); (( ${#cases[@]} )) || cases=(hdmi4k dpfb)
declare -A ARGS=([hdmi4k]="--ext-sink hdmi:3840x2160"
                 [dpfb]="--ext-sink dp:3840x2160 --sink-knobs fail-rate=0x14"
                 [mst]="--ext-sink mst:2560x1440+1920x1080"
                 [mstn]="--ext-sink mst:2560x1440+[1920x1080+1920x1080]")
declare -A WANT=([hdmi4k]="i915 hdmi sink: picture 594000 kHz scrambled=True"
                 [dpfb]="i915 link ext: trained rate=0x0a"
                 [mst]="i915 mst: seeded: 2 monitor(s), 0 payload(s), 0 stream(s)"
                 [mstn]="i915 mst: seeded: 3 monitor(s) (1 hub(s)), 0 payload(s), 0 stream(s)")
# i915 options for the dump boot (the firmware's view of the outputs)
declare -A DUMP_I915=([mst]="enable_dp_mst=0" [mstn]="enable_dp_mst=0")
rc=0
verdict() {  # WORKDIR
    python3 "$ROOT/fakegpu/harness/linux_verdict.py" "$1" 2>/dev/null | grep -m1 VERDICT
}
for c in "${cases[@]}"; do
    a=${ARGS[$c]:-}; [[ -n "$a" ]] || { echo "unknown case $c"; rc=2; continue; }
    seed=$RUNS/roundtrip-$TAG-$c-dump/state.json
    for phase in dump seed; do
        W=$RUNS/roundtrip-$TAG-$c-$phase; rm -rf "$W"; mkdir -p "$W"
        env WORKDIR="$W" EXTRA_MODEL_ARGS="$a" \
            $( [[ $phase = dump ]] && echo DUMP_STATE="$W/state.json" || echo SEED_STATE="$seed" ) \
            $( [[ $phase = dump && -n "${DUMP_I915[$c]:-}" ]] && echo I915_ARGS="${DUMP_I915[$c]}" ) \
            bash "$ROOT/fakegpu/harness/accept_linux.sh" >"$W.out" 2>&1
        v=$(verdict "$W"); lint=$(grep -ac HWLINT "$W/backend.log" 2>/dev/null)
        ok=1
        [[ "$v" = *"VERDICT: PASS"* ]] || ok=0
        [[ "${lint:-0}" = 0 ]] || ok=0
        [[ $phase = dump && ! -s "$W/state.json" ]] && ok=0
        if [[ $phase = seed ]]; then
            grep -aq "seed-state registers=" "$W/backend.log" || ok=0
            grep -aqF "${WANT[$c]}" "$W/backend.log" || ok=0
            # a docked seed ends with the dock in MST, monitors lit
            [[ $c = mst* ]] && { grep -aq "i915 mst: port [0-9.]*: picture" "$W/backend.log" || ok=0; }
        fi
        printf '%-8s %-5s %s  %s HWLINT=%s\n' "$c" "$phase" "$( ((ok)) && echo PASS || echo FAIL)" "$v" "${lint:-?}"
        ((ok)) || rc=1
    done
done
exit $rc

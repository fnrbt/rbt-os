#!/usr/bin/env bash
# tc_hotplug.sh -- ADL-P Type-C runtime hot-plug judged by Linux i915.
#
# Boots the canonical Linux probe on an ADL-P model with a DP monitor on TC1
# (DP-alt), with the guest watching its DRM connectors (HOTPLUG_TEST), and
# drives the cable through the model's ctl file once the guest is ready:
#   unplug / plug TC1, move to TC3 as a Thunderbolt dock, replug onto TC2 as
#   2-lane DP-alt.
# PASS = strict i915 verdict, no HWLINT, all 6 ctl commands acknowledged ok,
# and the guest sees the monitor follow the cable: DP-1 (TC1) connected ->
# disconnected -> connected -> disconnected, DP-3 (TC3) connected, DP-2 (TC2)
# connected at the end.  Usage: models/gpu/harness/tc_hotplug.sh  (WORKDIR=...)
set -uo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)"
W="${WORKDIR:-$ROOT/models/gpu/runs/tc-hotplug-$(date +%m%d-%H%M%S)-$$}"
rm -rf "$W"; mkdir -p "$W"
CTL="$W/gpu.ctl"
export BACKEND_MODE=inqemu WORKDIR="$W" HW_LINT=1 HOTPLUG_TEST="${HOTPLUG_TEST:-60}"
export EXTRA_MODEL_ARGS="--platform adl-p --edid-mode 1920x1080 --ext-sink dp:2560x1440 --ext-port tc1 --ctl-file $CTL"
"$ROOT/models/gpu/harness/accept_linux.sh" > "$W.out" 2>&1 &
pid=$!
ready=0
for _ in $(seq 1 900); do
    if grep -aqs '\[hotplug\] ready' "$W/probe.out" "$W/qemu.log"; then ready=1; break; fi
    kill -0 $pid 2>/dev/null || break
    sleep 1
done
if [[ $ready = 1 ]]; then
    while read -r secs cmd; do
        sleep "$secs"; echo "$cmd" >> "$CTL"
    done <<'CMDS'
2 status
2 unplug port=tc1
6 plug port=tc1
6 unplug
4 plug port=tc3 tc-mode=tbt
7 replug port=tc2 tc-mode=dp-alt:2
CMDS
fi
wait $pid
rc=0
verdict=$(python3 "$ROOT/models/gpu/harness/linux_verdict.py" "$W" 2>/dev/null | grep -m1 VERDICT)
echo "tc_hotplug: $verdict"
[[ "$verdict" == *"VERDICT: PASS"* ]] || rc=1
lint=$(grep -ac HWLINT "$W/backend.log" 2>/dev/null); echo "tc_hotplug: HWLINT=$lint"; [[ "$lint" = 0 ]] || rc=1
acks=$(grep -ac 'ctl #[0-9]* .* -> ok' "$W/backend.log"); errs=$(grep -ac 'ctl #[0-9]* .* -> error' "$W/backend.log")
echo "tc_hotplug: ctl ok=$acks error=$errs"; [[ "$acks" = 6 && "$errs" = 0 ]] || rc=1
# connector states the guest saw, in order (dedup consecutive)
seq=$(grep -ah '\[hotplug\] t=' "$W/qemu.log" "$W/probe.out" 2>/dev/null | sed -E 's/.*\] t=([0-9]+) status/\1/' \
      | sort -u -n -k1,1 | cut -d' ' -f2- | awk '{s=""; for(i=1;i<=NF;i++){split($i,a,"[=/]"); if(a[1]~/^DP-[123]$/ && a[2]=="connected") s=s a[1]} print (s==""?"none":s)}' | uniq | tr '\n' ' ')
echo "tc_hotplug: guest connectors: $seq"
[[ "$seq" == "DP-1 none DP-1 none DP-3 "*"DP-2 " ]] || { echo "tc_hotplug: unexpected connector sequence"; rc=1; }
echo "tc_hotplug: $([[ $rc = 0 ]] && echo PASS || echo FAIL) ($W)"
exit $rc

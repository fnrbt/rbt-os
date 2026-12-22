#!/usr/bin/env bash
# Unseeded, in-QEMU DG2 DDI-B SST. Use the merged RBT EFI and NativeAOT model.
# Run `oracle` for the live Linux i915 case first (no OS_EFI needed).
# `oracle-cold` retains the HBR2/pre-emphasis i915 case. Native cases:
# fallback (default), hbr2, hbr3, hotplug, or all four with `all`.
set -euo pipefail
ROOT=$(cd "${ROOT:-$(dirname "${BASH_SOURCE[0]}")/../../..}" && pwd)
: "${MODEL_SO:?set MODEL_SO to the rebuilt Intel model}" "${WORKDIR:?set WORKDIR for this run}"
mkdir -p "$WORKDIR"
WORKDIR=$(cd "$WORKDIR" && pwd)
MODEL_SO=$(realpath "$MODEL_SO")
[[ -r "$MODEL_SO" ]] || { echo "unreadable MODEL_SO: $MODEL_SO" >&2; exit 2; }
scenario=${1:-fallback}
if [[ "$scenario" = oracle-cold ]]; then
    WORKDIR="$WORKDIR" MODEL_SO="$MODEL_SO" BACKEND_MODE=inqemu PLATFORM=dg2 LMEM_GB=1 \
        SEED_STATE= VERDICT=strict HW_LINT=1 \
        EXTRA_MODEL_ARGS='--ext-sink dp:2560x1440 --sink-knobs max-lanes=2,min-preemph=2' \
        bash "$ROOT/models/gpu/harness/accept_linux.sh"
    grep -aqE 'i915 link ext: trained rate=0x14 \(540000 kHz\) lanes=2 tps3 levels=0/2,0/2' "$WORKDIR/backend.log"
    exit
fi
if [[ "$scenario" != oracle ]]; then
    : "${OS_EFI:?set OS_EFI to the merged RBT EFI}"
    OS_EFI=$(realpath "$OS_EFI")
    [[ -s "$OS_EFI" ]] || { echo "missing or empty OS_EFI: $OS_EFI" >&2; exit 2; }
fi
if [[ "$scenario" = all ]]; then
    for scenario in fallback hbr2 hbr3 hotplug; do
        ROOT="$ROOT" WORKDIR="$WORKDIR/$scenario" MODEL_SO="$MODEL_SO" OS_EFI="$OS_EFI" bash "$0" "$scenario"
    done
    exit
fi

case "$scenario" in
    fallback) mode=1280x720;  knobs=max-lanes=2,fail-lanes-above=1,min-swing=1
              final_mode=$mode; clock=74250;  rate=270000; lanes=1; pattern=3; levels=1/0 ;;
    hbr2)     mode=2560x1440; knobs=max-lanes=2,max-rate=0x1e,tps4=0,min-swing=1,min-preemph=2
              final_mode=$mode; clock=241500; rate=540000; lanes=2; pattern=3; levels=1/2,1/2 ;;
    hbr3)     mode=2560x1440; knobs=max-lanes=2,fail-lanes-above=1,max-rate=0x1e,min-preemph=1
              final_mode=$mode; clock=241500; rate=810000; lanes=1; pattern=4; levels=0/1 ;;
    hotplug|oracle)
              mode=1920x1080; knobs=max-lanes=2
              replacement=1280x720
              final_mode=1024x768; clock=65000; rate=270000; lanes=1; pattern=2; levels=1/0 ;;
    *) echo "usage: $0 [oracle|oracle-cold|fallback|hbr2|hbr3|hotplug|all]" >&2; exit 2 ;;
esac

STATE="$WORKDIR/dg2-dp-state.json"
if [[ "$scenario" = oracle ]]; then
    SERIAL="$WORKDIR/qemu.log"
    BACKEND="$WORKDIR/backend.log"
else
    EFI="$WORKDIR/fsc-fakegpu-vfio-BOOTX64.EFI"
    if [[ ! "$OS_EFI" -ef "$EFI" ]]; then cp -- "$OS_EFI" "$EFI"; fi
    SERIAL="$WORKDIR/fsc-fakegpu-vfio-qemu.log"
    BACKEND="$WORKDIR/fsc-fakegpu-vfio-backend.log"
fi
rm -f -- "$STATE" "$SERIAL" "$BACKEND" "$WORKDIR/early-stop.txt"
extra="--ext-sink dp:$mode --sink-knobs $knobs"
done_re='\[GPU-P\] console is surface'
grace=0
dma=
ctl_pid=
cleanup() {
    if [[ -n "$ctl_pid" ]]; then
        kill "$ctl_pid" 2>/dev/null || true
        wait "$ctl_pid" 2>/dev/null || true
    fi
}
trap cleanup EXIT

await_log() {
    until grep -aqE -- "$2" "$1" 2>/dev/null; do sleep 0.1; done
}
await_serial() { await_log "$SERIAL" "$1"; }
send() { printf '%s\n' "$@" >>"$ctl"; }

if [[ "$scenario" = oracle || "$scenario" = hotplug ]]; then
    # The existing model launchers word-split EXTRA_MODEL_ARGS.
    if [[ "$WORKDIR" = *[[:space:]]* ]]; then echo "live WORKDIR must not contain whitespace" >&2; exit 2; fi
    ctl="$WORKDIR/dg2.ctl"
    : >"$ctl"
    extra+=" --ctl-file $ctl"

    if [[ "$scenario" = oracle ]]; then
        pre_kms="$WORKDIR/pre-kms"
        mkdir -p "$pre_kms"
        cp -- "$ROOT/models/gpu/harness/dg2_dp_guest.sh" "$pre_kms/run"
        gcc -O2 -Wall -Wextra -static -o "$pre_kms/kms_matrix" "$ROOT/models/gpu/multi/kms/kms_matrix.c"
        (
            await_serial '\[dg2-live\] initial active'
            send 'status # initial' 'knobs min-swing=1' 'link-loss'
            # Wait for the driver to train at the new swing, not just for the
            # control ack or for the final userspace modeset to train for it.
            await_log "$BACKEND" 'i915 link ext: trained .* levels=1/0(,1/0)*$'
            send 'status # retrained' 'unplug'
            await_serial '\[dg2-live\] disconnected and off'
            send 'status # unplugged' 'knobs max-lanes=1 max-rate=0x0a' "plug dp:$replacement"
            await_serial '\[dg2-live\] replacement active'
            send 'status # replacement' "edid $final_mode" 'status # edid-updated' 'long-hpd'
        ) &
    else
        done_re='\[HPD\] port B plugged: pipe A lit \(#6\)'
        dma="$WORKDIR/dma"
        mkdir -p "$dma"
        rm -f -- "$dma/scanout_A1.bin"
        (
            await_serial '\[GPU-P\] console is surface'
            await_serial '\[HPD\] hotplug service started'
            send 'status # initial' 'irq-hpd dev=0x04'
            await_serial '\[HPD\] port B link OK \(#1\)'
            send 'status # healthy' 'knobs fail-lanes-above=1 min-swing=1' 'link-loss'
            await_serial '\[HPD\] port B retrained \(#2\)'
            send 'status # retrained' 'link-loss'
            await_serial '\[HPD\] port B retrained \(#3\)'
            send 'status # relocked' 'unplug'
            await_serial '\[HPD\] port B unplugged: outputs off \(#4\)'
            send 'status # unplugged' 'knobs max-lanes=1 max-rate=0x0a' "plug dp:$replacement"
            await_serial '\[HPD\] port B plugged: pipe A lit \(#5\)'
            send 'status # replacement' "edid $final_mode" 'status # edid-updated' 'long-hpd'
        ) &
    fi
    ctl_pid=$!
fi

if [[ "$scenario" = oracle ]]; then
    # Use normal GuC submission, but do not request HuC authentication via
    # MEI GSC: this display fixture does not provide that auxiliary device.
    # Pace idle time so the guest cannot outrun the host cable operator.
    WORKDIR="$WORKDIR" MODEL_SO="$MODEL_SO" BACKEND_MODE=inqemu PLATFORM=dg2 LMEM_GB=1 \
        SEED_STATE= VERDICT=strict HW_LINT=1 HOLD_DISPLAY=1 KEEP_ARTIFACTS=1 I915_ARGS=enable_guc=1 \
        ICOUNT="${ICOUNT-shift=1,sleep=on}" DUMP_STATE="$STATE" PROBE_PRE_KMS_DIR="$pre_kms" \
        EXTRA_MODEL_ARGS="$extra" \
        bash "$ROOT/models/gpu/harness/accept_linux.sh"
else
    WORKDIR="$WORKDIR" MODEL_SO="$MODEL_SO" SKIP_BUILD=1 BACKEND_MODE=inqemu PLATFORM=dg2 LMEM_GB=1 \
        SEED_STATE= STOLEN_MB=0 HW_LINT=1 TRACE=0 DUMP_STATE="$STATE" DMA_SNAPSHOT_DIR="$dma" TIMEOUT="${TIMEOUT:-40}" \
        EXTRA_MODEL_ARGS="$extra" DONE_RE="$done_re|KERNEL PANIC|\*\*\* system halted" DONE_GRACE="$grace" \
        bash "$ROOT/scripts/run_fake_gpu_vfio_user.sh" >"$WORKDIR/dg2-dp-run.out" 2>&1
fi
cleanup
ctl_pid=

require_line() {
    grep -aqE -- "$2" "$1" || { printf 'missing /%s/ in %s\n' "$2" "$1" >&2; exit 1; }
}
if [[ "$scenario" != oracle ]]; then
    require_line "$SERIAL" '\[MODESET\] display: DG2'
    require_line "$SERIAL" '\[MODESET\] no firmware display: cold-start modeset'
    require_line "$SERIAL" '\[GPU-INTEL\] takeover OK'
    require_line "$SERIAL" '\[GPU-P\] console is surface'
    require_line "$SERIAL" "\[MODESET\] port B -> pipe A $final_mode@[0-9]+\.[0-9]+Hz ${clock}kHz DP ${rate}kHz x$lanes .* ON"
    if grep -aqE 'KERNEL PANIC|\[PANIC\]|\*\*\* system halted|\[GPU-INTEL\] flip .*TIMEOUT' "$SERIAL" || grep -aq HWLINT "$BACKEND"; then
        echo "guest panic, flip timeout, or HWLINT; see $WORKDIR" >&2
        exit 1
    fi
fi
require_line "$BACKEND" "i915 link ext: trained rate=0x$(printf '%02x' "$((rate / 27000))") \($rate kHz\) lanes=$lanes tps$pattern levels=$levels$"
require_line "$BACKEND" '\[vfio-fakegpu\] PASS .*saw_pixels=True'
require_line "$BACKEND" 'model stopped \(qemu exit\), passed=1'

case "$scenario" in
    fallback)
        require_line "$SERIAL" '\[MODESET\] port B link training 162000kHz x2 FAILED'
        require_line "$SERIAL" '\[MODESET\] port B link training 270000kHz x1 OK vswing 1'
        ;;
    hbr2)
        require_line "$SERIAL" '\[MODESET\] port B DPCD rev 14 max 540000kHz x2 TPS3[[:space:]]*$'
        require_line "$SERIAL" '\[MODESET\] port B link training 540000kHz x2 OK vswing 1 pre-emph 2'
        ;;
    hbr3)
        require_line "$SERIAL" '\[MODESET\] port B link training 540000kHz x2 FAILED'
        require_line "$SERIAL" '\[MODESET\] port B link training 810000kHz x1 OK vswing 0 pre-emph 1'
        ;;
    hotplug)
        require_line "$SERIAL" '\[HPD\] port B link OK \(#1\)'
        require_line "$SERIAL" '\[HPD\] port B retrained \(#2\)'
        require_line "$SERIAL" '\[HPD\] port B retrained \(#3\)'
        require_line "$SERIAL" '\[HPD\] port B unplugged: outputs off \(#4\)'
        require_line "$SERIAL" "\[MODESET\] port B -> pipe A $replacement@.* 74250kHz DP 270000kHz x1 .* ON"
        require_line "$SERIAL" '\[MODESET\] port B DPCD rev 12 max 270000kHz x1[[:space:]]*$'
        require_line "$SERIAL" "$done_re"
        [[ $(grep -acF '[MODESET] primary scanout restored' "$SERIAL") = 4 ]]
        # Healthy short pulse: no disable. Two losses, physical replacement,
        # and the connected EDID change each cause one off/on cycle.
        [[ $(sed -nE 's/.*i915 pipe A (on|off).*/\1/p' "$BACKEND" | paste -sd ' ') = 'on off on off on off on off on' ]]
        ;;
    oracle)
        require_line "$SERIAL" '\[dg2-live\] disconnected and off'
        require_line "$SERIAL" '\[dg2-live\] live EDID updated'
        require_line "$SERIAL" "\[kms\] connector=[0-9]+ encoder=[0-9]+ mode=$final_mode $final_mode[[:space:]]*$"
        require_line "$BACKEND" "i915 scanout finish pipe=A plane=1 .* size=$final_mode "
        ;;
esac

python3 -I - "$STATE" "$final_mode" "$rate" "$lanes" "$dma" "$scenario" "$BACKEND" <<'PY'
import json
import re
import sys
from pathlib import Path

state = json.loads(Path(sys.argv[1]).read_text())
width, height = map(int, sys.argv[2].split('x'))
rate, lanes = map(int, sys.argv[3:5])
dma, scenario, backend = sys.argv[5:8]

if scenario in ("hotplug", "oracle"):
    log = Path(backend).read_text(errors="replace")
    assert not re.search(r"ctl #\d+ .* -> error", log), "model control command failed"
    statuses = {}
    for m in re.finditer(r"ctl #\d+ status # (\S+) -> ok (.*?) knobs=.* mode=(\S+)", log):
        fields = dict(field.split("=", 1) for field in m[2].split())
        statuses[m[1]] = fields | {"mode": m[3]}

    def locked(label, mode):
        s = statuses[label]
        assert s["connected"] == s["trained"] == s["src_driving"] == "True", (label, s)
        assert s["tps"] == s["src_pattern"] == "0" and s["lost"] == "False", (label, s)
        assert s["lanes"] == s["src_lanes"] and s["mode"] == mode, (label, s)
        return int(s["trainings"]), int(s["ok"])

    initial = locked("initial", "1920x1080")
    retrained = locked("retrained", "1920x1080")
    assert retrained[0] > initial[0] and retrained[1] == initial[1] + 1, "link loss was not retrained"
    if scenario == "hotplug":
        assert locked("healthy", "1920x1080") == initial, "healthy IRQ disturbed the link"
        relocked = locked("relocked", "1920x1080")
        assert relocked == (retrained[0] + 1, retrained[1] + 1), "second loss did not reuse the working tuple"
        assert statuses["retrained"]["lanes"] == "1" and statuses["retrained"]["rate"] == "0x14", "no native lane fallback"
    off = statuses["unplugged"]
    assert off["connected"] == off["trained"] == off["src_driving"] == off["lost"] == "False", off
    assert off["rate"] == "0x00" and off["lanes"] == off["tps"] == "0", "unplug retained DPCD settings"
    replacement = locked("replacement", "1280x720")
    assert replacement[1] > retrained[1] and statuses["replacement"]["lanes"] == "1", "new sink did not train"
    assert locked("edid-updated", "1024x768") == replacement, "silent EDID update disturbed the old stream"
    assert re.search(r"ctl #\d+ long-hpd -> ok long pulse", log), "no connected long pulse"

def reg(address):
    return int(state["registers"].get(f"0x{address:06x}", "0"), 16)

sink = state["aux_ext"]
dpcd = sink["dpcd"]
assert state["platform"] == "dg2" and state["device"] == "0x56a5", "wrong device"
assert state["sinks"]["ext_sink"] == f"dp:{width}x{height}", "wrong monitor is attached"
assert sink["connected"] and sink["link_trained"] and not sink["link_lost"], "external sink is not locked"
assert int(dpcd["0x100"], 16) == rate // 27000 and int(dpcd["0x101"], 16) & 0x1f == lanes, "wrong sink rate/width"
assert int(dpcd.get("0x102", "0"), 16) == 0, "sink is still in training"
assert reg(0x60540) & 0x80000700 == 0x80000300, "source is not sending the normal DP stream"
assert reg(0x64100) & 0x8000000e == 0x80000000 | ((lanes - 1) << 1), "DDI B width disagrees with sink"
assert reg(0x60400) & 0xff00000e == 0x92000000 | ((lanes - 1) << 1), "pipe A does not drive DDI B in DP SST"
assert reg(0x46140) >> 28 == 2 and reg(0x46014) >> 30 == 3, "no locked PHY B pixel clock"
pipe = next(p for p in state["pipes"] if p["pipe"] == "A")
assert pipe["enabled"] and pipe["hactive"] == width and pipe["flip_count"] >= 1, "no active flipped pipe"
assert reg(0x6000c) & 0xffff == height - 1, "wrong vertical active timing"
plane = next(p for p in state["planes"] if p["plane"] == "A1")
assert plane["enabled"] and int(plane["size"], 16) == ((height - 1) << 16) | (width - 1), "wrong scanout plane"
assert int(plane["surflive"], 16) != 0, "no live plane address"
if scenario != "oracle":
    pages = plane["scanout_pages"]
    assert pages and all(p is not None and int(p, 16) & (1 << 63) for p in pages), "scanout is not backed by DG2 local memory"
if dma:
    # The cropped plane must retain the 1080p compositor's pitch and
    # actual visible pixels, not merely a flip to the LMEM black page.
    assert plane["tiling"] == "linear", "unexpected scanout tiling"
    stride = int(plane["stride"], 16) * 64
    assert stride >= 1920 * 4, "the original canvas pitch was lost"
    raw = memoryview(Path(dma, "scanout_A1.bin").read_bytes())
    assert len(raw) == stride * height, "wrong final scanout length"
    assert any(any(raw[row:row + width * 4]) for row in range(0, len(raw), stride)), "replugged output is black"
PY
printf 'PASS: DG2 DDI-B %s: %s, %s kHz x%s / TPS%s, verified scanout (%s)\n' "$scenario" "$final_mode" "$rate" "$lanes" "$pattern" "$WORKDIR"

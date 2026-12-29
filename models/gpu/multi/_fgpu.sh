# shellcheck shell=bash
# Shared by the fakegpu multi hooks (kms, igt): the emulated Intel GPU at
# 00:02.0 with a host-side control channel.
#   FGPU_PLATFORM  adl-s (default) | adl-p | kbl | dg2 (discrete: behind a pcie-root-port
#                  at DEV_SLOT, GPU at 01:00.0; FGPU_LMEM_GB=N -> --lmem-gb N)
#   FGPU_BEHIND_RP 1: root-port topology for any platform (dg2 implies it)
#   FGPU_SINK      external sink, e.g. dp:1920x1080, hdmi:3840x2160 ("" = none)
#   FGPU_PORT      ADL-P external port (ddi-b, tc1..tc4); FGPU_TC_MODE dp-alt|legacy|tbt
#   FGPU_EDP       eDP panel preset (--edid-mode)
#   FGPU_KNOBS     --sink-knobs for the external sink (e.g. fail-rate=0x14)
#   FGPU_SEED      seed stem or path (default: unseeded)
#   FGPU_EXTRA     extra model flags
#   FGPU_CTL       none (default): no control channel (works with any model .so)
#                  file: relay into the model's --ctl-file
#                  qmp: relay through QMP qom-set <dev> ctl (fakegpu_control export)
# fgpu_ctl_watch relays "@@ctl CMD" lines the guest prints on the console to
# the model (the guest cannot reach the model any other way; the host plays
# the person plugging cables).  Either path executes the same command syntax
# (models/gpu/Core/Control.fs); acks are "ctl #N CMD -> ok|error" in the model log.
FGPU_DEVID=fgpu0
DEV_SLOT=02.0
GPU_MODEL_SO="${GPU_MODEL_SO:-$ROOT/models/gpu/Native/bin/Release/net10.0/linux-x64/publish/libfakegpu_model.so}"

fgpu_seed() {
    local a=${FGPU_SEED:-}
    [[ -z "$a" ]] && return 0
    if [[ -r "$a" ]]; then echo "$a"; else echo "$ROOT/models/gpu/harness/reference/seed_$a.json"; fi
}

fgpu_model_args() {
    local plat=${FGPU_PLATFORM:-adl-s} did=0x4680
    [[ $plat = kbl ]] && did=0x5916
    local a=(--width 320 --height 200 --size 0x1000000 --bar2-size 0x10000000
             --vendor 0x8086 --device "$did" --timeout 900
             --i915-ack-forcewake --i915-virtual-edp --i915-scanout-sniff
             --pci-msi-cap --irq-msi-count 1 --hw-lint
             --bar1-size 0 --bar3-size 0 --bar4-size 0 --bar5-size 0 --probe-no-fb
             )
    [[ "${FGPU_CTL:-none}" = file ]] && a+=(--ctl-file "$DEV_DIR/gpu.ctl")
    a+=(--platform "$plat")
    [[ $plat = dg2 && -n "${FGPU_LMEM_GB:-}" ]] && a+=(--lmem-gb "$FGPU_LMEM_GB")
    [[ $plat = adl-p || $plat = kbl ]] && a+=(--stolen-mb 128 --stolen-base "$(printf '0x%x' $(( (LOW_RAM_MB - 128) << 20 )))")
    [[ -n "${FGPU_SINK:-}" ]] && a+=(--ext-sink "$FGPU_SINK")
    [[ -n "${FGPU_PORT:-}" ]] && a+=(--ext-port "$FGPU_PORT")
    [[ -n "${FGPU_TC_MODE:-}" ]] && a+=(--tc-mode "$FGPU_TC_MODE")
    [[ -n "${FGPU_EDP:-}" ]] && a+=(--edid-mode "$FGPU_EDP")
    [[ -n "${FGPU_KNOBS:-}" ]] && a+=(--sink-knobs "$FGPU_KNOBS")
    local s; s=$(fgpu_seed)
    [[ -n "$s" ]] && a+=(--seed-state "$s")
    # shellcheck disable=SC2206
    [[ -n "${FGPU_EXTRA:-}" ]] && a+=($FGPU_EXTRA)
    echo "${a[*]}"
}

fgpu_behind_rp() { [[ "${FGPU_PLATFORM:-adl-s}" = dg2 || "${FGPU_BEHIND_RP:-0}" = 1 ]]; }

fgpu_qemu_args() {
    if fgpu_behind_rp; then
        # discrete topology: root port at our slot, the GPU at 01:00.0 behind it
        echo -device
        echo "pcie-root-port,id=rp_$FGPU_DEVID,bus=pcie.0,chassis=32,slot=32,addr=$DEV_ADDR"
        echo -device
        python3 -I -c 'import json, sys; print(json.dumps({"driver": "fsc-intel-gpu", "id": sys.argv[3], "model": sys.argv[1],
            "args": sys.argv[2], "romfile": "", "bus": "rp_" + sys.argv[3], "addr": "00.0", "express": "on"}))' \
            "$GPU_MODEL_SO" "$(fgpu_model_args)" "$FGPU_DEVID"
    else
        echo -device
        python3 -I -c 'import json, sys; print(json.dumps({"driver": "fsc-intel-gpu", "id": sys.argv[4], "model": sys.argv[1],
            "args": sys.argv[2], "romfile": "", "addr": sys.argv[3]}))' "$GPU_MODEL_SO" "$(fgpu_model_args)" "$DEV_ADDR" "$FGPU_DEVID"
    fi
    if [[ "${FGPU_CTL:-none}" = qmp ]]; then echo -qmp; echo "unix:${DEV_SOCK_DIR:-$DEV_DIR}/qmp.sock,server=on,wait=off"; fi
}

fgpu_available() {
    [[ -r "$GPU_MODEL_SO" ]] || { echo "no GPU model .so ($GPU_MODEL_SO)"; return 1; }
    local s; s=$(fgpu_seed)
    [[ -z "$s" || -r "$s" ]] || { echo "no seed $s"; return 1; }
}

# Background relay: console "@@ctl CMD" -> $DEV_DIR/gpu.ctl (until the boot ends).
fgpu_ctl_watch() {
    [[ "${FGPU_CTL:-none}" = none ]] && return 0
    : >"$DEV_DIR/gpu.ctl"
    rm -f "${DEV_SOCK_DIR:-$DEV_DIR}/qmp.sock"
    local send
    if [[ "${FGPU_CTL:-none}" = qmp ]]; then
        send="python3 -I $ROOT/models/gpu/harness/fgpu_qmp_ctl.py ${DEV_SOCK_DIR:-$DEV_DIR}/qmp.sock $FGPU_DEVID"
    else
        send=""
    fi
    CTL="$DEV_DIR/gpu.ctl" LOG="$SERIAL_LOG" SEND="$send" T="$(( ${TIMEOUT:-300} + 120 ))" setsid bash -c '
        timeout "$T" tail -n +1 -F "$LOG" 2>/dev/null | while IFS= read -r l; do
            l=${l%$'"'"'\r'"'"'}
            case "$l" in
                "@@ctl "*)
                    c=${l#@@ctl }
                    if [[ -n "$SEND" ]]; then r=$($SEND "$c" 2>&1); else echo "$c" >>"$CTL"; r="$c -> (file)"; fi
                    echo "$(date +%T.%N) $r" >>"$CTL.log" ;;
                *"[probe] done"*) pkill -P $$ timeout 2>/dev/null; exit 0 ;;
            esac
        done' </dev/null >/dev/null 2>&1 &
}

# The model's lines from the shared QEMU stderr.
fgpu_backend_log() { grep -a '\[vfio-fakegpu\]\|fsc-intel-gpu' "$QEMU_STDERR" >"$DEV_DIR/backend.log"; }

# Strict i915 verdict (same as the gpu hook).
# FGPU_VERDICT_ARGV (array): extra linux_verdict.py options.
fgpu_verdict() {
    fgpu_backend_log
    python3 "$ROOT/models/gpu/harness/linux_verdict.py" --qemu-log "$SERIAL_LOG" \
        --backend-log "$DEV_DIR/backend.log" --warn-filter "${DEV_KSITE:-i915|drm|gpu/drm}" --json "$DEV_DIR/verdict.json" "${FGPU_VERDICT_ARGV[@]}"
}

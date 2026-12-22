# shellcheck shell=bash
# kms: modeset matrix + runtime hotplug on the emulated Intel GPU.
#   DEV_ARG = SCENARIO[,key=val...]
#     SCENARIO  matrix   every mode of the external connector, from scratch
#               hotplug  unplug / plug / replug with another monitor /
#                        IRQ_HPD / link loss, re-probe + modeset after each
#               set:WxH[@R][+WxH...]  only these modes on the external connector
#               mst      sink=mst:A+B[+...]: every monitor behind the dock lit,
#                        then dock port 2 unplugged / replugged with SWAP's mode
#                        (CONNECTION_STATUS_NOTIFY, no upstream MST teardown)
#     keys      platform=adl-s|adl-p  sink=dp:1920x1080|hdmi:3840x2160|...
#               port=ddi-b|tc1..4  tcmode=dp-alt|legacy|tbt  knobs=k=v;k=v
#               edp=PRESET  seed=STEM  swap=KIND:MODE (hotplug: the monitor
#               plugged in on replug; default a 1280x720 one of the same kind)
#               debug=1 (drm.debug=0x104)  ctl=file|qmp (how commands reach the model)
#   e.g. harness/multi/multi.sh --mode linux kms:matrix,sink=hdmi:3840x2160
# Host side: the guest prints "@@ctl CMD" lines; a watcher relays them into
# the model's --ctl-file (the person at the machine).  Verdict: strict i915
# dmesg/HWLINT verdict + every "[km] RESULT" PASS + every hotplug step seen.
# shellcheck disable=SC1091
source "$DEV_HOOK_DIR/../_fgpu.sh"
DEV_KSITE='i915|drm|gpu/drm'

IFS=',' read -r -a _kv <<<"$DEV_ARG"
KMS_SCENARIO=${_kv[0]:-matrix}
for _x in "${_kv[@]:1}"; do
    case $_x in
        platform=*) FGPU_PLATFORM=${_x#*=} ;;
        sink=*) FGPU_SINK=${_x#*=} ;;
        port=*) FGPU_PORT=${_x#*=} ;;
        tcmode=*) FGPU_TC_MODE=${_x#*=} ;;
        knobs=*) FGPU_KNOBS=${_x#*=}; FGPU_KNOBS=${FGPU_KNOBS//;/,} ;;
        edp=*) FGPU_EDP=${_x#*=} ;;
        seed=*) FGPU_SEED=${_x#*=} ;;
        ctl=*) FGPU_CTL=${_x#*=} ;;
        swap=*) KMS_SWAP=${_x#*=} ;;
        debug=*) KMS_DEBUG=${_x#*=} ;;
    esac
done
FGPU_SINK=${FGPU_SINK:-dp:1920x1080}
FGPU_CTL=${FGPU_CTL:-file}     # the hotplug scenario needs a control channel
KMS_SWAP=${KMS_SWAP:-${FGPU_SINK%%:*}:1280x720}

dev_check_available() { fgpu_available; }

dev_prepare() {
    [[ $MODE = linux ]] || { echo "kms: Linux only"; return 77; }
    gcc -O2 -Wall -static -o "$DEV_DIR/kms_matrix" "$DEV_HOOK_DIR/kms_matrix.c" || return 1
    gcc -O2 -Wall -static -o "$DEV_DIR/drm_kms_probe" "$ROOT/scripts/drm_kms_probe.c" || return 1
    printf '%s\n%s\n%s\n' "$KMS_SCENARIO" "$KMS_SWAP" "$FGPU_SINK" >"$DEV_DIR/scenario"
    SERIAL_LOG="${SERIAL_LOG%.log}.raw" fgpu_ctl_watch
}

dev_files() {
    echo "$DEV_DIR/kms_matrix bin/kms_matrix"
    echo "$DEV_DIR/drm_kms_probe bin/drm_kms_probe"
    echo "$DEV_DIR/scenario etc/kms_scenario"
}
dev_kmods() { echo i915; }
dev_kmod_args() { echo "i915 enable_guc=0 reset=0 dmc_firmware_path=/dev/null enable_dc=0 disable_power_well=0 enable_fbc=0 enable_psr=0 enable_sagv=0"; }
# drm.debug=0x104 (KMS+DP debug) only on request: the strict verdict counts
# debug-level AUX timeouts, which an HDMI sink on a DP++ port gives on real
# hardware too.
dev_kernel_append() { [[ "${KMS_DEBUG:-0}" = 1 ]] && echo "drm.debug=0x104"; return 0; }
dev_qemu_args() { fgpu_qemu_args; }

# G1 observed a root MST disable/enable and payload clear after a downstream
# replug, even though every individual modeset passed and connectors came back.
# Check the source's actual teardown commands throughout the downstream cycle.
mst_check_hotplug() {
    awk '
        /ctl #[0-9]+ mst-unplug 2 -> ok / && phase == 0 { phase = 1 }
        /ctl #[0-9]+ mst-plug 2( [^ ]+)? -> ok / && phase == 1 { phase = 2 }
        /ctl #[0-9]+ # mst hotplug complete -> ok mark/ && phase == 2 { phase = 3 }
        phase > 0 && phase < 3 &&
            (/mst: MSTM_CTRL <- 0x[0-9a-f][02468ace] / ||
             /mst: CLEAR_PAYLOAD_ID_TABLE seq .* -> ack/) {
            print "MST hotplug tore down the upstream topology: " $0
            bad = 1
        }
        END {
            if (phase != 3) print "MST hotplug did not complete all three control acknowledgements"
            exit (bad || phase != 3)
        }
    ' "$1"
}

dev_linux_check() {
    local bad=0 n
    fgpu_verdict >"$DEV_DIR/verdict.txt" 2>&1 || bad=1
    tail -n 3 "$DEV_DIR/verdict.txt"
    grep -a '^\[km\]' "$DEV_GUEST_LOG" >"$DEV_DIR/results.txt" 2>/dev/null
    n=$(grep -c 'RESULT' "$DEV_DIR/results.txt")
    if (( n == 0 )); then echo "no modeset results"; bad=1; fi
    if grep -q 'RESULT.* FAIL' "$DEV_DIR/results.txt"; then
        grep 'RESULT.* FAIL' "$DEV_DIR/results.txt" | head -5; bad=1
    fi
    if grep -q 'TIMEOUT\|STEP-FAIL' "$DEV_DIR/results.txt"; then
        grep 'TIMEOUT\|STEP-FAIL' "$DEV_DIR/results.txt" | head -5; bad=1
    fi
    grep -a 'ctl #' "$DEV_DIR/backend.log" | sed 's/.*\(ctl #\)/  \1/' >"$DEV_DIR/ctl-acks.txt"
    if grep -q -- '-> error' "$DEV_DIR/ctl-acks.txt"; then grep -- '-> error' "$DEV_DIR/ctl-acks.txt" | head -3; bad=1; fi
    if [[ $KMS_SCENARIO = mst ]]; then mst_check_hotplug "$DEV_DIR/backend.log" || bad=1; fi
    echo "kms $KMS_SCENARIO ${FGPU_PLATFORM:-adl-s} $FGPU_SINK: $(grep -c 'RESULT.* PASS' "$DEV_DIR/results.txt")/$n modesets PASS, $(wc -l <"$DEV_DIR/ctl-acks.txt") ctl cmds$( (( bad )) && echo ' FAIL')"
    return $bad
}

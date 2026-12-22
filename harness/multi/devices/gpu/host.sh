# shellcheck shell=bash
# gpu: the emulated Intel GPU (fsc-intel-gpu + models/gpu/Native model .so) at
# 00:02.0 like a real iGPU.  DEV_ARG = a seed (stem of
# models/gpu/harness/reference/seed_<stem>.json, or a path); empty = unseeded
# (Linux) / gop_1024x768 (OS: the OS takes over a firmware handoff).
# The seed's sink config and stolen size are applied; stolen memory goes at
# the top of RAM below 4G (LOW_RAM_MB).
# DEV_ARG dg2[:<seed>] = discrete DG2: a pcie-root-port at 02.0 with the GPU at
# 01:00.0 behind it, model --platform dg2 (LMEM_GB=N -> --lmem-gb N).
DEV_SLOT=02.0
GPU_PLAT=""
case "$DEV_ARG" in dg2|dg2:*) GPU_PLAT=dg2; DEV_ARG=${DEV_ARG#dg2}; DEV_ARG=${DEV_ARG#:} ;; esac
DEV_KSITE='i915|drm|gpu/drm'
GPU_MODEL_SO="${GPU_MODEL_SO:-$ROOT/models/gpu/Native/bin/Release/net10.0/linux-x64/publish/libfakegpu_model.so}"

gpu_seed() {
    local a=$DEV_ARG
    [[ -z "$a" && $MODE = os ]] && a=gop_1024x768
    [[ -z "$a" ]] && return 0
    if [[ -r "$a" ]]; then echo "$a"; else echo "$ROOT/models/gpu/harness/reference/seed_$a.json"; fi
}

dev_check_available() {
    [[ -r "$GPU_MODEL_SO" ]] || { echo "no GPU model .so ($GPU_MODEL_SO)"; return 1; }
    local s; s=$(gpu_seed)
    [[ -z "$s" || -r "$s" ]] || { echo "no seed $s"; return 1; }
}

dev_prepare() {
    [[ $MODE = linux ]] || return 0
    gcc -O2 -Wall -static -o "$DEV_DIR/drm_kms_probe" "$ROOT/scripts/drm_kms_probe.c"
}

dev_files() { [[ $MODE = linux ]] && echo "$DEV_DIR/drm_kms_probe bin/drm_kms_probe"; return 0; }
dev_kmods() { echo i915; }
# The canonical probe's i915 options (models/gpu/harness/run_linux_probe.sh).
# i915 module options.  Default: none -- i915 runs fully at its defaults
# (GuC submission + SLPC, DMC, DC states, PSR, FBC, SAGV, reset policy as on
# real hardware).  I915_ARGS_MODE=legacy restores the old workaround set
# (no GuC/DMC/DC/PSR/FBC/SAGV, reset=0); I915_ARGS overrides both.
I915_ARGS_DEFAULT=''
I915_ARGS_LEGACY='enable_guc=0 reset=0 dmc_firmware_path=/dev/null enable_dc=0 disable_power_well=0 enable_fbc=0 enable_psr=0 enable_sagv=0'
if [[ -z "${I915_ARGS+x}" ]]; then
    if [[ "${I915_ARGS_MODE:-default}" = legacy ]]; then I915_ARGS="$I915_ARGS_LEGACY"; else I915_ARGS="$I915_ARGS_DEFAULT"; fi
fi
dev_kmod_args() { echo "i915 $I915_ARGS"; }

gpu_model_args() {
    local a=(--width 320 --height 200 --size 0x1000000 --bar2-size 0x10000000
             --vendor 0x8086 --device 0x4680 --timeout 900
             --i915-ack-forcewake --i915-virtual-edp --i915-scanout-sniff
             --pci-msi-cap --irq-msi-count 1 --hw-lint)
    [[ $GPU_PLAT = dg2 ]] && a+=(--platform dg2) && [[ -n "${LMEM_GB:-}" ]] && a+=(--lmem-gb "$LMEM_GB")
    [[ $MODE = linux ]] && a+=(--bar1-size 0 --bar3-size 0 --bar4-size 0 --bar5-size 0 --probe-no-fb)
    [[ $MODE = os ]] && a+=(--proof "$DEV_DIR/proof.txt" --dump-state "$DEV_DIR/state.json"
                            --dma-snapshot-dir "$DEV_DIR/dma")
    local s; s=$(gpu_seed)
    if [[ -n "$s" ]]; then
        a+=(--seed-state "$s")
        # shellcheck disable=SC2207
        a+=($(python3 -I -c '
import json, sys
d = json.load(open(sys.argv[1])); s = d.get("sinks") or {}; st = d.get("stolen") or {}
o = []
if s.get("edid_mode"): o += ["--edid-mode", s["edid_mode"]]
if s.get("ext_sink"): o += ["--ext-sink", s["ext_sink"]]
if st.get("mb"): o += ["--stolen-mb", str(st["mb"]), "--stolen-base", hex((int(sys.argv[2]) - int(st["mb"])) << 20)]
print(" ".join(o))' "$s" "$LOW_RAM_MB"))
    fi
    echo "${a[*]}"
}

dev_qemu_args() {
    if [[ $GPU_PLAT = dg2 ]]; then
        echo -device
        echo "pcie-root-port,id=rp_gpu,bus=pcie.0,chassis=31,slot=31,addr=$DEV_ADDR"
        echo -device
        python3 -I -c 'import json, sys; print(json.dumps({"driver": "fsc-intel-gpu", "model": sys.argv[1],
            "args": sys.argv[2], "romfile": "", "bus": "rp_gpu", "addr": "00.0", "express": "on"}))' \
            "$GPU_MODEL_SO" "$(gpu_model_args)"
        return
    fi
    echo -device
    python3 -I -c 'import json, sys; print(json.dumps({"driver": "fsc-intel-gpu", "model": sys.argv[1],
        "args": sys.argv[2], "romfile": "", "addr": sys.argv[3]}))' "$GPU_MODEL_SO" "$(gpu_model_args)" "$DEV_ADDR"
}

# Linux: the strict i915 verdict, with only i915/drm splats counted here
# (others are judged by the boot-wide kernel check); model lines only.
dev_linux_check() {
    grep -a '\[vfio-fakegpu\]\|fsc-intel-gpu' "$QEMU_STDERR" >"$DEV_DIR/backend.log"
    python3 "$ROOT/models/gpu/harness/linux_verdict.py" --qemu-log "$SERIAL_LOG" \
        --backend-log "$DEV_DIR/backend.log" --warn-filter "$DEV_KSITE" --json "$DEV_DIR/verdict.json"
}

# OS early stop: the takeover and demo run in the GPU proc after "[fsc] Ready."
dev_os_done() { echo '\[GPU-P\] console is surface'; }

# OS: takeover + demo scene presented, no HWLINT, model PASS.
dev_os_check() {
    grep -a '\[vfio-fakegpu\]\|fsc-intel-gpu' "$QEMU_STDERR" >"$DEV_DIR/backend.log"
    local bad=0 p
    for p in '\[GPU-INTEL\] takeover OK' '\[GFX\] demo scene presented' '\[GFX\] frame 5 present=' '\[GFX\] kernel log mirrored' '\[GPU-P\] console is surface'; do
        grep -aq "$p" "$SERIAL_LOG" || { echo "OS log: missing /$p/"; bad=1; }
    done
    if ! grep -aEq '\[vfio-fakegpu\] PASS .*saw_pixels=True' "$DEV_DIR/backend.log" ||
       ! grep -aFq 'model stopped (qemu exit), passed=1' "$DEV_DIR/backend.log"; then
        echo 'backend did not confirm scanout and clean device completion'; bad=1
    fi
    if grep -aq HWLINT "$DEV_DIR/backend.log"; then
        echo "HWLINT: $(grep -ac HWLINT "$DEV_DIR/backend.log") finding(s), e.g. $(grep -a -m1 HWLINT "$DEV_DIR/backend.log" | cut -c1-120)"; bad=1
    fi
    (( bad )) && { echo "gpu OS check FAIL"; return 1; }
    echo "takeover + demo scene OK, no HWLINT"
}

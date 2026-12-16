# shellcheck shell=bash
# gpupm: display power management of the emulated Intel GPU under i915 with
# its default module options (DMC firmware, DC5/DC6/DC9, PSR/PSR2 on the eDP
# panel, FBC, runtime PM with PCI D3hot).  The guest exercises idle, fbcon
# frontbuffer writes, two blank/runtime-suspend/resume cycles and a modeset
# (guest.sh); check.py judges the debugfs/sysfs readouts, plus the strict
# i915 verdict.
#   DEV_ARG = [platform=adl-s|adl-p][,seed=STEM][,psr=psr1|psr2|none|auto][,extra=FLAGS;FLAGS]
#   e.g. harness/multi/multi.sh --mode linux gpupm:platform=adl-p,seed=laptop_edp_1920x1080,psr=psr2
# shellcheck disable=SC1091
source "$DEV_HOOK_DIR/../_fgpu.sh"
DEV_KSITE='i915|drm|gpu/drm'
GPUPM_PSR=auto
IFS=',' read -r -a _kv <<<"$DEV_ARG"
for _x in "${_kv[@]}"; do
    case $_x in
        platform=*) FGPU_PLATFORM=${_x#*=} ;;
        seed=*) FGPU_SEED=${_x#*=} ;;
        psr=*) GPUPM_PSR=${_x#*=} ;;
        extra=*) FGPU_EXTRA=${_x#*=}; FGPU_EXTRA=${FGPU_EXTRA//;/ } ;;
    esac
done
# i915 module options.  Default: none -- i915 runs fully at its defaults
# (GuC submission + SLPC, DMC, DC states, PSR, FBC, SAGV, reset policy as on
# real hardware).  I915_ARGS_MODE=legacy restores the old workaround set
# (no GuC/DMC/DC/PSR/FBC/SAGV, reset=0); I915_ARGS overrides both.
I915_ARGS_DEFAULT=''
I915_ARGS_LEGACY='enable_guc=0 reset=0 dmc_firmware_path=/dev/null enable_dc=0 disable_power_well=0 enable_fbc=0 enable_psr=0 enable_sagv=0'
if [[ -z "${I915_ARGS+x}" ]]; then
    if [[ "${I915_ARGS_MODE:-default}" = legacy ]]; then I915_ARGS="$I915_ARGS_LEGACY"; else I915_ARGS="$I915_ARGS_DEFAULT"; fi
fi

dev_check_available() { fgpu_available; }
dev_prepare() {
    [[ $MODE = linux ]] || { echo "gpupm: Linux only"; return 77; }
    gcc -O2 -Wall -static -o "$DEV_DIR/drm_kms_probe" "$ROOT/scripts/drm_kms_probe.c"
}
dev_files() { echo "$DEV_DIR/drm_kms_probe bin/drm_kms_probe"; }
dev_kmods() { echo i915; }
dev_kmod_args() { echo "i915 $I915_ARGS"; }
dev_qemu_args() { fgpu_qemu_args; }
dev_linux_check() {
    local bad=0
    fgpu_verdict >"$DEV_DIR/verdict.txt" 2>&1 || { grep -m1 VERDICT "$DEV_DIR/verdict.txt"; bad=1; }
    python3 -I "$DEV_HOOK_DIR/check.py" "$DEV_GUEST_LOG" "$GPUPM_PSR" "${QEMU_STDERR:-$DEV_DIR/../qemu-stderr.log}" >"$DEV_DIR/check.txt" 2>&1 || bad=1
    grep '^FAIL' "$DEV_DIR/check.txt" | head -5
    tail -n 1 "$DEV_DIR/check.txt"
    return $bad
}

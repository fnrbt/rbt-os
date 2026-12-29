# shellcheck shell=bash
# gem (track G3): the emulated Intel GPU at 00:02.0 driven through the i915
# GEM uAPI by a static test (gemtest.c): every engine executes batches
# (store, nop, MI_MATH, contexts, fences, semaphores, blits vs a CPU
# reference) and a GPU hang is detected and reset by i915 (so i915 loads
# with its default reset policy, unlike the display-only "gpu" device).
# Replaces "gpu" (same slot); KMS is held as in "gpu" so the strict verdict
# still samples a scanout.
# DEV_ARG: comma list of options and subtests, e.g. "adlp,store,blit":
#   adlp      ADL-P (8086:46A6, 128 MiB stolen) instead of ADL-S
#   kbl       Kaby Lake-U GT2: engine discovery, checked MI stores, then a real
#             i915 rcs0 hang reset (gemtest hang-strict); use alone
#   guc=N     i915 enable_guc=N (default: 0 on ADL-S; i915's own default on ADL-P)
#   other words select gemtest subtests (default: all).
# shellcheck source=/dev/null
source "$ROOT/harness/multi/devices/gpu/host.sh"

gpu_seed() { :; }
gem_opt() { [[ ",$DEV_ARG," == *",$1,"* ]]; }
gem_guc() {
    local w
    for w in ${DEV_ARG//,/ }; do
        if [[ $w == guc=* ]]; then echo "${w#guc=}"; return; fi
    done
    gem_opt adlp || echo 0
}
eval "gpu_model_args_base() $(declare -f gpu_model_args | tail -n +2)"
gpu_model_args() {
    local a; a=$(gpu_model_args_base)
    if gem_opt kbl; then
        a="${a/--device 0x4680/--device 0x5916} --platform kbl --stolen-mb 128 --stolen-base $(printf '0x%x' $(( (LOW_RAM_MB - 128) << 20 )))"
    fi
    if gem_opt adlp; then
        a="$a --platform adl-p --stolen-mb 128 --stolen-base $(printf '0x%x' $(( (LOW_RAM_MB - 128) << 20 )))"
    fi
    echo "$a"
}

dev_prepare() {
    [[ $MODE = linux ]] || return 77
    if gem_opt kbl && [[ $DEV_ARG != kbl ]]; then
        echo "use gem:kbl alone; other workloads include Gen12 commands"
        return 1
    fi
    gcc -O2 -Wall -static -o "$DEV_DIR/drm_kms_probe" "$ROOT/scripts/drm_kms_probe.c" || return 1
    gcc -O2 -Wall -Wextra -static -o "$DEV_DIR/gemtest" "$DEV_HOOK_DIR/gemtest.c"
}
dev_files() {
    echo "$DEV_DIR/drm_kms_probe bin/drm_kms_probe"
    echo "$DEV_DIR/gemtest bin/gemtest"
}
# i915 with reset enabled (its default).
dev_kmod_args() {
    local g; g=$(gem_guc)
    echo "i915 ${g:+enable_guc=$g }dmc_firmware_path=/dev/null enable_dc=0 disable_power_well=0 enable_fbc=0 enable_psr=0 enable_sagv=0"
}

dev_linux_check() {
    grep -a '\[vfio-fakegpu\]\|fsc-intel-gpu' "$QEMU_STDERR" >"$DEV_DIR/backend.log"
    grep -a 'GEMTEST' "$DEV_GUEST_LOG" >"$DEV_DIR/gemtest.txt"
    local pass fail
    pass=$(grep -c ' PASS ' "$DEV_DIR/gemtest.txt"); fail=$(grep -c ' FAIL ' "$DEV_DIR/gemtest.txt")
    grep ' FAIL ' "$DEV_DIR/gemtest.txt" | head -20
    # gemtest hang-reset@rcs0 injects a GPU hang on purpose (outside any IGT test: "-").
    # KBL: allowed only inside t_hang's own kmsg window.
    local allow=-
    if gem_opt kbl; then
        allow="$DEV_DIR/allow_hang.txt"
        echo 'gemtest@hang' >"$allow"
    fi
    python3 "$ROOT/models/gpu/harness/linux_verdict.py" --qemu-log "$SERIAL_LOG" \
        --backend-log "$DEV_DIR/backend.log" --warn-filter "$DEV_KSITE" --allow-hang "$allow" --json "$DEV_DIR/verdict.json" >"$DEV_DIR/verdict.txt" 2>&1
    local vrc=$?
    tail -3 "$DEV_DIR/verdict.txt"
    grep -q 'GEMTEST-END' "$DEV_DIR/gemtest.txt" || { echo "gemtest did not finish (pass=$pass fail=$fail)"; return 1; }
    (( fail == 0 && vrc == 0 )) || { echo "gem FAIL: $pass pass, $fail fail, verdict rc=$vrc"; return 1; }
    if gem_opt kbl; then
        local engine
        for engine in rcs0 bcs0 vcs0 vecs0; do
            grep -q "GEMTEST exec-store@$engine PASS " "$DEV_DIR/gemtest.txt" ||
                { echo "missing KBL MI store: $engine"; return 1; }
        done
        local t
        for t in hang-reset hang-fence-error hang-innocent-stats after-reset hang-context-destroy; do
            grep -q "GEMTEST $t@rcs0 PASS " "$DEV_DIR/gemtest.txt" ||
                { echo "missing KBL reset check: $t@rcs0"; return 1; }
        done
        grep -aq 'i915 gt rcs0 reset' "$DEV_DIR/backend.log" ||
            { echo "model log: no rcs0 reset"; return 1; }
        grep -q '^linux_verdict (strict): .* flip=delivered$' "$DEV_DIR/verdict.txt" ||
            { echo "KBL KMS flip was not delivered"; return 1; }
    fi
    echo "gem PASS: $pass subtests, strict verdict PASS"
}

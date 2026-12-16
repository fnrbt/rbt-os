# shellcheck shell=bash
# gt (track J3): our OS drives the emulated Intel GT at 00:02.0 (os/gt_*.fs):
# GT bring-up (forcewake, GDRST, PAT, MOCS, RC6), execlists on rcs0/bcs0,
# per-client PPGTTs, blitter fills/copies, PPGTT batches, compute dispatch of
# GKP kernel packages, isolation (foreign VA -> page fault -> job fails) and
# hang recovery (engine reset, error fences), all checked in-OS against a CPU
# reference (fw_cfg opt/fsc/gttest -> "[GT-T] ..." lines), with HWLINT 0 and
# the model's own GT log as a second witness.
# DEV_ARG: comma list: adlp (ADL-P 8086:46A6 + 128 MiB stolen instead of ADL-S).
# Linux mode is SKIP: the i915 side of the GT is the "gem" hook (track G3).
# shellcheck source=/dev/null
source "$ROOT/harness/multi/devices/gpu/host.sh"

gt_opt() { [[ ",$DEV_ARG," == *",$1,"* ]]; }
gpu_seed() {
    local a=gop_1024x768
    gt_opt adlp && a=laptop_edp_1920x1080
    local f="$ROOT/fakegpu/harness/reference/seed_$a.json"
    [[ -r $f ]] || f="$ROOT/fakegpu/harness/reference/seed_gop_1024x768.json"
    echo "$f"
}
eval "gpu_model_args_base() $(declare -f gpu_model_args | tail -n +2)"
gpu_model_args() {
    local a; a=$(gpu_model_args_base)
    if gt_opt adlp && [[ $a != *"--platform"* ]]; then a="$a --platform adl-p"; fi
    echo "$a"
}
dev_check_available() {
    [[ $MODE = os ]] || { echo "linux side is the gem hook"; return 1; }
    [[ -r "$GPU_MODEL_SO" ]] || { echo "no GPU model .so ($GPU_MODEL_SO)"; return 1; }
}
# GuC/HuC firmware (pinned linux-firmware, tools/fw/fetch.sh) on a FAT32
# disk image as /firmware/i915/<name>, where the OS firmware service (fwsvc)
# finds it (the boot ESP is FAT16 vvfat; fwsvc reads FAT32 on AHCI/NVMe).
gt_fw_names() { if gt_opt adlp; then echo i915/adlp_guc_70.bin i915/tgl_huc.bin; fi; }
gt_fw_disk() {
    local d n img="$DEV_DIR/fwdisk.img"
    d=$(bash "$ROOT/tools/fw/fetch.sh" $(gt_fw_names)) || { echo "gt: firmware fetch failed" >&2; return 1; }
    # a real FAT32 image (mkfs.fat + mtools): vvfat's FAT32 mode asserts in QEMU
    rm -f "$img"; truncate -s 40M "$img"
    mkfs.fat -F 32 -s 1 -n GTFW "$img" >/dev/null || { echo "gt: mkfs.fat failed" >&2; return 1; }
    MTOOLS_SKIP_CHECK=1 mmd -i "$img" ::/firmware ::/firmware/i915
    for n in $(gt_fw_names); do MTOOLS_SKIP_CHECK=1 mcopy -i "$img" "$d/$n" "::/firmware/$n"; done
    if [[ ${MACHINE:-q35} = q35 ]]; then
        printf '%s\n' -drive "if=none,id=gtfw,format=raw,file=$img" -device ide-hd,drive=gtfw,bus=ide.4
    else
        printf '%s\n' -device ahci,id=gtfwahci -drive "if=none,id=gtfw,format=raw,file=$img" -device ide-hd,bus=gtfwahci.0,drive=gtfw
    fi
}
dev_os_qemu_args() {
    dev_qemu_args
    printf '%s\n' -fw_cfg name=opt/fsc/gttest,string=1
    [[ -z "$(gt_fw_names)" ]] || gt_fw_disk
}
dev_os_done() { echo '\[GT-T\] done pass=|GT\] init FAILED'; }
dev_os_env() { echo OS_TIMEOUT=300; echo POST_READY_MAX=240; }
dev_linux_check() { echo "linux side: see the gem hook"; return 77; }

dev_os_check() {
    grep -a '\[vfio-fakegpu\]\|fsc-intel-gpu' "$QEMU_STDERR" >"$DEV_DIR/backend.log"
    grep -a '\[GT' "$SERIAL_LOG" | tr -d '\r' >"$DEV_DIR/gt.txt"
    local bad=0 pass fail
    grep -q '\[GT\] init: ' "$DEV_DIR/gt.txt" || { echo "no GT init line"; bad=1; }
    # the self-test's own tally (other procs' output may share a line with a result)
    pass=$(sed -n 's/.*\[GT-T\] done pass=\([0-9]*\) fail=\([0-9]*\).*/\1/p' "$DEV_DIR/gt.txt" | tail -1)
    fail=$(sed -n 's/.*\[GT-T\] done pass=\([0-9]*\) fail=\([0-9]*\).*/\2/p' "$DEV_DIR/gt.txt" | tail -1)
    pass=${pass:-0}; fail=${fail:-1}
    grep -a '\[GT-T\] .* FAIL' "$DEV_DIR/gt.txt" | head -10
    grep -q '\[GT-T\] done pass=' "$DEV_DIR/gt.txt" || { echo "GT self-test did not finish"; bad=1; }
    (( fail == 0 )) || bad=1
    (( pass >= ${GT_MIN_PASS:-31} )) || { echo "only $pass checks passed (want >= ${GT_MIN_PASS:-31})"; bad=1; }
    # the model saw the work: ELSP loads on both engines, blits/walkers, the reset and the fault
    local m
    local marks=('i915 gt bcs0 ELSP load' 'i915 gt rcs0 ELSP load' 'i915 gt page fault' 'i915 gt bcs0 reset')
    # ADL-P: GuC submission (the GuC loads the contexts and resets engines)
    gt_opt adlp && marks=('i915 guc firmware running: submission=True' 'i915 gt page fault' 'bcs0: engine reset')
    if gt_opt adlp; then grep -q '\[GT-GUC\] GuC running' "$DEV_DIR/gt.txt" || { echo "GuC submission not in use"; bad=1; }; fi
    for m in "${marks[@]}"; do
        grep -aq "$m" "$DEV_DIR/backend.log" || { echo "model log: missing /$m/"; bad=1; }
    done
    # GT interrupt: armed when the display MSI stub carries our handler; then
    # completions must have arrived by interrupt, not only by polling.
    if grep -aq '\[GT-P\] started irq=1' "$DEV_DIR/gt.txt"; then
        local irqs; irqs=$(sed -n 's/.*\[GT\] stats:.* irqs=\([0-9]*\).*/\1/p' "$DEV_DIR/gt.txt" | tail -1)
        (( ${irqs:-0} > 0 )) || { echo "GT interrupt armed but no GT interrupt arrived"; bad=1; }
    fi
    if grep -aq HWLINT "$DEV_DIR/backend.log"; then
        echo "HWLINT: $(grep -ac HWLINT "$DEV_DIR/backend.log") finding(s), e.g. $(grep -a -m1 HWLINT "$DEV_DIR/backend.log" | cut -c1-160)"; bad=1
    fi
    (( bad )) && { echo "gt OS FAIL: $pass pass, $fail fail"; return 1; }
    echo "gt OS PASS: $pass checks, model saw ELSP/fault/reset, HWLINT 0"
}

# shellcheck shell=bash
# gt (track J3): our OS drives the emulated Intel GT at 00:02.0 (drivers/graphics/intel/gt_*.fs):
# GT bring-up (forcewake, GDRST, PAT, MOCS, RC6), execlists on rcs0/bcs0 and ADL-S vcs0,
# per-client PPGTTs, blitter fills/copies, PPGTT batches, compute dispatch of
# GKP kernel packages, isolation (foreign VA -> page fault -> job fails) and
# hang recovery (engine reset, error fences), all checked in-OS against a CPU
# reference (fw_cfg opt/fsc/gttest -> "[GT-T] ..." lines), with HWLINT 0 and
# the model's own GT log as a second witness.
# DEV_ARG: comma list: adlp (ADL-P 8086:46A6 + 128 MiB stolen instead of ADL-S),
# platform=kbl (Kaby Lake-U 8086:5916, ELSP, RCS + BCS, no VCS/LMEM),
# display (scoped fill/copy/scanout, denial and recovery), compose (nested
# software client -> physical RCS/BCS compositor), xtiled or ytiled (scanout seed).
# FAKEGPU_GUC_TRACE=1 additionally checks the GuC's BCS run/deregister trace.
# Linux mode is SKIP: the i915 side of the GT is the "gem" hook (track G3).
# shellcheck source=/dev/null
source "$ROOT/harness/multi/devices/gpu/host.sh"

gt_opt() { [[ ",$DEV_ARG," == *",$1,"* ]]; }
gt_seed_source() {
    local a=gop_1024x768
    gt_opt adlp && a=laptop_edp_1920x1080
    gt_opt xtiled && a=gop_1024x768_xtiled
    gt_opt ytiled && a=gop_1024x768_ytiled
    local f="$ROOT/models/gpu/harness/reference/seed_$a.json"
    [[ -r $f ]] || f="$ROOT/models/gpu/harness/reference/seed_gop_1024x768.json"
    echo "$f"
}
gpu_seed() {
    local f; f=$(gt_seed_source)
    if gt_opt platform=kbl; then f="$DEV_DIR/$(basename "$f" .json)_kbl.json"; fi
    echo "$f"
}
# The seeds are ADL-S captures, with PW1..PW5 in the low bits of PWR_WELL_CTL.
# On KBL, PW1/PW2 are fields 14/15: state bits 28/30 are visible in all four
# copies, and firmware holds request bits 29/31 in the BIOS copy.
dev_prepare() {
    gt_opt platform=kbl || return 0
    python3 -I - "$(gt_seed_source)" "$(gpu_seed)" <<'PY'
import json, sys
with open(sys.argv[1]) as f:
    seed = json.load(f)
regs = seed["registers"]
for reg in (0x45400, 0x45404, 0x45408, 0x4540C):
    key = f"0x{reg:06x}"
    wells = 0xF0000000 if reg == 0x45400 else 0x50000000
    regs[key] = f"0x{int(regs.get(key, '0'), 16) & 0x0FFFFFFF | wells:08x}"
with open(sys.argv[2], "w") as f:
    json.dump(seed, f, indent=1)
    f.write("\n")
PY
}
eval "gpu_model_args_base()$(declare -f gpu_model_args | tail -n +2)"
gpu_model_args() {
    local a; a=$(gpu_model_args_base)
    if gt_opt adlp && [[ $a != *"--platform"* ]]; then a="$a --platform adl-p"; fi
    if gt_opt platform=kbl; then a="${a/--device 0x4680/--device 0x5916} --platform kbl"; fi
    echo "$a"
}
dev_check_available() {
    [[ $MODE = os ]] || { echo "linux side is the gem hook"; return 1; }
    if gt_opt platform=kbl && { gt_opt adlp || gt_opt ytiled || gt_opt nofw; }; then
        echo "KBL requires ELSP and linear or X-tiled firmware scanout"; return 1
    fi
    if [[ $DEV_ARG == *platform=* ]] && ! gt_opt platform=kbl; then
        echo "unsupported gt platform: $DEV_ARG"; return 1
    fi
    [[ -r "$GPU_MODEL_SO" ]] || { echo "no GPU model .so ($GPU_MODEL_SO)"; return 1; }
}
gt_fw_names() { if gt_opt adlp && ! gt_opt nofw; then echo i915/adlp_guc_70.bin i915/tgl_huc.bin; fi; }
gt_fw_disk() {
    local d n img="$DEV_DIR/fwdisk.img"
    d=$(bash "$ROOT/tools/fw/fetch.sh" $(gt_fw_names)) || return 1
    truncate -s 40M "$img"
    mkfs.fat -F 32 -s 1 -n GTFW "$img" >/dev/null || return 1
    MTOOLS_SKIP_CHECK=1 mmd -i "$img" ::/firmware ::/firmware/i915 || return 1
    for n in $(gt_fw_names); do MTOOLS_SKIP_CHECK=1 mcopy -i "$img" "$d/$n" "::/firmware/$n" || return 1; done
    if [[ ${MACHINE:-q35} = q35 ]]; then
        printf '%s\n' -drive "if=none,id=gtfw,format=raw,file=$img" -device ide-hd,drive=gtfw,bus=ide.4
    else
        printf '%s\n' -device ahci,id=gtfwahci -drive "if=none,id=gtfw,format=raw,file=$img" -device ide-hd,bus=gtfwahci.0,drive=gtfw
    fi
}
dev_os_qemu_args() {
    dev_qemu_args
    # TCG's default qemu64 lacks instructions used by the desktop EFI.
    # Explicit EXTRA_QEMU_ARGS (e.g. -cpu host for KVM) take precedence.
    if [[ " ${EXTRA_QEMU_ARGS:-} " != *" -cpu "* ]]; then
        printf '%s\n' -cpu max
    fi
    if gt_opt compose; then
        printf '%s\n' -fw_cfg name=opt/fsc/render-probe,string=software -fw_cfg name=opt/fsc/gtcompose,string=1
        if gt_opt platform=kbl; then
            printf '%s\n' -fw_cfg name=opt/fsc/gt-slow-model,string=1
        fi
    elif gt_opt display; then
        printf '%s\n' -fw_cfg name=opt/fsc/compblit-test,string=1
    else
        printf '%s\n' -fw_cfg name=opt/fsc/gttest,string=1
    fi
    [[ -z "$(gt_fw_names)" ]] || gt_fw_disk
}
dev_os_done() {
    if gt_opt compose; then echo '\[GPU-BCS-T\].* (PASS|FAIL)|GT\] init FAILED|BCS unavailable|GT DMA quarantined|BCS frame rejected'
    elif gt_opt display; then echo '\[GPU-INTEL-T\].* (PASS|FAIL)|GT\] init FAILED'
    else echo '\[GT-T\] done pass=|GT\] init FAILED'; fi
}
# The desktop scheduler stalls before driver dispatch under shift=1,sleep=off.
dev_os_env() { echo ICOUNT=off; echo OS_TIMEOUT=300; echo POST_READY_MAX=240; }
dev_linux_check() { echo "linux side: see the gem hook"; return 77; }

dev_os_check() {
    grep -a '\[vfio-fakegpu\]\|fsc-intel-gpu' "$QEMU_STDERR" >"$DEV_DIR/backend.log"
    grep -a '\[GT' "$SERIAL_LOG" | tr -d '\r' >"$DEV_DIR/gt.txt"
    local bad=0 pass fail minimum=24
    if gt_opt platform=kbl; then
        # open + 4 blits + 3 batch checks + triangle + 3 RCS recovery + desktop + 2 isolation + 4 GKP + 4 BCS recovery.
        minimum=23
        grep -aq '\[GT\] init: KBL execlists, .*fw_timeouts=0 .*pat=gen8 mocs=gen9' "$DEV_DIR/gt.txt" ||
            { echo "no successful KBL GT initialization"; bad=1; }
        if grep -aqE 'i915 gt vcs|i915 guc firmware running' "$DEV_DIR/backend.log"; then
            echo "unexpected media/GuC submission on KBL"; bad=1
        fi
    fi
    if gt_opt compose; then
        grep -aq '\[GT-P\] started irq=1' "$DEV_DIR/gt.txt" || bad=1
        grep -aq '\[GPU-P\] started' "$SERIAL_LOG" || bad=1
        grep -aq '\[NEST\] parent surface configured' "$SERIAL_LOG" || bad=1
        grep -aqE '\[GPU-BCS-T\] shared=[1-8] pixels=[1-9][0-9]* bad=0 PASS' "$SERIAL_LOG" || bad=1
        grep -aqE '\[GPU-BCS-T\].* FAIL|GT DMA quarantined|BCS frame rejected|GT rejected/cancelled' "$SERIAL_LOG" && bad=1
        grep -aqE 'i915 gt bcs0 ELSP load|i915 guc bcs0: run ctx' "$DEV_DIR/backend.log" || bad=1
        if gt_opt platform=kbl; then
            grep -aq 'i915 gt rcs0 ELSP load' "$DEV_DIR/backend.log" || bad=1
            grep -aq 'Gen9 3DPRIMITIVE vertices=4' "$DEV_DIR/backend.log" || bad=1
            grep -aq '\[GPU\] RCS compositions=' "$SERIAL_LOG" || bad=1
        fi
        grep -aq HWLINT "$DEV_DIR/backend.log" && bad=1
        grep -a '\[GPU-BCS-T\]' "$SERIAL_LOG"
        (( bad == 0 )) || { echo "GT compose FAIL (require IRQ, shared client, checked live scanout and BCS model evidence)"; return 1; }
        echo "GT compose PASS (nested desktop, shared source, asynchronous BCS, CPU differential scanout, HWLINT 0)"
        return 0
    fi
    if gt_opt display; then
        grep -aq '\[GT-D\] BCS context rearmed' "$DEV_DIR/gt.txt" || bad=1
        grep -aq '\[GPU-INTEL-T\] fill/copy, bounds, cancelled=2 bad=0 PASS' "$SERIAL_LOG" || bad=1
        grep -aq '\[GPU-INTEL-T\] foreign endpoint denied' "$SERIAL_LOG" || bad=1
        if grep -aq '\[GPU-P\] started' "$SERIAL_LOG"; then bad=1; fi
        if gt_opt adlp && ! gt_opt nofw; then
            grep -aq 'i915 guc firmware running: submission=True' "$DEV_DIR/backend.log" || bad=1
            if [[ ${FAKEGPU_GUC_TRACE:-0} == 1 ]]; then
                [[ $(grep -ac 'i915 guc bcs0: run ctx' "$DEV_DIR/backend.log") -ge 3 ]] || bad=1
                grep -aq 'i915 guc H2G 0x4503 ' "$DEV_DIR/backend.log" || bad=1
            fi
        else
            # Execlists logs only the first three loads per engine. The
            # native pixel and recovery checks cover the later operations.
            [[ $(grep -ac 'i915 gt bcs0 ELSP load' "$DEV_DIR/backend.log") -ge 3 ]] || bad=1
            grep -aq 'i915 gt bcs0 reset' "$DEV_DIR/backend.log" || bad=1
        fi
        grep -aq HWLINT "$DEV_DIR/backend.log" && bad=1
        grep -a '\[GPU-INTEL-T\]' "$SERIAL_LOG"
        (( bad == 0 )) || { echo "GT display FAIL (require BCS/recovery model evidence and checked scanout)"; return 1; }
        echo "GT display PASS (scoped BCS fill/copy, completion, reset, checked scanout, HWLINT 0)"
        return 0
    fi
    grep -q '\[GT\] init: ' "$DEV_DIR/gt.txt" || { echo "no GT init line"; bad=1; }
    # the self-test's own tally (other procs' output may share a line with a result)
    pass=$(sed -n 's/.*\[GT-T\] done pass=\([0-9]*\) fail=\([0-9]*\).*/\1/p' "$DEV_DIR/gt.txt" | tail -1)
    fail=$(sed -n 's/.*\[GT-T\] done pass=\([0-9]*\) fail=\([0-9]*\).*/\2/p' "$DEV_DIR/gt.txt" | tail -1)
    pass=${pass:-0}; fail=${fail:-1}
    grep -a '\[GT-T\] .* FAIL' "$DEV_DIR/gt.txt" | head -10
    grep -q '\[GT-T\] done pass=' "$DEV_DIR/gt.txt" || { echo "GT self-test did not finish"; bad=1; }
    (( fail == 0 )) || bad=1
    grep -aFq '[GT-T] indexed texture, interpolation, blend and depth (GPGPU_WALKER) PASS' "$DEV_DIR/gt.txt" ||
        { echo "indexed programmable draw did not complete"; bad=1; }
    (( pass >= ${GT_MIN_PASS:-$minimum} )) || { echo "only $pass checks passed (want >= ${GT_MIN_PASS:-$minimum})"; bad=1; }
    # Require the OS to observe the VCS stores and the model to see the VCS0 submission.
    # ADL-P uses the existing render/copy-only configuration.
    local m
    local marks=('i915 gt bcs0 ELSP load' 'i915 gt rcs0 ELSP load' 'i915 gt page fault' 'i915 gt bcs0 reset')
    if gt_opt platform=kbl; then
        marks+=('Gen9 3DPRIMITIVE vertices=3' 'i915 gt rcs0 reset')
        for m in 'bcs batch (PPGTT stores)' 'rcs batch (PPGTT stores)' \
                 '3DPRIMITIVE triangle (SIMD8 RT write)' \
                 'rcs hang -> engine reset, guilty fences error' \
                 'rcs hang: job references released' \
                 'rcs banned ctx: new job errors, seqno monotonic' \
                 'Gen9 textured desktop quads (premultiplied source-over)' \
                 'compute gkp_fill_i32 (GPGPU_WALKER)' 'compute gkp_vadd_i32' 'compute gkp_saxpy_i32' \
                 'final close' 'final stats'; do
            grep -aFq "[GT-T] $m PASS" "$DEV_DIR/gt.txt" || { echo "missing KBL diagnostic: $m"; bad=1; }
        done
        # Desktop uploads share BCS with the injected hang and must survive it.
        # Whether one spans the reset is scheduling-dependent, so not required.
        if grep -aE 'GT DMA quarantined|GT rejected/cancelled|BCS frame rejected' "$SERIAL_LOG"; then
            echo "desktop upload lost during KBL GT diagnostics"; bad=1
        fi
    elif ! gt_opt adlp; then
        marks+=('i915 gt vcs0 ELSP load')
        grep -q '\[GT-T\] vcs batch (MFX_WAIT, PPGTT stores) PASS' "$DEV_DIR/gt.txt" || { echo "VCS batch did not complete"; bad=1; }
    fi
    if gt_opt adlp && ! gt_opt nofw; then
        marks=('i915 guc firmware running: submission=True' 'i915 gt page fault' 'bcs0: engine reset')
        grep -q '\[GT-GUC\] GuC running' "$DEV_DIR/gt.txt" || { echo "GuC submission not in use"; bad=1; }
    elif gt_opt nofw; then
        grep -q '\[GT-GUC\] no GuC firmware: execlists submission' "$DEV_DIR/gt.txt" || { echo "firmware fallback not observed"; bad=1; }
    fi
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
    echo "gt OS PASS: $pass checks, model saw submission/fault/reset, HWLINT 0"
}

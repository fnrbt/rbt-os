# fakehid laptop Embedded Controller hook for harness/multi (track T).
# ACPI EC (PNP0C09) on ports 0x62/0x66 with its SCI on a GPE, in QEMU's
# fsc-platform-model (ISA, no PCI function), plus lid / AC / battery /
# control-method power button / brightness hotkeys described by a per-run
# SSDT.  The brightness keys Notify an ACPI video bus, which Linux only
# binds on a PCI display function.  With the gpu device in the same run (the
# laptop configuration) the video bus goes under the iGPU's node (00:02.0,
# QEMU's \_SB.PCI0.S10; GFX0 on real firmware), so acpi_video pairs with
# i915 and the session side (ecmon) drives intel_backlight and eDP DPMS.
# EC alone: a bochs-display at DEV_SLOT carries it.
DEV_SLOT=0e.0
# the gpu hook is in this run (multi copies every hook into hooks/<dev>)
ec_with_gpu() { [[ -d "$DEV_HOOK_DIR/../gpu" ]]; }
ec_video_slot() { if ec_with_gpu; then echo 0x02; else echo "0x${DEV_SLOT%.*}"; fi; }
# The fsc OS has no ACPI video driver, and a bochs-display makes it bind a BGA
# GPU and run its demo scene (seconds of CPU in a native proc, starving the
# other drivers' procs).  OS mode without the gpu device: no display function,
# no video bus (the brightness _Qxx only log).
ec_bochs() { [[ $MODE != os ]] && ! ec_with_gpu; }
ec_video_args() { if ec_with_gpu || ec_bochs; then echo --video-slot "$(ec_video_slot)"; else echo --no-video; fi; }
DEV_KSITE='ACPI: EC|ec_sys|acpi.video|video|battery|ACPI: AC|button|PNP0C0[9ACD]|ACPI0003'
# The model .so is built from this tree's sources by the build service (a
# legacy published .so may predate the model); FAKEEC_SO overrides.  Every
# hook function runs in its own shell: ec_so resolves it each time (cache hit).
EC_SO="${FAKEEC_SO:-}"
ec_so() { [[ -n $EC_SO ]] || EC_SO=$("$ROOT/tools/build/b" path native:fakehid/NativeEc 2>/dev/null | tail -n 1); }
EC_H="$ROOT/fakehid/harness"
# DEV_ARG: a script name (fakehid/harness/ec/NAME.ecs) or path; default basic.
EC_SCRIPT=${DEV_ARG:-basic}
[[ $EC_SCRIPT = */* ]] || EC_SCRIPT="$EC_H/ec/$EC_SCRIPT.ecs"
# EC SCI: GPE0 bit 0x16 on q35 (ICH9, 64 GPEs), 0x07 on pc (PIIX4, 16 GPEs).
ec_gpe() { [[ $MACHINE = q35 ]] && echo 22 || echo 7; }

dev_check_available() {
    ec_so
    [[ -r $EC_SO ]] || { echo "no model .so (tools/build/b path native:fakehid/NativeEc failed)"; return 1; }
    [[ -r $EC_SCRIPT ]] || { echo "no EC script $EC_SCRIPT"; return 1; }
}

dev_prepare() {
    command -v iasl >/dev/null || { echo "iasl not installed"; return 77; }
    python3 -I "$EC_H/gen_ssdt_ec.py" --gpe "$(ec_gpe)" $(ec_video_args) --out "$DEV_DIR" || return 1
    gcc -O2 -Wall -static -o "$DEV_DIR/ecmon" "$EC_H/ecmon.c" || return 1
    cp "$EC_SCRIPT" "$DEV_DIR/script.ecs"
}

dev_qemu_args() {
    ec_so
    printf '%s\n' -acpitable "file=$DEV_DIR/fakeec-ssdt.aml"
    ec_bochs && printf '%s\n' -device "bochs-display,addr=0x${DEV_SLOT%.*}.0"
    # No log= file: the EC's lines go to QEMU's stderr, interleaved in order
    # with the GPU model's, so the verdict can tie panel/PWM changes to events.
    echo -device
    python3 -I -c 'import json,sys; print(json.dumps({"driver":"fsc-platform-model","model":sys.argv[1],
        "args":"--ec-script " + sys.argv[2] + " --ec-gpe " + sys.argv[3],"aux-gpe":int(sys.argv[3]),
        "id":"fakeec0"}))' \
        "$EC_SO" "$DEV_DIR/script.ecs" "$(ec_gpe)"
}

dev_kmods() { printf '%s\n' video ec_sys intel_hid; }
dev_kmod_args() { echo "ec_sys write_support=1"; }
dev_files() { echo "$DEV_DIR/ecmon bin/ecmon"; }

dev_linux_check() {
    grep -a '\[fakeec0\]\|\[vfio-fakegpu\]' "$QEMU_STDERR" >"$DEV_DIR/model.log"
    local laptop=(); ec_with_gpu && laptop=(--laptop)
    python3 -I "$EC_H/ec_verdict.py" --serial "$DEV_GUEST_LOG" --dmesg "$DMESG" --model-log "$DEV_DIR/model.log" \
        --gpe "$(ec_gpe)" --video-node "S$(printf %02X $(( $(ec_video_slot) << 3 )))" "${laptop[@]}" \
        --json "$DEV_DIR/verdict.json" >"$DEV_DIR/verdict.txt"
    local rc=$?
    cat "$DEV_DIR/verdict.txt"
    if [[ $rc = 0 ]]; then echo "ec: $(sed -n 's/^events *PASS *//p' "$DEV_DIR/verdict.txt")"
    else echo "ec FAIL: $(grep -E '^[a-z-]+ +FAIL' "$DEV_DIR/verdict.txt" | awk '{print $1}' | paste -sd, -)"; fi
    return $rc
}

# OS: the fsc OS boots with its EC driver (os/ec.fs); the driver
# starts the script itself (test rig) and ends with "[EC] status:".
dev_os_env() { printf '%s\n' ICOUNT=off POST_READY_MAX=60; }

dev_os_done() { echo '\[EC\] (status:|no PNP0C09)'; }

dev_os_check() {
    grep -aq '\[EC\]' "$SERIAL_LOG" || { echo "OS has no EC driver in this EFI (no [EC] lines)"; return 77; }
    grep -a '\[fakeec0\]\|\[vfio-fakegpu\]' "$QEMU_STDERR" >"$DEV_DIR/model.log"
    python3 -I "$EC_H/ec_os_verdict.py" "$SERIAL_LOG" "$DEV_DIR/model.log" --gpe "$(ec_gpe)" --ssdt "$DEV_DIR/fakeec-ssdt.dsl" \
        --json "$DEV_DIR/os-verdict.json" >"$DEV_DIR/os-verdict.txt"
    local rc=$?
    cat "$DEV_DIR/os-verdict.txt"
    if [[ $rc = 0 ]]; then echo "ec OS: $(sed -n 's/^queries *PASS *//p' "$DEV_DIR/os-verdict.txt")"
    else echo "ec OS FAIL: $(grep -E '^[a-z-]+ +FAIL' "$DEV_DIR/os-verdict.txt" | awk '{print $1}' | paste -sd, -)"; fi
    return $rc
}

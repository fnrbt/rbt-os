# fakehid touchpad hook for harness/multi (track T).
# Intel LPSS I2C controller (DesignWare) at 00:15.0 with an
# I2C-HID precision touchpad (DLL075B / 06CB:76AF) behind it.  The touchpad's
# interrupt is the fsc-pci-model aux line (GSI 19 on q35, 20 on pc), described
# with the I2C child in a per-run SSDT under \_SB.PCI0.SA8.
# HID_FAMILY (Linux and OS): spt = Sunrise Point-LP, cnp = Cannon Point-LP,
# adl (default) = Alder Lake-P; GPIO and timing data: harness/gen_ssdt.py.
DEV_SLOT=15.0
DEV_KSITE='pinctrl|INTC1055|INT344B|INT34BB|i2c.designware|i2c_designware|i2c.hid|i2c_hid|hid.multitouch|hid-generic|intel.lpss|idma64'
HID_SO="${FAKEHID_SO:-$ROOT/models/hid/Native/bin/Release/net10.0/linux-x64/publish/libfakehid_model.so}"
HID_H="$ROOT/models/hid/harness"
# DEV_ARG: comma-separated words: apic|gpio (interrupt wiring, default apic)
# and a gesture name (models/hid/harness/gestures/NAME.gesture) or path.
HID_IRQ=apic; HID_GESTURE=basic
for w in ${DEV_ARG//,/ }; do
    case "$w" in apic|gpio) HID_IRQ=$w ;; *) HID_GESTURE=$w ;; esac
done
[[ $HID_GESTURE = */* ]] || HID_GESTURE="$HID_H/gestures/$HID_GESTURE.gesture"

HID_FAMILY="${HID_FAMILY:-adl}"; HID_LPSS=""; HID_BARE_LPSS=""; HID_PINCTRL=""
case "$HID_FAMILY" in
    spt) HID_LPSS=0x9d60; HID_BARE_LPSS=0x9d61; HID_PINCTRL=pinctrl-sunrisepoint ;;
    cnp) HID_LPSS=0x9de8; HID_BARE_LPSS=0x9de9; HID_PINCTRL=pinctrl-cannonlake ;;
    adl) HID_LPSS=0x51e8; HID_PINCTRL=pinctrl-tigerlake ;;
esac

# HID_SECOND_LPSS=1 (Linux and OS, spt/cnp; set by models/hid/run_lpss.sh): add a
# second LPSS I2C controller with an empty bus at 00:14.0, below the touchpad's.
hid_second_lpss() { [[ ${HID_SECOND_LPSS:-} = 1 ]]; }

hid_gsi() { [[ $MACHINE = q35 ]] && echo 19 || echo 20; }

# HID_NACK_INPUT=1 (Linux and OS): the model NACKs the address of the first
# input-report read once; the judges then require exactly that one fault.
hid_nack_flag() { if [[ ${HID_NACK_INPUT:-} = 1 ]]; then echo --nack-input; fi; }

# spt/cnp (Linux and OS): the SSDT omits SSCN/FMCN/FPCN, so the stock Linux
# driver computes its timing from the real PCI input clock and the 230 ns SDA
# hold property instead of copying BIOS values.  HID_ACPI_TIMINGS=1 restores
# the BIOS timing methods.  adl always has them.
hid_timings_flag() {
    case "$HID_FAMILY" in
        spt|cnp) if [[ ${HID_ACPI_TIMINGS:-} != 1 ]]; then echo --no-timings; fi ;;
    esac
}

dev_check_available() {
    [[ -n $HID_LPSS ]] || { echo "HID_FAMILY=spt|cnp|adl, not '$HID_FAMILY'"; return 1; }
    ! hid_second_lpss || [[ -n $HID_BARE_LPSS ]] || { echo "HID_SECOND_LPSS=1 needs HID_FAMILY=spt|cnp, not '$HID_FAMILY'"; return 1; }
    [[ -r $HID_SO ]] || { echo "no $HID_SO (tools/build/b path native:models/hid/Native)"; return 1; }
    [[ -r $HID_GESTURE ]] || { echo "no gesture script $HID_GESTURE"; return 1; }
}

dev_prepare() {
    command -v iasl >/dev/null || { echo "iasl not installed"; return 77; }
    python3 -I "$HID_H/gen_ssdt.py" --family "$HID_FAMILY" --addr "$DEV_ADDR" --gsi "$(hid_gsi)" --irq "$HID_IRQ" $(hid_timings_flag) --out "$DEV_DIR" || return 1
    gcc -O2 -Wall -static -o "$DEV_DIR/evcap" "$HID_H/evcap.c" || return 1
    # Own copy of the model: each NativeAOT instance needs its own global log sink.
    if hid_second_lpss; then cp -L "$HID_SO" "$DEV_DIR/bare.so" || return 1; fi
    # Linux: the guest tool starts the script (vendor feature "GS") once evdev
    # capture runs. The OS has no such tool: start when PTP input mode is set.
    if [[ $MODE = os ]]; then sed 's/^start host\b/start ptp/' "$HID_GESTURE" >"$DEV_DIR/gesture.txt"
    else cp "$HID_GESTURE" "$DEV_DIR/gesture.txt"; fi
}

# dev_qemu_args [late-reset]
# late-reset (models/hid/run_lpss.sh): no gesture or NACK; RESET completes after 1700 ms.
dev_qemu_args() {
    local args=(--irq "$HID_IRQ" --lpss-device "$HID_LPSS")
    case "${1:-}" in
        '') args=(--gesture "$DEV_DIR/gesture.txt" "${args[@]}" $(hid_nack_flag)) ;;
        late-reset) args+=(--reset-ms 1700) ;;
        *) echo "dev_qemu_args: unknown variant '$1'" >&2; return 1 ;;
    esac
    if hid_second_lpss; then
        echo -device
        python3 -I -c 'import json,sys; print(json.dumps({"driver":"fsc-pci-model","model":sys.argv[1],
            "args":"--no-touchpad --lpss-device "+sys.argv[2],"addr":"14.0","romfile":"",
            "log":sys.argv[3],"id":"bare0"}))' \
            "$DEV_DIR/bare.so" "$HID_BARE_LPSS" "$DEV_DIR/bare.log" || return 1
    fi
    printf '%s\n' -acpitable "file=$DEV_DIR/fakehid-ssdt.aml" -device
    python3 -I -c 'import json,sys; print(json.dumps({"driver":"fsc-pci-model","model":sys.argv[1],
        "args":" ".join(sys.argv[5:]),"addr":sys.argv[2],"aux-gsi":int(sys.argv[3]),"romfile":"",
        "log":sys.argv[4],"id":"fakehid0"}))' \
        "$HID_SO" "$DEV_ADDR" "$(hid_gsi)" "$DEV_DIR/model.log" "${args[@]}"
}

dev_kmods() { [[ $HID_IRQ = gpio ]] && echo "$HID_PINCTRL"; printf '%s\n' hid hid-multitouch i2c-hid i2c-hid-acpi idma64 intel-lpss intel-lpss-pci; }

dev_files() { echo "$DEV_DIR/evcap bin/evcap"; }

dev_linux_check() {
    grep -a 'fakehid0' "$QEMU_STDERR" >"$DEV_DIR/qemu-model.log" 2>/dev/null
    python3 -I "$HID_H/verdict.py" "$DEV_DIR" --family "$HID_FAMILY" $(hid_nack_flag) --no-boot-check --guest-log "$DEV_GUEST_LOG" \
        --dmesg "$DMESG" --model-log "$DEV_DIR/model.log" --json "$DEV_DIR/verdict.json" >"$DEV_DIR/verdict.txt"
    local rc=$?
    cat "$DEV_DIR/verdict.txt"
    local s; s=$(sed -n 's/^gestures *\(PASS\|FAIL\) *//p' "$DEV_DIR/verdict.txt")
    if [[ $rc = 0 ]]; then echo "touchpad ($HID_FAMILY, $HID_IRQ irq): lpss+i2c-hid+hid-multitouch bound, $s"
    else echo "touchpad FAIL: $(grep -E '^[a-z-]+ +FAIL' "$DEV_DIR/verdict.txt" | awk '{print $1}' | paste -sd, -)"; fi
    return $rc
}

# OS boots with this device: the fsc OS idles without HLT (no icount time
# skip yet) and the driver finishes after the gesture script, well past Ready.
dev_os_env() { printf '%s\n' ICOUNT=off POST_READY_MAX=60; }

dev_os_done() { echo '\[TPD\] (status:|touchpad driver not started|no HID|report descriptor read failed)'; }

dev_os_check() {
    grep -aq '\[TPD\]' "$SERIAL_LOG" || { echo "OS has no touchpad driver in this EFI (no [TPD] lines)"; return 77; }
    python3 -I "$HID_H/os_verdict.py" "$SERIAL_LOG" "$DEV_DIR/model.log" --family "$HID_FAMILY" --irq "$HID_IRQ" $(hid_nack_flag) --json "$DEV_DIR/os-verdict.json" >"$DEV_DIR/os-verdict.txt"
    local rc=$?
    cat "$DEV_DIR/os-verdict.txt"
    local s; s=$(sed -n 's/^gestures *\(PASS\|FAIL\) *//p' "$DEV_DIR/os-verdict.txt")
    if [[ $rc = 0 ]]; then echo "touchpad OS ($HID_FAMILY, $HID_IRQ irq): $s"
    else echo "touchpad OS FAIL: $(grep -E '^[a-z-]+ +FAIL' "$DEV_DIR/os-verdict.txt" | awk '{print $1}' | paste -sd, -)"; fi
    return $rc
}

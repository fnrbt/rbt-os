# fakehid touchpad hook for harness/multi (track T).
# Intel LPSS I2C controller (DesignWare, 8086:51E8) at 00:15.0 with an
# I2C-HID precision touchpad (DLL075B / 06CB:76AF) behind it.  The touchpad's
# interrupt is the fsc-pci-model aux line (GSI 19 on q35, 20 on pc), described
# with the I2C child in a per-run SSDT under \_SB.PCI0.SA8.
DEV_SLOT=15.0
DEV_KSITE='pinctrl|INTC1055|i2c.designware|i2c_designware|i2c.hid|i2c_hid|hid.multitouch|hid-generic|intel.lpss|idma64'
HID_SO="${FAKEHID_SO:-$ROOT/models/hid/Native/bin/Release/net10.0/linux-x64/publish/libfakehid_model.so}"
HID_H="$ROOT/models/hid/harness"
# DEV_ARG: comma-separated words: apic|gpio (interrupt wiring, default apic)
# and a gesture name (models/hid/harness/gestures/NAME.gesture) or path.
HID_IRQ=apic; HID_GESTURE=basic
for w in ${DEV_ARG//,/ }; do
    case "$w" in apic|gpio) HID_IRQ=$w ;; *) HID_GESTURE=$w ;; esac
done
[[ $HID_GESTURE = */* ]] || HID_GESTURE="$HID_H/gestures/$HID_GESTURE.gesture"

hid_gsi() { [[ $MACHINE = q35 ]] && echo 19 || echo 20; }

dev_check_available() {
    [[ -r $HID_SO ]] || { echo "no $HID_SO (tools/build/b path native:models/hid/Native)"; return 1; }
    [[ -r $HID_GESTURE ]] || { echo "no gesture script $HID_GESTURE"; return 1; }
}

dev_prepare() {
    command -v iasl >/dev/null || { echo "iasl not installed"; return 77; }
    python3 -I "$HID_H/gen_ssdt.py" --addr "$DEV_ADDR" --gsi "$(hid_gsi)" --irq "$HID_IRQ" --out "$DEV_DIR" || return 1
    gcc -O2 -Wall -static -o "$DEV_DIR/evcap" "$HID_H/evcap.c" || return 1
    # Linux: the guest tool starts the script (vendor feature "GS") once evdev
    # capture runs. The OS has no such tool: start when PTP input mode is set.
    if [[ $MODE = os ]]; then sed 's/^start host\b/start ptp/' "$HID_GESTURE" >"$DEV_DIR/gesture.txt"
    else cp "$HID_GESTURE" "$DEV_DIR/gesture.txt"; fi
}

dev_qemu_args() {
    printf '%s\n' -acpitable "file=$DEV_DIR/fakehid-ssdt.aml" -device
    python3 -I -c 'import json,sys; print(json.dumps({"driver":"fsc-pci-model","model":sys.argv[1],
        "args":"--gesture " + sys.argv[2] + " --irq " + sys.argv[6],"addr":sys.argv[3],"aux-gsi":int(sys.argv[4]),"romfile":"",
        "log":sys.argv[5],"id":"fakehid0"}))' \
        "$HID_SO" "$DEV_DIR/gesture.txt" "$DEV_ADDR" "$(hid_gsi)" "$DEV_DIR/model.log" "$HID_IRQ"
}

dev_kmods() { [[ $HID_IRQ = gpio ]] && echo pinctrl-tigerlake; printf '%s\n' hid hid-multitouch i2c-hid i2c-hid-acpi idma64 intel-lpss intel-lpss-pci; }

dev_files() { echo "$DEV_DIR/evcap bin/evcap"; }

dev_linux_check() {
    grep -a 'fakehid0' "$QEMU_STDERR" >"$DEV_DIR/qemu-model.log" 2>/dev/null
    python3 -I "$HID_H/verdict.py" "$DEV_DIR" --no-boot-check --guest-log "$DEV_GUEST_LOG" \
        --dmesg "$DMESG" --model-log "$DEV_DIR/model.log" --json "$DEV_DIR/verdict.json" >"$DEV_DIR/verdict.txt"
    local rc=$?
    cat "$DEV_DIR/verdict.txt"
    local s; s=$(sed -n 's/^gestures *\(PASS\|FAIL\) *//p' "$DEV_DIR/verdict.txt")
    if [[ $rc = 0 ]]; then echo "touchpad ($HID_IRQ irq): lpss+i2c-hid+hid-multitouch bound, $s"
    else echo "touchpad FAIL: $(grep -E '^[a-z-]+ +FAIL' "$DEV_DIR/verdict.txt" | awk '{print $1}' | paste -sd, -)"; fi
    return $rc
}

# OS boots with this device: the fsc OS idles without HLT (no icount time
# skip yet) and the driver finishes after the gesture script, well past Ready.
dev_os_env() { printf '%s\n' ICOUNT=off POST_READY_MAX=60; }

dev_os_done() { echo '\[TPD\] (status:|touchpad driver not started|no HID|report descriptor read failed)'; }

dev_os_check() {
    grep -aq '\[TPD\]' "$SERIAL_LOG" || { echo "OS has no touchpad driver in this EFI (no [TPD] lines)"; return 77; }
    python3 -I "$HID_H/os_verdict.py" "$SERIAL_LOG" "$DEV_DIR/model.log" --json "$DEV_DIR/os-verdict.json" >"$DEV_DIR/os-verdict.txt"
    local rc=$?
    cat "$DEV_DIR/os-verdict.txt"
    local s; s=$(sed -n 's/^gestures *\(PASS\|FAIL\) *//p' "$DEV_DIR/os-verdict.txt")
    if [[ $rc = 0 ]]; then echo "touchpad OS ($HID_IRQ irq): $s"
    else echo "touchpad OS FAIL: $(grep -E '^[a-z-]+ +FAIL' "$DEV_DIR/os-verdict.txt" | awk '{print $1}' | paste -sd, -)"; fi
    return $rc
}

# fakehid ELAN touchpad hook for harness/multi (track T): the second, dissimilar
# touchpad.  Intel LPSS I2C controller (DesignWare, 8086:51E8) at 00:15.0 with
# an ELAN touchpad on the native ELAN I2C protocol (Linux elan_i2c, not
# i2c-hid): ACPI ELAN0634 at I2C 0x15, no PNP0C50 _CID.  Interrupt = the
# fsc-pci-model aux line (GSI 19 on q35, 20 on pc), level/active-low, direct
# or through GPP_E7 of the PCH GPIO controller.  Suspend: elan_i2c powers the
# pad off unless the client is a wakeup source (then SLEEP); the verdict
# follows the client's power/wakeup.
# Linux: probe, an s2idle suspend/resume cycle (pm_test=devices), then the
# gesture script (the model starts it after the resume) checked in evdev.
DEV_SLOT=15.0
DEV_KSITE='pinctrl|INTC1055|i2c.designware|i2c_designware|elan_i2c|ELAN0634|intel.lpss|idma64'
# The model .so is built from this tree's sources by the build service (the
# legacy published .so may predate the ELAN model); FAKEHID_SO overrides.
HID_SO="${FAKEHID_SO:-}"
HID_H="$ROOT/fakehid/harness"
# DEV_ARG: comma-separated words: apic|gpio (interrupt wiring, default apic)
# and a gesture name (fakehid/harness/gestures/NAME.gesture) or path.
HID_IRQ=apic; HID_GESTURE=elan
for w in ${DEV_ARG//,/ }; do
    case "$w" in apic|gpio) HID_IRQ=$w ;; *) HID_GESTURE=$w ;; esac
done
[[ $HID_GESTURE = */* ]] || HID_GESTURE="$HID_H/gestures/$HID_GESTURE.gesture"

hid_gsi() { [[ $MACHINE = q35 ]] && echo 19 || echo 20; }

# every hook function runs in its own shell: resolve the .so each time (a
# cache hit after the first build)
hid_so() { [[ -n $HID_SO ]] || HID_SO=$("$ROOT/tools/build/b" path native:fakehid/Native 2>/dev/null | tail -n 1); }

dev_check_available() {
    hid_so
    [[ -r $HID_SO ]] || { echo "no model .so (tools/build/b path native:fakehid/Native failed)"; return 1; }
    [[ -r $HID_GESTURE ]] || { echo "no gesture script $HID_GESTURE"; return 1; }
}

dev_prepare() {
    command -v iasl >/dev/null || { echo "iasl not installed"; return 77; }
    python3 -I "$HID_H/gen_ssdt.py" --pad elan --addr "$DEV_ADDR" --gsi "$(hid_gsi)" --irq "$HID_IRQ" --out "$DEV_DIR" || return 1
    gcc -O2 -Wall -static -o "$DEV_DIR/evcap" "$HID_H/evcap.c" || return 1
    # Linux starts the script with a suspend/resume cycle; the OS (no suspend
    # yet) starts it once absolute mode is on.
    if [[ $MODE = os ]]; then sed 's/^start host\b/start ptp/' "$HID_GESTURE" >"$DEV_DIR/gesture.txt"
    else cp "$HID_GESTURE" "$DEV_DIR/gesture.txt"; fi
}

dev_qemu_args() {
    hid_so
    printf '%s\n' -acpitable "file=$DEV_DIR/fakehid-ssdt.aml" -device
    python3 -I -c 'import json,sys; print(json.dumps({"driver":"fsc-pci-model","model":sys.argv[1],
        "args":"--pad elan --gesture " + sys.argv[2] + " --irq " + sys.argv[6],"addr":sys.argv[3],"aux-gsi":int(sys.argv[4]),"romfile":"",
        "log":sys.argv[5],"id":"fakehid-elan0"}))' \
        "$HID_SO" "$DEV_DIR/gesture.txt" "$DEV_ADDR" "$(hid_gsi)" "$DEV_DIR/model.log" "$HID_IRQ"
}

dev_kmods() { [[ $HID_IRQ = gpio ]] && echo pinctrl-tigerlake; printf '%s\n' elan_i2c idma64 intel-lpss intel-lpss-pci; }

dev_files() { echo "$DEV_DIR/evcap bin/evcap"; }

dev_linux_check() {
    python3 -I "$HID_H/elan_verdict.py" --guest-log "$DEV_GUEST_LOG" --dmesg "$DMESG" --model-log "$DEV_DIR/model.log" \
        --irq "$HID_IRQ" --json "$DEV_DIR/verdict.json" >"$DEV_DIR/verdict.txt"
    local rc=$?
    cat "$DEV_DIR/verdict.txt"
    local s; s=$(sed -n 's/^gestures *\(PASS\|FAIL\) *//p' "$DEV_DIR/verdict.txt")
    local r; r=$(sed -n 's/^resume *\(PASS\|FAIL\) *//p' "$DEV_DIR/verdict.txt")
    if [[ $rc = 0 ]]; then echo "elan ($HID_IRQ irq): elan_i2c bound, suspend/resume: $r; $s"
    else echo "elan FAIL: $(grep -E '^[a-z-]+ +FAIL' "$DEV_DIR/verdict.txt" | awk '{print $1}' | paste -sd, -)"; fi
    return $rc
}

dev_os_env() { printf '%s\n' ICOUNT=off POST_READY_MAX=60; }

dev_os_done() { echo '\[ELAN\] (status:|init failed)|\[TPD\] (touchpad driver not started|no HID)'; }

dev_os_check() {
    grep -aq '\[ELAN\]' "$SERIAL_LOG" || { echo "OS has no ELAN driver in this EFI (no [ELAN] lines)"; return 77; }
    python3 -I "$HID_H/os_verdict.py" --pad elan "$SERIAL_LOG" "$DEV_DIR/model.log" --json "$DEV_DIR/os-verdict.json" >"$DEV_DIR/os-verdict.txt"
    local rc=$?
    cat "$DEV_DIR/os-verdict.txt"
    local s; s=$(sed -n 's/^gestures *\(PASS\|FAIL\) *//p' "$DEV_DIR/os-verdict.txt")
    if [[ $rc = 0 ]]; then echo "elan OS ($HID_IRQ irq): $s"
    else echo "elan OS FAIL: $(grep -E '^[a-z-]+ +FAIL' "$DEV_DIR/os-verdict.txt" | awk '{print $1}' | paste -sd, -)"; fi
    return $rc
}

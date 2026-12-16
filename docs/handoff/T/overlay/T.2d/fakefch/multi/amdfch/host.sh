# fakefch AMD FCH hook for harness/multi (track AP).
# fsc-platform-model (no PCI function) with the AMD GPIO controller
# (AMDI0030 @0xfed81500), the SoC's DesignWare I2C controllers (AMDI0010;
# picasso: I2C2/I2C3 @0xfedc4000, cezanne: I2C0..3 @0xfedc2000) and an I2C-HID
# precision touchpad on the second controller whose interrupt is AMD GPIO
# pin 9, all described by a per-run SSDT (\_SB.GPIO, \_SB.I2Cn, \_SB.I2Cn.TPD0).
# Interrupts: "separate" gives every block its own aux line with the real
# DSDT flags (needs fsc-platform-model aux-gsi1..3, ABI draft 10); "shared"
# is a labelled debug stopgap (all Level/ActiveHigh on one GSI), never the default.
DEV_SLOT=""   # platform device: no PCI slot
DEV_KSITE='pinctrl.amd|amd_gpio|AMDI0030|AMDI0010|i2c.designware|i2c_designware|i2c.hid|i2c_hid|hid.multitouch|hid-generic'
FCH_SO="${FAKEFCH_SO:-$ROOT/fakefch/Native/bin/Release/net10.0/linux-x64/publish/libfakefch_model.so}"
FCH_H="$ROOT/fakefch/harness"
HID_H="$ROOT/fakehid/harness"
# DEV_ARG words: separate|shared (interrupt lines, default separate = real
# DSDT flags; shared = one-line debug stopgap, not the default),
# picasso|cezanne (SoC profile, default picasso) and a gesture name
# (fakehid/harness/gestures/NAME.gesture) or path.
FCH_LINES=separate; FCH_GESTURE=basic; FCH_PROFILE=picasso
for w in ${DEV_ARG//,/ }; do
    case "$w" in shared|separate) FCH_LINES=$w ;; picasso|cezanne) FCH_PROFILE=$w ;; *) FCH_GESTURE=$w ;; esac
done
case $FCH_PROFILE in
    picasso) FCH_I2C_BASE=0xfedc4000; FCH_I2C_COUNT=2 ;;
    cezanne) FCH_I2C_BASE=0xfedc2000; FCH_I2C_COUNT=3 ;;   # I2C3 is often the PSP-shared AMDI0019
esac
FCH_TP_BUS=1
[[ $FCH_GESTURE = */* ]] || FCH_GESTURE="$HID_H/gestures/$FCH_GESTURE.gesture"

# GPIO line first, then one per I2C controller.  q35: 19 (17, 18, ...);
# pc: 20 (21, 22, 23).  q35 has only 17-19 free, so cezanne's three
# controllers (4 lines) run on pc; on q35 they skip in separate mode.
fch_gsis() {
    if [[ $FCH_LINES = separate ]]; then
        local l; [[ $MACHINE = q35 ]] && l="19,17,18" || l="20,21,22,23"
        echo "$l" | cut -d, -f1-$((1 + FCH_I2C_COUNT))
    else
        [[ $MACHINE = q35 ]] && echo 19 || echo 20
    fi
}

dev_check_available() {
    [[ -r $FCH_SO ]] || { echo "no $FCH_SO (tools/build/b path native:fakefch/Native)"; return 1; }
    [[ -r $FCH_GESTURE ]] || { echo "no gesture script $FCH_GESTURE"; return 1; }
}

dev_prepare() {
    command -v iasl >/dev/null || { echo "iasl not installed"; return 77; }
    local g; g=$(fch_gsis)
    if [[ $FCH_LINES = separate && $(echo "$g" | tr , '\n' | wc -l) -ne $((1 + FCH_I2C_COUNT)) ]]; then
        echo "separate lines: $FCH_PROFILE needs $((1 + FCH_I2C_COUNT)) free GSIs ($MACHINE has $g)"; return 77
    fi
    python3 -I "$FCH_H/gen_ssdt_fch.py" --gsi "$g" --profile "$FCH_PROFILE" --i2c-count "$FCH_I2C_COUNT" \
        --tp-bus "$FCH_TP_BUS" --out "$DEV_DIR" || return 1
    gcc -O2 -Wall -static -o "$DEV_DIR/evcap" "$HID_H/evcap.c" || return 1
    if [[ $MODE = os ]]; then sed 's/^start host\b/start ptp/' "$FCH_GESTURE" >"$DEV_DIR/gesture.txt"
    else cp "$FCH_GESTURE" "$DEV_DIR/gesture.txt"; fi
}

dev_qemu_args() {
    printf '%s\n' -acpitable "file=$DEV_DIR/fakefch-ssdt.aml" -device
    python3 -I -c 'import json,sys
g=[int(x) for x in sys.argv[3].split(",")]
d={"driver":"fsc-platform-model","model":sys.argv[1],"id":"fakefch0","log":sys.argv[4],
   "args":"--gesture " + sys.argv[2] + " --irq-lines " + sys.argv[5] + " " + sys.argv[6],"aux-gsi":g[0]}
for i,v in enumerate(g[1:]): d["aux-gsi%d"%(i+1)]=v
print(json.dumps(d))' "$FCH_SO" "$DEV_DIR/gesture.txt" "$(fch_gsis)" "$DEV_DIR/model.log" "$FCH_LINES" \
        "--i2c-base $FCH_I2C_BASE --i2c-count $FCH_I2C_COUNT --tp-bus $FCH_TP_BUS"
}

dev_kmods() { printf '%s\n' hid hid-multitouch i2c-hid i2c-hid-acpi; }

dev_files() { echo "$DEV_DIR/evcap bin/evcap"; }

dev_linux_check() {
    python3 -I "$FCH_H/verdict_fch.py" --guest-log "$DEV_GUEST_LOG" --dmesg "$DMESG" \
        --model-log "$DEV_DIR/model.log" --json "$DEV_DIR/verdict.json" \
        --i2c-count "$FCH_I2C_COUNT" --lines "$FCH_LINES" >"$DEV_DIR/verdict.txt"
    local rc=$?
    cat "$DEV_DIR/verdict.txt"
    local s; s=$(sed -n 's/^gestures *\(PASS\|FAIL\) *//p' "$DEV_DIR/verdict.txt")
    if [[ $rc = 0 ]]; then echo "amdfch ($FCH_PROFILE, $FCH_LINES irq): amd_gpio + i2c_designware(AMDI0010) + i2c-hid bound, $s"
    else echo "amdfch FAIL: $(grep -E '^[a-z0-9-]+ +FAIL' "$DEV_DIR/verdict.txt" | awk '{print $1}' | paste -sd, -)"; fi
    return $rc
}

# OS mode (track T's drivers): os/amd_fch.fs finds the AMDI0010 controller the
# touchpad's I2cSerialBus names and the AMDI0030 GPIO from the ACPI tables,
# lpss_i2c.fs drives the DW core, i2c_hid.fs the HID-over-I2C PTP; judged
# like the Intel touchpad (fakehid/harness/os_verdict.py: every gesture frame
# through the OS input rings) plus the AMD-specific lines.  The fsc OS idles
# without HLT (no icount time), as in fakehid/multi/touchpad.
dev_os_env() { printf '%s\n' ICOUNT=off POST_READY_MAX=60; }

dev_os_done() { echo '\[TPD\] (status:|touchpad driver not started|no HID|report descriptor read failed)'; }

dev_os_check() {
    grep -aq '\[TPD\]' "$SERIAL_LOG" || { echo "OS has no touchpad driver in this EFI (no [TPD] lines)"; return 77; }
    python3 -I "$HID_H/os_verdict.py" "$SERIAL_LOG" "$DEV_DIR/model.log" --json "$DEV_DIR/os-verdict.json" >"$DEV_DIR/os-verdict.txt"
    local rc=$?
    # the touchpad's controller (_UID = profile's first + tp-bus) and its GPIO pin
    local uid0; [[ $FCH_PROFILE = picasso ]] && uid0=2 || uid0=0
    local want="I2C$((uid0 + FCH_TP_BUS))" amd=PASS
    grep -aqE "\[I2C\] AMD AMDI0010 $want mmio=0x$(printf %08x $((FCH_I2C_BASE + FCH_TP_BUS * 0x1000)))" "$SERIAL_LOG" || amd=FAIL
    grep -aqE '\[AGPIO\] ACPI: AMDI0030 mmio=0xfed81500 gsi=[0-9]+ pin=9\b' "$SERIAL_LOG" || amd=FAIL
    grep -aqE '\[TPD\] irq: .* level .*\(AMD GPIO controller, touchpad on its pin\) routed' "$SERIAL_LOG" || amd=FAIL
    printf '%-9s %s  %s\n' amd $amd "$want at the touchpad's I2cSerialBus, AMDI0030 pin 9 level on the GPIO line" >>"$DEV_DIR/os-verdict.txt"
    [[ $amd = PASS ]] || rc=1
    cat "$DEV_DIR/os-verdict.txt"
    local s; s=$(sed -n 's/^gestures *\(PASS\|FAIL\) *//p' "$DEV_DIR/os-verdict.txt")
    if [[ $rc = 0 ]]; then echo "amdfch OS ($FCH_PROFILE, $FCH_LINES irq): $want + AMD GPIO pin 9, $s"
    else echo "amdfch OS FAIL: $(grep -E '^[a-z0-9-]+ +FAIL' "$DEV_DIR/os-verdict.txt" | awk '{print $1}' | paste -sd, -)"; fi
    return $rc
}

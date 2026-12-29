# shellcheck shell=bash
# acpi: no QEMU device. Compares the OS's AML interpreter (drivers/acpi/acpi_*.fs) with
# Linux: every ACPI namespace device object (Device/Processor/ThermalZone/
# PowerResource) with its _HID and _STA.
# Linux: guest.sh lists /sys/bus/acpi/devices/*/{path,hid,status}.
# OS: the "@ADEV path hid sta" lines of the ACPI service proc.
# In --mode both, the OS check waits for the Linux list and diffs the two:
# same set of paths, same _STA, same _HID (where the device has one; Linux
# shows a synthetic id such as LNXSYBUS otherwise).
# Events: both boots get one ACPI power-button press (QMP system_powerdown,
# sent by inject.py once the guest/the OS service is ready). Linux must count
# it in /sys/firmware/acpi/interrupts/ff_pwr_btn, the OS must log
# "[acpi] event: fixed power button". The GPEs the OS enables at runtime must
# be the ones Linux shows "enabled" (ACPICA: _Lxx/_Exx minus _PRW wake GPEs).
# ACPI_POWEROFF_TEST=1 (harness/acpi/os_test.sh): do not inject a button press.
# Boot with a QMP observer and require a guest shutdown event and clean exit.
dev_qemu_args() {
    local sock="${DEV_SOCK_DIR:-$DEV_DIR}/qmp.sock"
    printf '%s\n' -acpitable "file=$DEV_HOOK_DIR/tz.aml"
    rm -f "$sock"
    if [[ -n "${ACPI_POWEROFF_TEST:-}" ]]; then
        python3 -I "$DEV_HOOK_DIR/inject.py" "$sock" > "$DEV_DIR/inject.log" 2>&1 < /dev/null &
        printf '%s\n' -chardev "socket,id=acpi-qmp,path=$sock,server=on,wait=on,logfile=$DEV_DIR/qmp.log" \
            -mon chardev=acpi-qmp,mode=control
    else
        local marker='ACPI-PWRBTN-READY'
        [[ $MODE = os ]] && marker='[acpi] service ready'
        python3 -I "$DEV_HOOK_DIR/inject.py" "$sock" "$(dirname "$SERIAL_LOG")" "$marker" \
            > "$DEV_DIR/inject.log" 2>&1 < /dev/null &
        printf '%s\n' -qmp "unix:$sock,server=on,wait=off"
    fi
}
dev_kmods() { echo button; echo thermal; echo ac; echo battery; }
# The ACPI service finishes after dispatch; give the event test time.
dev_os_env() { echo POST_READY_MAX=60; }
dev_os_done() { echo '\[acpi\] event: fixed power button'; }
dev_linux_check() {
    grep -q '^ADEV-END' "$DEV_GUEST_LOG" 2>/dev/null || { echo "guest listing missing"; return 1; }
    grep '^ADEV ' "$DEV_GUEST_LOG" | cut -d' ' -f2- | sort > "$DEV_DIR/linux-devs.txt"
    grep '^ATZ ' "$DEV_GUEST_LOG" | while read -r _ p rest; do echo "$p $(printf '%s\n' $rest | sort | tr '\n' ' ')"; done | sort > "$DEV_DIR/linux-tz.txt"
    grep '^APS ' "$DEV_GUEST_LOG" | cut -d' ' -f2- | sort > "$DEV_DIR/linux-ps.txt"
    grep '^AGPE ' "$DEV_GUEST_LOG" | awk '$3 == "enabled" { print $2 }' | sort > "$DEV_DIR/linux-gpes.txt"
    local pb; pb=$(awk '/^APWRBTN/ { print $2 }' "$DEV_GUEST_LOG")
    echo "$pb" > "$DEV_DIR/linux-pwrbtn.txt"
    [[ "${pb:-0}" -gt 0 ]] || { echo "power button press not seen by Linux (ff_pwr_btn=${pb:-?})"; return 1; }
    echo "$(wc -l < "$DEV_DIR/linux-devs.txt") ACPI device objects listed, GPEs enabled: $(tr '\n' ' ' < "$DEV_DIR/linux-gpes.txt")power button seen"
}
dev_os_poweroff_check() {
    local seq status="$(dirname "$SERIAL_LOG")/qemu-exit.txt"
    seq=$(grep -aoE 'quiesce test-ok: done|quiesce test-stuck: no ack within 300 ms|\[acpi\] S5 prepared|\[PWR\] poweroff s5=' "$SERIAL_LOG" | tr '\n' '|')
    if [[ $seq != 'quiesce test-ok: done|quiesce test-stuck: no ack within 300 ms|[acpi] S5 prepared|[PWR] poweroff s5=|' ]] ||
        grep -aqE 'poweroff failed|KERNEL PANIC' "$SERIAL_LOG"; then
        echo "quiesce/poweroff sequence failed: $seq"
        return 1
    fi
    if [[ ! -r $status || $(<"$status") != 0 ]] ||
        ! python3 -I "$DEV_HOOK_DIR/inject.py" --check-shutdown "$DEV_DIR/qmp.log"; then
        echo "QEMU did not exit cleanly after a guest-requested shutdown"
        return 1
    fi
    echo "quiesce + S5 guest poweroff"
}
dev_os_check() {
    if [[ -n "${ACPI_POWEROFF_TEST:-}" ]]; then dev_os_poweroff_check; return; fi
    local run lin t=0
    run=$(dirname "$(dirname "$DEV_DIR")"); lin="$run/linux/$DEV/linux-devs.txt"
    if [[ "${MULTI_MODE:-os}" = both ]]; then
        # The listing is written before the other evidence; wait for the
        # complete phase verdict rather than observing a partially written list.
        while [[ ! -f "$run/linux/results.tsv" && $t -lt 600 ]]; do sleep 2; t=$((t + 2)); done
        if ! awk -F '\t' -v key="linux/$DEV" '$1 == key && $2 == "PASS" { found = 1 } END { exit !found }' "$run/linux/results.tsv" 2>/dev/null; then
            echo "Linux ACPI check did not pass or did not finish"; return 1
        fi
        if [[ ! -s "$lin" || ! -f "$run/linux/$DEV/linux-tz.txt" || ! -f "$run/linux/$DEV/linux-ps.txt" || ! -f "$run/linux/$DEV/linux-gpes.txt" ]]; then
            echo "Linux ACPI comparison evidence missing"; return 1
        fi
    fi
    # OS markers are matched anywhere in a line: other procs' output can share it
    # the last @ADEV line per path is the state (re-listed once the EC is bound)
    grep -ao '@ADEV .*' "$SERIAL_LOG" | tr -d '\r' | cut -d' ' -f2- | awk '{ last[$1] = $0 } END { for (k in last) print last[k] }' | sort > "$DEV_DIR/os-devs.txt"
    [[ -s "$DEV_DIR/os-devs.txt" ]] || { echo "no @ADEV lines from the OS ACPI service: SKIP"; return 77; }
    local n; n=$(wc -l < "$DEV_DIR/os-devs.txt")
    grep -aq '\[acpi\] service ready' "$SERIAL_LOG" || { echo "ACPI service did not finish ($n devices)"; return 1; }
    # the last @GPE line per GPE is its state (a driver may take a GPE later)
    grep -ao '@GPE .*' "$SERIAL_LOG" | tr -d '\r' | awk '{ st[$2] = $5 } END { for (g in st) if (st[g] == "enabled") print g }' | sort > "$DEV_DIR/os-gpes.txt"
    grep -aq '\[acpi\] event: fixed power button' "$SERIAL_LOG" || { echo "OS: no power button event"; return 1; }
    [[ "${MULTI_MODE:-os}" = both ]] || { echo "$n ACPI devices, power button event (no Linux list to compare)"; return 0; }
    grep -ao '@TZ .*' "$SERIAL_LOG" | tr -d '\r' | while read -r _ p rest; do echo "$p $(printf '%s\n' $rest | sort | tr '\n' ' ')"; done | sort > "$DEV_DIR/os-tz.txt"
    if ! diff "$run/linux/$DEV/linux-tz.txt" "$DEV_DIR/os-tz.txt" > "$DEV_DIR/tz-diff.txt"; then
        echo "thermal zones differ: $(grep -c '^[<>]' "$DEV_DIR/tz-diff.txt") line(s), e.g. $(grep -m1 '^[<>]' "$DEV_DIR/tz-diff.txt")"; return 1
    fi
    # power supplies: by ACPI name (BAT0, ADP1); keys present on both sides; the
    # last line per device is its state (re-printed once the EC is bound)
    grep -ao '@\(AC\|BAT\) .*' "$SERIAL_LOG" | tr -d '\r' | awk '{ n = $2; sub(/.*\./, "", n); sub(/_+$/, "", n); $1 = ""; $2 = n; sub(/^ /, ""); last[n] = $0 } END { for (k in last) print last[k] }' | sort > "$DEV_DIR/os-ps.txt"
    if [[ -s "$run/linux/$DEV/linux-ps.txt" || -s "$DEV_DIR/os-ps.txt" ]]; then
        awk 'NR == FNR { for (i = 2; i <= NF; i++) L[$1, i] = $i; LN[$1] = NF; seen[$1] = 1; next }
             { if (!($1 in seen)) { print "only in OS: " $1; bad++; next }
               done[$1] = 1
               for (i = 2; i <= NF; i++) { split($i, kv, "="); k = kv[1]
                   for (j = 2; j <= LN[$1]; j++) { split(L[$1, j], lv, "="); if (lv[1] == k && lv[2] != kv[2]) { print $1 " " k ": OS " kv[2] " Linux " lv[2]; bad++ } } } }
             END { for (p in seen) if (!(p in done)) { print "only in Linux: " p; bad++ }; exit bad > 0 }' \
            "$run/linux/$DEV/linux-ps.txt" "$DEV_DIR/os-ps.txt" > "$DEV_DIR/ps-diff.txt" \
            || { echo "power supplies differ: $(head -n1 "$DEV_DIR/ps-diff.txt")"; return 1; }
    fi
    if ! diff -q "$run/linux/$DEV/linux-gpes.txt" "$DEV_DIR/os-gpes.txt" >/dev/null; then
        echo "enabled GPEs differ: OS $(tr '\n' ' ' < "$DEV_DIR/os-gpes.txt")Linux $(tr '\n' ' ' < "$run/linux/$DEV/linux-gpes.txt")"; return 1
    fi
    # track T's ec hook without the gpu hook gives only the Linux boot a display
    # function at its slot 0e (\_SB_.PCI0.S70_) with an ACPI video bus (by
    # design: the OS has no video driver); not part of the comparison
    local skip='-'
    [[ -d "$DEV_HOOK_DIR/../ec" && ! -d "$DEV_HOOK_DIR/../gpu" ]] && skip='\_SB_.PCI0.S70_'
    awk -v skip="$skip" 'function sk(p) { return skip != "-" && index(p, skip) == 1 }
         NR == FNR { if (sk($1)) next; lh[$1] = $2; ls[$1] = $3; next }
         { if (sk($1)) next
           seen[$1] = 1
           if (!($1 in lh)) { print "only in OS: " $0; bad++; next }
           if ($2 != "-" && lh[$1] !~ /^LNX/ && $2 != lh[$1]) { print "hid " $1 ": OS " $2 " Linux " lh[$1]; bad++ }
           if ($3 != ls[$1] && !($3 == "-" && ls[$1] == "-")) { print "sta " $1 ": OS " $3 " Linux " ls[$1]; bad++ } }
         END { for (p in lh) if (!(p in seen)) { print "only in Linux: " p " " lh[p] " " ls[p]; bad++ }
               exit bad > 0 }' "$lin" "$DEV_DIR/os-devs.txt" > "$DEV_DIR/diff.txt"
    local rc=$?
    head -n 5 "$DEV_DIR/diff.txt"
    if (( rc )); then echo "$(wc -l < "$DEV_DIR/diff.txt") difference(s) vs Linux over $n devices"; return 1; fi
    echo "$n ACPI devices match Linux (path, _HID, _STA); GPEs enabled $(tr '\n' ' ' < "$DEV_DIR/os-gpes.txt")match; $(wc -l < "$DEV_DIR/os-tz.txt") thermal zone(s) match; power button event delivered"
}

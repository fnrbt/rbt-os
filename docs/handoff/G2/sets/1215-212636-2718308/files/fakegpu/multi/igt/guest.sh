#!/bin/sh
# igt (guest): run each list entry, print "[igt] RESULT test@subtest STATUS secs".
mount -t debugfs debugfs /sys/kernel/debug 2>/dev/null
# IGT signals its own process group (spinner children, exit handlers); keep
# this shell (and PID 1 above it) out of it: each test runs in a new session
# (setsid), and stray INT/TERM/HUP here are caught, not fatal.  A handler
# (not '' = ignore) so the tests themselves keep default dispositions.
trap ':' INT TERM HUP QUIT
# No IGT_NO_FORCEWAKE: as on Intel CI, intel_mmio users hold the user forcewake
# (debugfs i915_forcewake_user) and i915_suspend@forcewake can open it.
mkdir -p /tmp /run /var/tmp; export HOME=/tmp
TO=$(cat /etc/igt_timeout 2>/dev/null || echo 120)
# Guest time budget (the harness kills this script at GUEST_TIMEOUT): keep
# RESERVE s for the end-of-list display probe and the dmesg dump, cap each
# test to what is left, and report entries that no longer fit as NOTRUN.
BUDGET=$(cat /etc/igt_budget 2>/dev/null || echo 150); RESERVE=45
# Suspend-safe clock: /bin/monotonic (multi.sh) excludes time spent in S3,
# which under icount jumps /proc/uptime by the whole rtcwake alarm.
gnow() { if [ -x /bin/monotonic ]; then /bin/monotonic; else cut -d. -f1 /proc/uptime; fi; }
T0=$(gnow)
left() { echo $(( BUDGET - RESERVE - ($(gnow) - T0) )); }
# Per-test windows in the kernel log ("igt: begin E" / "igt: end E rc=N"):
# linux_verdict.py --allow-hang FILE makes a GPU hang inside an allow_hang
# entry's window advisory.
kmsg() { echo "$*" >/dev/kmsg 2>/dev/null; }
B=/usr/libexec/igt-gpu-tools
if [ -x /usr/bin/udevadm ]; then
    mkdir -p /run/udev /etc/udev/rules.d
    ln -sf /usr/bin/udevadm /tmp/systemd-udevd
    /tmp/systemd-udevd --daemon >/dev/null 2>&1 && echo "[igt] udevd started"
fi
n=0; while [ ! -e /dev/dri/card0 ] && [ $n -lt 30 ]; do sleep 1; n=$((n + 1)); done
while read -r e; do
    t=${e%%@*}; sub=""; [ "$t" != "$e" ] && sub=${e#*@}
    if [ ! -x "$B/$t" ]; then echo "[igt] RESULT $e MISSING 0"; continue; fi
    l=$(left)
    if [ "$l" -lt 5 ]; then echo "[igt] RESULT $e NOTRUN 0 (guest time budget)"; continue; fi
    to=$TO; [ "$l" -lt "$to" ] && to=$l
    echo "[igt] begin $e"
    echo "@@ctl # igt $e"
    kmsg "igt: begin $e"
    start=$(date +%s)
    if [ -n "$sub" ]; then setsid timeout "$to" "$B/$t" --run-subtest "$sub" >/tmp/igt.out 2>&1 </dev/null; rc=$?
    else setsid timeout "$to" "$B/$t" >/tmp/igt.out 2>&1 </dev/null; rc=$?; fi
    kmsg "igt: end $e rc=$rc"
    sed 's/^/[igt-out] /' /tmp/igt.out
    secs=$(( $(date +%s) - start ))
    # per (dynamic) subtest verdicts
    awk -v t="$t" -v secs="$secs" '
        function st(x) { return x == "SUCCESS" ? "PASS" : (x == "SKIP" ? "SKIP" : (x == "CRASH" ? "CRASH" : "FAIL")) }
        /^Starting subtest: / { cur = substr($0, 19) }
        /^Subtest [^:]*: [A-Z]+/ { n = $0; sub(/^Subtest /, "", n); v = n; sub(/: .*/, "", n); sub(/^[^:]*: /, "", v); sub(/ .*/, "", v)
                                  print "[igt] RESULT " t "@" n " " st(v) " " secs }
        /^Dynamic subtest [^:]*: [A-Z]+/ { n = $0; sub(/^Dynamic subtest /, "", n); v = n; sub(/: .*/, "", n); sub(/^[^:]*: /, "", v); sub(/ .*/, "", v)
                                  print "[igt] RESULT " t "@" cur "@" n " " st(v) " " secs }' /tmp/igt.out >/tmp/igt.res
    cat /tmp/igt.res
    found=0; [ -s /tmp/igt.res ] && found=1
    if [ $found = 0 ]; then
        case $rc in 0) st=PASS ;; 77) st=SKIP ;; 124|143) st=TIMEOUT ;; 129|13[0-9]|1[4-9][0-9]|2[0-9][0-9]) st=CRASH ;; *) st=FAIL ;; esac
        echo "[igt] RESULT $e $st $secs (rc=$rc)"
    elif [ $rc = 124 ] || [ $rc = 143 ]; then
        echo "[igt] RESULT $e TIMEOUT $secs"
    elif [ $rc -gt 128 ] && [ $rc != 98 ]; then
        echo "[igt] RESULT $e CRASH $secs (rc=$rc)"
    fi
done </etc/igt_list
# Leave the display as the canonical probe does (the strict verdict samples it).
if [ -x /bin/drm_kms_probe ]; then
    /bin/drm_kms_probe /dev/dri/card0 -1 &
    n=0; while [ ! -e /kms_ready ] && [ "$n" -lt 30 ]; do sleep 1; n=$((n + 1)); done
    if [ -e /kms_ready ]; then echo "[probe] kms ready: $(cat /kms_ready) after ${n}s"; else echo "[probe] kms not ready after ${n}s"; fi
fi

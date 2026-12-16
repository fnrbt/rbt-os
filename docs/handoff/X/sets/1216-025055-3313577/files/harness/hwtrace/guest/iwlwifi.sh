# Guest sequence for an iwlwifi device: probe + firmware load, interface up,
# scan (no association), interface down, module unload.  Sourced by /init;
# mark() writes a phase marker into the trace.
for m in /mods/*.ko; do
    case "$m" in *-iwlwifi.ko) mark probe-begin ;; esac
    insmod "$m" || echo "insmod $m failed"
done
IF=""
for i in $(seq 1 100); do
    IF=$(ls /sys/class/ieee80211/*/device/net 2>/dev/null | head -1)
    [ -n "$IF" ] && break; sleep 0.1
done
mark probe-done "if=$IF"
sleep 2
mark idle-end
if [ -n "$IF" ]; then
    mark up-begin
    ip link set "$IF" up; rc=$?
    mark up-done "rc=$rc"
    sleep 2
    mark scan-begin
    iw dev "$IF" scan >/tmp/scan.txt 2>&1; rc=$?
    mark scan-done "rc=$rc bss=$(grep -c '^BSS ' /tmp/scan.txt)"
    sleep 1
    mark down-begin
    ip link set "$IF" down
    mark down-done
    sleep 1
fi
mark unload-begin
rmmod iwlmvm; rmmod iwlwifi
mark unload-done

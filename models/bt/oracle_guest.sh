#!/bin/sh
# Guest side of the fakebt Linux oracle (busybox sh), run before bt_guest.sh:
# identity, driver unload/reload and USB de-/re-authorisation.
# After each one btusb must run its whole vendor setup again and the
# controller must answer over HCI.  Prints "[t] NAME OK|FAIL detail".
say() { echo "[t] $*"; }
# bt_verdict.py accepts btusb's unbind-time resubmit message only between these
mark() { echo "<6>fakebt-oracle: unbind $1" >/dev/kmsg; }
wait_for() { n=$2; while [ "$n" -gt 0 ]; do eval "$1" && return 0; sleep 0.5; n=$((n - 1)); done; return 1; }
case $PROFILE in
    ax211) ID=8087:0033; DONE='hci0: Firmware timestamp' ;;
    mt7922) ID=13d3:3584; DONE='hci0: Device setup in' ;;
esac
find_dev() {
    for d in /sys/bus/usb/devices/*; do
        [ -r "$d/idVendor" ] || continue
        [ "$(cat "$d/idVendor"):$(cat "$d/idProduct")" = "$ID" ] && { echo "$d"; return 0; }
    done
    return 1
}
setups() { dmesg | grep -c "$DONE"; }
bound() { D=$(find_dev) && [ "$(basename "$(readlink "$D/$(basename "$D"):1.0/driver")")" = btusb ] && [ -e /sys/class/bluetooth/hci0 ]; }
# address as reported by the kernel management interface
addr() { timeout 10 btmgmt --index 0 info 2>/dev/null | sed -n 's/.*addr \([0-9A-F:]*\) .*/\1/p'; }
ready() {    # ready N: N setups finished and the index answers with its address
    wait_for 'bound' 60 && wait_for "[ \$(setups) -ge $1 ]" 120 && wait_for 'A=$(addr); [ -n "$A" ]' 20
}

if ! ready 1; then say "identity FAIL $ID did not come up: dev=$(find_dev) setups=$(setups)"; exit 1; fi
A0=$A
say "identity OK $ID speed=$(cat "$D/speed") version=$(cat "$D/version" | tr -d ' ') configs=$(cat "$D/bNumConfigurations") interfaces=$(cat "$D/bNumInterfaces" | tr -d ' ') addr=$A0"

# one NAME CMD: run CMD, expect one more complete setup and the same address
one() {
    name=$1; before=$(setups)
    mark begin; eval "$2"; rc=$?; mark end
    if [ $rc != 0 ]; then say "$name FAIL command failed"; return; fi
    if ready $((before + 1)) && [ "$A" = "$A0" ]; then say "$name OK setups=$(setups) addr=$A"
    else say "$name FAIL dev=$(find_dev) setups=$before->$(setups) addr=$A"; fi
}
reload() {
    rmmod btusb || return 1
    [ ! -e /sys/class/bluetooth/hci0 ] || return 1
    insmod /mods/btusb.ko
}
replug() {
    d=$(find_dev)
    echo 0 >"$d/authorized" || return 1
    wait_for '[ ! -e /sys/class/bluetooth/hci0 ]' 20 || return 1
    echo 1 >"$d/authorized"
}
one reload reload
one replug replug
one reload-again reload

# USB selective suspend with the controller powered.  The port suspends 100 ms
# after the last traffic, so a command needs a host resume, and the end of the
# 10.24 s inquiry can only arrive by remote wakeup.  (Not 0 ms: btusb then
# suspends again within 0.5 ms of a resume, before a full-speed interrupt
# endpoint is polled even once, and no event can ever get through.)
PEER=${PEER:-00:1B:DC:0F:00:01}
autosuspend() {
    before=$(setups)
    timeout 10 btmgmt --index 0 power on >/dev/null 2>&1
    echo 100 >"$d/power/autosuspend_delay_ms"; echo auto >"$d/power/control"
    wait_for '[ "$(cat $d/power/runtime_status)" = suspended ]' 20 || { say "autosuspend FAIL never suspended: $(cat "$d/power/runtime_status")"; return; }
    v=$(timeout 10 hcitool -i hci0 cmd 0x04 0x0001 2>&1 | grep -c '01 01 10 00')
    wait_for '[ "$(cat $d/power/runtime_status)" = suspended ]' 20 || { say "autosuspend FAIL not suspended again after a command"; return; }
    s0=$(cat "$d/power/runtime_suspended_time")
    inq=$(timeout 30 hcitool -i hci0 inq --flush 2>&1)
    s1=$(cat "$d/power/runtime_suspended_time")
    if [ "$v" = 1 ] && echo "$inq" | grep -qi "$PEER" && [ $((s1 - s0)) -ge 5000 ] && [ "$(setups)" = "$before" ]
    then say "autosuspend OK command after resume, inquiry completed by remote wakeup, suspended $((s1 - s0)) ms during the inquiry"
    else say "autosuspend FAIL cmd=$v suspended=$((s1 - s0))ms setups=$before->$(setups) inquiry: $(echo "$inq" | tr '\n\t' '  ')"; fi
}
d=$(find_dev)
delay=$(cat "$d/power/autosuspend_delay_ms")
autosuspend
echo on >"$d/power/control"
# btusb turns autosuspend on again at every probe: leave its normal delay
echo "$delay" >"$d/power/autosuspend_delay_ms"

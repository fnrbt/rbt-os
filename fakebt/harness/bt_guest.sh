#!/bin/sh
# fakebt guest checks (busybox sh), run inside the Linux guest after btusb
# is loaded.  Prints "[bt] ..." lines that bt_verdict.py judges.
# Env: PROFILE ax211|mt7922, TESTS (space list: setup power cycle scan lescan
#      pair l2ping hid rfkill suspend suspend-reset ctl), PEER (default radio peer)
PROFILE=${PROFILE:-ax211}
TESTS=${TESTS:-setup power cycle}
PEER=${PEER:-00:1B:DC:0F:00:01}
say() { echo "[bt] $*"; }
until_ok() { local tries=$1; shift; while [ "$tries" -gt 0 ]; do "$@" && return 0; sleep 0.5; tries=$((tries - 1)); done; return 1; }
have_hci() { [ -e /sys/class/bluetooth/hci0 ]; }
setup_done() { dmesg | grep -q -E 'hci0: (Firmware timestamp|Device setup in)'; }
mgmt() {
  sec=$1; shift
  timeout "$sec" btmgmt --index 0 "$@" >/tmp/mgmt.out 2>&1
  rc=$?
  sed 's/^/[bt] mgmt: /' /tmp/mgmt.out
  return "$rc"
}
power_on() { powered || btmgmt --index 0 power on >/dev/null 2>&1; until_ok 20 powered; }
powered() { btmgmt --index 0 info 2>/dev/null | grep -q 'current settings:.*powered'; }
unpowered() { btmgmt --index 0 info 2>/dev/null | grep 'current settings:' | grep -qv 'powered'; }
repower() { powered || { timeout 4 btmgmt --index 0 power on >/dev/null 2>&1 && powered; }; }

# The deadlines are host wall seconds; a wedged guest cannot police itself.
step() {
  case $1 in
    probe|ctl) sec=240 ;;
    scan|lescan|l2ping|pair|hid|audio) sec=90 ;;
    *) sec=60 ;;
  esac
  say "STEP $1 $sec"
}
step probe
until_ok 120 have_hci || { say "FAIL setup: no hci0"; ls /sys/class/bluetooth; exit 1; }
say "hci0 present: $(readlink -f /sys/class/bluetooth/hci0)"
until_ok 120 setup_done || { say "FAIL setup: vendor setup did not finish"; exit 1; }
# Enable SSP, Secure Connections and LE as bluetoothd does. The peer uses
# P-256 pairing, which requires Secure Connections encryption on both hosts.
for setting in ssp sc le bondable; do
  btmgmt --index 0 "$setting" on 2>&1 | sed 's/^/[bt] mgmt: /'
done
for t in $TESTS; do
step "$t"
case $t in
setup)
  if setup_done; then say "OK setup"; fi ;;
power)
  btmgmt --index 0 info 2>&1 | sed 's/^/[bt] info: /'
  btmgmt --index 0 power on 2>&1 | sed 's/^/[bt] mgmt: /'
  if until_ok 20 powered; then say "OK power on"; else say "FAIL power: not powered"; fi
  hciconfig -a hci0 2>&1 | sed 's/^/[bt] hciconfig: /' ;;
cycle)
  btmgmt --index 0 power off 2>&1 | sed 's/^/[bt] mgmt: /'
  if until_ok 20 unpowered && power_on; then say "OK cycle"
  else say "FAIL cycle: off/on did not change the powered state"; fi ;;
scan)    # BR/EDR inquiry with name resolution
  power_on
  mgmt 30 find -b
  if grep -qi "dev_found: $PEER type BR/EDR" /tmp/mgmt.out && grep -q 'name fakebt-peer' /tmp/mgmt.out
  then say "OK scan"; else say "FAIL scan: peer $PEER not found"; fi ;;
lescan)  # LE active scan
  power_on
  mgmt 30 find -l
  if grep -qi "dev_found: $PEER type LE" /tmp/mgmt.out
  then say "OK lescan"; else say "FAIL lescan: peer $PEER not found"; fi ;;
pair)    # SSP just-works, BR/EDR
  power_on
  btmgmt --index 0 bondable on >/dev/null 2>&1
  if mgmt 40 pair -c 3 -t 0 "$PEER" && grep -qi "paired with $PEER" /tmp/mgmt.out
  then say "OK pair"; else say "FAIL pair"; fi ;;
l2ping)
  power_on
  timeout 40 l2ping -c 3 -t 10 "$PEER" 2>&1 | tee /tmp/l2.out | sed 's/^/[bt] l2ping: /'
  if grep -q '3 sent, 3 received' /tmp/l2.out
  then say "OK l2ping"; else say "FAIL l2ping"; fi ;;
hid)     # exercise the bonded peer over Linux L2CAP -> HIDP -> evdev
  power_on
  if timeout 15 hid-oracle "$PROFILE" && timeout 10 hcitool -i hci0 dc "$PEER" &&
     sleep 1 && timeout 15 hid-oracle "$PROFILE"
  then say "OK hid"; else say "FAIL hid"; fi ;;
audio)
  if power_on && timeout 25 sco-oracle; then say "OK audio"; else say "FAIL audio"; fi ;;
rfkill)  # soft block must power the controller down, unblock must allow power on
  power_on
  rfkill list bluetooth 2>&1 | sed 's/^/[bt] rfkill: /'
  if rfkill block bluetooth && until_ok 20 unpowered && rfkill unblock bluetooth && power_on
  then say "OK rfkill"; else say "FAIL rfkill: block/unblock did not change the powered state"; fi ;;
suspend|suspend-reset)
  # With forced HCRST the dongle reprobes; Linux does not carry its power
  # state over to the new instance. Explicitly repower on that test leg.
  resume_power() {
    if [ "$t" = suspend-reset ]; then
      dmesg | grep -q 'root hub lost power or was reset' && until_ok 20 repower
    else until_ok 40 powered; fi
  }
  if power_on && rtcwake -m freeze -s 3 && resume_power &&
     mgmt 30 find -b && grep -qi "dev_found: $PEER" /tmp/mgmt.out
  then say "OK $t"; else say "FAIL $t"; fi ;;
ctl)     # bluetoothd + bluetoothctl: power, BR/EDR discovery and pairing
  # The mgmt test may already have bonded the peer. Start a fresh D-Bus bond
  # instead of letting bluetoothctl report a cached/already-paired device.
  btmgmt --index 0 unpair -t 0 "$PEER" >/dev/null 2>&1
  mkdir -p /run/dbus /var/lib/bluetooth
  dbus-daemon --config-file=/etc/dbus-1/system.conf --fork --nopidfile 2>&1 | sed 's/^/[bt] dbus: /'
  bluetoothd -n >/tmp/bluetoothd.log 2>&1 &
  until_ok 20 sh -c 'bluetoothctl list 2>/dev/null | grep -q Controller' || say "FAIL ctl: no controller via bluetoothd"
  c() { timeout 60 bluetoothctl --agent NoInputNoOutput "$@" 2>&1 | tee -a /tmp/ctl.out | sed 's/^/[bt] ctl: /'; }
  : >/tmp/ctl.out
  c power on
  c --timeout 15 scan bredr
  c pair "$PEER"
  c info "$PEER"
  sed 's/^/[bt] bluetoothd: /' /tmp/bluetoothd.log
  if grep -q "Device $PEER fakebt-peer" /tmp/ctl.out && grep -q 'Pairing successful' /tmp/ctl.out \
     && grep -q 'Paired: yes' /tmp/ctl.out
  then say "OK ctl"; else say "FAIL ctl"; fi ;;
*) say "FAIL $t: unknown test" ;;
esac
done
# Always issue a non-cached command over Linux's raw HCI socket, even with
# a custom test list. The verdict requires its actual Command Complete.
step hci
if power_on; then
  timeout 10 hcitool -i hci0 cmd 0x04 0x0001 2>&1 | sed 's/^/[bt] hci: /'
fi
step done

#!/bin/sh
# fakebt guest checks (busybox sh), run inside the Linux guest after btusb
# is loaded.  Prints "[bt] ..." lines that bt_verdict.py judges.
# Env: PROFILE ax211|mt7922, TESTS (space list: setup power cycle scan lescan
#      pair l2ping rfkill suspend), PEER (the model's default radio peer)
PROFILE=${PROFILE:-ax211}
TESTS=${TESTS:-setup power cycle}
PEER=${PEER:-00:1B:DC:0F:00:01}
say() { echo "[bt] $*"; }
until_ok() { t=$1; shift; while [ $t -gt 0 ]; do "$@" && return 0; sleep 0.5; t=$((t - 1)); done; return 1; }
have_hci() { [ -e /sys/class/bluetooth/hci0 ]; }
setup_done() { dmesg | grep -q -E 'hci0: (Firmware timestamp|Device setup in)'; }
mgmt() { timeout "$1" btmgmt --index 0 $2 2>&1 | tee /tmp/mgmt.out | sed 's/^/[bt] mgmt: /'; }
power_on() { powered || btmgmt --index 0 power on >/dev/null 2>&1; until_ok 20 powered; }
powered() { btmgmt --index 0 info 2>/dev/null | grep -q 'current settings:.*powered'; }

# Per-step deadlines (host wall seconds): before each step the guest prints
# "[bt] STEP <name> <seconds>"; run_bt.sh's watchdog ends the VM when a step
# overruns (a hung suspend cannot police itself).
deadline() { case $1 in probe) echo 240 ;; scan|lescan|l2ping) echo 90 ;; pair) echo 90 ;;
             suspend) echo 60 ;; ctl) echo 240 ;; done) echo 60 ;; *) echo 60 ;; esac; }
step() { echo "[bt] STEP $1 $(deadline $1)"; }
step probe
until_ok 120 have_hci || { say "FAIL setup: no hci0"; ls /sys/class/bluetooth; exit 1; }
say "hci0 present: $(readlink -f /sys/class/bluetooth/hci0)"
until_ok 120 setup_done || say "FAIL setup: vendor setup did not finish"
# What bluetoothd does at startup (the kernel leaves SSP and LE off until
# mgmt Set SSP / Set LE): without it pairing falls back to legacy PIN and LE
# discovery is rejected.
for st in "ssp on" "le on" "bondable on"; do
  btmgmt --index 0 $st 2>&1 | sed 's/^/[bt] mgmt: /'
done
for t in $TESTS; do
step $t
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
  btmgmt --index 0 power on 2>&1 | sed 's/^/[bt] mgmt: /'
  if until_ok 20 powered; then say "OK cycle"; else say "FAIL cycle: not powered after off/on"; fi ;;
scan)    # BR/EDR inquiry with name resolution
  power_on
  mgmt 30 "find -b"
  if grep -qi "dev_found: $PEER type BR/EDR" /tmp/mgmt.out && grep -q 'name fakebt-peer' /tmp/mgmt.out
  then say "OK scan"; else say "FAIL scan: peer $PEER not found"; fi ;;
lescan)  # LE active scan
  power_on
  mgmt 30 "find -l"
  if grep -qi "dev_found: $PEER type LE" /tmp/mgmt.out
  then say "OK lescan"; else say "FAIL lescan: peer $PEER not found"; fi ;;
pair)    # SSP just-works, BR/EDR
  power_on
  btmgmt --index 0 bondable on >/dev/null 2>&1
  mgmt 40 "pair -c 3 -t 0 $PEER"
  if grep -qi "paired with $PEER" /tmp/mgmt.out
  then say "OK pair"; else say "FAIL pair"; fi ;;
l2ping)
  power_on
  timeout 40 l2ping -c 3 -t 10 "$PEER" 2>&1 | tee /tmp/l2.out | sed 's/^/[bt] l2ping: /'
  if grep -q '3 sent, 3 received' /tmp/l2.out
  then say "OK l2ping"; else say "FAIL l2ping"; fi ;;
rfkill)  # soft block must power the controller down, unblock must allow power on
  power_on
  idx=$(basename "$(ls -d /sys/class/bluetooth/hci0/rfkill* 2>/dev/null | head -1)")
  rfkill list bluetooth 2>&1 | sed 's/^/[bt] rfkill: /'
  rfkill block bluetooth
  until_ok 20 sh -c '! btmgmt --index 0 info 2>/dev/null | grep -q "current settings:.*powered"'
  b=$?
  rfkill unblock bluetooth
  if [ -n "$idx" ] && [ $b -eq 0 ] && power_on; then say "OK rfkill"
  else say "FAIL rfkill: idx=$idx blocked_off=$b"; fi ;;
suspend) # s2idle with an RTC wake, then the controller must still be usable
  power_on
  rtcwake -m freeze -s 3 2>&1 | sed 's/^/[bt] rtcwake: /'
  if until_ok 40 powered && mgmt 30 "find -b" && grep -qi "dev_found: $PEER" /tmp/mgmt.out
  then say "OK suspend"; else say "FAIL suspend"; fi ;;
ctl)     # bluetoothd + bluetoothctl: power, scan, pair, connect, info
  mkdir -p /run/dbus /var/lib/bluetooth
  dbus-daemon --config-file=/etc/dbus-1/system.conf --fork --nopidfile 2>&1 | sed 's/^/[bt] dbus: /'
  bluetoothd -n >/tmp/bluetoothd.log 2>&1 &
  until_ok 20 sh -c 'bluetoothctl list 2>/dev/null | grep -q Controller' || say "FAIL ctl: no controller via bluetoothd"
  c() { timeout 60 bluetoothctl --agent NoInputNoOutput "$@" 2>&1 | tee -a /tmp/ctl.out | sed 's/^/[bt] ctl: /'; }
  : >/tmp/ctl.out
  c power on
  c --timeout 15 scan on
  c pair "$PEER"
  c connect "$PEER"
  c info "$PEER"
  sed 's/^/[bt] bluetoothd: /' /tmp/bluetoothd.log
  if grep -q "Device $PEER fakebt-peer" /tmp/ctl.out && grep -q 'Pairing successful' /tmp/ctl.out \
     && grep -q 'Paired: yes' /tmp/ctl.out
  then say "OK ctl"; else say "FAIL ctl"; fi ;;
*) say "FAIL $t: unknown test" ;;
esac
done
step done

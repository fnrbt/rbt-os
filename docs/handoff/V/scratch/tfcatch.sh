#!/usr/bin/env bash
# tfcatch.sh EFI RUNDIR : smp4 NVMe run that pauses on triple fault and dumps all CPUs
V=/home/dave/.cache/tmp/claude-1000/s/403727433924/scratchpad/trackV
EFI=$1; R=$2; rm -rf $R; mkdir -p $R
cp --sparse=always $V/img/full-512.img $R/d.img
(SMP=4 STOP="" NVME=$R/d.img EXTRA="-action reboot=shutdown,shutdown=pause -no-shutdown" $V/run.sh $EFI $R 500 > $R/run.log 2>&1) &
RP=$!
while kill -0 $RP 2>/dev/null; do
  sleep 5
  [ -S $R/mon.sock ] || continue
  st=$(timeout 10 python3 -I $V/tools/mon.py $R/mon.sock "info status" 2>/dev/null)
  if echo "$st" | grep -q "paused\|shutdown"; then
    timeout 30 python3 -I $V/tools/mon.py $R/mon.sock "info registers -a" "x/8gx \$rsp" > $R/tf.txt 2>&1
    echo "PAUSED: dumped $R/tf.txt"
    timeout 10 python3 -I $V/tools/mon.py $R/mon.sock quit >/dev/null 2>&1
    break
  fi
  grep -aq "STOR\] DONE" $R/serial.raw && { echo "completed without fault"; timeout 10 python3 -I $V/tools/mon.py $R/mon.sock quit >/dev/null 2>&1; break; }
done
wait $RP; rm -f $R/d.img

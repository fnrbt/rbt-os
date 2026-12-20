#!/bin/sh
# fakeusb guest checks (busybox sh): run inside the Linux guest after the
# USB host controller and uvcvideo are up.  Prints "[uvc] ..." result lines
# that uvc_verdict.py judges; "@@HOST <cmd>" lines ask the host harness to
# act (ctl commands to the model: cable unplug/plug, privacy shutter), the
# host answers by writing the command's result to the model log only, so the
# guest waits for the effect it can observe itself.
#
# Env: PROFILE c270|b751, TESTS (space list), VID PID (hex, no 0x),
#      HOSTCTL 1 = a host is listening for @@HOST lines (own harness only).
PROFILE=${PROFILE:-c270}
TESTS=${TESTS:-enum formats compliance capture controls unplug suspend audio}
HOSTCTL=${HOSTCTL:-0}
case $PROFILE in
  c270) VID=046d; PID=0825 ;;
  b751) VID=04f2; PID=b751 ;;
esac
say() { echo "[uvc] $*"; }

usbdev() {   # sysfs dir of the camera
  for d in /sys/bus/usb/devices/*; do
    [ -f $d/idVendor ] || continue
    [ "$(cat $d/idVendor)" = $VID ] && [ "$(cat $d/idProduct)" = $PID ] && { echo $d; return 0; }
  done
  return 1
}

# capture nodes of the camera: /dev/videoN whose device is our interface
# and which can capture video (not the metadata node); "IF NODE" per line
nodes() {
  for v in /sys/class/video4linux/video*; do
    [ -e $v/device ] || continue
    p=$(readlink -f $v/device)
    case $p in *"$(basename $(usbdev))":*) ;; *) continue ;; esac
    n=/dev/$(basename $v)
    if v4l2-ctl -d $n --all 2>/dev/null | grep -q 'Device Caps.*' && \
       v4l2-ctl -d $n --all 2>/dev/null | sed -n '/Device Caps/,/^[A-Z]/p' | grep -q 'Video Capture'; then
      echo "$(basename $p | sed 's/.*://') $n"
    fi
  done
}

wait_dev() {   # tries of ~0.5 s guest time each (plus the probing work)
  for i in $(seq 1 ${1:-30}); do
    d=$(usbdev) && [ -n "$(nodes)" ] && return 0
    sleep 0.5
  done
  return 1
}

# Ask the host to act.  Under icount with sleep=off guest time can run far
# ahead of host time, so never rely on a fixed sleep: callers poll for the
# effect they can observe (privacy value, device gone/back) with until_ok.
host() { [ "$HOSTCTL" = 1 ] && echo "@@HOST $*"; }
until_ok() {   # until_ok TRIES CMD...: run CMD every 0.2 s until it succeeds
  t=$1; shift
  while [ $t -gt 0 ]; do "$@" && return 0; sleep 0.2; t=$((t - 1)); done
  return 1
}
priv_is() { [ "$(v4l2-ctl -d $n -C privacy 2>/dev/null | sed 's/.*: *//')" = "$1" ]; }
cam_gone() { ! usbdev >/dev/null && [ ! -e $NODE1 ]; }

wait_dev 80 || { say "FAIL enum: no camera $VID:$PID with a capture node"; ls /sys/bus/usb/devices; exit 1; }
D=$(usbdev)
say "device $D speed=$(cat $D/speed) removable=$(cat $D/removable 2>/dev/null) bcdDevice=$(cat $D/bcdDevice) version=$(cat $D/version) product=$(cat $D/product 2>/dev/null) serial=$(cat $D/serial 2>/dev/null)"
say "port $(readlink -f $D/port 2>/dev/null) connect_type=$(cat $D/port/connect_type 2>/dev/null) acpi=$(cat $D/port/firmware_node/path 2>/dev/null) hc_acpi=$(cat $(readlink -f $D/../..)/firmware_node/path 2>/dev/null)"
nodes | while read i n; do say "node $i $n $(cat /sys/class/video4linux/$(basename $n)/name)"; done
NODE1=$(nodes | head -n1 | cut -d' ' -f2)
NODE2=$(nodes | sed -n 2p | cut -d' ' -f2)

for t in $TESTS; do
case $t in
enum)
  say "OK enum $(nodes | wc -l) capture node(s)" ;;
formats)
  for n in $NODE1 $NODE2; do
    echo "[uvc] formats-begin $n"
    v4l2-ctl -d $n --list-formats-ext
    echo "[uvc] formats-end $n"
  done ;;
compliance)
  for n in $NODE1 $NODE2; do
    echo "[uvc] compliance-begin $n"
    timeout 900 v4l2-compliance -d $n -s 20 2>&1
    echo "[uvc] compliance-end $n rc=$?"
  done ;;
capture)
  if [ -n "${CAPS:-}" ]; then
    # "W H ..." on the first capture node, "@2 FMT W H ..." on the second (IR)
    echo "$CAPS" | tr ',' '\n' | while read c; do
      case "$c" in "@2 "*) uvccap $NODE2 ${c#@2 } ;; *) uvccap $NODE1 $c ;; esac
    done
  elif [ $PROFILE = c270 ]; then
    set -- "YUYV 640 480 30 60" "YUYV 160 120 30 30" "YUYV 1280 720 7 10" "YUYV 352 288 15 20" \
           "MJPG 640 480 30 60" "MJPG 1280 720 30 30" "MJPG 1280 960 30 20" "MJPG 176 144 5 10"
    for c in "$@"; do uvccap $NODE1 $c; done
  else
    set -- "MJPG 1920 1080 30 30" "MJPG 640 480 30 30" "YUYV 640 480 30 30" "YUYV 1280 720 10 10" "YUYV 320 180 30 20"
    for c in "$@"; do uvccap $NODE1 $c; done
    # the IR function has two 640x360 frame descriptors (15 and 30 fps)
    uvccap $NODE2 GREY 640 360 15 15
    uvccap $NODE2 GREY 640 360 30 30
  fi ;;
controls)
  n=$NODE1
  v4l2-ctl -d $n -l 2>&1 | sed 's/^/[uvc] ctl /'
  if [ $PROFILE = c270 ]; then set -- brightness=200 contrast=100 saturation=10 gain=255 power_line_frequency=1 sharpness=7 white_balance_automatic=0 white_balance_temperature=5000 auto_exposure=1 exposure_time_absolute=333
  else set -- brightness=-20 contrast=70 saturation=10 sharpness=80 gamma=140 white_balance_automatic=0 white_balance_temperature=3200 auto_exposure=1 exposure_time_absolute=300; fi
  bad=0
  for kv in "$@"; do
    k=${kv%=*}; v=${kv#*=}
    v4l2-ctl -d $n -c $kv 2>&1 | sed 's/^/[uvc] set /'
    got=$(v4l2-ctl -d $n -C $k 2>/dev/null | sed 's/.*: *//; s/ (.*)$//')
    [ "$got" = "$v" ] || { say "control $k: set $v got '$got'"; bad=1; }
  done
  # out-of-range must be refused by the driver/device
  if [ $PROFILE = c270 ]; then v4l2-ctl -d $n -c brightness=300 >/dev/null 2>&1; fi
  [ $bad = 0 ] && say "OK controls round-trip $#" || say "FAIL controls round-trip"
  if [ $PROFILE = b751 ] && [ "$HOSTCTL" = 1 ]; then
    p0=$(v4l2-ctl -d $n -C privacy 2>/dev/null | sed 's/.*: *//')  # bool: 0/1
    host ctl shutter close
    until_ok 600 priv_is 1
    p1=$(v4l2-ctl -d $n -C privacy 2>/dev/null | sed 's/.*: *//')
    uvccap $n MJPG 640 480 30 5 >/tmp/dark.txt 2>&1; dark=$(grep -c 'counter=-1/-1 BAD' /tmp/dark.txt)
    host ctl shutter open
    until_ok 600 priv_is 0
    p2=$(v4l2-ctl -d $n -C privacy 2>/dev/null | sed 's/.*: *//')
    if [ "$p0$p1$p2" = 010 ] && [ "$dark" -ge 1 ]; then say "OK privacy shutter 0->1->0, dark frames while closed"
    else say "FAIL privacy shutter values $p0 $p1 $p2 dark=$dark"; fi
  fi ;;
unplug)
  [ "$HOSTCTL" = 1 ] || { say "SKIP unplug (no host control)"; continue; }
  for cycle in 1 2; do
    old=$(cat "$(usbdev)/devnum") || { say "FAIL unplug: no original device"; break; }
    : >/tmp/unplug.txt
    uvccap "$NODE1" MJPG 640 480 30 600 >/tmp/unplug.txt 2>&1 &
    cap=$!
    if ! until_ok 100 grep -q '^UVCCAP active$' /tmp/unplug.txt; then
      say "FAIL unplug cycle=$cycle: camera never streamed"
      wait "$cap"
      break
    fi
    host ctl unplug
    until_ok 600 cam_gone
    gone=$?
    wait "$cap"; cap_rc=$?
    tail -n 3 /tmp/unplug.txt | sed 's/^/[uvc] unplug-cap /'
    host ctl plug
    if ! wait_dev 300; then say "FAIL unplug cycle=$cycle: no re-enumeration"; break; fi
    new=$(cat "$(usbdev)/devnum")
    NODE1=$(nodes | head -n1 | cut -d' ' -f2); NODE2=$(nodes | sed -n 2p | cut -d' ' -f2)
    uvccap "$NODE1" YUYV 640 480 30 10 >/tmp/replug.txt 2>&1; r=$?
    tail -n1 /tmp/replug.txt | sed 's/^/[uvc] /'
    if [ "$gone" = 0 ] && [ "$cap_rc" = 3 ] && [ -n "$new" ] && [ "$old" != "$new" ] &&
       grep -q '^UVCCAP frame 0 .* ok$' /tmp/unplug.txt && [ "$r" = 0 ]; then
      say "OK unplug cycle=$cycle dev=$old->$new verified capture interrupted, re-enumerated, streaming again"
    else
      say "FAIL unplug cycle=$cycle dev=$old->$new gone_rc=$gone cap_rc=$cap_rc replug_rc=$r"
      break
    fi
  done ;;
suspend)
  D=$(usbdev)
  echo 200 >$D/power/autosuspend_delay_ms 2>/dev/null
  echo auto >$D/power/control
  sleep 3
  s1=$(cat $D/power/runtime_status)
  uvccap $NODE1 YUYV 640 480 30 10 >/tmp/susp.txt 2>&1; r=$?
  tail -n1 /tmp/susp.txt | sed 's/^/[uvc] /'
  sleep 3
  s2=$(cat $D/power/runtime_status)
  echo on >$D/power/control
  if [ "$s1" = suspended ] && [ $r = 0 ] && [ "$s2" = suspended ]; then say "OK runtime suspend/resume ($s1 -> capture -> $s2)"
  else say "FAIL runtime suspend s1=$s1 capture_rc=$r s2=$s2"; fi ;;
audio)
  [ $PROFILE = c270 ] || continue
  if grep -q . /proc/asound/cards 2>/dev/null; then
    cat /proc/asound/cards | sed 's/^/[uvc] asound /'
    grep -q 'USB-Audio' /proc/asound/cards && say "OK audio snd-usb-audio bound" || say "FAIL audio not bound"
  else say "FAIL audio: no /proc/asound/cards"; fi ;;
esac
done
say "done"

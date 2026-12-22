# headset guest side (busybox sh): the ThinkPad USB-C Dock Gen2 USB Audio
# (UAC2, fakeusb dock-audio) under snd-usb-audio.  Lines for the host:
#   MULTI-HEADSET OK|FAIL|INFO ...
#   @@headset-ctl CMD      host relays CMD to the model (qom-set ctl)
# The model checks every played frame itself ("uac2: playback" lines in its
# log); captures are checked here with uac2pat.
ok() { echo "MULTI-HEADSET OK $*"; }
fail() { echo "MULTI-HEADSET FAIL $*"; }
info() { echo "MULTI-HEADSET INFO $*"; }
C=
i=0
while [ $i -lt 100 ] && [ -z "$C" ]; do
    for d in /proc/asound/card*; do
        [ -r "$d/usbid" ] && [ "$(cat "$d/usbid")" = "17ef:30d1" ] && C=${d#/proc/asound/card}
    done
    [ -z "$C" ] && sleep 0.1
    i=$((i + 1))
done
if [ -z "$C" ]; then
    fail "no ALSA card for 17ef:30d1"
    cat /proc/asound/cards 2>/dev/null | sed 's/^/MULTI-HEADSET INFO cards: /'
    echo "MULTI-HEADSET OK done"
    exit 0
fi
ok "card $C: $(cat /proc/asound/card$C/id) ($(head -n1 /proc/asound/card$C/usbmixer 2>/dev/null))"
for s in /proc/asound/card$C/stream*; do sed "s/^/MULTI-HEADSET INFO $(basename $s): /" "$s"; done
amixer -c "$C" controls 2>&1 | sed 's/^/MULTI-HEADSET INFO ctl: /'
J_OUT=$(amixer -c "$C" controls 2>/dev/null | sed -n "s/.*name='\([^']*Output Jack\)'.*/\1/p" | head -n1)
J_IN=$(amixer -c "$C" controls 2>/dev/null | sed -n "s/.*name='\([^']*Input Jack\)'.*/\1/p" | head -n1)
jack() { amixer -c "$C" cget "iface=CARD,name=$1" 2>/dev/null | sed -n 's/^ *: values=//p'; }
[ -n "$J_OUT" ] && [ -n "$J_IN" ] && ok "jack controls '$J_OUT' + '$J_IN'" || fail "jack controls missing (out '$J_OUT' in '$J_IN')"
[ "$(jack "$J_OUT")" = on ] && [ "$(jack "$J_IN")" = on ] && ok "headset plugged at boot: both jacks on" \
    || fail "boot jack state out=$(jack "$J_OUT") in=$(jack "$J_IN") (want on/on)"

# playback: rate/format per run; the model logs one line per stream
# Periods of rate/10 frames, so every stream is a whole number of periods:
# snd-usb-audio (7.0, low-latency playback) never sends the last partial
# period of a drained stream (usbmon, 44.1 kHz with aplay's default 5513-frame
# period: Linux submitted 351916 bytes = 87979 of the 88200 frames written),
# so a ragged end is Linux's choice and would hide what the device got.
play() {   # FRAMES RATE BITS
    local f=S16_LE
    [ "$3" = 24 ] && f=S24_3LE
    info "play $1 frames $2 Hz $3 bit"
    if uac2pat gen "$1" "$3" | aplay -q -D "hw:$C,0" -f $f -r "$2" -c 2 -t raw \
        --period-size=$(($2 / 10)) --buffer-size=$(($2 * 2 / 5)) 2>/tmp/aplay.err; then
        ok "aplay $2 Hz $3 bit"
    else
        fail "aplay $2 Hz $3 bit: $(head -c 200 /tmp/aplay.err)"
    fi
}
play 96000 48000 16
play 96000 96000 24
play 88200 44100 16

# capture: the mic of the plugged headset
rec() {   # NAME RATE
    rm -f /tmp/cap.raw
    if arecord -q -D "hw:$C,0" -f S16_LE -r "$2" -c 1 -t raw -d 2 /tmp/cap.raw 2>/tmp/arec.err; then
        r=$(uac2pat check /tmp/cap.raw 1) && ok "capture $1 $2 Hz: $r" || fail "capture $1 $2 Hz: $r"
    else
        fail "arecord $2 Hz: $(head -c 200 /tmp/arec.err)"
    fi
}
rec mic 48000
rec mic 44100

# jack: unplug the mic (TRS headphones), then nothing, then the headset again;
# the dock sends an interrupt per terminal, snd-usb-audio re-reads it
jwait() {   # CTL WANT
    local n=0
    while [ $n -lt 30 ] && [ "$(jack "$1")" != "$2" ]; do sleep 0.1; n=$((n + 1)); done
    [ "$(jack "$1")" = "$2" ]
}
echo "@@headset-ctl jack headphone"
jwait "$J_IN" off && [ "$(jack "$J_OUT")" = on ] && ok "jack headphone: mic off, headset on" \
    || fail "jack headphone: in=$(jack "$J_IN") out=$(jack "$J_OUT")"
rm -f /tmp/cap.raw
arecord -q -D "hw:$C,0" -f S16_LE -r 48000 -c 1 -t raw -d 1 /tmp/cap.raw 2>/dev/null
nz=$(od -An -v -tx1 /tmp/cap.raw 2>/dev/null | tr -s ' ' '\n' | grep -vc '^00$\|^$')
[ "$nz" = 0 ] && [ -s /tmp/cap.raw ] && ok "no mic: capture is silence" || fail "no mic: $nz non-zero bytes"
echo "@@headset-ctl jack none"
jwait "$J_OUT" off && ok "jack none: headset off" || fail "jack none: out=$(jack "$J_OUT")"
echo "@@headset-ctl jack headset"
jwait "$J_OUT" on && jwait "$J_IN" on && ok "jack headset: both on" || fail "jack headset: in=$(jack "$J_IN") out=$(jack "$J_OUT")"

# mixer: volume / mute round trips through the feature units
for c in $(amixer -c "$C" controls 2>/dev/null | sed -n "s/.*name='\([^']*\(Volume\|Switch\)\)'.*/\1/p" | tr ' ' '_'); do
    n=$(echo "$c" | tr '_' ' ')
    v=$(amixer -c "$C" cget "name=$n" 2>/dev/null | sed -n 's/^ *: values=//p')
    info "mixer '$n' = $v"
done
# HID: the headset buttons (interface 3, Consumer Control under hid-generic);
# a vol-up press on the model must reach the input device as KEY_VOLUMEUP
# (EV_KEY 0x73) down then up
EV=$(awk '/^N: /{n=$0} /^H: /{if (n ~ /Consumer Control/ && n ~ /Dock Gen2/) for (i=2;i<=NF;i++) if ($i ~ /^event/) {sub("Handlers=","",$i); print $i}}' /proc/bus/input/devices 2>/dev/null | head -n1)
if [ -n "$EV" ] && [ -c "/dev/input/$EV" ]; then
    rm -f /tmp/ev.bin
    cat "/dev/input/$EV" > /tmp/ev.bin &
    EP=$!
    sleep 0.3
    echo "@@headset-ctl button vol-up"
    n=0
    while [ $n -lt 30 ] && [ "$(od -An -v -tx1 /tmp/ev.bin 2>/dev/null | tr -s ' \n' ' ' | grep -o '01 00 73 00 0[01] 00 00 00' | wc -l)" -lt 2 ]; do
        sleep 0.1; n=$((n + 1))
    done
    kill $EP 2>/dev/null
    k=$(od -An -v -tx1 /tmp/ev.bin 2>/dev/null | tr -s ' \n' ' ' | grep -o '01 00 73 00 0[01] 00 00 00' | sed 's/.* \(0[01]\) 00 00 00/\1/' | tr -d '\n ')
    [ "$k" = 0100 ] && ok "HID buttons: $EV vol-up press + release (KEY_VOLUMEUP)" \
        || fail "HID buttons: $EV key events '$k' (want 01 then 00 for KEY_VOLUMEUP)"
else
    fail "HID buttons: no Consumer Control input device for the dock"
fi
echo "MULTI-HEADSET OK done"

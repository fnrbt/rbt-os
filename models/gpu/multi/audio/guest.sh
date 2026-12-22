#!/bin/sh
# audio guest check (busybox sh).  Result lines: MULTI-AUDIO OK|FAIL|INFO ...
failed=0
ok()   { echo "MULTI-AUDIO OK $*"; }
fail() { echo "MULTI-AUDIO FAIL $*"; failed=1; }
info() { echo "MULTI-AUDIO INFO $*"; }
PLAY=1; HOTPLUG=0; LIGHT=0; LINK=0; ANALOG=
[ -r /etc/audio_opts ] && eval "$(cat /etc/audio_opts)"
P=/sys/bus/pci/devices/$DEV_PCI

# PCI identity and driver
info "pci $(cat $P/vendor):$(cat $P/device) rev $(cat $P/revision) class $(cat $P/class) subsys $(cat $P/subsystem_vendor):$(cat $P/subsystem_device)"
# i915 must be bound first; the controller probe completes after it
i=0
C=
while [ $i -lt 120 ] && [ -z "$C" ]; do
    for sc in "$P"/sound/card[0-9]*; do
        card=${sc##*/}
        if [ -e "/proc/asound/$card/codec#2" ]; then
            CARD=${card#card}
            C=/proc/asound/$card
            break
        fi
    done
    [ -n "$C" ] || { sleep 1; i=$((i+1)); }
done
drv=$(basename "$(readlink $P/driver 2>/dev/null)")
[ "$drv" = snd_hda_intel ] && ok "driver snd_hda_intel" || fail "driver '$drv'"
[ -n "$C" ] && ok "codec#2 after ${i}s" || { fail "no codec#2 on $DEV_PCI after ${i}s"; cat /proc/asound/cards; exit 1; }
cat /proc/asound/cards | sed 's/^/MULTI-AUDIO INFO cards: /'
ls "$C" | tr '\n' ' ' | sed "s/^/MULTI-AUDIO INFO card$CARD: /"; echo
vid=$(sed -n 's/^Vendor Id: //p' $C/codec#2)
name=$(sed -n 's/^Codec: //p' $C/codec#2)
info "codec#2 '$name' $vid"
case "$name" in *HDMI*) ok "codec name $name";; *) fail "codec name '$name' (generic fallback?)";; esac
# the HDMI driver binding (snd_hda_codec_intelhdmi), not generic
codec_id="C${CARD}D2"
HW2="/dev/snd/hw$codec_id"
cdrv=$(basename "$(readlink "/sys/bus/hdaudio/devices/hdaudio$codec_id/driver" 2>/dev/null)")
info "hdaudio$codec_id driver '$cdrv'"
echo "@@codec-begin"; cat $C/codec#2; echo "@@codec-end"

info "opts play=$PLAY hotplug=$HOTPLUG light=$LIGHT model-link=$LINK"
present_count() { n=0; for e in $C/eld#2.*; do grep -q '^monitor_present[[:space:]]*1' $e && n=$((n+1)); done; echo $n; }
if [ "$LIGHT" = 1 ]; then
    hdmi_light /dev/dri/card0 >/tmp/light.log 2>&1 &
    LIGHT_PID=$!
    # never leave it holding DRM master for the hooks that run after us
    trap 'kill $LIGHT_PID 2>/dev/null' EXIT TERM INT
    i=0; while [ $i -lt 20 ] && [ "$(present_count)" = 0 ]; do sleep 1; i=$((i+1)); done
    sed 's/^/MULTI-AUDIO INFO /' /tmp/light.log
    [ "$(present_count)" != 0 ] && ok "lit external sink: ELD present after ${i}s" || fail "lit external sink: no ELD after ${i}s"
fi

# ELD per pin/device entry
n=0; present=0
for e in $C/eld#2.*; do
    [ -e "$e" ] || continue
    n=$((n+1))
    mp=$(sed -n 's/^monitor_present[[:space:]]*//p' $e); ev=$(sed -n 's/^eld_valid[[:space:]]*//p' $e)
    if [ "$mp" = 1 ]; then
        present=$((present+1))
        echo "@@eld-begin $(basename $e)"; cat $e; echo "@@eld-end"
        info "$(basename $e) monitor_present=$mp eld_valid=$ev name=$(sed -n 's/^monitor_name[[:space:]]*//p' $e)"
    fi
done
[ $n -eq 36 ] && ok "eld 36 entries (9 pins x 4 devices), $present with a monitor" || fail "eld entries $n (want 36)"

# the codec's own pin view (verbs over hwdep) must agree with i915's (ELD via
# the audio component).  Real i915 sets AUDIO_OUTPUT_ENABLE (pin sense PD) and
# invalidates ELD_VALID (the ELD goes over the component, not the hardware ELD
# buffer), so: PD == monitor_present; if the codec does report ELDV its ELD
# monitor name must match.
if [ -x /bin/hda_pins ] && [ -e "$HW2" ]; then
    hda_pins "$HW2" >/tmp/pins 2>&1
    sed 's/^/MULTI-AUDIO INFO codec /' /tmp/pins
    mism=0; i=0
    while read -r w1 nid pd eldv name rest; do
        e=$C/eld#2.$((i * 4)); i=$((i + 1))
        mp=$(sed -n 's/^monitor_present[[:space:]]*//p' $e)
        hw=0; [ "$pd" = pd=1 ] && hw=1
        sw=0; [ "$mp" = 1 ] && sw=1
        if [ $hw != $sw ]; then
            if [ "$LINK" = 1 ]; then fail "pin $nid: codec says $pd, i915 says monitor_present=$mp"; mism=1
            else info "pin $nid: codec says $pd, i915 says monitor_present=$mp (GPU model has no fakegpu_audio_pin: not checked)"; fi
            continue
        fi
        if [ "$eldv" = eldv=1 ]; then
            mn=$(sed -n 's/^monitor_name[[:space:]]*//p' $e)
            [ "${name#name=}" = "$mn" ] || { fail "pin $nid: codec ELD name '${name#name=}' vs i915 '$mn'"; mism=1; }
        fi
    done </tmp/pins
    [ $mism = 0 ] && [ "$LINK" = 1 ] && ok "codec pin sense agrees with i915 ($(grep -c 'pd=1' /tmp/pins) present, $(grep -c 'eldv=1' /tmp/pins) with hw ELD)"
else
    fail "no hda_pins or $HW2"
fi

# HDMI PCM devices: 9 pins x 4 devices -> dynamic PCMs, first is device 3
pcms=$(grep -c "^0*$CARD-[0-9]*: HDMI" /proc/asound/pcm)
info "hdmi pcms $pcms"
[ "$pcms" -ge 4 ] && ok "hdmi pcms $pcms" || fail "hdmi pcms $pcms"

play_check() {   # $1 = pcm device number
    d=$1; st=$C/pcm${d}p/sub0/status
    # With a monitor the codec checks every frame of the pattern.
    if grep -qs 'monitor_present[[:space:]]*1' "$C"/eld#2.*; then
        info "hdmi-pattern dev $d frames 144000"
        pcmpat gen 144000 | /usr/bin/aplay -D "hw:$CARD,$d" -f S16_LE -r 48000 -c 2 -t raw >"/tmp/aplay.$d" 2>&1 &
    else
        /usr/bin/aplay -D "hw:$CARD,$d" -f S16_LE -r 48000 -c 2 -d 3 -t raw /dev/zero >"/tmp/aplay.$d" 2>&1 &
    fi
    apid=$!
    sleep 1; h1=$(sed -n 's/^hw_ptr[[:space:]]*:[[:space:]]*//p' "$st"); s1=$(sed -n 's/^state:[[:space:]]*//p' "$st")
    sleep 1; h2=$(sed -n 's/^hw_ptr[[:space:]]*:[[:space:]]*//p' "$st")
    rc=0; wait "$apid" || rc=$?
    out=$(tr '\n' ' ' <"/tmp/aplay.$d")
    info "aplay hw:$CARD,$d rc=$rc state=$s1 hw_ptr $h1 -> $h2; $out"
    if [ "$rc" = 0 ] && [ "$s1" = RUNNING ] && [ -n "$h1" ] && [ -n "$h2" ] && [ "$h2" -gt "$h1" ] && \
       ! printf '%s\n' "$out" | grep -qi 'underrun\|xrun\|error'; then
        # 1 s of 48 kHz: the position should move by ~48000 frames
        dl=$((h2 - h1))
        if [ $dl -gt 40000 ] && [ $dl -lt 56000 ]; then ok "playback hw:$CARD,$d hw_ptr +$dl/1s"
        else fail "playback hw:$CARD,$d hw_ptr +$dl in 1s (want ~48000)"; fi
    else
        fail "playback hw:$CARD,$d rc=$rc state=$s1 hw_ptr $h1 -> $h2; $out"
    fi
}

if [ "$PLAY" = 1 ]; then
    if [ ! -x /usr/bin/aplay ]; then
        fail "playback requested but /usr/bin/aplay is missing or not executable"
    else
        dev=$(sed -n "s/^0*$CARD-\([0-9][0-9]*\): HDMI.*/\1/p" /proc/asound/pcm | head -1)
        if [ -n "$dev" ]; then
            play_check "$(expr "$dev" + 0)"
        else
            fail "no HDMI pcm to play"
        fi
    fi
fi

if [ "$HOTPLUG" = 1 ]; then
    pdsnap() { hda_pins "$HW2" 2>/dev/null | grep -c 'pd=1'; }
    snap() { for e in $C/eld#2.*; do printf '%s ' "$(sed -n 's/^monitor_present[[:space:]]*//p' $e)"; done; }
    s0=$(snap)
    p0=$(pdsnap)
    echo "@@ctl unplug"; sleep 5; s1=$(snap); p1=$(pdsnap)
    echo "@@ctl plug"; sleep 8; s2=$(snap); p2=$(pdsnap)
    info "hotplug codec pins with PD: before $p0 unplugged $p1 replugged $p2"
    if [ "$LINK" = 1 ]; then
        [ "$p0" -ge 1 ] && [ "$p1" = 0 ] && [ "$p2" = "$p0" ] && ok "hotplug: codec pin sense follows ($p0/$p1/$p2)" \
            || fail "hotplug: codec pin sense $p0/$p1/$p2 (want N/0/N)"
    fi
    sed 's/^/MULTI-AUDIO INFO /' /tmp/light.log
    info "hotplug monitor_present: before [$s0] unplugged [$s1] replugged [$s2]"
    case "$s0" in
    *1*)
        case "$s1" in *1*) fail "hotplug: still present after unplug";; *) ok "hotplug: unplug clears ELD";; esac
        [ "$s2" = "$s0" ] && ok "hotplug: replug restores ELD" || fail "hotplug: replug [$s2] != before [$s0]" ;;
    *) fail "hotplug: no monitor before unplug (sink EDID without audio?)" ;;
    esac
fi
if [ -n "$ANALOG" ] && [ -r /lib/audio_analog.sh ]; then
    . /lib/audio_analog.sh
fi
[ -n "${LIGHT_PID:-}" ] && { kill $LIGHT_PID 2>/dev/null; wait $LIGHT_PID 2>/dev/null; }
info "runtime pm: controller $(cat $P/power/runtime_status) codec $(cat /sys/bus/hdaudio/devices/hdaudioC0D2/power/runtime_status 2>/dev/null)"
[ "$failed" = 0 ] && ok done
exit "$failed"

# audio guest: analog codec checks (Realtek ALC256 as on System76 darp8);
# sourced by guest.sh (busybox sh; ok/fail/info and $C from guest.sh).
#
# Playback sends the pcmpat pattern; the codec checks every frame and logs
# where it went (speaker / headphone), the host matches those log lines to
# the "@@audio-phase play-*" markers below.  Capture: the codec produces the
# pattern from the selected live mic; pcmpat checks it here, frame by frame.
# Jack changes: "@@audio-jack STATE" lines, relayed by the host over QMP.
A0=$C/codec#0
analog_id="C${CARD}D0"
HW="/dev/snd/hw$analog_id"
if [ ! -e $A0 ]; then fail "analog: no $A0"; return 0; fi
echo "@@codec0-begin"; cat $A0; echo "@@codec0-end"

name=$(sed -n 's/^Codec: //p' $A0)
vid=$(sed -n 's/^Vendor Id: //p' $A0)
ssid=$(sed -n 's/^Subsystem Id: //p' $A0)
drv=$(basename "$(readlink "/sys/bus/hdaudio/devices/hdaudio$analog_id/driver" 2>/dev/null)")
info "analog codec '$name' $vid ssid $ssid driver $drv"
[ "$name" = "Realtek ALC256" ] && [ "$vid" = 0x10ec0256 ] && ok "analog codec Realtek ALC256" \
    || fail "analog codec '$name' $vid"
[ "$ssid" = 0x15587716 ] && ok "analog ssid 0x15587716 (darp8)" || fail "analog ssid $ssid"
[ "$drv" = snd_hda_codec_alc269 ] && ok "analog driver snd_hda_codec_alc269" || fail "analog driver '$drv'"
# the quirk's first fixup: pin 0x19 = headset mic jack, no presence detect.
# Linux keeps fixup pin configs driver-side (the codec still reads back the
# firmware value, as on hardware): sysfs driver_pin_configs
dpc=$(cat "/sys/class/sound/hw$analog_id/driver_pin_configs" 2>/dev/null | tr '\n' ' ')
info "driver_pin_configs: $dpc"
case "$dpc" in *"0x19 0x03a11120"*)
    ok "quirk ALC256_FIXUP_SYSTEM76_MIC_NO_PRESENCE applied (driver pin 0x19 = 0x03a11120)" ;;
*) fail "driver pin 0x19 not 0x03a11120 (quirk not applied): $dpc" ;; esac

ctl() { amixer -q -c "$CARD" cset "name=$1" "$2" 2>&1 | sed 's/^/MULTI-AUDIO INFO amixer: /'; }
cget() { amixer -c "$CARD" cget "${2:-iface=MIXER},name=$1" 2>/dev/null | sed -n 's/^ *: values=//p'; }
hpjack() { cget 'Front Headphone Jack' iface=CARD; }
coef() {   # coef NID IDX -> value (hex)
    hdaverb $HW "$1" 0x5 "$2" "$1" 0xc 0 2>/dev/null | sed -n '2s/.*-> 0x0000//p'
}
# jack STATE: ask the host to plug STATE, then wait (up to 10 s) until Linux
# reports the matching Front Headphone Jack state, then 1 s more for the
# jack callbacks (headset mode) to run
jack() {
    want=on; [ "$1" = none ] && want=off
    echo "@@audio-jack $1"
    i=0; while [ $i -lt 50 ] && [ "$(hpjack)" != $want ]; do sleep 0.2; i=$((i + 1)); done
    sleep 1
    [ "$(hpjack)" = $want ] && ok "jack $1: Front Headphone Jack $want" \
        || fail "jack $1: Front Headphone Jack '$(hpjack)' (want $want)"
}

# unity gain on the capture path so the pattern arrives bit-exact
ctl 'Master Playback Switch' on
ctl 'Speaker Playback Switch' on,on
ctl 'Headphone Playback Switch' on,on
ctl 'Capture Switch' on,on
ctl 'Capture Volume' 23,23          # ADC amp step 0x17 = 0 dB (ofs 0x17)
ctl 'Internal Mic Boost Volume' 0,0
ctl 'Headset Mic Boost Volume' 0,0

play() {   # play PHASE: 2 s of the pattern to the analog PCM
    echo "@@audio-phase play-$1"
    pcmpat gen 96000 | aplay -q -D "hw:$CARD,0" -f S16_LE -r 48000 -c 2 -t raw >/tmp/aplay.a 2>&1
    rc=$?
    [ $rc = 0 ] && ok "analog play-$1 rc=0" || fail "analog play-$1 rc=$rc $(tr '\n' ' ' </tmp/aplay.a)"
}
record() {   # record PHASE SOURCE
    ctl 'Capture Source' "$2"
    echo "@@audio-phase rec-$1"
    arecord -q -D "hw:$CARD,0" -f S16_LE -r 48000 -c 2 -t raw -d 2 /tmp/cap.raw >/tmp/arec.a 2>&1
    rc=$?
    r=$(pcmpat check /tmp/cap.raw)
    prc=$?
    info "analog rec-$1 ($2): rc=$rc $r"
    if [ $rc = 0 ] && [ $prc = 0 ]; then ok "analog rec-$1 pattern exact ($r)"
    else fail "analog rec-$1 rc=$rc $r $(tr '\n' ' ' </tmp/arec.a)"; fi
}

# 1. nothing plugged: speaker; internal mic
[ "$(hpjack)" = off ] && ok "jack: unplugged at boot" || fail "jack: '$(hpjack)' at boot"
play spk
record int 'Internal Mic'

# 2. headphone: jack sense -> auto-mute moves playback to the headphone
jack headphone
play hp
c45=$(coef 0x20 0x45); info "headphone mode coef 0x45=0x$c45"
[ "$c45" = c489 ] && ok "headphone mode (coef 0x45=0xc489)" || fail "headphone mode coef 0x45=0x$c45 (want c489)"

# 3. CTIA headset: selecting the headset mic puts the jack in headset mode;
#    Linux detects the type through coefficient 0x45/0x46
jack none
jack headset
record hs-ctia 'Headset Mic'
c45=$(coef 0x20 0x45); info "CTIA headset coef 0x45=0x$c45"
[ "$c45" = d489 ] && ok "headset type CTIA (coef 0x45=0xd489)" || fail "CTIA headset coef 0x45=0x$c45 (want d489)"

# 4. OMTP headset
ctl 'Capture Source' 'Internal Mic'
jack none
jack headset-omtp
record hs-omtp 'Headset Mic'
c45=$(coef 0x20 0x45); info "OMTP headset coef 0x45=0x$c45"
[ "$c45" = e489 ] && ok "headset type OMTP (coef 0x45=0xe489)" || fail "OMTP headset coef 0x45=0x$c45 (want e489)"

# 5. unplug again: back to the speaker
ctl 'Capture Source' 'Internal Mic'
jack none
play spk2

# 6. plug while the controller is runtime-suspended: the link is in reset, so
#    the codec can't send an unsolicited response; it signals a wake instead
#    (STATESTS, PME) and Linux re-reads the jack on resume.  power_save 1 s.
ps=/sys/module/snd_hda_intel/parameters/power_save
rt=/sys/bus/pci/devices/0000:00:1f.3/power/runtime_status
info "power_save was $(cat $ps)"; echo 1 > $ps
i=0; while [ $i -lt 100 ] && [ "$(cat $rt)" != suspended ]; do sleep 0.2; i=$((i + 1)); done
if [ "$(cat $rt)" = suspended ]; then
    ok "controller runtime-suspended (link reset) after idle"
    jack headphone
    info "controller after the plug: $(cat $rt)"
    jack none
else
    fail "controller not runtime-suspended after 20 s idle (power_save 1): $(cat $rt)"
fi
echo "@@audio-phase end"

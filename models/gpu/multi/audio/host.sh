# shellcheck shell=bash
# audio: Intel display audio (HDMI/DP) on the emulated Alder Lake PC.
# Adds the PCH HD Audio controller at 00:1f.3 (intel-hda-adl, ADL-S 8086:7ad0
# or ADL-P 8086:51c8) with the iDisp codec at address 2 (hda-intel-hdmi,
# "Alderlake HDMI" 0x80862815 / "Alderlake-P HDMI" 0x8086281c).  The codec
# reads the display engine's audio state from the GPU model (fsc-intel-gpu at
# 02.0, export fakegpu_audio_pin), so pair it with a GPU hook:
#   harness/multi/multi.sh --mode linux gpu audio
#   harness/multi/multi.sh --mode linux igt:kms_hdmi_inject@inject-audio,sink=hdmi:1920x1080 audio
# On q35 the ICH9 SMBus sits at 1f.3; as on Intel PCHs since SPT it moves to
# 1f.4 (machine property smbus-function=4).
#   DEV_ARG = [platform=adl-s|adl-p][,play=0][,hotplug=1]
#     play=0     skip the aplay playback check (otherwise aplay is required)
#     hotplug=1  the guest asks the host to unplug/replug the external sink
#                ("@@ctl" lines; needs the GPU hook's ctl relay, e.g. igt:...,ctl=qmp)
#                and checks that the ELD follows (implies light=1)
#     light=1    run hdmi_light in the guest: a minimal compositor that lights
#                each connected HDMI/DP connector and turns it off on unplug
#                (i915 only enables display audio on an active pipe)
#     analog=alc256  also the analog codec at address 0: Realtek ALC256 as on
#                the System76 Darter Pro darp8 (Clevo NS50PU, ADL-P): the
#                controller gets darp8's identity (class 0x040300, subsystem
#                1558:7716, as coreboot's devicetree sets for every PCH
#                function), the codec SSID 0x15587716 selects the Linux quirk
#                ALC256_FIXUP_SYSTEM76_MIC_NO_PRESENCE -> headset mode.
#                Implies platform=adl-p.  The guest plays/records the pcmpat
#                pattern (checked by the codec / the guest), and toggles the
#                combo jack through QMP ("@@audio-jack STATE" console lines,
#                relayed as qom-set alc0 jack STATE).
#     display=1  (OS mode) a display sink with audio is connected (pair with a
#                GPU seed that lights HDMI/DP, e.g. gpu:edp1024_hdmi1920x1080):
#                the OS display driver enables audio and sends the ELD, the
#                OS audio driver plays the pattern to it, the iDisp codec
#                checks every frame (os_check.py display rules)
#     debug=N    codec trace level (QEMU stderr; 1 = streams, 2 = + verbs)
# Linux: snd_hda_intel binds and binds the i915 audio component, the codec
# probes with the right vendor ID, codec#2 matches a real ADL codec dump,
# eld#2.* exist (one per pin/device), HDMI playback runs (hw_ptr advances,
# no xrun), dmesg has no snd_hda errors.
DEV_SLOT=1f.3
DEV_KSITE='snd_hda|hdaudio|snd-hda|sound/hda'

AUDIO_PLATFORM=adl-s; AUDIO_PLAY=1; AUDIO_HOTPLUG=0; AUDIO_LIGHT=0; AUDIO_DEBUG=0; AUDIO_ANALOG=; AUDIO_DISPLAY=0
IFS=',' read -r -a _akv <<<"${DEV_ARG:-}"
for _x in "${_akv[@]}"; do
    case $_x in
        platform=*) AUDIO_PLATFORM=${_x#*=} ;;
        play=*) AUDIO_PLAY=${_x#*=} ;;
        hotplug=*) AUDIO_HOTPLUG=${_x#*=} ;;
        light=*) AUDIO_LIGHT=${_x#*=} ;;
        debug=*) AUDIO_DEBUG=${_x#*=} ;;
        analog=*) AUDIO_ANALOG=${_x#*=} ;;
        display=*) AUDIO_DISPLAY=${_x#*=} ;;
    esac
done
[[ $AUDIO_HOTPLUG = 1 ]] && AUDIO_LIGHT=1
[[ -n $AUDIO_ANALOG ]] && AUDIO_PLATFORM=adl-p

# ADL-P (with the analog tools and ALSA files) needs more than the default
# guest RAM for its initramfs (r17: "write error" unpacking at 1 GiB)
dev_memory() { [[ $AUDIO_PLATFORM = adl-p ]] && echo 2048; return 0; }

dev_check_available() {
    [[ $MACHINE = q35 ]] || { echo "audio: q35 only (the PCH HDA lives at 1f.3)"; return 1; }
}

dev_qemu_args() {
    local pch=s var=adl-s
    [[ $AUDIO_PLATFORM = adl-p ]] && { pch=p; var=adl-p; }
    printf '%s\n' -machine smbus-function=4
    local ident=""
    # darp8: coreboot devicetree "subsystemid 0x1558 0x7716 inherit"; the
    # collector shows the HDA as class 0x040300
    [[ $AUDIO_ANALOG = alc256 ]] && ident=',"class-code":262912,"subsystem-vendor-id":5464,"subsystem-id":30486'
    printf '%s\n' -device "{\"driver\":\"intel-hda-adl\",\"id\":\"hda0\",\"addr\":\"$DEV_ADDR\",\"pch\":\"$pch\"$ident}"
    if [[ $AUDIO_ANALOG = alc256 ]]; then
        printf '%s\n' -device "{\"driver\":\"hda-realtek-alc\",\"id\":\"alc0\",\"bus\":\"hda0.0\",\"cad\":0,\"debug\":$AUDIO_DEBUG}"
        printf '%s\n' -qmp "unix:${DEV_SOCK_DIR:-$DEV_DIR}/audio-qmp.sock,server=on,wait=off"
    fi
    printf '%s\n' -device "{\"driver\":\"hda-intel-hdmi\",\"bus\":\"hda0.0\",\"cad\":2,\"variant\":\"$var\",\"debug\":$AUDIO_DEBUG}"
}

# Background relay: console "@@audio-jack STATE" -> qom-set alc0 jack STATE
# (the host plays the person plugging a headset in); log in jack.log.
audio_jack_watch() {
    rm -f "${DEV_SOCK_DIR:-$DEV_DIR}/audio-qmp.sock"; : >"$DEV_DIR/jack.log"
    SOCK="${DEV_SOCK_DIR:-$DEV_DIR}/audio-qmp.sock" PY="$DEV_HOOK_DIR/audio_qmp.py" JL="$DEV_DIR/jack.log" \
    LOG="${SERIAL_LOG%.log}.raw" T="$(( ${TIMEOUT:-300} + 120 ))" setsid bash -c '
        timeout "$T" tail -n +1 -F "$LOG" 2>/dev/null | while IFS= read -r l; do
            l=${l%$'"'"'\r'"'"'}
            case "$l" in
                "@@audio-jack "*)
                    st=${l#@@audio-jack }
                    echo "$(date +%T.%N) $(python3 -I "$PY" "$SOCK" /machine/peripheral/alc0 jack "$st" 2>&1)" >>"$JL" ;;
                *"MULTI-AUDIO OK done"*|*"[HDA] TEST "*) pkill -P $$ timeout 2>/dev/null; exit 0 ;;
            esac
        done' </dev/null >/dev/null 2>&1 &
}

# codec driver first, so it is there when the controller enumerates codecs
dev_kmods() {
    [[ $MODE = linux ]] || return 0
    printf '%s\n' snd_hda_codec_intelhdmi
    [[ $AUDIO_ANALOG = alc256 ]] && printf '%s\n' snd_hda_codec_alc269
    printf '%s\n' snd_hda_intel
}

dev_prepare() {
    # asked for audio but the QEMU lacks the devices: a FAIL, not a SKIP
    local devs; devs=$("$QEMU_BIN" -device help 2>/dev/null)
    [[ $devs == *'"intel-hda-adl"'* && $devs == *'"hda-intel-hdmi"'* ]] \
        || { echo "audio: $QEMU_BIN has no intel-hda-adl / hda-intel-hdmi"; return 1; }
    if [[ $AUDIO_ANALOG = alc256 ]]; then
        [[ $devs == *'"hda-realtek-alc"'* ]] || { echo "audio: $QEMU_BIN has no hda-realtek-alc"; return 1; }
    elif [[ -n $AUDIO_ANALOG ]]; then
        echo "audio: analog=$AUDIO_ANALOG unknown (alc256)"; return 1
    fi
    [[ $AUDIO_ANALOG = alc256 ]] && audio_jack_watch
    [[ $MODE = linux ]] || return 0
    if [[ $AUDIO_PLAY = 1 ]] && ! type -P aplay >/dev/null; then
        echo "audio: playback requires host aplay (use play=0 to skip playback)"
        return 1
    fi
    local t
    for t in hda_pins hdmi_light hdaverb pcmpat; do
        gcc -O2 -Wall -static -o "$DEV_DIR/$t" "$DEV_HOOK_DIR/$t.c" || return 1
    done
    return 0
}

dev_files() {
    [[ $MODE = linux ]] || return 0
    echo "$DEV_DIR/hda_pins bin/hda_pins"
    echo "$DEV_DIR/hdmi_light bin/hdmi_light"
    echo "$DEV_DIR/hdaverb bin/hdaverb"
    echo "$DEV_DIR/pcmpat bin/pcmpat"
    # link=1: the GPU model exports the display-audio state the codec reads
    local link=0 so=${GPU_MODEL_SO:-$ROOT/models/gpu/Native/bin/Release/net10.0/linux-x64/publish/libfakegpu_model.so}
    [[ $(nm -D "$so" 2>/dev/null) == *' fakegpu_audio_pin'* ]] && link=1   # (no pipe: pipefail + grep -q)
    printf 'PLAY=%s HOTPLUG=%s LIGHT=%s LINK=%s ANALOG=%s\n' "$AUDIO_PLAY" "$AUDIO_HOTPLUG" "$AUDIO_LIGHT" "$link" "$AUDIO_ANALOG" >"$DEV_DIR/opts"
    echo "$DEV_DIR/opts etc/audio_opts"
    echo "$DEV_HOOK_DIR/analog.sh lib/audio_analog.sh"
    if [[ $AUDIO_PLAY = 1 ]]; then
        local b l
        b=$(type -P aplay) || return 1
        echo "$b usr/bin/aplay"
        echo "$b usr/bin/arecord"          # aplay picks its mode from argv[0]
        local m; m=$(command -v amixer) && echo "$m usr/bin/amixer"
        { ldd "$b"; [[ -n $m ]] && ldd "$m"; } | awk '/=>/ {print $3} /ld-linux/ {print $1}' | sort -u | while read -r l; do
            [[ -r "$l" ]] && echo "$l ${l#/}"
        done
        (cd /usr/share/alsa && find alsa.conf alsa.conf.d pcm cards ctl -type f) | while read -r l; do
            echo "/usr/share/alsa/$l usr/share/alsa/$l"
        done
    fi
}

dev_linux_check() {
    local bad=0 l guest_end
    grep -a 'hda-intel-hdmi\|intel-hda' "$QEMU_STDERR" >"$DEV_DIR/backend.log" 2>/dev/null
    grep -a '^MULTI-AUDIO' "$DEV_GUEST_LOG" >"$DEV_DIR/results.txt" 2>/dev/null
    grep -aE 'snd_hda|hdaudio|HDA Intel' "$DMESG" >"$DEV_DIR/dmesg-audio.txt" 2>/dev/null
    while read -r l; do echo "$l"; done < <(grep -a '^MULTI-AUDIO FAIL' "$DEV_GUEST_LOG")
    grep -aq '^MULTI-AUDIO FAIL' "$DEV_GUEST_LOG" && bad=1
    grep -aFxq 'MULTI-AUDIO OK done' "$DEV_GUEST_LOG" || { echo "guest: no successful audio completion"; bad=1; }
    guest_end=$(tail -n 1 "$DEV_GUEST_LOG" 2>/dev/null)
    if [[ $guest_end != "@@multi end $DEV rc=0" ]]; then
        echo "guest: no successful exit (${guest_end:-no end marker})"
        bad=1
    fi
    if [[ $AUDIO_PLAY = 1 ]] && ! grep -aEq '^MULTI-AUDIO OK playback hw:[0-9]+,[0-9]+ hw_ptr \+[0-9]+/1s$' "$DEV_GUEST_LOG"; then
        echo "guest: no successful HDMI playback"
        bad=1
    fi
    # kernel side: any snd_hda error / warning line is a failure
    if grep -aEi '(snd_hda|hdaudio|hda[-_]intel).*(error|fail|timeout|unexpected|no response|spurious|bad|invalid|azx_get_response|refused|unstable)' "$DMESG" \
        | grep -v 'set audio clock frequency' >"$DEV_DIR/dmesg-bad.txt"; then
        echo "dmesg: $(wc -l <"$DEV_DIR/dmesg-bad.txt") snd_hda problem line(s), e.g. $(head -1 "$DEV_DIR/dmesg-bad.txt" | cut -c1-160)"
        bad=1
    fi
    if ! python3 -I "$DEV_HOOK_DIR/codec_cmp.py" "$DEV_GUEST_LOG" "$DEV_HOOK_DIR/ref_codec_$AUDIO_PLATFORM.txt" \
            "$DEV_DIR/codec-diff.txt" >"$DEV_DIR/codec-cmp.txt" 2>&1; then
        cat "$DEV_DIR/codec-cmp.txt"; bad=1
    fi
    grep -aEq 'bound 0000:00:02.0 \(ops [a-z0-9_]*audio_component_bind_ops' "$DMESG" \
        || { echo "dmesg: no i915 audio component binding"; bad=1; }
    # pattern played to a monitor: every frame reached the sink, with the audio infoframe
    if grep -aq '^MULTI-AUDIO INFO hdmi-pattern' "$DEV_GUEST_LOG"; then
        if ! python3 -I "$DEV_HOOK_DIR/hdmi_check.py" "$DEV_GUEST_LOG" "$QEMU_STDERR" >"$DEV_DIR/hdmi-check.txt" 2>&1; then
            grep -v '^OK ' "$DEV_DIR/hdmi-check.txt"; bad=1
        fi
    fi
    if [[ $AUDIO_ANALOG = alc256 ]]; then
        if ! python3 -I "$DEV_HOOK_DIR/analog_check.py" "$DEV_GUEST_LOG" "$QEMU_STDERR" "$DMESG" \
                "$DEV_DIR/jack.log" >"$DEV_DIR/analog-check.txt" 2>&1; then
            grep -v '^OK ' "$DEV_DIR/analog-check.txt"; bad=1
        fi
    fi
    if (( bad )); then echo "audio FAIL"; return 1; fi
    echo "audio OK: $(grep -c '^MULTI-AUDIO OK' "$DEV_DIR/results.txt") checks ($(grep -a '^MULTI-AUDIO OK eld' "$DEV_GUEST_LOG" | head -1 | cut -c17-80))"
}

# OS mode: drivers/audio/hda.fs (controller-owner proc) + harness/probes/hda_test.fs (test client).
# Needs analog=alc256 and/or display=1: the client plays/records the pattern on the analog
# codec, the codec model judges what arrived.  The client finishes after
# "[fsc] Ready."
dev_os_qemu_args() {
    dev_qemu_args
    printf '%s\n' -fw_cfg name=opt/fsc/hdatest,string=1
    if [[ $AUDIO_ANALOG = alc256 ]]; then printf '%s\n' -fw_cfg name=opt/fsc/audio-sync,string=1; fi
}
dev_os_done() { echo '\[HDA\] TEST (PASS|FAIL)'; }
# as fakenic: under icount the OS's PAUSE spins crawl virtual time
dev_os_env() { printf '%s\n' ICOUNT=off POST_READY_MAX=60; }
dev_os_check() {
    grep -a '\[HDA\]' "$SERIAL_LOG" | tr -d '\r' >"$DEV_DIR/os-hda.log"
    [[ -s "$DEV_DIR/os-hda.log" ]] || { echo "no fsc OS HDA driver output"; return 1; }
    local what=""
    [[ $AUDIO_ANALOG = alc256 ]] && what=analog
    [[ $AUDIO_DISPLAY = 1 ]] && what=${what:+both}; [[ $AUDIO_DISPLAY = 1 && -z $what ]] && what=display
    [[ -n $what ]] || { echo "audio OS check needs analog=alc256 and/or display=1"; return 77; }
    grep -a 'hda-realtek-alc\|hda-intel-hdmi\|intel-hda' "$QEMU_STDERR" >"$DEV_DIR/backend.log" 2>/dev/null
    grep -a '\[AUDIO\]' "$SERIAL_LOG" | tr -d '\r' >>"$DEV_DIR/os-hda.log"
    if ! python3 -I "$DEV_HOOK_DIR/os_check.py" "$SERIAL_LOG" "$QEMU_STDERR" "$DEV_DIR/jack.log" "$what" \
            >"$DEV_DIR/os-check.txt" 2>&1; then
        grep -v '^OK ' "$DEV_DIR/os-check.txt"; echo "audio OS FAIL"; return 1
    fi
    echo "audio OS OK ($what): $(grep -c '^OK' "$DEV_DIR/os-check.txt") checks; $(grep -a 'play spk\|play hdmi' "$DEV_DIR/os-hda.log" | head -1 | cut -c7-120)"
}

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
#     play=0     skip the aplay playback check
#     hotplug=1  the guest asks the host to unplug/replug the external sink
#                ("@@ctl" lines; needs the GPU hook's ctl relay, e.g. igt:...,ctl=qmp)
#                and checks that the ELD follows (implies light=1)
#     light=1    run hdmi_light in the guest: a minimal compositor that lights
#                each connected HDMI/DP connector and turns it off on unplug
#                (i915 only enables display audio on an active pipe)
#     debug=N    codec trace level (QEMU stderr; 1 = streams, 2 = + verbs)
# Linux: snd_hda_intel binds and binds the i915 audio component, the codec
# probes with the right vendor ID, codec#2 matches a real ADL codec dump,
# eld#2.* exist (one per pin/device), HDMI playback runs (hw_ptr advances,
# no xrun), dmesg has no snd_hda errors.
DEV_SLOT=1f.3
DEV_KSITE='snd_hda|hdaudio|snd-hda|sound/hda'

AUDIO_PLATFORM=adl-s; AUDIO_PLAY=1; AUDIO_HOTPLUG=0; AUDIO_LIGHT=0; AUDIO_DEBUG=0
IFS=',' read -r -a _akv <<<"${DEV_ARG:-}"
for _x in "${_akv[@]}"; do
    case $_x in
        platform=*) AUDIO_PLATFORM=${_x#*=} ;;
        play=*) AUDIO_PLAY=${_x#*=} ;;
        hotplug=*) AUDIO_HOTPLUG=${_x#*=} ;;
        light=*) AUDIO_LIGHT=${_x#*=} ;;
        debug=*) AUDIO_DEBUG=${_x#*=} ;;
    esac
done
[[ $AUDIO_HOTPLUG = 1 ]] && AUDIO_LIGHT=1

dev_check_available() {
    [[ $MACHINE = q35 ]] || { echo "audio: q35 only (the PCH HDA lives at 1f.3)"; return 1; }
}

dev_qemu_args() {
    local pch=s var=adl-s
    [[ $AUDIO_PLATFORM = adl-p ]] && { pch=p; var=adl-p; }
    printf '%s\n' -machine smbus-function=4
    printf '%s\n' -device "{\"driver\":\"intel-hda-adl\",\"id\":\"hda0\",\"addr\":\"$DEV_ADDR\",\"pch\":\"$pch\"}"
    printf '%s\n' -device "{\"driver\":\"hda-intel-hdmi\",\"bus\":\"hda0.0\",\"cad\":2,\"variant\":\"$var\",\"debug\":$AUDIO_DEBUG}"
}

# codec driver first, so it is there when the controller enumerates codecs
dev_kmods() { [[ $MODE = linux ]] && printf '%s\n' snd_hda_codec_intelhdmi snd_hda_intel; return 0; }

dev_prepare() {
    # asked for audio but the QEMU lacks the devices: a FAIL, not a SKIP
    local devs; devs=$("$QEMU_BIN" -device help 2>/dev/null)
    [[ $devs == *'"intel-hda-adl"'* && $devs == *'"hda-intel-hdmi"'* ]] \
        || { echo "audio: $QEMU_BIN has no intel-hda-adl / hda-intel-hdmi"; return 1; }
    [[ $MODE = linux ]] || return 0
    gcc -O2 -Wall -static -o "$DEV_DIR/hda_pins" "$DEV_HOOK_DIR/hda_pins.c" || return 1
    gcc -O2 -Wall -static -o "$DEV_DIR/hdmi_light" "$DEV_HOOK_DIR/hdmi_light.c" || return 1
}

dev_files() {
    [[ $MODE = linux ]] || return 0
    echo "$DEV_DIR/hda_pins bin/hda_pins"
    echo "$DEV_DIR/hdmi_light bin/hdmi_light"
    # link=1: the GPU model exports the display-audio state the codec reads
    local link=0 so=${GPU_MODEL_SO:-$ROOT/fakegpu/Native/bin/Release/net10.0/linux-x64/publish/libfakegpu_model.so}
    [[ $(nm -D "$so" 2>/dev/null) == *' fakegpu_audio_pin'* ]] && link=1   # (no pipe: pipefail + grep -q)
    printf 'PLAY=%s HOTPLUG=%s LIGHT=%s LINK=%s\n' "$AUDIO_PLAY" "$AUDIO_HOTPLUG" "$AUDIO_LIGHT" "$link" >"$DEV_DIR/opts"
    echo "$DEV_DIR/opts etc/audio_opts"
    if [[ $AUDIO_PLAY = 1 ]]; then
        local b l
        b=$(command -v aplay) || return 0
        echo "$b usr/bin/aplay"
        ldd "$b" | awk '/=>/ {print $3} /ld-linux/ {print $1}' | while read -r l; do
            [[ -r "$l" ]] && echo "$l ${l#/}"
        done
        (cd /usr/share/alsa && find alsa.conf alsa.conf.d pcm cards -type f) | while read -r l; do
            echo "/usr/share/alsa/$l usr/share/alsa/$l"
        done
    fi
}

dev_linux_check() {
    local bad=0 l
    grep -a 'hda-intel-hdmi\|intel-hda' "$QEMU_STDERR" >"$DEV_DIR/backend.log" 2>/dev/null
    grep -a '^MULTI-AUDIO' "$DEV_GUEST_LOG" >"$DEV_DIR/results.txt" 2>/dev/null
    grep -aE 'snd_hda|hdaudio|HDA Intel' "$DMESG" >"$DEV_DIR/dmesg-audio.txt" 2>/dev/null
    while read -r l; do echo "$l"; done < <(grep -a '^MULTI-AUDIO FAIL' "$DEV_GUEST_LOG")
    grep -aq '^MULTI-AUDIO FAIL' "$DEV_GUEST_LOG" && bad=1
    grep -aq '^MULTI-AUDIO OK done' "$DEV_GUEST_LOG" || { echo "guest: did not finish"; bad=1; }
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
    if (( bad )); then echo "audio FAIL"; return 1; fi
    echo "audio OK: $(grep -c '^MULTI-AUDIO OK' "$DEV_DIR/results.txt") checks ($(grep -a '^MULTI-AUDIO OK eld' "$DEV_GUEST_LOG" | head -1 | cut -c17-80))"
}

dev_os_check() { echo "audio: no OS driver yet"; return 77; }

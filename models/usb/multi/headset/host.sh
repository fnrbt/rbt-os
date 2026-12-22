# shellcheck shell=bash
# headset: a USB Audio Class 2 headset jack -- the audio function of the
# Lenovo ThinkPad USB-C Dock Gen2 (17ef:30d1, full speed; fakeusb profile
# dock-audio, Core/Uac2.fs) with a TRRS headset plugged in, on its own xHCI
# at 00:0d.0 (the ADL TCSS xHCI, where a USB-C dock attaches; the webcam hook
# uses the same slot, so the two do not run together).
# Linux: snd-usb-audio binds it with a clean dmesg; playback at 48 kHz/16 bit,
# 96 kHz/24 bit and 44.1 kHz/16 bit is checked frame by frame by the model;
# mic capture at 48 and 44.1 kHz is checked in the guest (uac2pat); the jack
# (headset -> headphone -> none -> headset) is driven on the model over QMP
# and must reach the ALSA jack controls through the dock's interrupt
# endpoint; judged by models/usb/harness/uac2_verdict.py. OS mixes two stereo
# inputs while capturing the mic, checks buffer return and jack interrupts,
# and confirms the exact mixed samples at the model.
# Option: jack=headset|headphone|none  what is plugged at power-on (default
# headset; the guest checks expect headset).
DEV_SLOT=0d.0
DEV_KSITE='snd.usb.audio|snd_usb_audio|usb [0-9]-[0-9]|xhci_hcd 0000:00:0d'
HS_TREE="$ROOT/fakeusb"
HS_SO="${FAKEUSB_SO:-$HS_TREE/Native/out/libfakeusb_model.so}"
HS_JACK=headset
for kv in ${DEV_ARGS//,/ }; do
    case $kv in
        jack=*) HS_JACK=${kv#jack=} ;;
    esac
done

dev_check_available() {
    [[ -r "$HS_SO" ]] || { echo "model not built: $HS_SO (dotnet publish models/usb/Native)"; return 1; }
    "$QEMU_BIN" -device help 2>/dev/null | grep -q '"fsc-usb-model"' ||
        { echo "QEMU has no fsc-usb-model device"; return 1; }
}

hs_ctl_watch() {
    local sock="${DEV_SOCK_DIR:-$DEV_DIR}/hs-qmp.sock"
    rm -f "$sock"; : >"$DEV_DIR/ctl.log"
    SOCK="$sock" PY="$HS_TREE/harness/uac2_qmp.py" CL="$DEV_DIR/ctl.log" \
    LOG="${SERIAL_LOG%.log}.raw" T="$(( ${TIMEOUT:-300} + 120 ))" setsid bash -c '
        timeout "$T" tail -n +1 -F "$LOG" 2>/dev/null | while IFS= read -r l; do
            l=${l%$'"'"'\r'"'"'}
            case "$l" in
                "@@headset-ctl "*)
                    c=${l#@@headset-ctl }
                    echo "$(date +%T.%N) $c: $(python3 -I "$PY" "$SOCK" /machine/peripheral/dockaudio ctl "$c" 2>&1)" >>"$CL" ;;
                *"MULTI-HEADSET OK done"*|*"[UAC] TEST "*) pkill -P $$ timeout 2>/dev/null; exit 0 ;;
            esac
        done' </dev/null >/dev/null 2>&1 &
}

dev_prepare() {
    cp "$HS_SO" "$DEV_DIR/model.so" || return 1
    case $HS_JACK in headset|headphone|none) ;; *) echo "headset: jack=$HS_JACK (headset|headphone|none)"; return 1 ;; esac
    hs_ctl_watch
    [[ $MODE = linux ]] || return 0
    gcc -O2 -Wall -static -o "$DEV_DIR/uac2pat" "$HS_TREE/harness/uac2pat.c" || return 1
}

dev_qemu_args() {
    printf '%s\n' -qmp "unix:${DEV_SOCK_DIR:-$DEV_DIR}/hs-qmp.sock,server=on,wait=off" \
        -device "qemu-xhci,id=hsxhci,p2=4,p3=4,addr=$DEV_ADDR" -device
    python3 -I -c 'import json,sys; so,log,args=sys.argv[1:4]; print(json.dumps({"driver":"fsc-usb-model","id":"dockaudio",
        "bus":"hsxhci.0","port":"1","model":so,"log":log,"args":args}))' \
        "$DEV_DIR/model.so" "$DEV_DIR/model.log" "--profile dock-audio --jack $HS_JACK"
}

dev_kmods() { [[ $MODE = linux ]] && { echo snd-usb-audio; echo usbhid; echo hid-generic; }; return 0; }

dev_files() {
    [[ $MODE = linux ]] || return 0
    echo "$DEV_DIR/uac2pat bin/uac2pat"
    local b m l
    b=$(command -v aplay) || return 0
    echo "$b usr/bin/aplay"
    echo "$b usr/bin/arecord"          # aplay picks its mode from argv[0]
    m=$(command -v amixer) && echo "$m usr/bin/amixer"
    { ldd "$b"; [[ -n $m ]] && ldd "$m"; } | awk '/=>/ {print $3} /ld-linux/ {print $1}' | sort -u | while read -r l; do
        [[ -r "$l" ]] && echo "$l ${l#/}"
    done
    (cd /usr/share/alsa && find alsa.conf alsa.conf.d pcm cards ctl -type f 2>/dev/null) | while read -r l; do
        echo "/usr/share/alsa/$l usr/share/alsa/$l"
    done
}

dev_linux_check() {
    python3 -I "$HS_TREE/harness/uac2_verdict.py" --guest-log "$DEV_GUEST_LOG" --dmesg "$DMESG" \
        --model-log "$DEV_DIR/model.log" --ctl-log "$DEV_DIR/ctl.log" --json "$DEV_DIR/verdict.json" \
        >"$DEV_DIR/verdict.txt"
    local rc=$?
    cat "$DEV_DIR/verdict.txt"
    return $rc
}

dev_os_qemu_args() {
    dev_qemu_args
    printf '%s\n' -fw_cfg name=opt/fsc/uactest,string=1 \
        -fw_cfg "name=opt/fsc/uac-controller,string=00:$DEV_ADDR"
}

dev_os_done() { echo '\[UAC\] TEST (PASS|FAIL)'; }
dev_os_env() { printf '%s\n' ICOUNT=off POST_READY_MAX=60; }
dev_os_check() {
    python3 -I "$HS_TREE/harness/run_os_uac.py" --check "$SERIAL_LOG" "$DEV_DIR/model.log"
}

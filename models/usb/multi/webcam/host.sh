# shellcheck shell=bash
# webcam: two emulated UVC cameras (fakeusb model on QEMU's fsc-usb-model)
# behind their own xHCI at 00:0d.0, as a laptop has them:
#   * built-in: ThinkPad X1 Carbon Gen 10 camera (Chicony 04f2:b751, RGB +
#     Windows-Hello IR functions, privacy shutter) on USB2 port 8, which the
#     SSDT's _UPC/_PLD marks internal / not user visible -> Linux "fixed";
#   * external: Logitech C270 (046d:0825, video + UAC1 mic) on port 2, user
#     visible -> "removable".
# Linux: uvcvideo binds both with a clean dmesg, list-formats-ext matches the
# descriptors, pattern-checked captures (YUYV, MJPEG, IR GREY), control
# round-trips; judged by models/usb/harness/uvc_verdict.py.  OS: SKIP until the
# fsc OS has a UVC driver ("[UVC]" lines).
# 00:14.0 belongs to xhci-kbd, so the cameras get their own controller (ADL
# has a second, TCSS, xHCI at 00:0d.0).
DEV_SLOT=0d.0
DEV_KSITE='uvcvideo|xhci_hcd 0000:00:0d|usb [0-9]-[0-9]'
CAM_TREE="$ROOT/fakeusb"
CAM_SO="${FAKEUSB_SO:-$CAM_TREE/Native/out/libfakeusb_model.so}"
CAM_INT_PORT=8
CAM_EXT_PORT=2

dev_check_available() {
    [[ -r "$CAM_SO" ]] || { echo "model not built: $CAM_SO (dotnet publish models/usb/Native)"; return 1; }
    "$QEMU_BIN" -device help 2>/dev/null | grep -q '"fsc-usb-model"' ||
        { echo "QEMU has no fsc-usb-model device yet (track W patch for track Q)"; return 1; }
    [[ "$MODE" = os ]] || command -v iasl >/dev/null || { echo "no iasl for the port SSDT"; return 1; }
}
dev_prepare() {
    cp "$CAM_SO" "$DEV_DIR/model.so" || return 1
    cp "$CAM_SO" "$DEV_DIR/model2.so" || return 1     # second instance: own copy
    python3 -I "$CAM_TREE/harness/gen_ssdt_usb.py" --slot "$DEV_ADDR" --adr-offset 4 --out "$DEV_DIR" \
        --internal $CAM_INT_PORT --external 1 --external $CAM_EXT_PORT >/dev/null || return 1
    if [[ "$MODE" = linux ]]; then
        "$CAM_TREE/harness/deps.sh" "$DEV_DIR/deps" >/dev/null || return 1
    fi
}
_cam_json() {   # id port so log args
    python3 -I -c 'import json,sys; i,p,so,log,args=sys.argv[1:6]; print(json.dumps({"driver":"fsc-usb-model","id":i,
        "bus":"wxhci.0","port":p,"model":so,"log":log,"args":args}))' "$@"
}
dev_qemu_args() {
    printf '%s\n' -acpitable "file=$DEV_DIR/fakeusb-ssdt.aml" \
        -device "qemu-xhci,id=wxhci,p2=10,p3=4,addr=$DEV_ADDR" -device
    _cam_json camint $CAM_INT_PORT "$DEV_DIR/model.so" "$DEV_DIR/model-int.log" "--profile b751"
    printf '%s\n' -device
    _cam_json camext $CAM_EXT_PORT "$DEV_DIR/model2.so" "$DEV_DIR/model-ext.log" "--profile c270"
}
dev_kmods() { echo uvcvideo; echo snd-usb-audio; }
dev_files() {
    local d="$DEV_DIR/deps" b lib
    echo "$CAM_TREE/harness/uvc_guest.sh /bin/uvc_guest.sh"
    echo "$d/uvccap /bin/uvccap"
    for b in v4l2-ctl; do
        echo "$d/x/usr/bin/$b /bin/$b"
        for lib in $(LD_LIBRARY_PATH="$d/x/usr/lib/x86_64-linux-gnu" ldd "$d/x/usr/bin/$b" | awk '/=>/ {print $3} /ld-linux/ {print $1}'); do
            echo "$lib lib/x86_64-linux-gnu/$(basename "$lib")"
        done
    done
}
dev_linux_check() {
    local rc=0 cam prof caps sum=""
    for cam in int ext; do
        [[ $cam = int ]] && prof=b751 caps=4 || prof=c270 caps=4
        sed -n "/^@@cam $prof begin/,/^@@cam $prof end/p" "$DEV_GUEST_LOG" >"$DEV_DIR/guest-$prof.log"
        python3 -I "$CAM_TREE/harness/uvc_verdict.py" "$DEV_DIR" --profile $prof --hc xhci \
            --tests "enum formats capture controls" --no-hostctl --want-caps $caps --guest-log "$DEV_DIR/guest-$prof.log" \
            --dmesg "$DMESG" --model-log "$DEV_DIR/model-$cam.log" --json "$DEV_DIR/verdict-$prof.json" \
            >"$DEV_DIR/verdict-$prof.txt" || rc=1
        sed "s/^/$prof: /" "$DEV_DIR/verdict-$prof.txt"
        sum+="$prof $(tail -n1 "$DEV_DIR/verdict-$prof.txt" | awk '{print $2}') "
    done
    echo "webcam: built-in(b751) + external(c270): $sum"
    return $rc
}
dev_os_check() {
    grep -aq '\[UVC\]' "$SERIAL_LOG" || { echo "no [UVC] output: SKIP (no OS UVC driver yet)"; return 77; }
    grep -aq '\[UVC\] TEST PASS' "$SERIAL_LOG" || { echo "OS: $(grep -a '\[UVC\]' "$SERIAL_LOG" | tail -n1 | cut -c1-100)"; return 1; }
    echo "OS: $(grep -a '\[UVC\] TEST PASS' "$SERIAL_LOG" | tail -n1 | cut -c1-100)"
}

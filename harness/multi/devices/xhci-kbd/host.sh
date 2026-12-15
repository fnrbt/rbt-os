# shellcheck shell=bash
# xhci-kbd: QEMU's xHCI controller at 00:14.0 (like Intel's) with a USB
# keyboard.  Linux: the keyboard enumerates and gets an evdev node.  OS: the
# OS's xHCI driver reports "[USB] Keyboard ready".
DEV_SLOT=14.0
DEV_KSITE='xhci|usb [0-9]|usbhid|hid-generic'
dev_qemu_args() { printf '%s\n' -device "qemu-xhci,id=mxhci,addr=$DEV_ADDR" -device usb-kbd,bus=mxhci.0; }
dev_kmods() { echo xhci-pci; echo usbhid; echo hid-generic; }
dev_linux_check() {
    grep -q "MULTI-KBD OK" "$DEV_GUEST_LOG" 2>/dev/null || { echo "guest: $(grep -m1 'MULTI-KBD FAIL' "$DEV_GUEST_LOG" 2>/dev/null || echo 'no result')"; return 1; }
    if grep -aEi 'xhci.*(error|fail|timeout|halted)' "$DMESG" >/dev/null; then
        echo "dmesg: $(grep -aEi -m1 'xhci.*(error|fail|timeout|halted)' "$DMESG" | cut -c1-120)"; return 1
    fi
    grep -m1 "MULTI-KBD OK" "$DEV_GUEST_LOG"
}
dev_os_check() {
    grep -aq '\[XHCI\]' "$SERIAL_LOG" || { echo "no [XHCI] output: SKIP"; return 77; }
    grep -aq '\[USB\] Keyboard ready' "$SERIAL_LOG" || { echo "OS: no '[USB] Keyboard ready' ($(grep -a '\[XHCI\]' "$SERIAL_LOG" | tail -n1 | cut -c1-80))"; return 1; }
    echo "OS: USB keyboard ready"
}

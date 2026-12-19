# shellcheck shell=bash
# Shared checks for the block-device hooks (nvme, ahci).
blk_linux_check() {  # name, dmesg error regex
    local bad=0
    grep -q "MULTI-BLK read OK" "$DEV_GUEST_LOG" 2>/dev/null || { echo "guest: $(grep -m1 'MULTI-BLK FAIL' "$DEV_GUEST_LOG" 2>/dev/null || echo 'no read result')"; bad=1; }
    grep -q "MULTI-BLK write done" "$DEV_GUEST_LOG" 2>/dev/null || { echo "guest: write not done"; bad=1; }
    if [[ "$(dd if="$DEV_DIR/disk.img" bs=1 skip=4096 count=${#WSIG} status=none)" != "$WSIG" ]]; then
        echo "image: guest write not found at byte 4096"; bad=1
    fi
    if grep -aEi "$2" "$DMESG" >"$DEV_DIR/dmesg-errors.txt" 2>/dev/null; then
        echo "dmesg: $(wc -l <"$DEV_DIR/dmesg-errors.txt") $1 error line(s), e.g. $(head -n1 "$DEV_DIR/dmesg-errors.txt" | cut -c1-100)"; bad=1
    fi
    (( bad )) && { echo "$1 FAIL"; return 1; }
    echo "read + write through $1 OK"
}
blk_os_check() {  # OS log tag regex
    grep -aE "$1" "$SERIAL_LOG" >"$DEV_DIR/os-lines.txt" 2>/dev/null
    [[ -s "$DEV_DIR/os-lines.txt" ]] || { echo "no OS driver output (/$1/): SKIP"; return 77; }
    if grep -aEi 'fail|error|timeout|unsupported' "$DEV_DIR/os-lines.txt" >/dev/null; then
        echo "OS: $(grep -aEi -m1 'fail|error|timeout|unsupported' "$DEV_DIR/os-lines.txt" | cut -c1-120)"; return 1
    fi
    # A successful PCI probe alone says nothing about usable disks.
    if ! grep -Eq -- "$2 -> bdev[0-9]+" "$DEV_DIR/os-lines.txt" ||
       ! grep -Eq 'driver running, irq vector=' "$DEV_DIR/os-lines.txt"; then
        echo "OS: missing disk registration or driver process"; return 1
    fi
    if ! grep -aEq '\[STOR\] lost-interrupts=0([^0-9]|$)' "$SERIAL_LOG" ||
       ! grep -aFq '[STOR] DONE' "$SERIAL_LOG"; then
        echo "OS: incomplete storage scan or lost interrupts"; return 1
    fi
    echo "OS: registered disk and finished storage scan without lost interrupts"
}

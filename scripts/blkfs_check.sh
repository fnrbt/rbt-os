#!/usr/bin/env bash
# SCSI + USB-MSC block drivers through the bdev request protocol (track M U4).
# Boots headless q35 -smp ${BFC_SMP:-1} with a virtio-scsi FAT32 disk (HELLO.TXT)
# and a blank xHCI usb-storage disk, and checks:
#   [FAT32] SCSI reads HELLO.TXT, creates WORLD.TXT and reads it back
#   JFS on USB: legacy VFS readback and a 1000-byte handle roundtrip on a client pair
#   the host sees WORLD.TXT on the SCSI image after shutdown (mtools)
#   both drivers registered as bdevs (scsi / usb kinds), no PANIC
# Env: BFC_ROOT, BFC_OS (os/ source dir), BFC_DIR, BFC_TMO (900), BFC_SMP, QEMU.
set -uo pipefail
R=${BFC_ROOT:-$(cd "$(dirname "$0")/.." && pwd)}
source "$R/scripts/hostfiles.sh"
source "$R/scripts/rbt_stress_efi.sh"
TMO=${BFC_TMO:-900}
SMP=${BFC_SMP:-1}
W=${BFC_DIR:-$R/.cache/blkfs_check/$$}
rm -rf "$W"; mkdir -p "$W/tmp" "$W/esp/EFI/BOOT"
trap 'rm -rf "$W/src" "$W/tmp" "$W/esp" "$W/usb.img"' EXIT
export TMPDIR=$W/tmp
rbt_stress_efi "$R" "$W" "${BFC_OS:-$R/os}" > "$W/build.log" 2>&1 \
    || { tail -20 "$W/build.log"; echo "BFC FAIL build"; exit 1; }
SD=$W/scsi.img
dd if=/dev/zero of="$SD" bs=1M count=34 status=none
mkfs.fat -F 32 -s 1 "$SD" >/dev/null 2>&1 || { echo "BFC FAIL mkfs.fat"; exit 1; }
echo "hello from scsi" | mcopy -i "$SD" - ::HELLO.TXT || { echo "BFC FAIL mcopy"; exit 1; }
dd if=/dev/zero of="$W/usb.img" bs=1M count=34 status=none
Q=${QEMU:-${QEMU_BIN:-$("$R/tools/build/b" path qemu | tail -1)}}
L=$W/serial.log
: > "$L"
rm -f "$W/vm.started"
"$R/tools/build/b" vm --weight "$SMP" --max $((TMO + 120)) -- bash -c 'echo "$B_VM_STARTED" > "$0"; exec "$@"' "$W/vm.started" \
    "$Q" -machine q35 -m 1024 -smp "$SMP" -vga none -net none -display none -serial "file:$L" -no-reboot \
    -drive if=pflash,format=raw,readonly=on,file="$OVMF_CODE" \
    -drive if=none,id=esp,format=raw,file=fat:rw:$W/esp -device ide-hd,drive=esp,bus=ide.5 \
    -drive file="$SD",if=none,id=scsi0,format=raw -device virtio-scsi-pci,id=scsi -device scsi-hd,drive=scsi0,bus=scsi.0 \
    -device qemu-xhci,id=xhci -drive file="$W/usb.img",if=none,id=usbd,format=raw -device usb-storage,bus=xhci.0,drive=usbd \
    2>"$W/qemu.stderr" & QP=$!
until [ -s "$W/vm.started" ] || ! kill -0 $QP 2>/dev/null; do sleep 2; done
t0=$SECONDS
done_() { grep -aEq "$stress_panic" "$L" && return 0; grep -aq 'SCSI WORLD.TXT (\|SCSI WORLD.TXT not\|SCSI write failed' "$L" && grep -aq '\[VFS-T\] done' "$L"; }
until done_ || ! kill -0 $QP 2>/dev/null || (( SECONDS - t0 > TMO )); do sleep 5; done
sleep 3; kill $QP 2>/dev/null; wait $QP 2>/dev/null
fail() { echo "BFC FAIL $* (log $L)"; exit 1; }
grep -aEq "$stress_panic" "$L" && { grep -aE -A12 "$stress_panic" "$L" | cut -c1-160; fail "kernel panic"; }
g() { grep -a "$1" "$L" | head -1 | tr -d '\r'; }
h=$(g 'SCSI HELLO.TXT');  grep -q 'hello from scsi' <<<"$h" || fail "SCSI HELLO.TXT: '$h'"
w=$(g 'SCSI WORLD.TXT (');  grep -q 'hello from fat32 write' <<<"$w" || fail "SCSI WORLD.TXT readback: '$w'"
grep -aq '\[VFS-T\] done' "$L" || fail "no [VFS-T] done within ${TMO}s"
rd=$(g '\[VFS-T\] read='); grep -q 'hello from vfs' <<<"$rd" || fail "USB/JFS VFS readback: '$rd'"
hm=$(g '\[VFS-T\] connect='); grep -q 'connect=1 hwrite=1000 hread=1000 match=1 deny=1' <<<"$hm" || fail "USB/JFS VFS handle roundtrip: '$hm'"
grep -aq '\[BUFCAP\] STRICT' "$L" && fail "[BUFCAP] STRICT: $(g '\[BUFCAP\] STRICT')"
hw=$(mtype -i "$SD" ::WORLD.TXT 2>/dev/null)
[ "$hw" = "hello from fat32 write" ] || fail "host does not see WORLD.TXT on the SCSI image: '$hw'"
fsck.fat -n "$SD" > "$W/fsck.log" 2>&1 || { cat "$W/fsck.log" | head; fail "fsck.fat"; }
grep -aq '\[SCSI-BLK\] bdev' "$L" || fail "SCSI driver did not register a bdev"
grep -aq '\[USB-BLK\] bdev' "$L" || fail "USB driver did not register a bdev"
echo "BFC PASS smp=$SMP | $h | $w | $rd | $hm | host mtype WORLD.TXT ok | fsck ok"

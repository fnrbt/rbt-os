#!/usr/bin/env bash
# Virtio-SCSI oracle test (track V): scsi.fs + the virtio.fs legacy queue.
# usage: scripts/storage/test_vscsi.sh [pc|q35 ...]   (default: pc q35)
# Boots the OS EFI (B_PIN_EFI, else `tools/build/b path efi`; never another
# image) with one virtio-scsi disk: a FAT32 volume holding HELLO.TXT. Checks:
#   - the driver set up its request queue ([SCSI] Q=n, n > 0);
#   - READ CAPACITY gave the image's size ([SCSI-BLK] N blocks x 512B);
#   - the FS proc read HELLO.TXT over SCSI with the host's content;
#   - the FS proc's WORLD.TXT (SCSI WRITE(10)) is on the disk afterwards,
#     with the content the OS read back, and fsck.fat -n is clean.
set -uo pipefail
ROOT="${ROOT:-$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)}"
S="$ROOT/scripts/storage"
WORK="${WORKDIR:-$ROOT/.cache/storage-test}/vscsi.$$"
mkdir -p "$WORK"
if [[ -n "${B_PIN_EFI:-}" ]]; then
  EFI="$B_PIN_EFI"
  [[ -s "$EFI" ]] || { echo "FAIL: EFI BUILD FAILED (B_PIN_EFI=$EFI missing or empty)"; exit 2; }
else
  EFI="$("$ROOT/tools/build/b" path efi | tail -1)" || EFI=""
  [[ -s "$EFI" ]] || { echo "FAIL: EFI BUILD FAILED (tools/build/b path efi)"; exit 2; }
fi
echo "EFI: $EFI sha256=$(sha256sum < "$EFI" | cut -c1-16) built=$(date -r "$EFI" '+%F %T')"
cp "$EFI" "$WORK/os.efi"; EFI="$WORK/os.efi"
MACHS=("$@"); ((${#MACHS[@]})) || MACHS=(pc q35)
HELLO="hello from scsi $$"
one() {
  local m=$1 R="$WORK/$1"; mkdir -p "$R"
  local img="$R/d.img" blocks=$((34 * 2048))
  truncate -s $((blocks * 512)) "$img"
  mkfs.fat -F 32 -s 1 -n FSCTEST "$img" >/dev/null || { echo "$m: FAIL (mkfs)"; return 1; }
  printf '%s\n' "$HELLO" | mcopy -i "$img" - ::HELLO.TXT || { echo "$m: FAIL (mcopy)"; return 1; }
  MACH=$m STOP="SCSI WORLD.TXT (" \
    EXTRA="-device virtio-scsi-pci,id=vs0 -drive file=$img,if=none,id=sc0,format=raw -device scsi-hd,drive=sc0,bus=vs0.0" \
    bash "$S/run_qemu.sh" "$EFI" "$R" 300 > "$R/run.log" 2>&1
  local t="$R/serial.txt" f=0
  bad() { echo "$m: FAIL ($1; see $t)"; f=1; }
  grep -aqE '^\[SCSI\] Q=[1-9]' "$t" || bad "no virtqueue"
  grep -aqF "[SCSI-BLK] $blocks blocks x 512B" "$t" || bad "capacity != $blocks x 512"
  grep -aqF "[FAT32] SCSI HELLO.TXT (" "$t" && grep -aqF "$HELLO" "$t" || bad "HELLO.TXT not read over SCSI"
  grep -aqF "[FAT32] SCSI created WORLD.TXT" "$t" || bad "WORLD.TXT not written"
  local w; w=$(mtype -i "$img" ::WORLD.TXT 2>/dev/null) || w=""
  [[ -n "$w" ]] || bad "WORLD.TXT not on the disk"
  [[ -n "$w" ]] && { grep -aF "[FAT32] SCSI WORLD.TXT (" "$t" | grep -aqF "${w%%$'\n'*}" || bad "WORLD.TXT on disk differs from the OS read-back"; }
  fsck.fat -n "$img" > "$R/fsck.txt" 2>&1 || { bad "fsck.fat -n"; sed 's/^/  fsck: /' "$R/fsck.txt" | head -20; }
  if ((f == 0)); then echo "$m: PASS"; rm -f "$img"; else grep -aE '^\[(SCSI|SCSI-BLK|FAT32)\]' "$t" | head -20 | sed 's/^/  serial: /'; fi
  return $f
}
rc=0; pids=()
for m in "${MACHS[@]}"; do one "$m" > "$WORK/$m.result" 2>&1 & pids+=($!); done
for p in "${pids[@]}"; do wait $p || rc=1; done
cat "$WORK"/*.result
if ((rc == 0)); then echo PASS; else echo "FAIL (work dir $WORK)"; fi
exit $rc

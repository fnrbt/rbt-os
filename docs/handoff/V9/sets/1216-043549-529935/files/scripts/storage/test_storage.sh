#!/usr/bin/env bash
# Storage oracle test (track V): NVMe / AHCI drivers + block layer + FAT32.
# usage: scripts/storage/test_storage.sh [CONFIG...]   (default: q35-nvme pc-ahci q35-foreign)
#   CONFIG: q35-nvme q35-nvme-smp4 pc-nvme q35-nvme-4kn q35-ahci pc-ahci
#           q35-rawfat q35-foreign q35-jfs boot-nvme boot-ahci
# Each config boots the OS EFI (B_PIN_EFI, else `tools/build/b path efi`)
# under QEMU with a generated test disk, then checks on the host:
#   - every host-written file the OS read has the host's CRC;
#   - the OS read its own BOOTX64.EFI from the disk's ESP (CRC);
#   - fsck.fat -n is clean and every OS-written file is byte-exact (mtools);
#   - every partition not named FSCTEST-* (and the GPT) is unchanged;
#   - the OS self-test verdict.
# Disks: GPT with ESP + FSCTEST-FAT + FSCTEST-RAW + "Linux data" (or JFS,
# raw whole-disk FAT labelled FSCTEST, or a foreign layout that must stay
# untouched). The OS only writes to FSCTEST-marked partitions/volumes.
set -uo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
S="$ROOT/scripts/storage"
WORK="${WORKDIR:-$ROOT/.cache/storage-test}/storage.$$"
mkdir -p "$WORK"
# The image under test: B_PIN_EFI when set (it must exist: a failed build
# is a FAIL, never a fallback to another EFI), else `b path efi`.
if [[ -n "${B_PIN_EFI:-}" ]]; then
  EFI="$B_PIN_EFI"
  [[ -s "$EFI" ]] || { echo "FAIL: EFI BUILD FAILED (B_PIN_EFI=$EFI missing or empty)"; exit 2; }
else
  EFI="$("$ROOT/tools/build/b" path efi | tail -1)" || EFI=""
  [[ -s "$EFI" ]] || { echo "FAIL: EFI BUILD FAILED (tools/build/b path efi)"; exit 2; }
fi
echo "EFI: $EFI sha256=$(sha256sum < "$EFI" | cut -c1-16) built=$(date -r "$EFI" '+%F %T')"
cp "$EFI" "$WORK/os.efi"; EFI="$WORK/os.efi"
CONFIGS=("$@"); ((${#CONFIGS[@]})) || CONFIGS=(q35-nvme pc-ahci q35-foreign)
img() { local f="$WORK/img/$1-$2.img"; mkdir -p "$WORK/img"
  [[ -f "$f" ]] || bash "$S/mkimg.sh" "$f" "$2" "$1" "$EFI" >/dev/null || return 1; echo "$f"; }
one() {
  local n=$1 R="$WORK/$1" kind=full ss=512 disk=nvme env=()
  mkdir -p "$R"
  case $n in
    q35-nvme) ;; q35-nvme-smp4) env=(SMP=4) ;; pc-nvme) env=(MACH=pc) ;;
    q35-nvme-4kn) ss=4096 ;; q35-ahci) disk=ahci ;; pc-ahci) disk=ahci; env=(MACH=pc) ;;
    q35-rawfat) kind=rawfat ;; q35-foreign) kind=foreign ;; q35-jfs) kind=jfs ;;
    boot-nvme) env=(BOOT=nvme) ;; boot-ahci) disk=ahci; env=(BOOT=ahci) ;;
    *) echo "$n: unknown config"; return 1 ;;
  esac
  local base; base=$(img $kind $ss) || { echo "$n: FAIL (image)"; return 1; }
  cp --sparse=always "$base" "$R/d.img"; cp "$base.meta" "$R/d.img.meta"; ln -sfn "$base.parts" "$R/d.img.parts"
  local o=""; [[ $ss = 4096 ]] && o=":logical_block_size=4096,physical_block_size=4096"
  if [[ $disk = nvme ]]; then env+=("NVME=$R/d.img$o"); else env+=("AHCI=$R/d.img"); fi
  env "${env[@]}" bash "$S/run_qemu.sh" "$EFI" "$R" 600 > "$R/run.log" 2>&1
  if ! grep -aq '\[STOR\] DONE' "$R/serial.txt"; then echo "$n: FAIL (no [STOR] DONE; see $R/serial.txt)"; return 1; fi
  if python3 -I "$S/verify.py" "$R/d.img" "$R/serial.txt" "$EFI" > "$R/verify.txt" 2>&1; then
    echo "$n: PASS"; rm -f "$R/d.img"; return 0
  else echo "$n: FAIL"; grep -v '^PASS' "$R/verify.txt"; return 1; fi
}
# images first (serially), then the boots in parallel
for c in "${CONFIGS[@]}"; do
  case $c in q35-nvme-4kn) img full 4096 ;; q35-rawfat) img rawfat 512 ;; q35-foreign) img foreign 512 ;;
             q35-jfs) img jfs 512 ;; *) img full 512 ;; esac >/dev/null || { echo "FAIL: image for $c"; exit 1; }
done
rc=0; pids=()
for c in "${CONFIGS[@]}"; do one "$c" > "$WORK/$c.result" 2>&1 & pids+=($!); done
for p in "${pids[@]}"; do wait $p || rc=1; done
cat "$WORK"/*.result
if ((rc == 0)); then echo PASS; rm -rf "$WORK/img"; else echo "FAIL (work dir $WORK)"; fi
exit $rc

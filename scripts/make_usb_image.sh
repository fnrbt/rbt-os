#!/usr/bin/env bash
# Build a bootable USB-stick image for a real UEFI PC:
#   GPT, one EFI System Partition (FAT32, enough clusters for any firmware)
#   holding EFI/BOOT/BOOTX64.EFI.  Write it with:
#     sudo dd if=fsc-usb.img of=/dev/sdX bs=4M conv=fsync status=progress
#   (double-check /dev/sdX: everything on that device is overwritten).
#
# usage: scripts/make_usb_image.sh [-o OUT.img] [-e BOOTX64.EFI] [-s SIZE_MiB]
#   -o  output image            (default: fsc-usb.img)
#   -e  existing EFI binary     (default: build the OS with the repo compiler)
#   -s  image size in MiB       (default: 128; ESP = image minus 2 MiB of GPT)
#   FSC=/path/to/fsc            compiler used when building (default: repo's)
#   OS_FILES="..."              source list override (default: the standard one)
#
# No root, no loop devices: sgdisk/sfdisk write the GPT, mkfs.fat --offset
# formats the partition in place, mtools copy the file in.
#
# Why not BootImage.fs's built-in FAT: it makes too few clusters for FAT32
# (< 65525), which OVMF and real firmware reject. mkfs.fat -F 32 -s 1 on
# >= 64 MiB gives a valid FAT32 (130k+ clusters at 512 B).
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
OUT=fsc-usb.img
EFI=""
SIZE_MIB=128
while getopts "o:e:s:h" opt; do
    case $opt in
        o) OUT=$OPTARG ;;
        e) EFI=$OPTARG ;;
        s) SIZE_MIB=$OPTARG ;;
        *) sed -n '2,20p' "$0"; exit 2 ;;
    esac
done
if (( SIZE_MIB < 72 )); then
    echo "size must be >= 72 MiB (FAT32 needs >= 65525 clusters)" >&2; exit 2
fi
for t in mkfs.fat mcopy mmd; do
    command -v "$t" >/dev/null || { echo "missing tool: $t (dosfstools / mtools)" >&2; exit 2; }
done

WORK="$(mktemp -d "${TMPDIR:-/tmp}/fsc-usb.XXXXXX")"
trap 'rm -rf "$WORK"' EXIT

if [[ -z "$EFI" ]]; then
    FSC="${FSC:-$ROOT/bin/Debug/net10.0/fsc}"
    # default list: os/files.txt (kept in one place)
    if [[ -z "${OS_FILES:-}" ]]; then
        OS_FILES="$(bash "$ROOT/scripts/os_files.sh" | tr '\n' ' ')"
    fi
    [[ -n "$OS_FILES" ]] || { echo "could not read the OS file list (os/files.txt)" >&2; exit 1; }
    EFI="$WORK/BOOTX64.EFI"
    echo "building OS with $FSC ..."
    # shellcheck disable=SC2086
    (cd "$ROOT" && "$FSC" --emit-pe "$EFI" $OS_FILES) >"$WORK/build.log" 2>&1 \
        || { tail -20 "$WORK/build.log"; exit 1; }
    tail -1 "$WORK/build.log"
fi
[[ -s "$EFI" ]] || { echo "no EFI binary at $EFI" >&2; exit 1; }

# Partition: 1 MiB aligned start, ESP to 1 MiB before the end (backup GPT).
START=2048                                   # sectors (1 MiB)
END_SECTORS=$(( SIZE_MIB * 2048 ))
PART_SECTORS=$(( END_SECTORS - START - 2048 ))
rm -f "$OUT"
truncate -s "${SIZE_MIB}M" "$OUT"
if command -v sgdisk >/dev/null; then
    # (no -q: with it this sgdisk version silently skips writing the table)
    sgdisk -o -n "1:${START}:+${PART_SECTORS}" -t 1:EF00 -c 1:"FSC ESP" "$OUT" >/dev/null 2>&1
else
    printf 'label: gpt\nstart=%d, size=%d, type=C12A7328-F81F-11D2-BA4B-00A0C93EC93B, name="FSC ESP"\n' \
        "$START" "$PART_SECTORS" | sfdisk -q "$OUT"
fi

# FAT32, 512 B clusters, formatted in place inside the image
# (explicit size in KiB keeps the backup GPT outside the filesystem;
#  mkfs.fat warns that the file is larger, which is expected)
mkfs.fat -F 32 -s 1 -S 512 -n FSC-ESP --offset "$START" "$OUT" $(( PART_SECTORS / 2 )) 2>&1 \
    | grep -v "block count mismatch" >/dev/null || true
if command -v sgdisk >/dev/null; then
    sgdisk -v "$OUT" 2>/dev/null | grep -q "No problems found" \
        || { echo "GPT check failed" >&2; exit 1; }
fi
IMG="$OUT@@$(( START * 512 ))"
MTOOLS_SKIP_CHECK=1 mmd -i "$IMG" ::/EFI ::/EFI/BOOT
MTOOLS_SKIP_CHECK=1 mcopy -i "$IMG" "$EFI" ::/EFI/BOOT/BOOTX64.EFI
MTOOLS_SKIP_CHECK=1 mdir -i "$IMG" ::/EFI/BOOT | grep -i bootx64 >/dev/null \
    || { echo "BOOTX64.EFI missing after copy" >&2; exit 1; }

echo "wrote $OUT (${SIZE_MIB} MiB, GPT + FAT32 ESP, EFI/BOOT/BOOTX64.EFI $(stat -c %s "$EFI") bytes)"
echo "to flash: sudo dd if=$OUT of=/dev/sdX bs=4M conv=fsync status=progress"

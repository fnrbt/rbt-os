#!/usr/bin/env bash
# Build a bootable USB-stick image for a real UEFI PC:
#   MBR with one EFI System Partition (type 0xEF, FAT32, no end-of-disk backup
#   header so `dd` works on any size USB stick) holding EFI/BOOT/BOOTX64.EFI.
#   Pass -g to emit GPT instead (requires exact disk size or gdisk/sgdisk -e).
#   Write it with:
#     sudo dd if=rbt-os-usb.img of=/dev/sdX bs=4M conv=fsync status=progress
#   (double-check /dev/sdX: everything on that device is overwritten).
#
# usage: scripts/make_usb_image.sh [-o OUT.img] [-e BOOTX64.EFI] [-s SIZE_MiB] [-f FILES_TXT] [-w FW_DIR] [-g] [-l]
#   -o  output image            (default: rbt-os-usb.img)
#   -e  existing EFI binary     (default: use the build service's RBT EFI)
#   -s  image size in MiB       (default: 128; ESP = image minus 2 MiB)
#   -f  source manifest file    (passed as --files-from to tools/build/b, e.g. os/files_desktop.txt)
#   -w  firmware directory      (default: $FW_DIR from scripts/hostfiles.sh; copies available iwlwifi blobs into ESP:/firmware/)
#   -g  use GPT instead of MBR type 0xEF (default is MBR 0xEF for arbitrary USB stick sizes)
#   -l  authorize automatic redacted boot-log rotation on this stick and
#       reserve RBTDIAG.TXT for explicit Logs exports (28 MiB + headers)
#   OS_FILES="..."              build this source list instead of os/files.txt
#
# No root, no loop devices: sfdisk/sgdisk write the partition table,
# mkfs.fat --offset formats the partition in place, mtools copy the file in.
#
# Why not BootImage.fs's built-in FAT: it makes too few clusters for FAT32
# (< 65525), which OVMF and real firmware reject. mkfs.fat -F 32 -s 1 on
# >= 64 MiB gives a valid FAT32 (130k+ clusters at 512 B).
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$HERE/.." && pwd)"
if [[ -f "$HERE/hostfiles.sh" ]]; then
    # shellcheck source=hostfiles.sh
    source "$HERE/hostfiles.sh"
fi
OUT=rbt-os-usb.img
EFI=""
SIZE_MIB=128
FILES_FROM=""
USB_FW_DIR="${FW_DIR:-}"
USE_GPT=0
LOGS=0
while getopts "o:e:s:f:w:glh" opt; do
    case $opt in
        o) OUT=$OPTARG ;;
        e) EFI=$OPTARG ;;
        s) SIZE_MIB=$OPTARG ;;
        f) FILES_FROM=$OPTARG ;;
        w) USB_FW_DIR=$OPTARG ;;
        g) USE_GPT=1 ;;
        l) LOGS=1 ;;
        *) sed -n '2,23p' "$0"; exit 2 ;;
    esac
done
if (( SIZE_MIB < 72 )); then
    echo "size must be >= 72 MiB (FAT32 needs >= 65525 clusters)" >&2; exit 2
fi
for t in mkfs.fat mcopy mmd; do
    command -v "$t" >/dev/null || { echo "missing tool: $t (dosfstools / mtools)" >&2; exit 2; }
done

if [[ -z "$EFI" ]]; then
    if [[ -n "$FILES_FROM" ]]; then
        [[ -f "$FILES_FROM" ]] || { echo "missing files manifest: $FILES_FROM" >&2; exit 2; }
        FILES_FROM="$(realpath -m -- "$FILES_FROM")"
        EFI=$("$ROOT/tools/build/b" path efi --files-from "$FILES_FROM")
    elif [[ -n "${OS_FILES:-}" ]]; then
        read -r -d '' -a sources <<<"$OS_FILES" || true
        ((${#sources[@]})) || { echo "OS_FILES is empty" >&2; exit 2; }
        EFI=$("$ROOT/tools/build/b" path efi --files "${sources[@]}")
    elif [[ -n "${B_PIN_EFI:-}${B_PIN_EFI_COMPILER:-}" ]]; then
        [[ ${B_PIN_EFI_COMPILER:-} = rbt ]] || {
            echo "Expected a pinned RBT EFI (B_PIN_EFI_COMPILER=${B_PIN_EFI_COMPILER:-unset})" >&2
            exit 1
        }
        EFI=${B_PIN_EFI:-}
    else
        EFI=$("$ROOT/tools/build/b" path efi)
    fi
fi
[[ -s "$EFI" ]] || { echo "no EFI binary at $EFI" >&2; exit 1; }

# Partition: 1 MiB aligned start, ESP to 1 MiB before the end.
START=2048                                   # sectors (1 MiB)
END_SECTORS=$(( SIZE_MIB * 2048 ))
PART_SECTORS=$(( END_SECTORS - START - 2048 ))
rm -f "$OUT"
truncate -s "${SIZE_MIB}M" "$OUT"
if (( USE_GPT )); then
    PT_LABEL="GPT"
    if command -v sgdisk >/dev/null; then
        # (no -q: with it this sgdisk version silently skips writing the table)
        sgdisk -o -n "1:${START}:+${PART_SECTORS}" -t 1:EF00 -c 1:"RBT ESP" "$OUT" >/dev/null 2>&1
    else
        printf 'label: gpt\nstart=%d, size=%d, type=C12A7328-F81F-11D2-BA4B-00A0C93EC93B, name="RBT ESP"\n' \
            "$START" "$PART_SECTORS" | sfdisk -q "$OUT"
    fi
else
    PT_LABEL="MBR 0xEF"
    printf 'label: dos\nstart=%d, size=%d, type=0xef, bootable\n' \
        "$START" "$PART_SECTORS" | sfdisk -q "$OUT"
fi

# FAT32, 512 B clusters, formatted in place inside the image
# (explicit size in KiB keeps the tail outside the filesystem;
#  mkfs.fat warns that the file is larger, which is expected)
mkfs.fat -F 32 -s 1 -S 512 -n RBT-ESP --offset "$START" "$OUT" $(( PART_SECTORS / 2 )) 2>&1 \
    | grep -v "block count mismatch" >/dev/null || true
if (( USE_GPT )) && command -v sgdisk >/dev/null; then
    sgdisk -v "$OUT" 2>/dev/null | grep -q "No problems found" \
        || { echo "GPT check failed" >&2; exit 1; }
fi
IMG="$OUT@@$(( START * 512 ))"
MTOOLS_SKIP_CHECK=1 mmd -i "$IMG" ::/EFI ::/EFI/BOOT
MTOOLS_SKIP_CHECK=1 mcopy -i "$IMG" "$EFI" ::/EFI/BOOT/BOOTX64.EFI
MTOOLS_SKIP_CHECK=1 mdir -i "$IMG" ::/EFI/BOOT | grep -i bootx64 >/dev/null \
    || { echo "BOOTX64.EFI missing after copy" >&2; exit 1; }

# On a freshly formatted ESP, mcopy allocates these extents contiguously.
# The OS verifies both FATs and the immutable first/last sectors of each file
# before using it. It never updates the ESP metadata or allocates clusters.
if (( LOGS )); then
    LOG_TMP="$(mktemp -d)"
    trap 'rm -rf "$LOG_TMP"' EXIT
    for file in RBTLOG0.BIN RBTLOG1.BIN RBTLOG2.BIN RBTDIAG.TXT; do
        {
            printf '%-511s\n' "RBT LOG STORAGE v1: $file"
            if [[ "$file" == RBTDIAG.TXT ]]; then
                printf '%-511s\n' "No diagnostic export yet."
                dd if=/dev/zero bs=1M count=16 status=none | tr '\000' ' '
            else
                dd if=/dev/zero bs=512 count=8193 status=none
            fi
            printf '%-511s\n' "RBT END STORAGE v1: $file"
        } > "$LOG_TMP/$file"
        MTOOLS_SKIP_CHECK=1 mcopy -i "$IMG" "$LOG_TMP/$file" "::/$file"
    done
    rm -rf "$LOG_TMP"
    trap - EXIT
    echo "enabled automatic boot-log rotation (RBTLOG0..2.BIN); Logs exports to RBTDIAG.TXT"
fi

# Stage available Intel Wi-Fi firmware blobs directly onto ESP:/firmware/ so
# bare-metal boots work without manual copying.
FW_NAMES=(
    iwlwifi-7265D-29.ucode
    iwlwifi-8265-36.ucode
    iwlwifi-8000C-36.ucode
    iwlwifi-cc-a0-77.ucode
    iwlwifi-ty-a0-gf-a0-89.ucode
    iwlwifi-ty-a0-gf-a0.pnvm
    iwlwifi-so-a0-gf-a0-89.ucode
    iwlwifi-so-a0-gf-a0.pnvm
    fonts.rbtf
)
FW_STAGED=0
if [[ -n "$USB_FW_DIR" && -d "$USB_FW_DIR" ]]; then
    FW_TMP="$(mktemp -d)"
    trap 'rm -rf "$FW_TMP"' EXIT
    for name in "${FW_NAMES[@]}"; do
        src_raw="$USB_FW_DIR/$name"
        src_zst="$USB_FW_DIR/$name.zst"
        dst="$FW_TMP/$name"
        if [[ -f "$src_raw" ]]; then
            cp -- "$src_raw" "$dst"
        elif [[ -f "$src_zst" ]] && command -v zstd >/dev/null; then
            zstd -dc -- "$(readlink -f -- "$src_zst")" > "$dst"
        elif [[ -f "$USB_FW_DIR/intel/iwlwifi/$name" ]]; then
            cp -- "$USB_FW_DIR/intel/iwlwifi/$name" "$dst"
        elif [[ -f "$USB_FW_DIR/intel/iwlwifi/$name.zst" ]] && command -v zstd >/dev/null; then
            zstd -dc -- "$(readlink -f -- "$USB_FW_DIR/intel/iwlwifi/$name.zst")" > "$dst"
        else
            continue
        fi
        if (( FW_STAGED == 0 )); then
            MTOOLS_SKIP_CHECK=1 mmd -i "$IMG" ::/firmware
        fi
        MTOOLS_SKIP_CHECK=1 mcopy -i "$IMG" "$dst" "::/firmware/$name"
        FW_STAGED=$(( FW_STAGED + 1 ))
    done
fi

echo "wrote $OUT (${SIZE_MIB} MiB, ${PT_LABEL} + FAT32 ESP, EFI/BOOT/BOOTX64.EFI $(stat -c %s "$EFI") bytes, ${FW_STAGED} firmware file(s))"
echo "to flash: sudo dd if=$OUT of=/dev/sdX bs=4M conv=fsync status=progress"

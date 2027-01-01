#!/usr/bin/env bash
# bash scripts/run_waydroid.sh {preflight|desktop} {x86_64|aarch64} STAGE [calculator|arm64|dual]
# bash scripts/run_waydroid.sh prepare x86_64 STAGE virgl
# prepare checks the real nine-module Calculator initrd and disposable desktop
# disk offline. It saves the initrd, checksums and partition layout, not the disk.
# This mode never starts a VM and does not qualify a renderer or host firmware.
# One boot of the verified Android images on a disposable disk. preflight boots
# the guest directly in QEMU; desktop runs it as Component Linux inside RBT-OS.
# arm64 and dual replace the calculator with JNI ABI probes (x86_64 desktop only).
#
# STAGE is an existing private directory (0700, yours, outside this repository):
#   kernel/ARCH/{kernel,modules/}  media/ARCH/{system,vendor}.img
#   jni/out/{arm64,dual}/ and bridge/verified/ for the ABI probes
# Evidence (serial.log, qemu.out, screenshots) stays in STAGE/run/*; the disk
# and EFI copy are always removed.
# desktop requires OS_EFI, HOME_RBO and COMPOSIT_RBO. QEMU_BIN overrides QEMU
# and must emulate ARCH.
set -euo pipefail
umask 077

die() { echo "run_waydroid.sh: $1" >&2; exit "${2:-1}"; }
usage() { die "usage: $0 {preflight|desktop} {x86_64|aarch64} STAGE [calculator|arm64|dual]
       $0 prepare x86_64 STAGE virgl" 2; }
# regular NAME: the absolute path of the file that variable NAME gives.
regular() {
    local path
    [[ -n ${!1:-} ]] || die "set $1" 2
    path=$(realpath -e -- "${!1}") || die "$1 does not exist: ${!1}" 2
    [[ -f $path && -s $path && -r $path ]] || die "$1 is not a readable, nonempty file: $path" 2
    printf '%s\n' "$path"
}
# QEMU's option parser reads a doubled comma as a literal one.
escape() { printf '%s\n' "${1//,/,,}"; }

(($# == 3 || $# == 4)) || usage
mode=$1 arch=$2 app=${4:-calculator}
case $mode:$arch:$app in
    preflight:x86_64:calculator | preflight:aarch64:calculator) ;;
    prepare:x86_64:virgl) ;;
    desktop:x86_64:calculator | desktop:x86_64:arm64 | desktop:x86_64:dual) ;;
    desktop:aarch64:*) die 'desktop needs x86_64: RBT-OS has no ARM virtualization yet' 2 ;;
    *) usage ;;
esac

# Resolve every caller-relative path before changing directory.
root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd -P)
stage=$(realpath -e -- "$3")
[[ -d $stage && -O $stage && -w $stage ]] || die "STAGE is not your writable directory: $stage" 2
(( (8#$(stat -c %a -- "$stage") & 8#077) == 0 )) || die "STAGE is not private (chmod 700): $stage" 2
[[ $stage/ != "$root"/* ]] || die 'STAGE must be outside the repository' 2
[[ $stage != *:* ]] || die 'STAGE must not contain a colon (QEMU fat: syntax)' 2
[[ ! -L $stage/run ]] || die 'STAGE/run must not be a symlink' 2
qemu=qemu-system-$arch
if [[ $mode == desktop ]]; then
    efi=$(regular OS_EFI)
    home=$(regular HOME_RBO)
    compositor=$(regular COMPOSIT_RBO)
    source "$root/scripts/hostfiles.sh"
    ovmf=$(regular OVMF_CODE)
fi
if [[ $mode != prepare ]]; then
    qemu=${QEMU_BIN:-$qemu}
    found=$(type -P -- "$qemu") || die "QEMU not found: $qemu" 2
    qemu=$(realpath -e -- "$found")
    [[ ${qemu##*/} == "qemu-system-$arch" ]] || die "QEMU does not emulate $arch: $qemu" 2
fi
cd "$root"
[[ -f scripts/run_waydroid.py ]] || die 'scripts/run_waydroid.py is missing'

mkdir -p -- "$stage/run"
work=$(mktemp -d -- "$stage/run/$mode-$arch.XXXXXXXX")
trap 'rm -rf -- "$work/disk.raw" "$work/disk-stage" "$work/esp"' EXIT
# Bash runs these only once the current child exits, so the disk outlives QEMU.
trap 'exit 129' HUP
trap 'exit 130' INT
trap 'exit 143' TERM
printf 'Waydroid %s: %s\n' "$mode" "$work"
# Only disk-stage/root enters the filesystem; temporary files stay beside it.
mkdir -p -- "$work/disk-stage/root" "$work/disk-stage/tmp"
export TMPDIR=$work/disk-stage/tmp

kernel=$stage/kernel/$arch/kernel
media=$stage/media/$arch
payload=(--app-dir "$root/user/android-guest/app")
component=android-calculator
profile=()
case $app in
    virgl) profile=(--virgl) ;;
    arm64 | dual)
        payload=(--app-dir "$stage/jni/out/$app" --bridge-dir "$stage/bridge/verified")
        component=android-abi ;;
esac
python3 -I scripts/waydroid_kernel.py check "$arch" "$stage/kernel/$arch" "${profile[@]}"
python3 -I scripts/waydroid_media.py --arch "$arch" --output "$media" --verify
bash scripts/waydroid_initrd.sh --arch "$arch" "${payload[@]}" "${profile[@]}" \
    --modules-dir "$stage/kernel/$arch/modules" --output "$work/initrd.gz"

# Build ext4 from private copies of the verified images. mke2fs 1.47.0 takes only
# a directory; fakeroot makes its owners root without a host chown or mount.
# desktop leaves 1 MiB before and after the filesystem for the GPT, written last.
bytes=$(( $(stat -Lc %s -- "$media/system.img") + $(stat -Lc %s -- "$media/vendor.img") ))
mib=$(( (bytes + 1048575) / 1048576 + 3072 ))
start=0
[[ $mode == preflight ]] || start=1
truncate -s "$((mib + 2 * start))M" "$work/disk.raw"
mkdir -m700 -- "$work/disk-stage/root/data"
cp --reflink=auto --dereference -- "$media/system.img" "$work/disk-stage/root/system.img"
cp --reflink=auto --dereference -- "$media/vendor.img" "$work/disk-stage/root/vendor.img"
chmod 0444 -- "$work/disk-stage/root/system.img" "$work/disk-stage/root/vendor.img"
fakeroot -- mke2fs -q -t ext4 -b 4096 -m 0 -d "$work/disk-stage/root" \
    -E "offset=$((start * 1048576)),root_owner=0:0" "$work/disk.raw" "$((mib * 256))"

if [[ $mode != preflight ]]; then
    python3 -I scripts/storage/gptmake.py "$work/disk.raw" "$((mib + 2))" 512 \
        "FSCVM-android:linux:1:$mib"
fi
if [[ $mode == prepare ]]; then
    # Read the on-disk tables and the filesystem at the actual guest offset.
    # The successful receipt is published last; no VM or admission is involved.
    sfdisk --verify "$work/disk.raw"
    sfdisk --json "$work/disk.raw" > "$work/gpt.json"
    fs=$(blkid -p -O "$((start * 1048576))" -s TYPE -o value "$work/disk.raw")
    [[ $fs == ext4 ]] || die "expected ext4 at ${start}MiB, found $fs"
    # Bind the copies passed to mke2fs to the pins, not just the source names.
    python3 -I scripts/waydroid_media.py --arch "$arch" --output "$work/disk-stage/root" --verify
    printf '%q ' bash scripts/run_waydroid.sh "$mode" "$arch" "$stage" "$app" > "$work/command"
    printf '\n' >> "$work/command"
    sha256sum -- "$work"/{command,gpt.json,initrd.gz} "$kernel" "$stage/kernel/$arch/config" \
        "$stage/kernel/$arch/modules/"*.ko "$media"/{system,vendor}.img \
        scripts/{run_waydroid.sh,waydroid_kernel.py,waydroid_media.py,waydroid_initrd.sh,storage/gptmake.py} \
        user/android-guest/{init.c,boot.h,app/{app,rbt.rc,waydroid.prop,virgl.prop,virgl-check}} \
        user/linux-guest/{rbt_wl_shim.c,rbt_vsock_proto.h} > "$work/.inputs"
    mv -- "$work/.inputs" "$work/inputs.sha256"
    printf 'Prepared %s %s guest media only (no VM): %s/inputs.sha256\n' "$component" "$app" "$work"
    exit 0
fi

disk="if=none,id=android,format=raw,file=$(escape "$work/disk.raw")"
cmdline='androidboot.hardware=waydroid selinux=0'
smp=2 memory=3072 seconds=90 kvm=(--kvm)
case $mode:$arch in
    preflight:x86_64)
        args=(-nodefaults -machine q35 -enable-kvm -cpu host
              -kernel "$kernel" -initrd "$work/initrd.gz"
              -append "console=ttyS0,115200 rdinit=/init $cmdline loglevel=7"
              -drive "$disk" -device virtio-blk-pci,drive=android) ;;
    preflight:aarch64)
        kvm=()
        args=(-nodefaults -machine virt,gic-version=3 -cpu max -accel tcg
              -kernel "$kernel" -initrd "$work/initrd.gz"
              -append "console=ttyAMA0,115200 rdinit=/init $cmdline loglevel=7"
              -drive "$disk" -device virtio-blk-device,drive=android) ;;
    desktop:x86_64)
        smp=3 memory=6144 seconds=240
        install -Dm600 -- "$efi" "$work/esp/EFI/BOOT/BOOTX64.EFI"
        args=(-machine q35 -enable-kvm -cpu host
              -drive "if=pflash,format=raw,readonly=on,file=$(escape "$ovmf")"
              -drive "format=raw,file=fat:rw:$(escape "$work/esp")"
              -vga none -device virtio-gpu-pci,xres=1024,yres=768
              -drive "$disk" -device nvme,serial=home,drive=android
              -global fw_cfg_io.x-file-slots=64)
        # The guest's entire authority: this disk, and Home's display and input.
        for file in "home=$home" "compositor=$compositor" \
                    "hv/kernel=$kernel" "hv/initrd=$work/initrd.gz"; do
            args+=(-fw_cfg "name=opt/fsc/${file%%=*},file=$(escape "${file#*=}")")
        done
        for value in home-linux=1 home-appliance=1 \
                     hv=linux hv/linux-kind=2 "hv/component-id=$component" \
                     hv/disk=FSCVM-android hv/ram-mib=3072 hv/smp=2 hv/boots=1 \
                     "hv/cmdline=loglevel=7 $cmdline"; do
            args+=(-fw_cfg "name=opt/fsc/${value%%=*},string=${value#*=}")
        done
        if [[ ${WAYDROID_GPU_PROFILE:-venus} == venus ]]; then
            args+=(-fw_cfg "name=opt/fsc/hv/venus,string=1"
                   -fw_cfg "name=opt/fsc/hv/pci,string=1")
        elif [[ ${WAYDROID_GPU_PROFILE:-} == virgl-compat ]]; then
            args+=(-fw_cfg "name=opt/fsc/hv/virgl-compat,string=1")
        fi ;;
esac
args+=(-smp "$smp" -m "$memory" -display none -nic none -monitor none -no-reboot
       -serial file:serial.log -qmp unix:qmp.sock,server=on,wait=off)

# The lock is another user's file in sticky /tmp, so open it read-only. This
# shell holds it, and the VM slot, until after the driver has stopped QEMU.
exec 9</tmp/vst-qemu.lock
flock -x -w 120 9 || die '/tmp/vst-qemu.lock is still busy after 120 s'
# b exits 0 even when it could not get a slot; only the --print line proves
# admission. Take the PID here: inside $(...) BASHPID is the substitution's.
holder=$BASHPID
admitted=$(tools/build/b vm hold --print --pid "$holder" --mem "$memory" --weight "$smp" \
    --max "$((seconds + 10))" --tag "waydroid $mode $arch $app" "${kvm[@]}" 9<&-) ||
    die 'b vm hold failed'
[[ $admitted =~ ^export\ B_VM_STARTED=[0-9]+\ B_VM_WAITED=[0-9]+$ ]] ||
    die 'b vm hold did not confirm a VM slot; not starting QEMU'
python3 -IB scripts/run_waydroid.py "$mode" "$app" "$work" "$seconds" "$qemu" "${args[@]}"

#!/usr/bin/env bash
# User-visible acceptance of Machines on the root desktop, driven by PS/2 input.
# OS_EFI=... NT_CATALOG=... NT_APP_DISK=/path/apps.raw bash scripts/test_machines.sh [all]
#   Four cold boots, each with its own firmware variables, logs and screenshots:
#     seed/    create a machine, pin it, open it from Home and save a note
#     reopen/  prove the saved note, then stop, unpin, reset and delete the machine
#     verify/  check that the removals survive a cold boot
#     absent/  open Machines with neither a catalog nor a disk
#   The first three share one private copy of a fresh image from
#     dotnet fsi --define:HOST_TEST scripts/storage/app_disk.fsx apps.raw
#   The source must be a regular file and is never attached.
#   NT_CATALOG must list Notepad first (package 0). Calculator may follow it.
# OS_EFI=... bash scripts/test_machines.sh absent
#   Only the last boot. NT_CATALOG and NT_APP_DISK are not used.
# The next two are never part of all. Each is one boot with no catalog or disk, and
# needs nested virtualization:
# OS_EFI=... VMLINUZ=... [LINUX_INITRD=...] bash scripts/test_machines.sh linux
#   Linux sessions (opt/fsc/hv), launched on demand. The initrd's session accepts only
#   an ephemeral machine, prints MACHINES-LINUX-READY and stays up for 120 s, so that
#   Stop has something to stop. Without LINUX_INITRD it is built here.
# OS_EFI=... VMLINUZ=... VM_INITRD=... bash scripts/test_machines.sh vm
#   An independent graphical guest (opt/fsc/vm).
# VMLINUZ=... bash scripts/test_machines.sh linux-initrd OUT
#   Only build the LINUX_INITRD of the linux mode, as a new file OUT to copy to another
#   host along with VMLINUZ. No QEMU, EFI, lock or privileges are needed.
# Building the initrd needs the modules of VMLINUZ's own release on this host.
# Every boot runs scripts/machines.py PHASE DIR SECONDS QEMU ARGS..., with the work
# directory as NT_PROOF_DIR for shared evidence. The first failure ends the run.
# Optional: WORKDIR (parent of the work directory, default .cache), QEMU_BIN,
#   TIMEOUT (seconds for each boot, default 120),
#   MEMORY (MiB, default 2048, or 4096 for linux and vm).
# VM slots come from tools/build/b. A host without it takes /tmp/vst-qemu.lock for
# each boot (180 s wait, then exit 3), so the caller must not hold that lock.
set -euo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
usage() { echo "test_machines.sh: $1" >&2; exit 2; }
# regular NAME: print the absolute path of the regular file that variable NAME gives.
regular() {
    local path
    [[ -n ${!1:-} ]] || usage "set $1"
    path=$(realpath -e -- "${!1}") || usage "$1 does not exist: ${!1}"
    [[ -f $path && -s $path && -r $path ]] || usage "$1 is not a readable, nonempty regular file: $path"
    printf '%s\n' "$path"
}
mode=${1:-all}
smp=2 mem=2048 phases=("$mode")
case $mode in
    all) phases=(seed reopen verify absent) ;;
    absent) ;;
    linux | vm) smp=4 mem=4096 ;;
    linux-initrd) (($# == 2)) && [[ -n $2 ]] || usage 'linux-initrd needs one output path' ;;
    *) usage "unknown argument: $mode (expected all, absent, linux, vm or linux-initrd OUT)" ;;
esac
[[ $mode == linux-initrd ]] || (($# <= 1)) || usage "$mode takes no more arguments"
mem=${MEMORY:-$mem}
seconds=${TIMEOUT:-120}

disk= kernel= initrd= build=
grants=()  # QEMU arguments of every boot except absent.
if [[ $mode == linux-initrd ]]; then
    build=$(realpath -m -- "$2")
    [[ ! -e $build ]] || usage "output already exists: $build"
else
    OS_EFI=${OS_EFI:-${B_PIN_EFI:-}}
    efi=$(regular OS_EFI)
    QEMU_BIN=${QEMU_BIN:-$root/models/gpu/qemu/prefix/bin/qemu-system-x86_64}
    qemu=$(regular QEMU_BIN)
fi
case $mode in
    all)
        disk=$(regular NT_APP_DISK)
        # The harness may read the index from another directory.
        NT_CATALOG=$(realpath -e -- "${NT_CATALOG:?set NT_CATALOG}")
        export NT_CATALOG
        # A rejected catalog fails the assignment, and so the script.
        lines=$(python3 -B "$root/harness/nt-host/engine/catalog.py" args "$NT_CATALOG")
        mapfile -t grants <<<"$lines"
        grants+=(-drive if=none,id=apps,file=../apps.raw,format=raw
                 -device nvme,drive=apps,serial=APPBLOCKS
                 -fw_cfg name=opt/fsc/app-blocks,string=1) ;;
    linux | linux-initrd)
        kernel=$(regular VMLINUZ)
        if [[ $mode == linux && -n ${LINUX_INITRD:-} ]]; then
            initrd=$(regular LINUX_INITRD)
        else
            # The release in the bzImage header selects the modules, not the running kernel.
            release=$(python3 -I -c '
import sys
with open(sys.argv[1], "rb") as f:
    head = f.read(0x210)
    if head[0x202:0x206] != b"HdrS": sys.exit("VMLINUZ is not a bzImage")
    f.seek(int.from_bytes(head[0x20e:0x210], "little") + 0x200)
    print(f.read(256).split(b"\0")[0].split()[0].decode())' "$kernel")
            KVER=${KVER:-$release}
        fi ;;
    vm)
        kernel=$(regular VMLINUZ)
        initrd=$(regular VM_INITRD) ;;
esac
source "$root/scripts/hostfiles.sh"

base=${WORKDIR:-$root/.cache}
mkdir -p -- "$base"
work=$(mktemp -d -p "$base" machines.XXXXXXXX)
work=$(realpath -- "$work")
echo "Machines: $work"

# build_initrd OUT: the guest image, with the linux mode's session in it.
build_initrd() {
    [[ $KVER == "$release" && -d $MOD_DIR ]] ||
        usage "VMLINUZ is $release, but the modules are $MOD_DIR (KVER=$KVER)"
    mkdir -p -- "$work/root/bin"
    cat >"$work/root/bin/rbt-guest-session" <<'EOF'
#!/bin/sh
set -eu
kind=${RBT_LINUX_KIND:-unset}
if [ "$kind" != ephemeral ]; then
    echo "MACHINES-LINUX-FAILED: kind=$kind, expected ephemeral" >&2
    exit 1
fi
kernel=$(/bin/busybox uname -r)
uptime=$(/bin/busybox cat /proc/uptime)
echo "MACHINES-LINUX-READY kind=$kind kernel=$kernel uptime=$uptime"
# Stay up until Machines stops this VM.
exec /bin/sleep 120
EOF
    chmod 0755 -- "$work/root/bin/rbt-guest-session"
    INCLUDE_KMODS=1 KMOD_DIR=$MOD_DIR LINUX_GUEST_ROOTFS="$work/root" \
        bash "$root/scripts/build_linux_guest_initrd.sh" "$1"
    rm -rf -- "$work/root"
}
if [[ $mode == linux-initrd ]]; then
    build_initrd "$build"
    rmdir -- "$work"
    echo "LINUX_INITRD=$build (for $release)"
    exit 0
fi
if [[ $mode == linux && -z $initrd ]]; then
    initrd=$work/linux.cpio.gz
    build_initrd "$initrd"
fi
# QEMU's option parser reads a doubled comma as a literal one.
case $mode in
    linux)
        # No opt/fsc/hv/eager: that would start System Linux, which this initrd refuses.
        grants=(-fw_cfg name=opt/fsc/hv,string=linux
                -fw_cfg name=opt/fsc/hv/linux-kind,string=1
                -fw_cfg name=opt/fsc/hv/ram-mib,string=1024
                -fw_cfg "name=opt/fsc/hv/kernel,file=${kernel//,/,,}"
                -fw_cfg "name=opt/fsc/hv/initrd,file=${initrd//,/,,}"
                -fw_cfg name=opt/fsc/hv/cmdline,string=loglevel=4) ;;
    vm)
        grants=(-fw_cfg "name=opt/fsc/vm/kernel,file=${kernel//,/,,}"
                -fw_cfg "name=opt/fsc/vm/initrd,file=${initrd//,/,,}"
                -fw_cfg name=opt/fsc/vm/cmdline,string=fbcon=nodefer
                -fw_cfg name=opt/fsc/vm/grant,string=1701) ;;
esac
export NT_PROOF_DIR=$work
install -Dm0644 -- "$efi" "$work/esp/EFI/BOOT/BOOTX64.EFI"
if [[ -n $disk ]]; then
    cp --reflink=auto --sparse=always -- "$disk" "$work/apps.raw"
    chmod u+rw -- "$work/apps.raw"
fi

lock=(flock --no-fork --verbose -w 180 -E 3 /tmp/vst-qemu.lock)
if [[ -x $root/tools/build/b || -n ${B_PIN_DIR:-} ]]; then
    lock=()
    "$root/tools/build/b" vm hold --pid "$BASHPID" --kvm --weight "$smp" --mem "$mem" \
        --max "$((seconds * ${#phases[@]}))" --tag "machines $mode"
fi
# boot PHASE: become the harness, which runs QEMU inside $work/PHASE. Without b, flock
# execs the harness, which then holds the lock until it exits.
boot() {
    local dir=$work/$1
    [[ $1 != absent ]] || grants=()
    [[ -n $disk && $1 != absent ]] || unset NT_CATALOG NT_APP_DISK
    mkdir -- "$dir"
    install -m0600 -- "$OVMF_VARS" "$dir/vars.fd"
    # The FAT directory is read-only. IDE disks must be writable, so writes to it go to
    # a discarded overlay.
    exec "${lock[@]}" python3 -IB "$root/scripts/machines.py" "$1" "$dir" "$seconds" \
        "$qemu" -machine q35,accel=kvm -cpu host -m "$mem" -smp "$smp" \
        -drive "if=pflash,format=raw,readonly=on,file=${OVMF_CODE//,/,,}" \
        -drive if=pflash,format=raw,file=vars.fd \
        -drive format=raw,snapshot=on,file=fat:../esp -display none -vga none \
        -device virtio-gpu-pci,xres=1024,yres=768 -nic none -monitor none \
        -fw_cfg name=opt/fsc/theme,string=motif \
        -fw_cfg name=opt/rbt-os/desktop-home,string=1 \
        -fw_cfg name=opt/fsc/start-profile,string=desktop \
        -serial file:serial.log -no-reboot -qmp unix:qmp.sock,server=on,wait=off "${grants[@]}"
}
# On SIGTERM the harness stops its QEMU. Only a boot that is still running is signalled.
stop() {
    trap '' TERM INT HUP
    kill $(jobs -pr) 2>/dev/null || :
    wait
    exit 143
}
trap stop TERM INT HUP
for phase in "${phases[@]}"; do
    echo "Machines $phase: $work/$phase"
    boot "$phase" &
    wait "$!"
done
echo "PASS: Machines ${phases[*]} ($work)"

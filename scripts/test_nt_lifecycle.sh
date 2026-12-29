#!/usr/bin/env bash
# OS_EFI=... ENGINE_PAGES=... bash scripts/test_nt_lifecycle.sh pair
# OS_EFI=... NT_CATALOG=... HOME_RBO=... [COMPOSIT_RBO=...] bash scripts/test_nt_lifecycle.sh home
#   Default home proof: one boot, profiles in RAM.
#   NT_APP_DISK=/path/apps.raw: two cold boots, home-save then home-reopen, sharing
#     one private copy of a clean image from
#     dotnet fsi --define:HOST_TEST scripts/storage/app_disk.fsx apps.raw
#     The source is never attached. Boot logs and screenshots are kept in first/ and
#     second/; both boots get the work directory as NT_PROOF_DIR for shared evidence.
#   NT_FRESH_ONLY=1: one boot in mode home-fresh, without a disk.
#   These two options exclude each other and are refused with pair.
# OS_EFI=... NT_CATALOG=... NT_APP_DISK=/path/apps.raw HOME_RBO=... [COMPOSIT_RBO=...] \
#     bash scripts/test_nt_lifecycle.sh storage
#   Three cold boots, storage-seed, storage-disposable then storage-verify, sharing one
#   private copy of the disk as above. NT_CATALOG is the parent of three catalogs, seed/,
#   disposable/ and verify/, one per boot. Logs are kept in work subdirectories of the
#   same names. NT_APP_DISK is required and NT_FRESH_ONLY is refused.
# OS_EFI=... NT_CATALOG=... NT_APP_DISK=/path/apps.raw NOTES_RBO=... TIMEOUT=220 \
#     bash scripts/test_nt_lifecycle.sh activation
#   One boot of the root desktop (DesktopHome, not Home.rbo) with a private copy of the
#   disk. Its Apps menu runs Shell Deny, then Shell Guest, whose ShellExecuteW opens
#   Notes. NT_CATALOG must hold org.rbt.shellguest as package 0, and org.rbt.shelldeny.
#   NOTES_RBO is user/apps/pkg_notes/build.sh's output. Logs and screenshots are kept in
#   boot/. NT_APP_DISK is required, NT_FRESH_ONLY is refused and HOME_RBO is not used.
# TIMEOUT (default 120 seconds) applies to each boot.
# ENGINE_PAGES must be a desktop engine image (build.sh --desktop).
# For home, NT_CATALOG is the OUT directory of harness/nt-host/engine/catalog-proof.sh.
set -euo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
efi=${OS_EFI:-${B_PIN_EFI:?set OS_EFI or use the pinned EFI}}
usage() { echo "test_nt_lifecycle.sh: $1" >&2; exit 2; }
case ${NT_FRESH_ONLY:-} in
    ''|1) ;;
    *) usage 'NT_FRESH_ONLY must be 1 or unset' ;;
esac
if [[ -n ${NT_APP_DISK+set} ]]; then
    [[ -n $NT_APP_DISK || ${1:-pair} == @(storage|activation) ]] || usage 'NT_APP_DISK is empty; unset it for the RAM proof'
    [[ -z ${NT_FRESH_ONLY:-} ]] || usage 'NT_APP_DISK and NT_FRESH_ONLY=1 exclude each other'
fi
case ${1:-pair} in
    home) ;;
    storage|activation)
        [[ -n ${NT_APP_DISK:-} ]] || usage "$1 requires NT_APP_DISK"
        [[ -z ${NT_FRESH_ONLY:-} ]] || usage "$1 refuses NT_FRESH_ONLY"
        ;;
    *) [[ -z ${NT_APP_DISK:-}${NT_FRESH_ONLY:-} ]] || usage 'NT_APP_DISK requires home, storage or activation; NT_FRESH_ONLY requires home' ;;
esac
# grant DIR: check a catalog and append its QEMU arguments, one per line, for the next boot.
grants=()
grant() {
    local lines
    # A rejected catalog fails the assignment, and so the script.
    lines=$(python3 -B "$root/harness/nt-host/engine/catalog.py" args "$1")
    grants+=("$lines")
}
# Boot i runs harness mode modes[i] in $work/dirs[i], or in $work itself, with grants[i].
dirs=()
disk=
case ${1:-pair} in
    pair)
        mode=pair; w=1920; h=1080
        modes=(pair)
        pages=$(realpath -e -- "${ENGINE_PAGES:?set ENGINE_PAGES}")
        args=(-fw_cfg "name=opt/fsc/pager,file=${pages//,/,,}"
              -fw_cfg name=opt/fsc/engine,string=1 -fw_cfg name=opt/fsc/engine-screen,string=1)
        ;;
    home|storage)
        mode=$1; w=1024; h=768
        if [[ -n ${NT_FRESH_ONLY:-} ]]; then mode=home-fresh; fi
        modes=("$mode")
        if [[ -n ${NT_APP_DISK:-} ]]; then
            disk=$(realpath -e -- "$NT_APP_DISK")
            [[ -f $disk ]] || usage "NT_APP_DISK is not a regular file: $disk"
            if [[ $mode == storage ]]; then
                dirs=(seed disposable verify)
                modes=("${dirs[@]/#/storage-}")
            else
                mode=home-disk
                dirs=(first second)
                modes=(home-save home-reopen)
            fi
        fi
        home=$(realpath -e -- "${HOME_RBO:?set HOME_RBO}")
        package=$(realpath -e -- "${COMPOSIT_RBO:-${home%/*}/Composit.rbo}")
        : "${NT_CATALOG:?set NT_CATALOG}"
        # Check every catalog before the first boot.
        for i in "${!modes[@]}"; do
            if [[ $mode == storage ]]; then grant "$NT_CATALOG/${dirs[i]}"; else grant "$NT_CATALOG"; fi
        done
        args=(-fw_cfg "name=opt/fsc/home,file=${home//,/,,}" -fw_cfg "name=opt/fsc/compositor,file=${package//,/,,}")
        ;;
    activation)
        mode=activation; w=1024; h=768
        modes=(activation)
        dirs=(boot)
        disk=$(realpath -e -- "$NT_APP_DISK")
        [[ -f $disk ]] || usage "NT_APP_DISK is not a regular file: $disk"
        notes=$(realpath -e -- "${NOTES_RBO:?set NOTES_RBO}")
        # The harness reads the menu's order from the index, from another directory.
        NT_CATALOG=$(realpath -e -- "${NT_CATALOG:?set NT_CATALOG}")
        export NT_CATALOG
        grant "$NT_CATALOG"
        args=(-fw_cfg name=opt/rbt-os/desktop-home,string=1
              -fw_cfg name=opt/fsc/start-profile,string=desktop
              -fw_cfg "name=opt/fsc/pkg-notes,file=${notes//,/,,}")
        ;;
    *) echo 'usage: test_nt_lifecycle.sh pair|home|storage|activation' >&2; exit 2 ;;
esac
source "$root/scripts/hostfiles.sh"
qemu=$(realpath -e -- "${QEMU_BIN:-$root/models/gpu/qemu/prefix/bin/qemu-system-x86_64}")
seconds=${TIMEOUT:-120}
mem=${MEMORY:-2048}
work=$(mktemp -d -p "${WORKDIR:-$root/.cache}" "nt-$mode.XXXXXXXX")
work=$(realpath -- "$work")
echo "NT $mode: $work"
boots=${#modes[@]}
if [[ $mode == activation ]]; then
    # Only this mode names the one program that may open Notes.
    python3 -B "$root/harness/nt-host/engine/catalog.py" selector "$NT_CATALOG" 0 nt:org.rbt.shellguest > "$work/home-notes"
    args+=(-fw_cfg "name=opt/fsc/home-notes,file=${work//,/,,}/home-notes")
fi
if [[ -n $disk ]]; then
    cp --reflink=auto --sparse=always -- "$disk" "$work/apps.raw"
    chmod u+rw -- "$work/apps.raw"
    export NT_PROOF_DIR=$work
    # Each boot runs in its own subdirectory, with its own firmware variables.
    args+=(-drive if=pflash,format=raw,file=vars.fd
           -drive if=none,id=apps,file=../apps.raw,format=raw
           -device nvme,drive=apps,serial=APPBLOCKS
           -fw_cfg name=opt/fsc/app-blocks,string=1)
fi
if [[ -x $root/tools/build/b || -n ${B_PIN_DIR:-} ]]; then
    "$root/tools/build/b" vm hold --pid "$BASHPID" --kvm --weight 2 --mem "$mem" --max "$((seconds * boots))" --tag nt-lifecycle
fi
# boot I: replace this shell with the harness, which runs QEMU inside boot I's directory.
boot() {
    local dir=$work${dirs[$1]:+/${dirs[$1]}} granted=()
    if [[ -n ${grants[$1]:-} ]]; then mapfile -t granted <<<"${grants[$1]}"; fi
    install -Dm0644 "$efi" "$dir/esp/EFI/BOOT/BOOTX64.EFI"
    if [[ -n $disk ]]; then install -m0600 "$OVMF_VARS" "$dir/vars.fd"; fi
    exec python3 -IB "$root/scripts/nt_lifecycle.py" "${modes[$1]}" "$dir" "$seconds" \
        "$qemu" -machine q35,accel=kvm -cpu host -m "$mem" -smp 2 \
        -drive "if=pflash,format=raw,readonly=on,file=${OVMF_CODE//,/,,}" \
        -drive format=raw,file=fat:rw:esp -display none -vga none \
        -device "virtio-gpu-pci,xres=$w,yres=$h" -nic none -monitor none \
        -fw_cfg name=opt/fsc/theme,string=motif \
        -serial file:serial.log -no-reboot -qmp unix:qmp.sock,server=on,wait=off "${granted[@]}" "${args[@]}"
}
# This shell holds the VM slot across every boot, so pass a stop on to the current one.
stop() {
    trap '' TERM INT HUP
    local child
    for child in $(jobs -p); do kill "$child" 2>/dev/null || :; done
    wait || :
    exit 143
}
for ((i = 0; i < boots - 1; i++)); do
    trap stop TERM INT HUP
    boot "$i" &
    wait "$!"
    trap - TERM INT HUP
done
boot "$((boots - 1))"

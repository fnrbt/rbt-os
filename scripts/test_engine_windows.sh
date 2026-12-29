#!/usr/bin/env bash
# WORKDIR=/writable/scratch B_PINS='efi qemu nonative' tools/build/b run bash scripts/test_engine_windows.sh
# ENGINE_PAGES may name a prebuilt engine.pages from the same source as the EFI.
# NT_DISKS=1 holds each F12 hive flush for live peer input and checks the stopped image.
# NT_RECOVERY=1 (fresh NT_DISKS=1 WINAPPS=1 run) cuts QEMU during a third
# F12, then cold-boots the same media. TIMEOUT applies to each boot.
# NT_HOTKEYS=1 exercises desktop hotkeys before launching optional Win32 apps.
# WINAPPS=1 plays WinMine and exercises independent live Calculators across both F12s.
# With NT_DISKS=1, also reopen each desktop's distinct WinMine difficulty after F12.
# Add NOTEPAD=1 for fast Alt+Tab round trips and peer clipboard isolation.
# NT_REGEDIT=1 NT_DISKS=1 opens stock Registry Editor (F3) and checks
# distinct HKCR and HKCC selections in each desktop's committed DEFAULT hive.
# NT_PUZZLES=1 builds Simon Tatham's Fifteen (F8) with the pinned MinGW
# compiler and downloads verified headers/source, or use matching ENGINE_PAGES.
# NT_DOCUMENTS=1 exercises Clipboard Viewer (F4), Notepad Save As/Open (F7)
# and D:\notes.txt (F9). In the common file list Ctrl+C copies the selected
# name and Delete asks before permanent removal. The proof deletes only
# desktop 0's snapshot.clp after F12 and checks the final files on both D: volumes.
# D: is a private CowFs volume on each NT disk; the DEFAULT hive's Documents key is
# only read, to import the files of older versions once. Both tests require NT_DISKS=1
# to check persistence across F12; add NT_RECOVERY=1 WINAPPS=1 for cold boot.
# LINUX_DESKTOP=1 checks the same xterm shell and Xorg scanout after each restart.
# HOME_DESKTOP=1 adds Home, Dinah and the browser to that Linux run. Supply
# HOME_RBO, WISP_UNIT and either BROWSER_IMAGE or a listening BROWSER_SOCKET.
# BROWSER_LIVE=1 uses a --live BROWSER_IMAGE launched from Home instead of
# the tile. The HTTP fixture and guest DNS require private network/mount namespaces.
# With the host producer, the socket serves only one boot.
# COM2 remains connected until QEMU exits. The producer's own timeout (90s
# in serve.py) is separate from TIMEOUT, including when using SSH forwarding.
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/.." && pwd)
: "${WORKDIR:=$ROOT/.cache/engine-windows-$$}"
WORKDIR=$(realpath -m -- "$WORKDIR")
boots=1
browser=()
network=(-nic none)
isolate=()
if [[ ${BROWSER_LIVE:-0} == 1 && ( ${HOME_DESKTOP:-0} != 1 || -z ${BROWSER_IMAGE:-} ) ]]; then
    echo 'BROWSER_LIVE requires HOME_DESKTOP=1 and a live BROWSER_IMAGE' >&2
    exit 2
fi
if [[ ${NT_PUZZLES:-0} == 1 || ${NT_DOCUMENTS:-0} == 1 || ${NT_REGEDIT:-0} == 1 ]] && [[ ${NT_DISKS:-0} != 1 ]]; then
    echo 'NT_PUZZLES, NT_DOCUMENTS and NT_REGEDIT require NT_DISKS=1' >&2
    exit 2
fi
if [[ ${HOME_DESKTOP:-0} == 1 ]]; then
    if [[ ${LINUX_DESKTOP:-0} != 1 || ${NT_RECOVERY:-0} == 1 ]]; then
        echo 'HOME_DESKTOP requires LINUX_DESKTOP=1 without NT_RECOVERY' >&2
        exit 2
    fi
    home=$(realpath -- "${HOME_RBO:?supply home.rbo}")
    package=$(realpath -e -- "${COMPOSIT_RBO:-${home%/*}/Composit.rbo}")
    [[ -s $home ]] || { printf 'Missing Home RBO: %s\n' "$home" >&2; exit 2; }
    unit=$(realpath -- "${WISP_UNIT:?set WISP_UNIT to the normal Dinah client directory}")
    for file in dinah.elf counters.dnu blend.rbx; do
        [[ -s $unit/$file ]] || { printf 'Missing Wisp file: %s\n' "$unit/$file" >&2; exit 2; }
    done
    if [[ -n ${BROWSER_IMAGE:-} ]]; then
        [[ -s $BROWSER_IMAGE && -z ${BROWSER_SOCKET:-} ]] || { echo 'supply only one browser source' >&2; exit 2; }
        image=$(realpath -- "$BROWSER_IMAGE")
        browser=(-fw_cfg "name=opt/fsc/browser-image,file=${image//,/,,}")
    else
        socket=$(realpath -- "${BROWSER_SOCKET:?start the browser producer or set BROWSER_IMAGE}")
        [[ -S $socket ]] || { printf 'Missing browser socket: %s\n' "$socket" >&2; exit 2; }
        browser=(-serial "unix:${socket//,/,,}")
    fi
    # Combined boot media plus ACPI exceed QEMU's default 32 fw_cfg slots.
    browser+=(-global fw_cfg_io.x-file-slots=64
             -fw_cfg "name=opt/fsc/home,file=${home//,/,,}"
             -fw_cfg "name=opt/fsc/compositor,file=${package//,/,,}"
             -fw_cfg name=opt/fsc/wisp,string=1
             -fw_cfg "name=opt/fsc/dinah,file=${unit//,/,,}/dinah.elf"
             -fw_cfg "name=opt/fsc/dinah-unit,file=${unit//,/,,}/counters.dnu"
             -fw_cfg "name=opt/fsc/caps-box,file=${unit//,/,,}/blend.rbx")
    if [[ ${BROWSER_LIVE:-0} == 1 ]]; then
        browser+=(-fw_cfg name=opt/fsc/browser-live,string=1)
        network=(-netdev user,id=web,ipv6=off -device virtio-net-pci,netdev=web)
    else
        browser+=(-fw_cfg name=opt/fsc/browser,string=1)
    fi
fi
if [[ ${NT_RECOVERY:-0} == 1 ]]; then
    if [[ ${NT_DISKS:-0} != 1 || ${WINAPPS:-0} != 1 ]]; then
        echo 'NT_RECOVERY requires NT_DISKS=1 WINAPPS=1' >&2
        exit 2
    fi
    boots=2
fi
efi=${OS_EFI:-${B_PIN_EFI:?set OS_EFI or run with a pinned EFI}}
[[ -s $efi ]] || { printf 'Missing EFI: %s\n' "$efi" >&2; exit 2; }
if [[ -z ${ENGINE_PAGES:-} ]]; then
    cache=${REACTOS_MODULE_CACHE:-${XDG_CACHE_HOME:-$HOME/.cache}/fsc-reactos-modules/57f246028d7c0d0c4d31742f81d1becc991ff727}
    bash "$ROOT/harness/nt-host/engine/build.sh" "$cache" "$WORKDIR/image" --desktop
    ENGINE_PAGES=$WORKDIR/image/engine.pages
fi
[[ -s $ENGINE_PAGES ]] || { printf 'Missing engine pages: %s\n' "$ENGINE_PAGES" >&2; exit 2; }
pages=$(realpath -- "$ENGINE_PAGES")
source "$ROOT/scripts/hostfiles.sh"
qemu=$(realpath -- "${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}")
seconds=${TIMEOUT:-120}
memory=${MEMORY:-2048}
extra=()
cpus=2
if [[ ${LINUX_DESKTOP:-0} == 1 ]]; then
    cpus=4
    memory=${MEMORY:-3584}
    seconds=${TIMEOUT:-240}
    if [[ ${HOME_DESKTOP:-0} == 1 ]]; then seconds=${TIMEOUT:-300}; fi
    initrd=${INITRD:-$WORKDIR/desktop.cpio.gz}
    if [[ -z ${INITRD:-} ]]; then bash harness/hv/mkdesktop.sh "$initrd"; fi
    initrd=$(realpath -- "$initrd")
    extra+=(-fw_cfg name=opt/fsc/hv,string=linux
            -fw_cfg "name=opt/fsc/hv/kernel,file=${VMLINUZ//,/,,}"
            -fw_cfg "name=opt/fsc/hv/initrd,file=${initrd//,/,,}"
            -fw_cfg name=opt/fsc/hv/cmdline,string=loglevel=4
            -fw_cfg name=opt/fsc/hv/gpu,string=800x600
            -fw_cfg name=opt/fsc/hv/smp,string=2
            -fw_cfg name=opt/fsc/hv/ram-mib,string=1024)
fi

driver=("$ROOT/scripts/engine_windows.py")
if [[ ${NT_DISKS:-0} == 1 ]]; then
    driver=("$ROOT/scripts/engine_nt_disks.py" run)
    # Without a variables flash OVMF writes NvVars on the first FAT volume.
    install -Dm600 "$OVMF_VARS" "$WORKDIR/vars.fd"
    extra+=(-drive if=pflash,unit=1,format=raw,file=vars.fd)
    # The window oracle runs QEMU inside WORKDIR, alongside the persistent image.
    extra+=(-drive file=blkdebug::nt-disks.raw,if=none,id=test-drive,format=raw,cache=writeback
            -device nvme,drive=test-drive,serial=fsc-nt-disks
            -trace events=nt-disks.events,file=nt-disks.trace
            -fw_cfg name=opt/fsc/nt/disk0,string=FSCVM-nt-a
            -fw_cfg name=opt/fsc/nt/disk1,string=FSCVM-nt-b)
fi

mkdir -p "$WORKDIR/esp/EFI/BOOT"
install -m 0644 "$efi" "$WORKDIR/esp/EFI/BOOT/BOOTX64.EFI"
# A standalone KVM host can run just the drivers and prebuilt EFI/pages.
if [[ -x "$ROOT/tools/build/b" || -n ${B_PIN_DIR:-} ]]; then
    "$ROOT/tools/build/b" vm hold --pid "$BASHPID" --kvm --weight "$cpus" --mem "$memory" \
        --max "$((seconds * boots))" --tag engine-screen
fi

if [[ ${BROWSER_LIVE:-0} == 1 ]]; then
    # libslirp forwards the DHCP resolver to the namespace-local DNS server.
    printf 'nameserver 127.0.0.2\n' >"$WORKDIR/resolv.conf"
    isolate=(unshare -mn -- sh -ec '
        ip link set lo up
        mount --bind "$1" /etc/resolv.conf
        shift
        exec "$@"
    ' mixed-browser "$WORKDIR/resolv.conf")
fi

# q35's built-in relative PS/2 mouse and keyboard; no USB tablet or host window.
# The driver grabs the horizontal Motif title and clicks its close button.
exec "${isolate[@]}" python3 -IB "${driver[@]}" "$WORKDIR" "$seconds" \
    "$qemu" -machine q35,accel=kvm -cpu host -m "$memory" -smp "$cpus" "${extra[@]}" \
    -drive "if=pflash,unit=0,format=raw,readonly=on,file=${OVMF_CODE//,/,,}" \
    -drive format=raw,file=fat:rw:esp \
    -display none -vga none -device virtio-gpu-pci,xres=1920,yres=1080 \
    "${network[@]}" -monitor none -serial file:serial.log "${browser[@]}" -no-reboot \
    -qmp unix:qmp.sock,server=on,wait=off \
    -fw_cfg name=opt/fsc/theme,string=motif \
    -fw_cfg "name=opt/fsc/pager,file=${pages//,/,,}" \
    -fw_cfg name=opt/fsc/engine,string=1 \
    -fw_cfg name=opt/fsc/engine-screen,string=1

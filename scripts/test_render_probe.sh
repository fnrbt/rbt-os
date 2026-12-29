#!/usr/bin/env bash
# RBT render probe under tools/build/b run. GL=0 is the no-VirGL control.
# Standalone KVM with a prepared image (also needs hostfiles.sh and render_probe_qmp.py):
# OS_EFI=BOOTX64.EFI QEMU_BIN=qemu-system-x86_64 GL=0 RENDER_DEPTH=2 bash scripts/test_render_probe.sh
# GL=1 requires GPU_WORKER=/absolute/path/gpu-worker.elf, built from this tree
# by user/gpu-worker/build.sh. No installed worker is looked up. The EGL run reads
# its scanout over a private VNC socket, using d3d9_check.py and what it imports.
# GL_DISPLAY=sdl,gl=on uses a private Xvfb and software GL for hosts where
# the EGL render node is unavailable; otherwise the GL run uses egl-headless.
set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$HERE/.." && pwd)"
fail() { echo "RENDER-PROBE: FAIL: $*" >&2; exit 1; }

EFI="${B_PIN_EFI:-${OS_EFI:?run with tools/build/b run or supply OS_EFI}}"
[[ -s "$EFI" ]] || fail "missing EFI: $EFI"
source "$HERE/hostfiles.sh"
QEMU="${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}"
command -v "$QEMU" >/dev/null || fail "QEMU not found: $QEMU"
[[ -r /dev/kvm && -w /dev/kvm ]] || fail "KVM requires read/write access to /dev/kvm"
limit="${TIMEOUT:-120}"
[[ "$limit" =~ ^[1-9][0-9]*$ ]] || fail "TIMEOUT must be a positive integer"

runner=()
capture=qmp
memory=512
extra=()
case "${GL:-1}" in
    1)
        mode=virgl
        worker="${GPU_WORKER:?GL=1 requires GPU_WORKER=/absolute/path from user/gpu-worker/build.sh}"
        [[ $worker == /* ]] || fail "GPU_WORKER must be an absolute path: $worker"
        [[ -f $worker && -r $worker && -s $worker ]] || fail "missing GPU_WORKER: $worker"
        extra+=(-fw_cfg "name=opt/fsc/gpu-worker,file=${worker//,/,,}")
        # The PAL host has a 768 MiB heap, besides native scene scratch.
        memory=3072
        device=virtio-gpu-gl-pci
        display="${GL_DISPLAY:-egl-headless,rendernode=/dev/dri/renderD128}"
        case "$display" in
            egl-headless,rendernode=/dev/dri/renderD128)
                [[ -r /dev/dri/renderD128 && -w /dev/dri/renderD128 ]] ||
                    fail "no read/write access to /dev/dri/renderD128; use GL_DISPLAY=sdl,gl=on for Xvfb"
                # QMP has no surface to dump for a GL texture. QEMU makes this socket in
                # the work directory it runs in, so its other paths must be absolute.
                capture=egl
                extra+=(-vnc unix:scanout.sock)
                QEMU=$(realpath -s -- "$(command -v "$QEMU")")
                OVMF_CODE=$(realpath -s -- "$OVMF_CODE")
                ;;
            sdl,gl=on)
                for cmd in xvfb-run Xvfb xauth xwininfo import; do
                    command -v "$cmd" >/dev/null || fail "Xvfb capture requires $cmd"
                done
                runner=(env LIBGL_ALWAYS_SOFTWARE=1 SDL_VIDEODRIVER=x11 SDL_VIDEO_WINDOW_POS=0,0
                        xvfb-run -a -s '-screen 0 1920x1440x24')
                capture=x11
                ;;
            *) fail "GL_DISPLAY must be egl-headless,rendernode=/dev/dri/renderD128 or sdl,gl=on" ;;
        esac
        ;;
    0) mode=software; device=virtio-gpu-pci; display=none ;;
    *) fail "GL must be 0 or 1" ;;
esac

devices=$("$QEMU" -device help 2>&1) || fail "cannot query QEMU devices: $devices"
[[ "$devices" == *"name \"$device\""* ]] ||
    fail "$QEMU lacks $device; set QEMU_BIN=/usr/bin/qemu-system-x86_64 explicitly for VirGL"
backends=$("$QEMU" -display help 2>&1) || fail "cannot query QEMU displays: $backends"
grep -Fxq "${display%%,*}" <<< "$backends" || fail "$QEMU lacks display backend ${display%%,*}"

if [[ -n ${BROWSER_IMAGE:-} ]]; then
    [[ -s $BROWSER_IMAGE && -z ${BROWSER_SOCKET:-} ]] || fail "provide a browser image or socket, not both"
fi
probe="name=opt/fsc/render-probe,string=$mode"
if [[ ${DIRECT_EDITOR:-0} = 1 ]]; then
    [[ $mode = software && ${HOME_DESKTOP:-0} = 0 && ${NATIVE_APPS:-0} = 0 &&
       -z ${ROOT_DISK:-}${ROOT_CASE:-}${RENDER_BOX:-}${WISP_UNIT:-}${BROWSER_SOCKET:-} ]] ||
        fail "DIRECT_EDITOR requires GL=0 without other probes"
    mode=direct-editor
    probe="name=opt/fsc/direct-editor,string=1"
elif [[ ${HOME_DESKTOP:-0} = 1 ]]; then
    [[ $mode = software && ${NATIVE_APPS:-0} != 1 &&
       -z ${ROOT_DISK:-}${ROOT_CASE:-}${RENDER_BOX:-}${WISP_UNIT:-}${BROWSER_SOCKET:-} ]] ||
        fail "HOME_DESKTOP requires GL=0 without other probes"
    mode=home
    if [[ ${HOME_RECOVERY:-0} = 1 ]]; then mode=home-recovery; fi
    : "${HOME_RBO:?supply home.rbo from user/home/build.sh}"
    probe="name=opt/fsc/home,file=${HOME_RBO//,/,,}"
    if [[ $mode == home ]]; then
        package=${COMPOSIT_RBO:-$(dirname -- "$HOME_RBO")/Composit.rbo}
        [[ -s $package ]] || fail "missing desktop package: $package"
        extra+=(-fw_cfg "name=opt/fsc/compositor,file=${package//,/,,}")
    fi
elif [[ -n ${ROOT_DISK:-} ]]; then
    [[ $mode = software && -z ${RENDER_BOX:-}${WISP_UNIT:-} && -f $ROOT_DISK ]] || fail "root desktop requires GL=0 and a provisioned disk"
    mode=${ROOT_CASE:?choose a root desktop probe}
    probe="name=opt/fsc/root-env,string=1"
    extra=(-drive "if=none,id=rootvol,file=${ROOT_DISK//,/,,},format=raw" -device nvme,drive=rootvol,serial=FSCROOT)
    case "$mode" in
        home-save|home-restore|home-revoke|home-denied|home-life-save|home-life-restore|home-swap|home-rollback|home-default|home-recovery)
            extra+=(-fw_cfg name=opt/fsc/home,string=1)
            if [[ $mode = home-revoke ]]; then extra+=(-fw_cfg name=opt/fsc/revoke-document,string=1); fi ;;
        pair-save|pair-restore)
            extra+=(-fw_cfg name=opt/fsc/dinah,string=1) ;;
        apps-save|apps-restore|apps-memory|apps-revoke|apps-denied)
            document=${PDF_PACK:-$ROOT/../rbt-wisp/pdfviewer/PdfPages.rbp}
            [[ -s $document ]] || fail "missing PDF_PACK: $document"
            extra+=(-fw_cfg "name=opt/fsc/apps,file=${document//,/,,}")
            if [[ $mode = apps-revoke ]]; then extra+=(-fw_cfg name=opt/fsc/revoke-document,string=1); fi ;;
        web-save|web-restore|web-memory)
            [[ -n ${BROWSER_IMAGE:-}${BROWSER_SOCKET:-} ]] || fail "supply BROWSER_IMAGE or BROWSER_SOCKET"
            extra+=(-fw_cfg name=opt/fsc/browser,string=1) ;;
        *) fail "unknown root desktop probe: $mode" ;;
    esac
    if [[ $mode = *-memory ]]; then extra+=(-fw_cfg name=opt/fsc/ephemeral,string=1); fi
elif [[ -n ${BROWSER_SOCKET:-}${BROWSER_IMAGE:-}${WISP_UNIT:-} ]]; then
    [[ $mode = software && -z ${RENDER_BOX:-} && ${NATIVE_APPS:-0} != 1 ]] || fail "Browser and Wisp require GL=0 without RENDER_BOX or NATIVE_APPS"
    if [[ -n ${WISP_UNIT:-} ]]; then
        mode=wisp
        probe="name=opt/fsc/wisp,string=1"
        extra=(-fw_cfg "name=opt/fsc/dinah,file=${WISP_UNIT//,/,,}/dinah.elf"
               -fw_cfg "name=opt/fsc/dinah-unit,file=${WISP_UNIT//,/,,}/counters.dnu"
               -fw_cfg "name=opt/fsc/caps-box,file=${WISP_UNIT//,/,,}/blend.rbx")
    fi
    if [[ -n ${BROWSER_SOCKET:-}${BROWSER_IMAGE:-} ]]; then
        if [[ $mode = wisp ]]; then
            extra+=(-fw_cfg "$probe")
            mode=combined
        else
            mode=browser
        fi
        probe="name=opt/fsc/browser,string=1"
    fi
elif [[ ${NATIVE_APPS:-0} = 1 ]]; then
    [[ $mode = software && -z ${RENDER_BOX:-} ]] || fail "NATIVE_APPS requires GL=0 without RENDER_BOX"
    mode=apps
    document=${PDF_PACK:-$ROOT/../rbt-wisp/pdfviewer/PdfPages.rbp}
    [[ -s $document ]] || fail "missing PDF_PACK: $document"
    probe="name=opt/fsc/apps,file=${document//,/,,}"
fi
if [[ -n ${BROWSER_IMAGE:-} ]]; then
    extra+=(-fw_cfg "name=opt/fsc/browser-image,file=${BROWSER_IMAGE//,/,,}")
elif [[ -n ${BROWSER_SOCKET:-} ]]; then
    extra+=(-serial "unix:${BROWSER_SOCKET//,/,,}")
fi
if [[ -n ${RENDER_BOX:-} ]]; then
    [[ $mode = software && -s $RENDER_BOX ]] || fail "RENDER_BOX requires GL=0 and a packaged blend image"
    extra=(-fw_cfg "name=opt/fsc/render-box,file=$RENDER_BOX")
fi
case "${RENDER_DEPTH:-1}" in
    1) ;;
    2)
        [[ $mode = software && -z ${RENDER_BOX:-} ]] ||
            fail "RENDER_DEPTH=2 requires GL=0 without other probes"
        mode=recursive
        extra+=(-fw_cfg name=opt/fsc/render-depth,string=2)
        ;;
    *) fail "RENDER_DEPTH must be 1 or 2" ;;
esac
base="${WORKDIR:-$ROOT/models/gpu/runs/render-probe}"
mkdir -p "$base"
base="$(cd "$base" && pwd)"
work="$(mktemp -d "$base/$mode.XXXXXX")"
mkdir -p "$work/esp/EFI/BOOT"
install -m 0644 "$EFI" "$work/esp/EFI/BOOT/BOOTX64.EFI"
sock="$(sock_dir "$work")/qmp.sock"

# Acquire local VM/KVM slots before starting the guest's deadline.
if [[ -x "$ROOT/tools/build/b" || -n ${B_PIN_EFI:-} ]]; then
    "$ROOT/tools/build/b" vm hold --pid "$BASHPID" --kvm --mem "$memory" --max "$limit" --tag "render-probe $mode"
fi
printf 'RENDER-PROBE: %s (%s, %s, %s)\n' "$mode" "$QEMU" "$display" "$work"
"${runner[@]}" python3 -I "$HERE/render_probe_qmp.py" "$mode" "$capture" "$limit" "$work" "$sock" \
    "$QEMU" -enable-kvm -cpu host -machine q35 -smp 1 -m "$memory" \
    -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" \
    -drive "format=raw,file=fat:rw:$work/esp" \
    -name render-probe -vga none -device "$device,id=render-gpu,xres=1024,yres=768" \
    -display "$display" -monitor none -nic none -no-reboot \
    -fw_cfg name=opt/fsc/theme,string=motif -fw_cfg "$probe" \
    -serial "file:$work/serial.log" "${extra[@]}" \
    -qmp "unix:$sock,server=on,wait=off"
if [[ -n ${RENDER_BOX:-} ]]; then
    grep -aF '[RENDER-PROBE] loaded renderer tint PASS' "$work/serial.log"
fi

#!/usr/bin/env bash
# On the KVM host: bash scripts/test_browser_live.sh certs "$WORKDIR"
# bash user/browser/guest.sh "$image" --live
# Fixture-only check (no VM): bash scripts/test_browser_live.sh fixtures "$WORKDIR"
# WORKDIR=... OS_EFI=... HOME_RBO=... COMPOSIT_RBO=... BROWSER_IMAGE=... \
#   [BROWSER_CA_BUNDLE=...] [MEDIA_IMAGE=...] bash scripts/test_browser_live.sh
# MEDIA_IMAGE enables stills + muted H.264. BROWSER_MOVIE=0 tests only stills.
# BROWSER_AUDIO=1 needs an image with a JS compiler for the unmute gesture.
# BROWSER_FONT can supply a local TTF instead of DejaVu Sans Mono.
# BROWSER_STORAGE=1 provisions a fresh JFS disk for URL restore and Ctrl+S.
set -euo pipefail
if [[ ${1:-} == certs && $# == 2 ]]; then
    umask 077
    mkdir -p -- "$2"
    cd -- "$2"
    # Reissuing a leaf must not invalidate an already built guest image.
    if [[ ! -e ca.pem ]]; then
        openssl req -new -x509 -newkey ec -pkeyopt ec_paramgen_curve:P-256 -nodes -days 7 \
            -keyout ca.key -out ca.pem -subj '/CN=RBT local browser acceptance CA' \
            -addext basicConstraints=critical,CA:TRUE -addext keyUsage=critical,keyCertSign
    fi
    issue() {
        openssl req -new -newkey ec -pkeyopt ec_paramgen_curve:P-256 -nodes \
            -keyout "$1.key" -subj '/CN=host.test' |
            openssl x509 -req -days 3 -CA ca.pem -CAkey ca.key -CAcreateserial -out "$1.pem" \
                -extfile <(printf '%s\n' basicConstraints=critical,CA:FALSE keyUsage=critical,digitalSignature \
                    extendedKeyUsage=serverAuth "subjectAltName=DNS:$2")
    }
    issue server host.test
    issue wrong other.test
    # A matching SAN alone must not suffice either.
    openssl req -new -x509 -newkey ec -pkeyopt ec_paramgen_curve:P-256 -nodes -days 3 \
        -keyout untrusted.key -out untrusted.pem -subj '/CN=host.test' \
        -addext basicConstraints=critical,CA:FALSE -addext subjectAltName=DNS:host.test \
        -addext extendedKeyUsage=serverAuth -addext keyUsage=critical,digitalSignature
    realpath ca.pem
    exit
fi

root=$(cd "$(dirname "$0")/.." && pwd)
font=${BROWSER_FONT:-$(fc-match -f '%{file}' 'DejaVu Sans Mono')}
BROWSER_FONT=$(realpath -e -- "$font")
export BROWSER_FONT
media=0
if [[ -n ${MEDIA_IMAGE:-} || ${1:-} == fixtures ]]; then media=1; fi
export BROWSER_MOVIE=${BROWSER_MOVIE:-$media}
export BROWSER_AUDIO=${BROWSER_AUDIO:-0}
case "$media$BROWSER_MOVIE$BROWSER_AUDIO" in
    000|100|110|111) ;;
    *) echo 'BROWSER_AUDIO=1 requires BROWSER_MOVIE=1 and MEDIA_IMAGE' >&2; exit 2 ;;
esac
if [[ ${1:-} == fixtures && $# == 2 ]]; then
    work=$(realpath -e -- "$2")
    args=(fixtures)
elif [[ $# == 0 ]]; then
    source "$root/scripts/hostfiles.sh"
    work=$(realpath -e -- "${WORKDIR:?run certs WORKDIR first}")
    efi=${OS_EFI:-${B_PIN_EFI:?supply OS_EFI or run with a pinned EFI}}
    home=$(realpath -e -- "${HOME_RBO:?supply a compiled Home application}")
    package=$(realpath -e -- "${COMPOSIT_RBO:-${home%/*}/Composit.rbo}")
    browser=$(realpath -e -- "${BROWSER_IMAGE:?supply the --live browser image}")
    ca=$(realpath -e -- "${BROWSER_CA_BUNDLE:-$work/ca.pem}")
    qemu=$(realpath -e -- "${QEMU_BIN:-$root/models/gpu/qemu/prefix/bin/qemu-system-x86_64}")
    seconds=${TIMEOUT:-240}
    install -Dm644 "$efi" "$work/esp/EFI/BOOT/BOOTX64.EFI"
    if [[ -x "$root/tools/build/b" || -n ${B_PIN_DIR:-} ]]; then
        "$root/tools/build/b" vm hold --pid "$BASHPID" --kvm --weight 2 --mem 1536 \
            --max "$seconds" --tag browser-live
    fi
    args=("$work" "$seconds" "$qemu" -machine q35,accel=kvm -cpu host -m 1536 -smp 2
          -drive "if=pflash,format=raw,readonly=on,file=${OVMF_CODE//,/,,}"
          -drive format=raw,file=fat:rw:esp -display none -vga none
          -device virtio-gpu-pci,xres=1024,yres=768
          -netdev user,id=u,ipv6=off -device virtio-net-pci,netdev=u
          -monitor none -no-reboot -serial file:serial.log -qmp unix:qmp.sock,server=on,wait=off
          -global fw_cfg_io.x-file-slots=64
          -fw_cfg "name=opt/fsc/home,file=${home//,/,,}"
          -fw_cfg "name=opt/fsc/compositor,file=${package//,/,,}"
          -fw_cfg "name=opt/fsc/browser-image,file=${browser//,/,,}"
          -fw_cfg "name=opt/fsc/browser-ca,file=${ca//,/,,}"
          -fw_cfg name=opt/fsc/browser-live,string=1)
    if [[ ${BROWSER_STORAGE:-0} == 1 ]]; then
        seed=$(mktemp -d "$work/seed.XXXXXXXX")
        cp "$home" "$seed/home.rbo"
        cp "$package" "$seed/Composit.rbo"
        export BROWSER_DISK="$seed.img"
        python3 "$root/scripts/storage/root_disk.py" "$BROWSER_DISK" "$seed"
        args+=(-fw_cfg name=opt/fsc/root-env,string=1
               -drive "if=none,id=rootvol,file=${BROWSER_DISK//,/,,},format=raw"
               -device nvme,drive=rootvol,serial=FSCROOT)
    fi
    if [[ -n ${MEDIA_IMAGE:-} ]]; then
        media=$(realpath -e -- "$MEDIA_IMAGE")
        args+=(-fw_cfg "name=opt/fsc/media-image,file=${media//,/,,}")
    fi
    if [[ $BROWSER_AUDIO == 1 ]]; then
        rm -f -- "$work/movie.wav"
        args+=(-audiodev wav,id=web,path=movie.wav,out.frequency=48000,out.channels=2,out.format=s16
               -device intel-hda -device hda-duplex,audiodev=web)
    fi
else
    echo "usage: $0 [certs|fixtures WORKDIR]" >&2
    exit 2
fi

# libslirp forwards the DHCP resolver to /etc/resolv.conf. Keep that mount,
# all listeners and the VM in a private namespace with no external route.
cd "$work"
printf 'nameserver 127.0.0.2\n' >resolv.conf
exec unshare -mn -- sh -ec '
    ip link set lo up
    mount --bind resolv.conf /etc/resolv.conf
    exec python3 -IB "$@"
' browser-live "$root/scripts/browser_live.py" "${args[@]}"

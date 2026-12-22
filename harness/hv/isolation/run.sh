#!/usr/bin/env bash
# WORKDIR=/absolute/fresh/path tools/build/b run bash harness/hv/isolation/run.sh oracle|nested
set -euo pipefail
umask 077
ROOT=$(cd "$(dirname "$0")/../../.." && pwd)
cd "$ROOT"
source scripts/hostfiles.sh
mode=${1:-oracle}
case "$mode" in oracle|nested) ;; *) echo 'usage: run.sh [oracle|nested]' >&2; exit 2;; esac
: "${WORKDIR:?set WORKDIR to a fresh absolute directory}"
[[ $WORKDIR == /* ]]
if [[ ${2:-} != --vm ]]; then
    export WORKDIR B_VM_MEM=256
    if [[ $mode == nested ]]; then export B_VM_MEM=2304; fi
    exec tools/build/b vm --kvm --tag "hv-isolation-$mode" -- bash harness/hv/isolation/run.sh "$mode" --vm
fi
: "${VMLINUZ:?missing pinned Linux image}"
QEMU_BIN=${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}
[[ -x $QEMU_BIN ]]
mkdir -p -- "$WORKDIR"
export TMPDIR=$WORKDIR
iso=$ROOT/harness/hv/isolation
cc -static -O2 -Wall -Wextra -Werror "$iso/probe.c" -o "$WORKDIR/probe"
HV_INIT_SCRIPT=$iso/init.sh bash harness/hv/mkinitrd.sh "$WORKDIR/base.gz"
pack() { (cd "$1"; find . -print0 | sort -z | cpio --quiet --null -o -H newc) | gzip -n; }
mkdir "$WORKDIR/extra"
install -m 0755 "$WORKDIR/probe" "$WORKDIR/extra/probe"
common=(-enable-kvm -cpu host -display none -vga none -nic none -monitor none -no-reboot)
linux=(-machine microvm -m 256 -smp 1 -kernel "$VMLINUZ")
limit=${TIMEOUT:-90}
log=$WORKDIR/client.log
: >"$log"

if [[ $mode == oracle ]]; then
    # Package only the stock Linux tools, their dynamic dependencies and the
    # exact modules required for the test router, rather than a root disk.
    stage=$WORKDIR/extra
    mkdir "$stage/oracle"
    install -m 0755 "$iso/oracle.sh" "$stage/oracle/run"
    for bin in ip nft; do
        tool=$(command -v "$bin")
        install -m 0755 "$tool" "$stage/oracle/$bin"
        ldd "$tool" | awk '$1 ~ /^\// { print $1 } $3 ~ /^\// { print $3 }' |
            while read -r lib; do
                install -D -m 0755 "$lib" "$stage$lib"
            done
    done
    for module in veth nft_ct nft_chain_nat nft_nat; do
        modprobe -C /dev/null -d "$MODROOT" -S "$KVER" --show-depends "$module"
    done | awk '$1 == "insmod" && !seen[$2]++ {print $2}' >"$WORKDIR/modules"
    while read -r module; do
        name=${module##*/}; name=${name%%.ko*}.ko
        case "$module" in
            *.zst) zstd -qdc "$module" >"$stage/oracle/$name" ;;
            *.xz) xz -dc "$module" >"$stage/oracle/$name" ;;
            *.ko) cp "$module" "$stage/oracle/$name" ;;
            *) exit 1 ;;
        esac
        printf '%s\n' "$name"
    done <"$WORKDIR/modules" >"$stage/oracle/modules"
fi
cat "$WORKDIR/base.gz" >"$WORKDIR/initrd.gz"
pack "$WORKDIR/extra" >>"$WORKDIR/initrd.gz"
rm -r -- "$WORKDIR/extra"
rm -- "$WORKDIR/base.gz" "$WORKDIR/probe"

if [[ $mode == oracle ]]; then
    timeout "$limit" "$QEMU_BIN" "${common[@]}" "${linux[@]}" \
        -initrd "$WORKDIR/initrd.gz" -append 'console=ttyS0 quiet hviso=oracle' \
        -serial "file:$log" >"$WORKDIR/client.qemu" 2>&1 &
    oracle=$!
    trap 'kill "$oracle" 2>/dev/null || true; wait "$oracle" 2>/dev/null || true' EXIT
    grep -aE -m1 'HVISO-ORACLE-PASS|HVISO-FAIL' < <(tail --pid="$oracle" -n +1 -Fs .1 "$log")
    grep -aF 'HVISO-' "$log"
    grep -aqF HVISO-ORACLE-PASS "$log"
    if grep -aqF HVISO-FAIL "$log"; then exit 1; fi
    exit
fi

: "${B_PIN_EFI:?missing pinned EFI}"
mkdir -p "$WORKDIR/esp/EFI/BOOT"
install -m 0644 "$B_PIN_EFI" "$WORKDIR/esp/EFI/BOOT/BOOTX64.EFI"
for id in 0 1; do
    img=$WORKDIR/disk$id.img
    truncate -s 12M "$img"
    sgdisk -o -n 1:2048:+8M -t 1:8300 -c 1:FSCVM-net$id "$img" >/dev/null
done
# Version, launch, TCP port, IPv4 service, no DNS (all multibyte fields BE).
printf '\001\000\007\271\012\000\311\002\000\000\000\000' >"$WORKDIR/grant"
SOCK=$(sock_dir "$WORKDIR")/wire.sock
peerlog=$WORKDIR/service.log
: >"$peerlog"
client= service=
stop() {
    local pid
    for pid in $client $service; do kill "$pid" 2>/dev/null || true; done
    for pid in $client $service; do wait "$pid" 2>/dev/null || true; done
    rm -f -- "$SOCK"
}
trap stop EXIT
trap 'exit 130' INT
trap 'exit 143' HUP TERM
timeout "$limit" "$QEMU_BIN" "${common[@]}" "${linux[@]}" \
    -initrd "$WORKDIR/initrd.gz" -append 'console=ttyS0 quiet hviso=service' \
    -netdev "stream,id=wire,server=on,addr.type=unix,addr.path=$SOCK" \
    -device virtio-net-device,netdev=wire -serial "file:$peerlog" >"$WORKDIR/service.qemu" 2>&1 &
service=$!
# Do not buffer the short readiness record while the service waits for us.
ready=$(grep -aE -m1 'HVISO-READY|HVISO-FAIL' < <(tail --pid="$service" -n +1 -Fs .1 "$peerlog"))
[[ $ready == *HVISO-READY* ]]

# Both nested VMs get independent network registrations, one above a Unix
# wire to the service and one without any forwarding grant.
timeout "$limit" "$QEMU_BIN" "${common[@]}" -machine q35 -m 2048 -smp 4 \
    -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" \
    -drive "format=raw,file=fat:rw:$WORKDIR/esp" \
    -drive "file=$WORKDIR/disk0.img,if=none,id=disk0,format=raw" -device nvme,serial=net0,drive=disk0 \
    -drive "file=$WORKDIR/disk1.img,if=none,id=disk1,format=raw" -device nvme,serial=net1,drive=disk1 \
    -netdev "stream,id=wire,server=off,addr.type=unix,addr.path=$SOCK" \
    -device virtio-net-pci,netdev=wire,disable-modern=on,disable-legacy=off,romfile= \
    -serial "file:$log" -fw_cfg name=opt/fsc/hv,string=linux \
    -fw_cfg name=opt/fsc/hv/managed,string=2 -fw_cfg name=opt/fsc/hv/boots,string=2 \
    -fw_cfg name=opt/fsc/hv/ram-mib,string=256 -fw_cfg name=opt/fsc/hv/smp,string=2 \
    -fw_cfg name=opt/fsc/hv/disk,string=FSCVM-net0 -fw_cfg name=opt/fsc/hv/disk2,string=FSCVM-net1 \
    -fw_cfg "name=opt/fsc/hv/egress,file=$WORKDIR/grant" \
    -fw_cfg "name=opt/fsc/hv/kernel,file=$VMLINUZ" -fw_cfg "name=opt/fsc/hv/initrd,file=$WORKDIR/initrd.gz" \
    -fw_cfg 'name=opt/fsc/hv/cmdline,string=printk.time=0 loglevel=6' >"$WORKDIR/client.qemu" 2>&1 &
client=$!
grep -aE -m1 'HVISO-FAIL|KERNEL PANIC|\[MANAGER\] (PASS|FAIL)' \
    < <(tail --pid="$client" -n +1 -Fs .1 "$log")
tr -d '\r' <"$log" >"$WORKDIR/client.txt"
log=$WORKDIR/client.txt
grep -aE 'HVISO-|\[MANAGER\]' "$log"
for marker in 'HVISO-LISTEN 10.0.100.2:1977' 'HVISO-LISTEN 10.0.101.2:1977' \
              'HVISO-GRANT id=0 bytes=4096/4096' 'HVISO-TUPLE id=0' 'HVISO-NO-GRANT id=1' \
              'HVISO-PASS id=0' 'HVISO-PASS id=1' '[MANAGER] PASS'; do
    grep -aqF "$marker" "$log"
done
tr -d '\r' <"$peerlog" >"$WORKDIR/service.txt"
grep -aqFx 'HVISO-ACCEPT 10.0.201.2:1977 from=10.0.200.2' "$WORKDIR/service.txt"
if grep -aqE 'HVISO-FAIL|KERNEL PANIC|\[MANAGER\] FAIL' "$log" ||
   grep -aF 'HVISO-ACCEPT ' "$WORKDIR/service.txt" | grep -vFxq 'HVISO-ACCEPT 10.0.201.2:1977 from=10.0.200.2'; then
    exit 1
fi
printf 'HVISO-NESTED-PASS %s\n' "$WORKDIR"

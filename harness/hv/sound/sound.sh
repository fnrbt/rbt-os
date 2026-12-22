#!/usr/bin/env bash
# tools/build/b run bash harness/hv/sound/sound.sh [oracle|nested]
set -euo pipefail
umask 077
root=$(cd "$(dirname "$0")/../../.." && pwd)
: "${VMLINUZ:?use tools/build/b run}" "${BUSYBOX:?}" "${MODROOT:?}" "${KVER:?}" "${WORKDIR:?fresh absolute output directory}"
[[ $WORKDIR == /* ]]
mode=${1:-oracle}
[[ $# -le 1 && ( $mode == oracle || $mode == nested ) ]]
mkdir -p "$WORKDIR"
work=$(mktemp -d "$WORKDIR/$mode.XXXXXXXX")
trap 'rm -rf -- "$work/root" "$work/esp" "$work/initrd.gz" "$work/modules"' EXIT
printf 'Audio %s artifacts: %s\n' "$mode" "$work"
r=$work/root
mkdir -p "$r"/{bin,dev,proc,sys}
cp "$BUSYBOX" "$r/bin/busybox"
TMPDIR=$work cc -static -O2 -Wall -Wextra -Werror "$root/harness/hv/sound/pcm.c" -o "$r/pcm"
for mod in virtio_pci virtio_mmio virtio_snd; do
    /usr/sbin/modprobe -C /dev/null -d "$MODROOT" -S "$KVER" --show-depends "$mod"
done | awk '$1 == "insmod" && !seen[$2]++ {print $2}' > "$work/modules"
while IFS= read -r path; do
    name=${path##*/}; name=${name%%.ko*}.ko
    case $path in
        *.ko.zst) zstd -dc "$path" > "$r/$name" ;;
        *.ko.xz) xz -dc "$path" > "$r/$name" ;;
        *.ko) cp "$path" "$r/$name" ;;
        *) exit 1 ;;
    esac
    echo "$name"
done < "$work/modules" > "$r/load"
cat > "$r/init" <<'EOF'
#!/bin/busybox sh
set -eu
export PATH=/bin
/bin/busybox --install -s /bin
trap 'poweroff -f || halt -f' EXIT
mount -t proc proc /proc
mount -t sysfs sys /sys
mount -t devtmpfs dev /dev
while IFS= read -r mod; do
    if [ "$mod" = virtio_snd.ko ]; then
        insmod "/$mod" pcm_buffer_ms=200
    else
        insmod "/$mod"
    fi
done < /load
# Emit each result as one printk record, including on a multi-vCPU guest.
dmesg -n 8
[ "$(cat /proc/sys/kernel/printk_devkmsg)" = on ] || echo on >/proc/sys/kernel/printk_devkmsg
set -o pipefail
/pcm 2>&1 | while IFS= read -r line; do printf '<6>%s\n' "$line" >/dev/kmsg; done
EOF
chmod +x "$r/init"
(cd "$r"; find . -print0 | cpio --null -o -H newc --quiet | gzip -n) > "$work/initrd.gz"
qemu=${QEMU_BIN:-$root/models/gpu/qemu/prefix/bin/qemu-system-x86_64}
audio="wav,id=proof,path=$work/play.wav,out.frequency=48000,out.channels=2,out.format=s16"
common=(-display none -vga none -nic none -monitor none -nodefaults -no-reboot
        -audiodev "$audio")
weight=1
if [[ $mode == oracle ]]; then
    vm=(-machine q35,accel=tcg -m 384 -kernel "$VMLINUZ" -initrd "$work/initrd.gz"
        -serial "file:$work/serial.log" -append 'console=ttyS0 quiet'
        -device virtio-sound-pci,streams=1,audiodev=proof)
    max=45
    cmd=(timeout --kill-after=5 "$max" "$qemu" "${common[@]}" "${vm[@]}")
else
    : "${OVMF_CODE:?}" "${B_PIN_EFI:?}"
    mkdir -p "$work/esp/EFI/BOOT"
    cp "$B_PIN_EFI" "$work/esp/EFI/BOOT/BOOTX64.EFI"
    vm=(-machine q35,accel=kvm -cpu host -m 1536 -serial stdio
        -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE"
        -drive "format=raw,file=fat:rw:$work/esp"
        -device ich9-intel-hda,id=hda -device hda-micro,bus=hda.0,audiodev=proof
        -fw_cfg name=opt/fsc/hv,string=linux -fw_cfg name=opt/fsc/hv/boots,string=1
        -fw_cfg name=opt/fsc/hv/sound,string=1
        -fw_cfg "name=opt/fsc/hv/cmdline,string=${HVSOUND_CMDLINE:-quiet}"
        -fw_cfg "name=opt/fsc/hv/kernel,file=$VMLINUZ"
        -fw_cfg "name=opt/fsc/hv/initrd,file=$work/initrd.gz")
    [[ ${PCI:-0} == 0 || ${PCI:-0} == 1 ]]
    max=90
    if [[ ${PCI:-0} == 1 ]]; then
        vm+=(-smp 4 -fw_cfg name=opt/fsc/hv/smp,string=2 -fw_cfg name=opt/fsc/hv/pci,string=1)
        weight=4
        max=200
    fi
    cmd=(python3 -I "$root/harness/hv/sound/run_nested.py" "$work/serial.log" "$max"
        "$qemu" "${common[@]}" "${vm[@]}")
fi
"$root/tools/build/b" vm --mem 1536 --weight "$weight" --max "$max" --tag "hv-audio-$mode" -- \
    "${cmd[@]}" > "$work/qemu.log" 2>&1 || {
    tail -n 35 "$work/qemu.log" "$work/serial.log"; exit 1;
}
grep -F 'HVSOUND-ALSA-OK 32768 frames playback only' "$work/serial.log" || {
    tail -n 35 "$work/qemu.log" "$work/serial.log"; exit 1;
}
python3 -I "$root/harness/hv/sound/check.py" "$work/play.wav"

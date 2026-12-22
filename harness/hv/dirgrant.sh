#!/usr/bin/env bash
# Linux reference for an explicit read-only tree and a writable subtree.
# Neither VM receives its sibling's private directory or any host root.
set -euo pipefail
: "${B_PIN_DIR:?run under b}" "${TMPDIR:?}" "${MODROOT:?}" "${KVER:?}"
if [[ ${1:-} != --held ]]; then
    exec tools/build/b vm --mem 512 --kvm --tag hv-dirgrant -- bash "$0" --held
fi
w=$(mktemp -d "$TMPDIR/dirgrant.XXXXXXXX")
trap 'rm -rf -- "$w"' EXIT
r=$w/root
mkdir -p "$r"/{bin,proc,sys,dev,private,shared} "$w"/{one,two,shared}
cp "$BUSYBOX" "$r/bin/busybox"
for module in virtio_pci 9pnet_virtio 9p; do
    modprobe -C /dev/null -d "$MODROOT" -S "$KVER" --show-depends "$module"
done | awk '$1 == "insmod" && !seen[$2]++ {print $2}' > "$w/modules"
while read -r path; do
    name=${path##*/}; name=${name%%.ko*}.ko
    case $path in
        *.ko.zst) zstd -dc "$path" > "$r/$name" ;;
        *.ko.xz) xz -dc "$path" > "$r/$name" ;;
        *.ko) cp "$path" "$r/$name" ;;
        *) exit 1 ;;
    esac
    echo "$name"
done < "$w/modules" > "$r/load"
cat > "$r/init" <<'EOF'
#!/bin/busybox sh
set -eu
export PATH=/bin
/bin/busybox --install -s /bin
trap 'poweroff -f' EXIT
mount -t proc proc /proc
mount -t sysfs sys /sys
mount -t devtmpfs dev /dev
while read -r module; do insmod "/$module"; done < /load
mount -t 9p -o trans=virtio,version=9p2000.L private /private
mount -t 9p -o trans=virtio,version=9p2000.L shared /shared
case " $(cat /proc/cmdline) " in
    *' guest=one '*) me=one; other=two ;;
    *' guest=two '*) me=two; other=one; test "$(cat /shared/one)" = one ;;
    *) exit 1 ;;
esac
test "$(cat /private/id)" = "$me"
test ! -e "/private/$other"
if touch /private/changed; then exit 1; fi
cat /private/id > "/shared/$me"
sync
umount /shared
umount /private
echo "GRANT $me PASS"
EOF
chmod +x "$r/init"
(cd "$r"; find . -print0 | cpio --null -o -H newc --quiet | gzip -n) > "$w/initrd.gz"
for id in one two; do printf '%s\n' "$id" > "$w/$id/id"; touch "$w/$id/$id"; done
for id in one two; do
    timeout 45 "${QEMU_BIN:-$PWD/models/gpu/qemu/prefix/bin/qemu-system-x86_64}" \
        -machine q35,accel=kvm -cpu host -m 384 -nodefaults -no-reboot -display none -monitor none \
        -kernel "$VMLINUZ" -initrd "$w/initrd.gz" -append "console=ttyS0 rdinit=/init quiet guest=$id" \
        -fsdev "local,id=p,path=$w/$id,security_model=none,readonly=on" -device virtio-9p-pci,fsdev=p,mount_tag=private \
        -fsdev "local,id=s,path=$w/shared,security_model=none" -device virtio-9p-pci,fsdev=s,mount_tag=shared \
        -serial "file:$w/$id.log"
    grep -aF "GRANT $id PASS" "$w/$id.log" || { tail -30 "$w/$id.log"; exit 1; }
    cmp "$w/$id/id" "$w/shared/$id"
    test ! -e "$w/$id/changed"
done

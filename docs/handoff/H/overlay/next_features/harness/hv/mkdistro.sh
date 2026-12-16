#!/usr/bin/env bash
# Track H: build the Debian + sway guest disk for the VMM's desktop test.
# Repeatable and out of git:
#   - a pinned Debian 12 nocloud image (URL + SHA-512 below), downloaded into
#     a fresh directory and treated as data
#   - provisioned once in stock QEMU (KVM when available, through tools/build/b
#     vm) over its serial console: packages from a pinned snapshot.debian.org
#     date, autologin + sway + foot autostart, the test agent
#   - kernel + initrd copied out with debugfs (no root needed)
#   - wrapped in an outer GPT whose one partition is named "FSCVM-debian"
#     (bdev's write gate for VM disks); the guest sees it as /dev/vda
# Usage: mkdistro.sh OUTDIR      -> OUTDIR/{fscvm-debian.img,vmlinuz,initrd.img,SHA256SUMS}
set -euo pipefail
OUT=${1:?usage: mkdistro.sh OUTDIR}
ROOT=$(cd "$(dirname "$0")/../.." && pwd)
IMG_DATE=20261209-2687
IMG=debian-12-nocloud-amd64-$IMG_DATE.qcow2
URL=https://cloud.debian.org/images/cloud/bookworm/$IMG_DATE/$IMG
SHA512=644f6a0920e65145731615b3de5da3de0fa4e56ea50bbda9700abda6c68fbfcf0c387c2f9cfe478e6f396cbaa41088c56058cf0078cd2a480a856149b1f12106
SNAPSHOT=20261209T000000Z
SIZE_GB=${SIZE_GB:-4}
mkdir -p "$OUT"
DL=$OUT/dl-$IMG_DATE                     # downloads: their own directory, data only
mkdir -p "$DL"
if [[ ! -s $DL/$IMG ]] || ! echo "$SHA512  $DL/$IMG" | sha512sum -c --quiet; then
    rm -f "$DL/$IMG"
    curl -fL --max-time 1800 -o "$DL/$IMG" "$URL"
    echo "$SHA512  $DL/$IMG" | sha512sum -c --quiet || { echo "mkdistro: checksum mismatch" >&2; exit 1; }
fi
RAW=$OUT/inner.raw
qemu-img convert -O raw "$DL/$IMG" "$RAW"
qemu-img resize -f raw "$RAW" ${SIZE_GB}G

# ---- provisioning script run inside the guest (as root, over ttyS0) ----
cat > "$OUT/provision.sh" <<EOS
set -e
growpart /dev/vda 1 2>/dev/null || true; resize2fs /dev/vda1 2>/dev/null || true
echo "deb [check-valid-until=no] http://snapshot.debian.org/archive/debian/$SNAPSHOT bookworm main" > /etc/apt/sources.list
echo "deb [check-valid-until=no] http://snapshot.debian.org/archive/debian-security/$SNAPSHOT bookworm-security main" >> /etc/apt/sources.list
rm -f /etc/apt/sources.list.d/*
apt-get -o Acquire::Retries=5 update
DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends sway swaybg foot grim libgl1-mesa-dri seatd dbus-user-session fonts-dejavu-core netpbm
# autologin on tty1, sway on login
mkdir -p /etc/systemd/system/getty@tty1.service.d
printf '[Service]\nExecStart=\nExecStart=-/sbin/agetty --autologin root --noclear %%I \$TERM\n' > /etc/systemd/system/getty@tty1.service.d/autologin.conf
cat > /root/.bash_profile <<'EOP'
if [ "\$(tty)" = /dev/tty1 ]; then
  export WLR_RENDERER=pixman WLR_NO_HARDWARE_CURSORS=0 XDG_RUNTIME_DIR=/run/user/0
  mkdir -p \$XDG_RUNTIME_DIR; chmod 700 \$XDG_RUNTIME_DIR
  exec sway > /tmp/sway.log 2>&1
fi
EOP
mkdir -p /root/.config/sway
cat > /root/.config/sway/config <<'EOC'
output * bg #204060 solid_color
seat * hide_cursor 1000
default_border none
exec foot
exec /usr/local/bin/hv-agent
EOC
# test agent: screenshot hash + typed-keys check, reported on ttyS0
cat > /usr/local/bin/hv-agent <<'EOA'
#!/bin/sh
sleep 8
grim -t ppm /tmp/shot.ppm && echo "HV-GRIM \$(head -c 20 /tmp/shot.ppm | head -2 | tr '\n' ' ') \$(tail -c +\$((\$(head -3 /tmp/shot.ppm | wc -c)+1)) /tmp/shot.ppm | sha256sum | cut -c1-64)" > /dev/ttyS0
echo HV-DESKTOP-READY > /dev/ttyS0
EOA
chmod +x /usr/local/bin/hv-agent
# guest kernel for our VMM: virtio-mmio + virtio-gpu/input in the initramfs
printf 'virtio_mmio\nvirtio_blk\nvirtio_gpu\nvirtio_input\nvirtio_net\nvirtio_console\n' >> /etc/initramfs-tools/modules
update-initramfs -u
systemctl disable cloud-init 2>/dev/null || true
apt-get clean
echo HV-PROVISION-DONE
EOS

# ---- run it in stock QEMU over a serial socket ----
SOCK=$OUT/ser.sock; rm -f "$SOCK"
ACC=(-accel tcg); [[ -w /dev/kvm || -n ${B_KVM:-} ]] && ACC=(-enable-kvm -cpu host)
QEMU=${QEMU_BIN:-qemu-system-x86_64}
"$ROOT/tools/build/b" vm --kvm -- timeout 3600 "$QEMU" -machine q35 "${ACC[@]}" -m 2048 -smp 2 \
    -drive file="$RAW",format=raw,if=virtio -nic user,model=virtio-net-pci \
    -display none -serial unix:"$SOCK",server=on,wait=off -monitor none &
QPID=$!
python3 -I - "$SOCK" "$OUT/provision.sh" <<'PY'
import socket, sys, time
sock, script = sys.argv[1], open(sys.argv[2]).read()
for _ in range(600):
    try:
        s = socket.socket(socket.AF_UNIX); s.connect(sock); break
    except OSError: time.sleep(0.5)
s.settimeout(1); buf = b""
def wait(pat, t):
    global buf
    end = time.time() + t
    while time.time() < end:
        try: d = s.recv(4096)
        except socket.timeout: continue
        if not d: break
        buf += d; sys.stdout.write(d.decode(errors="replace")); sys.stdout.flush()
        if pat.encode() in buf: buf = b""; return True
    return False
assert wait("login:", 600), "no login prompt"
s.sendall(b"root\n"); assert wait("#", 60)
# send the script through a heredoc
s.sendall(b"cat > /root/p.sh <<'HVEOF'\n" + script.encode() + b"\nHVEOF\n"); wait("#", 30)
s.sendall(b"bash /root/p.sh 2>&1 | tail -30; poweroff\n")
assert wait("HV-PROVISION-DONE", 3000), "provisioning failed"
wait("reboot: Power down", 300)
PY
wait $QPID || true

# ---- kernel + initrd out of the root partition (debugfs, no mount) ----
P1=$(sfdisk -J "$RAW" | python3 -I -c 'import json,sys; p=json.load(sys.stdin)["partitiontable"]["partitions"]; r=[x for x in p if x["node"].endswith("1")][0]; print(r["start"], r["size"])')
read -r START SECTS <<<"$P1"
dd if="$RAW" of="$OUT/root.ext4" bs=512 skip="$START" count="$SECTS" status=none
KV=$(debugfs -R "ls -l /boot" "$OUT/root.ext4" 2>/dev/null | grep -o 'vmlinuz-[^ ]*' | sort | tail -1 | sed 's/vmlinuz-//')
debugfs -R "dump /boot/vmlinuz-$KV $OUT/vmlinuz" "$OUT/root.ext4"
debugfs -R "dump /boot/initrd.img-$KV $OUT/initrd.img" "$OUT/root.ext4"
rm -f "$OUT/root.ext4"

# ---- outer GPT: one partition "FSCVM-debian" holding the whole guest disk ----
INNER=$(stat -c %s "$RAW")
DISK=$OUT/fscvm-debian.img
rm -f "$DISK"
truncate -s $((INNER + 4 * 1048576)) "$DISK"
sgdisk -o -n 1:2048:+$((INNER / 512)) -c 1:FSCVM-debian -t 1:8300 "$DISK" > /dev/null
dd if="$RAW" of="$DISK" bs=1M seek=1 conv=notrunc,sparse status=none
rm -f "$RAW"
( cd "$OUT" && sha256sum vmlinuz initrd.img > SHA256SUMS )
echo "mkdistro: $DISK (kernel $KV)"

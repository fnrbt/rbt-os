#!/usr/bin/env bash
# ivshmem roles (track J): the OS must bind the fake GPU's ivshmem-plain device
# and leave every other ivshmem device alone.  Roles are identified by the
# 32-bit magic at offset 0 of BAR2, never by size (gpu_drv.fs
# fakeGpuTryBindShared): the probe maps BAR2, checks the magic, and releases
# the mapping on a mismatch.
#
# q35 with two ivshmem-plain devices of the SAME size (16 MiB):
#   00:05.0  foreign: starts with E's encoder magic "FSCQENC1" (probed first)
#   00:06.0  the fake GPU (scripts/fake_gpu_ivshmem_host.py writes "FSGP")
# PASS: the foreign one is reported "not the fake GPU ... mapping released",
# the fake GPU binds ([GPU-IVSHMEM] fb=), and the host model sees the guest's
# frame (its proof file).
# env: EFI (default: build from os/files.txt with tools/build/b), WORKDIR
set -uo pipefail
ROOT="${ROOT:-$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)}"
cd "$ROOT"
source "$ROOT/scripts/hostfiles.sh"
W="${WORKDIR:-$ROOT/fakegpu/runs/ivshmem-roles-$(date +%m%d-%H%M%S)-$$}"
rm -rf "$W"; mkdir -p "$W/esp/EFI/BOOT"
fail() { echo "IVSHMEM-ROLES: FAIL ($*; workdir $W)"; exit 1; }
if [[ -z "${EFI:-}" ]]; then
    mapfile -t FILES < <(bash "$ROOT/scripts/os_files.sh")
    EFI=$("$ROOT/tools/build/b" path efi --files "${FILES[@]}" | tail -n 1)
fi
[[ -s "$EFI" ]] || fail "no EFI ($EFI)"
cp "$EFI" "$W/esp/EFI/BOOT/BOOTX64.EFI"

# Foreign region: 16 MiB, E's encoder magic at offset 0.
truncate -s 16M "$W/foreign.shm"
printf 'FSCQENC1' | dd of="$W/foreign.shm" conv=notrunc status=none

# Host-wide VM slot, taken before any timer starts (tools/build/README.md).
if [[ -x "$ROOT/tools/build/b" ]]; then "$ROOT/tools/build/b" vm hold --pid "$BASHPID" --max 120 --tag "ivshmem-roles" || true; fi
python3 -I "$ROOT/scripts/fake_gpu_ivshmem_host.py" --path "$W/fake.shm" \
    --width 320 --height 200 --timeout 90 --proof "$W/proof" --ppm "$W/out.ppm" > "$W/host.log" 2>&1 &
hp=$!
for _ in $(seq 1 100); do grep -q initialized "$W/host.log" 2>/dev/null && break; sleep 0.1; done
timeout 90 qemu-system-x86_64 -machine q35 -m 512 -smp 1 \
    -drive if=pflash,format=raw,readonly=on,file="$OVMF_CODE" \
    -drive format=raw,file=fat:rw:"$W/esp" -display none -vga none -net none \
    -object memory-backend-file,id=foreign,share=on,mem-path="$W/foreign.shm",size=16M \
    -device ivshmem-plain,memdev=foreign,addr=0x5 \
    -object memory-backend-file,id=fakegpu,share=on,mem-path="$W/fake.shm",size=16M \
    -device ivshmem-plain,memdev=fakegpu,addr=0x6 \
    -serial file:"$W/serial.log" -no-reboot > "$W/qemu.out" 2>&1
wait "$hp"
log="$W/serial.log"
grep -a "GPU-IVSHMEM" "$log" | sed 's/^/  /'
grep -aq "KERNEL PANIC" "$log" && fail "panic"
grep -aq '\[GPU-IVSHMEM\] not the fake GPU (magic 0x\?0*51435346), mapping released' "$log" \
    || fail "foreign ivshmem (magic FSCQ) not identified and released"
grep -aq '\[GPU-IVSHMEM\] fb=' "$log" || fail "fake GPU ivshmem not bound"
[[ $(grep -ac '\[GPU-IVSHMEM\] fb=' "$log") = 1 ]] || fail "more than one ivshmem bound"
grep -q "saw_pixels=1" "$W/proof" 2>/dev/null || fail "host model saw no frame ($(tail -1 "$W/host.log"))"
echo "IVSHMEM-ROLES: PASS (foreign released, fake GPU bound; workdir $W)"

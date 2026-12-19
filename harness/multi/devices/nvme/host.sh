# shellcheck shell=bash
# nvme: QEMU's NVMe controller (one 64 MiB namespace) at 00:04.0.
# Linux: the guest reads the host's signature in LBA 0 and writes its own at
# byte 4096; the host checks both.  OS: judged from the OS's "[NVME" lines
# (SKIP while the OS has no NVMe driver output).
DEV_SLOT=04.0
DEV_KSITE='nvme'
SIG="FSC-MULTI-NVME-R-0001"
WSIG="FSC-MULTI-NVME-W-0001"
dev_prepare() {
    truncate -s 64M "$DEV_DIR/disk.img" && printf '%s' "$SIG" | dd of="$DEV_DIR/disk.img" conv=notrunc status=none
}
dev_qemu_args() {
    printf '%s\n' -drive "if=none,id=mnvme,format=raw,file=$DEV_DIR/disk.img" \
        -device "nvme,serial=fscmulti01,drive=mnvme,addr=$DEV_ADDR"
}
dev_kmods() { echo nvme; }
. "$DEV_HOOK_DIR/../_blk_common.sh" 2>/dev/null || . "$ROOT/harness/multi/devices/_blk_common.sh"
dev_linux_check() { blk_linux_check nvme 'nvme.*(timeout|I/O error|failed|reset)'; }
dev_os_done() { echo '\[STOR\] DONE'; }
dev_os_check() { blk_os_check '\[NVME' 'ns 1'; }

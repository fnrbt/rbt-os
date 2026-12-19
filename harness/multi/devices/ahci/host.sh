# shellcheck shell=bash
# ahci: a SATA disk on the ICH9 AHCI controller.  q35 has it built in at
# 00:1f.2 (disk on port 0, ide.0); on pc an ich9-ahci is added at 00:1f.0.
# Checks as for nvme ("[AHCI" lines in the OS log).
if [[ $MACHINE = q35 ]]; then DEV_SLOT=1f.2; else DEV_SLOT=1f.0; fi
DEV_KSITE='ahci|ata[0-9]|libata'
SIG="FSC-MULTI-AHCI-R-0001"
WSIG="FSC-MULTI-AHCI-W-0001"
dev_prepare() {
    truncate -s 64M "$DEV_DIR/disk.img" && printf '%s' "$SIG" | dd of="$DEV_DIR/disk.img" conv=notrunc status=none
}
dev_qemu_args() {
    local bus=ide.0
    if [[ $MACHINE != q35 ]]; then printf '%s\n' -device "ich9-ahci,id=mahci,addr=$DEV_ADDR"; bus=mahci.0; fi
    printf '%s\n' -drive "if=none,id=mahci0,format=raw,file=$DEV_DIR/disk.img" -device "ide-hd,drive=mahci0,bus=$bus"
}
dev_kmods() { echo ahci; echo sd_mod; }
. "$DEV_HOOK_DIR/../_blk_common.sh" 2>/dev/null || . "$ROOT/harness/multi/devices/_blk_common.sh"
dev_linux_check() { blk_linux_check ahci 'ata[0-9.]*: .*(failed|error|timeout|exception)'; }
dev_os_done() { echo '\[STOR\] DONE'; }
dev_os_check() { blk_os_check '\[AHCI' ' p0\]'; }

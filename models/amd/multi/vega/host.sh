# shellcheck shell=bash
# vega: emulated AMD Vega APU iGPU (fakeamd model on fsc-pci-model) at 00:08.0.
# DEV_ARG = chip: raven (1002:15dd, default) | picasso (1002:15d8).
# The UMA carve-out (VRAM) sits at the top of RAM below 4G and is reserved in
# E820 like an SBIOS does; the VBIOS is published in an ACPI VFCT table.
# Linux: amdgpu probes the device; judged by models/amd/harness/amd_verdict.py
# (strict dmesg: no amdgpu errors/warnings, IP blocks initialised, ring and
# IB tests). The VBIOS has no display object table, so Linux runs headless;
# the native display check separately requests a posted DCN1 linear primary.
DEV_SLOT=08.0
DEV_KSITE='amdgpu|drm|gpu/drm|ttm'
AMD_TREE="$ROOT/models/amd"
AMD_SO="${FAKEAMD_SO:-$AMD_TREE/Native/out/libfakeamd.so}"
AMD_CHIP="${DEV_ARG:-raven}"
AMD_VRAM_MB="${AMD_VRAM_MB:-256}"
AMD_REBIND="${AMD_REBIND:-1}"

_amd_ids() {   # vendor device subsys_vendor subsys_device revision
    case "$AMD_CHIP" in
        raven) echo "0x1002 0x15dd 0x1002 0x15dd 0xc4" ;;
        picasso) echo "0x1002 0x15d8 0x1002 0x15d8 0xc2" ;;
        *) return 1 ;;
    esac
}

dev_check_available() {
    [[ "$AMD_REBIND" = 0 || "$AMD_REBIND" = 1 ]] || { echo "AMD_REBIND must be 0 or 1"; return 1; }
    [[ -r "$AMD_SO" ]] || { echo "model not built: $AMD_SO (b path native:models/amd/Native)"; return 1; }
    _amd_ids >/dev/null || { echo "unknown chip $AMD_CHIP"; return 1; }
    [[ "$MODE" = os ]] || compgen -G "$MOD_DIR/kernel/drivers/gpu/drm/amd/amdgpu/amdgpu.ko*" >/dev/null ||
        { echo "no amdgpu module for $KVER"; return 1; }
}
dev_memory() { echo 1536; }
dev_prepare() {
    cp "$AMD_SO" "$DEV_DIR/model.so" || return 1
    local ids
    ids=$(_amd_ids) || return 1
    python3 -I "$AMD_TREE/harness/mkvbios.py" --chip "$AMD_CHIP" --vram-mb "$AMD_VRAM_MB" "$DEV_DIR/vbios.rom" || return 1
    # shellcheck disable=SC2086
    set -- $ids
    python3 -I "$AMD_TREE/harness/vfct.py" "$DEV_DIR/vbios.rom" "$DEV_DIR/vfct.aml" 0 0x${DEV_SLOT%.*} ${DEV_SLOT#*.} "$1" "$2" "$3" "$4" "$5" || return 1
}
dev_qemu_args() {
    printf '%s\n' -acpitable "file=$DEV_DIR/vfct.aml" -device
    python3 -I -c 'import json,sys; print(json.dumps({"driver":"fsc-pci-model","model":sys.argv[1],
        "log":sys.argv[3],"romfile":"","addr":sys.argv[2],"args":sys.argv[4]}))' \
        "$DEV_DIR/model.so" "$DEV_ADDR" "$DEV_DIR/model.log" \
        "--chip $AMD_CHIP --vram-mb $AMD_VRAM_MB --low-ram-mb $LOW_RAM_MB${AMD_SCANOUT:+ --scanout}"
}
dev_kmods() { echo amdgpu; }
dev_kernel_append() { echo "fakeamd.rebind=$AMD_REBIND"; }
dev_kmod_args() { :; }
# Only this chip's firmware goes into the initrd (amdgpu names ~700 files).
dev_fw_filter() { echo "amdgpu ^amdgpu/${AMD_CHIP}_"; }
dev_linux_check() {
    rm -f "$DEV_DIR/model.so"
    python3 -I "$AMD_TREE/harness/amd_verdict.py" --dmesg "$DMESG" --model-log "$DEV_DIR/model.log" \
        --guest-log "$DEV_GUEST_LOG" --bdf "$DEV_PCI" --chip "$AMD_CHIP" --rebind "$AMD_REBIND" --json "$DEV_DIR/verdict.json"
}
dev_os_check() {
    rm -f "$DEV_DIR/model.so"
    echo "no fsc OS amdgpu driver yet (track AO)"; return 77
}

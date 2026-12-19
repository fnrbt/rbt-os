# Sourced by os/run*.sh. Never boot a stale image left in the source tree.
stage_interactive_efi() {
    local root=$1 image=${EFI:-}
    if [[ -z $image ]]; then
        if [[ -n ${B_PINNED:-}${B_PIN_EFI:-}${B_PIN_EFI_COMPILER:-} ]]; then
            if [[ ${B_PIN_EFI_COMPILER:-} != rbt || ! -s ${B_PIN_EFI:-} ]]; then
                echo 'Expected a pinned RBT EFI image' >&2
                return 1
            fi
            image=$B_PIN_EFI
        else
            image=$("$root/tools/build/b" path efi) || return 1
        fi
    fi
    [[ -s $image ]] || { echo "Missing EFI image: $image" >&2; return 1; }
    mkdir -p "$root/.cache"
    ESP_DIR=$(mktemp -d "$root/.cache/interactive-esp.XXXXXXXX")
    trap 'rm -rf -- "$ESP_DIR"' EXIT
    mkdir -p "$ESP_DIR/EFI/BOOT"
    cp "$image" "$ESP_DIR/EFI/BOOT/BOOTX64.EFI"
}

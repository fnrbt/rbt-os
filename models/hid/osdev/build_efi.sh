#!/usr/bin/env bash
# Build the OS EFI (os/files.txt, which lists the touchpad and EC drivers and
# os/kernel.fs starts them) through the build service. Prints the EFI path.
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)"
cd "$ROOT"
if [[ -n "${B_PIN_EFI:-}${B_PIN_EFI_COMPILER:-}" ]]; then
    [[ ${B_PIN_EFI_COMPILER:-} = rbt && -s ${B_PIN_EFI:-} ]] || {
        echo "Expected a pinned RBT EFI (B_PIN_EFI=${B_PIN_EFI:-unset}, B_PIN_EFI_COMPILER=${B_PIN_EFI_COMPILER:-unset})" >&2
        exit 1
    }
    printf '%s\n' "$B_PIN_EFI"
else
    tools/build/b path efi
fi

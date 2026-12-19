#!/usr/bin/env bash
# Launch a freestanding capsule and require both its verdict and host exit.
set -euo pipefail
cd "$(dirname "$0")/.."
export WORKDIR=${WORKDIR:-$PWD/.cache/caps-$$}
mkdir -p "$WORKDIR"
if [[ -z ${OS_KVM_CAPS:-} ]]; then
    export OS_KVM_CAPS=$WORKDIR/unit
    sh user/caps/build.sh "$OS_KVM_CAPS/client.elf"
    bash user/boxes/build.sh "$OS_KVM_CAPS/blend.rbx" ../rbt-renderer/PixelRaster.fs user/boxes/Blend.fs
fi
export OS_EFI=${OS_EFI:-${B_PIN_EFI:-$(tools/build/b path efi)}}
export OS_KVM_WHERE=local OS_KVM_ALIVE='^\[C-CAPS\] exit='
bash scripts/os_kvm.sh
grep -axE '\[C-CAPS\] PASS[[:space:]]*' "$WORKDIR/serial.log"
grep -axE '\[C-CAPS\] exit=0[[:space:]]*' "$WORKDIR/serial.log"

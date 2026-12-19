#!/usr/bin/env bash
# Run the native VM and a separate compiled unit with the counter service.
set -euo pipefail
cd "$(dirname "$0")/.."
export WORKDIR=${WORKDIR:-$PWD/.cache/dinah-$$}
mkdir -p "$WORKDIR"
if [[ -z ${OS_KVM_DINAH:-} ]]; then
    export OS_KVM_DINAH=$WORKDIR/unit
    sh user/dinah/build.sh "$OS_KVM_DINAH"
fi
export OS_EFI=${OS_EFI:-${B_PIN_EFI:-$(tools/build/b path efi)}}
export OS_KVM_WHERE=local OS_KVM_ALIVE='^\[DINAH\] exit='
bash scripts/os_kvm.sh
grep -ax '42' "$WORKDIR/serial.log"
grep -axE '\[DINAH\] exit=0[[:space:]]*' "$WORKDIR/serial.log"

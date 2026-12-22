#!/usr/bin/env bash
# Native OS laptop input matrix. Exercise the touchpad and EC together so
# lid/hotkey reports cannot masquerade as frames from the touchpad.
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)"
if [[ -z ${B_PINNED:-} ]]; then
    export WORKDIR="$(realpath -m "${WORKDIR:-$ROOT/models/hid/runs/wave-input-$$}")"
    export B_SNAPSHOT="${B_SNAPSHOT:+$B_SNAPSHOT }models/hid/osdev"
    export B_PINS='qemu efi native:models/hid/Native native:models/hid/NativeEc native:models/fch/Native nonative'
    export B_QEMU=source B_NATIVE=source B_STRICT=1
    exec "$ROOT/tools/build/b" run bash models/hid/osdev/wave_test.sh
fi

cd "$ROOT"
unset OS_EFI
base="${WORKDIR:-$ROOT/models/hid/runs}"
mkdir -p "$base"
G=$(mktemp -d "$base/matrix-XXXXXXXX")
rc=0
run_leg() {
    local w="$G/$1" machine=$2
    shift 2
    if WORKDIR="$w" harness/multi/multi.sh --mode os --require-all --machine "$machine" "$@" | tee "$w.out"; then
        tools/build/b slim "$w" --pass
    else
        rc=1
    fi
}
run_leg q35-gpio q35 touchpad:gpio ec
run_leg q35-apic q35 touchpad:apic
run_leg pc-gpio pc touchpad:gpio ec
run_leg pc-elan pc elan:gpio ec
run_leg q35-picasso q35 amdfch:picasso
run_leg pc-cezanne pc amdfch:cezanne ec
echo "rc=$rc" >"$G/result.txt"
exit "$rc"

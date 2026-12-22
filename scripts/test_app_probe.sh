#!/bin/bash
set -euo pipefail
ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
if [[ -z ${B_PIN_DIR:-} ]]; then
    pins='qemu nonative'
    if [[ -z ${OS_EFI:-} ]]; then pins+=' efi'; fi
    cd "$ROOT"
    exec env B_ROOT="$ROOT" B_PINS="$pins" "$ROOT/tools/build/b" run bash scripts/test_app_probe.sh
fi

if [[ -z ${OS_EFI:-} ]]; then
    [[ ${B_PIN_EFI_COMPILER:-} = rbt && -s ${B_PIN_EFI:-} ]] || {
        echo 'test_app_probe: require a pinned RBT EFI or explicit OS_EFI' >&2
        exit 1
    }
    export OS_EFI="$B_PIN_EFI"
fi

export WORKDIR="${WORKDIR:-$ROOT/models/gpu/runs/app-probe-$$}"
OS_KVM_WHERE="${OS_KVM_WHERE:-local}" OS_KVM_APP_PROBE=1 \
    OS_KVM_HELLO='[APP-PROBE] shared-rva=' \
    OS_KVM_ALIVE='^\[APP-PROBE\] PASS 8192 paragraphs; widths 20/32; cursors 2/3; restart reset; forced GC[[:space:]]*$' \
    bash "$ROOT/scripts/os_kvm.sh"

# .NET executes only on the host and supplies no values to the guest.
dotnet fsi --exec "$ROOT/scripts/app_reference.fsx" "$WORKDIR/serial.log"

# An identical closure adapter or entry trampoline would not prove sharing.
python3 -I - "$OS_EFI" "$WORKDIR/serial.log" <<'PY'
from pathlib import Path
import re
import sys

efi, log = map(Path, sys.argv[1:])
rva = int(re.search(rb'\[APP-PROBE\] shared-rva=(\d+)', log.read_bytes())[1])
symbols = [line.split() for line in efi.with_name("image.map").read_text().splitlines()
           if line and not line.startswith("#")]
body, = (s for s in symbols if s[-1].startswith("AppProbe_application$"))
start = int(body[0], 16)
if body[2] != ".text" or not start <= rva < start + int(body[1], 16):
    raise SystemExit(f"worker continuation {rva:#x} outside {body}")
print(f"PASS: shared continuation {rva:#x} in {body[-1]} at RVA {start:#x}")
PY

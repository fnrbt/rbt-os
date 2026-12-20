#!/usr/bin/env bash
# Check q35 i8042 bare, wheel and Explorer reports against Linux and RBT.
set -euo pipefail
ROOT=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
if [[ -z ${B_PIN_DIR:-} ]]; then
    cd "$ROOT"
    B_PINS='efi nonative' exec "$ROOT/tools/build/b" run --timeout 150 bash scripts/test_os_ps2.sh
fi
source "$ROOT/scripts/hostfiles.sh"
exec python3 -I "$ROOT/scripts/test_os_ps2.py" --linux --efi "${B_PIN_EFI:?missing pinned EFI}"

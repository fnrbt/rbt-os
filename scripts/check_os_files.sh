#!/usr/bin/env bash
# Claimed test for os/files.txt (single source of the OS source list):
#  1. the list parses, is non-empty and every listed file exists;
#  2. no launcher keeps its own copy of the list;
#  3. the build service and scripts/os_files.sh agree on the sources: the
#     canonical EFI matches the RBT EFI built from the shell-parsed list.
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"
mapfile -t L < <(bash scripts/os_files.sh)
((${#L[@]} > 0)) || { echo "FAIL: empty os/files.txt"; exit 1; }
for f in "${L[@]}"; do [[ -f "$f" ]] || { echo "FAIL: listed file missing: $f"; exit 1; }; done
echo "list: ${#L[@]} files, all present"
copies=""
for f in scripts/*.sh os/*.sh models/hid/osdev/*.sh models/nic/multi/nic/*.sh harness/multi/*.sh; do
    [[ -f "$f" && "$f" != scripts/check_os_files.sh ]] || continue
    if grep -q 'drivers/usb/xhci\.fs' "$f" && grep -q 'services/network/tcp\.fs' "$f"; then copies="$copies $f"; fi
done
[[ -z "$copies" ]] || { echo "FAIL: scripts still carry their own OS file list: $copies"; exit 1; }
echo "no script keeps a private copy of the list"
canonical=$(tools/build/b path efi)
from_shell_list=$(tools/build/b path efi --files "${L[@]}")
[[ -s "$canonical" && -s "$from_shell_list" ]] || { echo "FAIL: missing or empty EFI"; exit 1; }
cmp -s "$canonical" "$from_shell_list" || { echo "FAIL: EFI from the shell-parsed source list differs"; exit 1; }
echo "EFI from os/files.txt: $(stat -c %s "$canonical") bytes, matches shell-parsed source list"
echo PASS

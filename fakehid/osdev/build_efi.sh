#!/usr/bin/env bash
# Build the OS EFI (os/files.txt, which lists the touchpad and EC drivers and
# os/kernel.fs starts them) through the build service. Prints the EFI path.
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$ROOT"
mapfile -t files < <(bash scripts/os_files.sh)
tools/build/b path efi --files "${files[@]}"

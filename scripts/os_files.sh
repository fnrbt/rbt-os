#!/usr/bin/env bash
# Print the OS kernel source list (os/files.txt), one path per line, in
# compile order. Usage from a script:
#   mapfile -t OS_FILES < <(bash "$ROOT/scripts/os_files.sh")
# Optional $1: a different list file.
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
LIST="${1:-$ROOT/os/files.txt}"
[[ -s "$LIST" ]] || { echo "os_files.sh: missing $LIST" >&2; exit 1; }
sed -e 's/#.*//' "$LIST" | tr -s ' \t' '\n\n' | sed '/^$/d'

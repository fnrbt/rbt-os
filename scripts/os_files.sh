#!/usr/bin/env bash
# Print the OS kernel source list (os/files.txt), one path per line, in
# compile order. Usage from a script:
#   mapfile -t OS_FILES < <(bash "$ROOT/scripts/os_files.sh")
# Optional $1: a different list file.
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# Direct compiler invocations need F# paths; b expands the project itself.
mode=${1:-}
out=()
case $mode in
    --compile) out=("$2"); shift 2 ;;
    --sources) shift ;;
esac
LIST="${1:-$ROOT/os/files.txt}"
[[ -s "$LIST" ]] || { echo "os_files.sh: missing $LIST" >&2; exit 1; }
sed -e 's/#.*//' "$LIST" | tr -s ' \t' '\n\n' | sed '/^$/d' |
while IFS= read -r path; do
    if [[ $path == lib/protocols/Rbt.Contracts.fsproj && ( $mode == --compile || $mode == --sources ) ]]; then
        B_ROOT="$ROOT" "$ROOT/tools/build/b" contract-sources "${out[@]}"
    else
        printf '%s\n' "$path"
    fi
done

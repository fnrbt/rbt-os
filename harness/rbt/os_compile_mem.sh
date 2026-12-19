#!/usr/bin/env bash
# Usage: tools/build/b run bash harness/rbt/os_compile_mem.sh [--files-from MANIFEST]
# Measure an uncached native compile and link, excluding pin setup and slot wait.
# Env: MAX_RSS_MB (3072), MAX_WALL_S (1800), MAX_CODE_MB (48), WORKDIR.
set -euo pipefail
D=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
R=$(cd "$D/../.." && pwd)
if [[ $# == 0 ]]; then
    set -- --files-from "$R/os/files.txt"
elif [[ $# != 2 || $1 != --files-from ]]; then
    echo 'Usage: os_compile_mem.sh [--files-from MANIFEST]' >&2
    exit 2
fi
MAX_RSS_MB=${MAX_RSS_MB:-3072}
MAX_WALL_S=${MAX_WALL_S:-1800}
MAX_CODE_MB=${MAX_CODE_MB:-48}
for limit in "$MAX_RSS_MB" "$MAX_WALL_S" "$MAX_CODE_MB"; do
    [[ $limit =~ ^[1-9][0-9]*$ ]] || { echo 'FAIL: limits must be positive integers' >&2; exit 2; }
done
if [[ -n ${WORKDIR:-} ]]; then
    W=$(realpath -m "$WORKDIR")
    mkdir -p "$W"
else
    mkdir -p "$R/.cache"
    W=$(mktemp -d -p "$R/.cache" rbt-osmem.XXXXXX)
    trap 'rm -rf "$W"' EXIT
fi
ulimit -c 0
export LC_ALL=C
rc=0
B_SCOPE_SLOT_MB=$((MAX_RSS_MB * 2)) "$R/tools/build/b" slot --tag rbt-os-compile-mem -- \
    /usr/bin/time -q -f '%M %e' -o "$W/time.txt" \
    timeout --kill-after=10s "${MAX_WALL_S}s" bash "$D/image_build.sh" "$W" "$@" \
    > "$W/build.log" 2>&1 || rc=$?
if ((rc != 0)); then
    printf 'FAIL: native compile/link (status %s)\n' "$rc" >&2
    tail -40 "$W/build.log" >&2
    exit 1
fi
read -r rss_kb wall_s < "$W/time.txt"
# PE32+ SizeOfCode counts executable code, not data, relocations, or headers.
code_hex=$(objdump -p "$W/image.efi" | awk '$1 == "SizeOfCode" {print $2}')
[[ $code_hex =~ ^[0-9a-fA-F]+$ ]] || { echo 'FAIL: missing EFI SizeOfCode' >&2; exit 1; }
code=$((16#$code_hex))
printf 'os_compile_mem: peak=%s KiB wall=%ss code=%s bytes (limits %s MiB %ss %s MiB)\n' \
    "$rss_kb" "$wall_s" "$code" "$MAX_RSS_MB" "$MAX_WALL_S" "$MAX_CODE_MB"
if ((rss_kb > MAX_RSS_MB * 1024 || code == 0 || code > MAX_CODE_MB * 1048576)) ||
   ! awk -v wall="$wall_s" -v limit="$MAX_WALL_S" 'BEGIN { exit !(wall <= limit) }'; then
    echo 'FAIL: native compile/link exceeded a resource limit' >&2
    exit 1
fi
echo 'PASS: native compile/link fits resource limits'

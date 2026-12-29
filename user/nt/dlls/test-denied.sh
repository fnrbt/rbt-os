#!/usr/bin/env bash
# Build rbtcap.dll, then run denied.c against it under Wine, where there is no broker.
# WINE overrides the runner. WINEPREFIX and the rest of the environment pass through.
# Exit: 0 pass, 1 build failure, 2 usage, 3 no runner, 4 no pass line, otherwise the
# runner's status; 10..128 is the number of the failed require() in denied.c.
set -euo pipefail
[[ $# == 2 && $1 = /* && $2 = /* ]] || {
    echo 'usage: test-denied.sh ABSOLUTE_MODULE_CACHE ABSOLUTE_OUTPUT' >&2
    exit 2
}
fail() { echo "rbtcap denied: $2" >&2; exit "$1"; }
here=$(cd "$(dirname "$0")" && pwd)
wine=$(command -v -- "${WINE:-wine}") || fail 3 "no runner '${WINE:-wine}' (set WINE to a Wine executable)"

bash "$here/build.sh" "$1" "$2" || fail 1 'build.sh failed'
cache=$(realpath -e -- "$1")
out=$(realpath -e -- "$2")
work=$(mktemp -d "$out/.denied.XXXXXXXX")
trap 'rm -rf -- "$work"' EXIT

source "$here/sdk.sh"
TMPDIR=$work PATH="$cache/tools/usr/bin:$PATH" "$cache/tools/usr/bin/x86_64-w64-mingw32-gcc" \
    "${sdk_flags[@]}" -fno-tree-loop-distribute-patterns -nostdlib -Wl,--entry,entry,--subsystem,console,--disable-auto-import,--no-undefined \
    "$here/denied.c" "$out/librbtcap.a" -lkernel32 -o "$work/denied.exe" || fail 1 'denied.c did not build'
cp -- "$out/rbtcap.dll" "$work/"

status=0
"$wine" "$work/denied.exe" > "$work/stdout" || status=$?
if (( status )); then
    check=$(grep -nF "require($status," "$here/denied.c") || check='not a check in denied.c; the runner or loader failed'
    fail "$status" "exit code $status: $check"
fi
# A runner that exits 0 without running the program is not a pass.
grep -qF 'rbtcap denied: all checks passed' "$work/stdout" || fail 4 "$wine exited 0 without the pass line"
echo 'PASS: rbtcap.dll rejects invalid input and fails closed without a grant'

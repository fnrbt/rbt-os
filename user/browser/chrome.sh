#!/usr/bin/env bash
# Run the native Wisp shell on a software surface, without booting the OS.
set -euo pipefail
cd "$(dirname "$0")/../.."
export RBTC_RUN_HEAP_MB=${RBTC_RUN_HEAP_MB:-12}
compiler=("${RBTC:-$(tools/build/b path rbtc)}")
if [[ ${compiler[0]} == *.dll ]]; then compiler=(dotnet "${compiler[0]}"); fi
browser=${BROWSER_ROOT:-../browser}/app/src
# Use the same renderer, text and Wisp dependencies as the managed desktop,
# excluding the compositor protocol and scene server.
mapfile -t sources < <(bash scripts/os_files.sh tools/managed-rbo/composit.txt | awk '
    /^\.\.\/rbt-composit\// || /^os\/(composit|shell_wire)/ { next }
    { print }
    $1 == "../rbt-wisp/Host.fs" { exit }
')
sources+=(../rbt-wisp/Atrium.fs "$browser"/{KeyMap,Shell/Pointer,Shell/TextField,Shell/Controls,Chrome}.fs
         os/overlay.fs user/browser/Chrome.fs user/browser/ChromeChecks.fs)
result=$("${compiler[@]}" --run --buffer $((800 * 90 * 4)) --define ADDR64 --define RBT --entry main "${sources[@]}")
if ! grep -qx 'result 1' <<<"$result"; then
    echo "Native browser chrome check failed: $result" >&2
    exit 1
fi
echo 'PASS: native Wisp browser surface, address editing, history and tabs'

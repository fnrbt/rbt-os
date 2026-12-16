#!/bin/bash
# Compiler memory/size guard: compile the OS (os/files.txt) and check peak
# RSS, wall time and code size. Linearize used to count variable uses over
# the whole program, giving locals thousands of dead copies: the 91-file OS
# needed 16 GB / 509 s and produced an 81 MB image (0.9 GB / 58 s / 21 MB
# with per-function counts).
# usage: harness/fsc/os_compile_mem.sh [FSC_DLL]  (default bin/Debug/net10.0/fsc.dll)
# Env: MAX_RSS_MB (3072), MAX_WALL_S (1800; wall time depends on host load: 28 s idle, ~600 s on a saturated host), MAX_CODE_MB (48), WORKDIR.
set -u
ROOT="${FSC_ROOT:-$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)}"
F="${1:-$ROOT/bin/Debug/net10.0/fsc.dll}"
MAX_RSS_MB=${MAX_RSS_MB:-3072}; MAX_WALL_S=${MAX_WALL_S:-1800}; MAX_CODE_MB=${MAX_CODE_MB:-48}
W="${WORKDIR:-$(mktemp -d "${TMPDIR:-$ROOT/.cache}/osmem.XXXXXX")}"; mkdir -p "$W"
cd "$ROOT"
mapfile -t FILES < <(bash scripts/os_files.sh)
# hard cap so a regression cannot take the host down
( ulimit -c 0
  TMPDIR="$W" /usr/bin/time -f "maxrss_kb=%M wall_s=%e" -o "$W/time.txt" \
    timeout "$((MAX_WALL_S * 2))" dotnet "$F" --emit-pe "$W/os.efi" "${FILES[@]}" > "$W/log.txt" 2>&1 < /dev/null ) &
pid=$!
while kill -0 $pid 2>/dev/null; do
    for p in $(pgrep -P $pid) $(pgrep -f "$W/os.efi"); do
        r=$(awk '/VmRSS/{print int($2/1024)}' /proc/$p/status 2>/dev/null)
        if [[ -n "$r" ]] && (( r > MAX_RSS_MB * 2 )); then kill -9 $p 2>/dev/null; echo "os_compile_mem: killed at ${r} MB"; fi
    done
    sleep 1
done
wait $pid; rc=$?
rss=$(( $(sed -n 's/.*maxrss_kb=\([0-9]*\).*/\1/p' "$W/time.txt") / 1024 ))
wall=$(sed -n 's/.*wall_s=\([0-9.]*\).*/\1/p' "$W/time.txt"); wall=${wall%.*}
code=$(grep -ao 'Compiled [0-9]* bytes' "$W/log.txt" | grep -o '[0-9][0-9]*')
echo "os_compile_mem: rc=$rc peak=${rss}MB wall=${wall}s code=${code:-?} bytes (limits ${MAX_RSS_MB}MB ${MAX_WALL_S}s ${MAX_CODE_MB}MB)"
[[ $rc = 0 && -n "$code" ]] || { echo "os_compile_mem: FAIL (compile)"; tail -5 "$W/log.txt"; exit 1; }
(( rss <= MAX_RSS_MB && wall <= MAX_WALL_S && code <= MAX_CODE_MB * 1048576 )) || { echo "os_compile_mem: FAIL"; exit 1; }
echo "os_compile_mem: PASS"

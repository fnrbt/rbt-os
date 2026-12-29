#!/usr/bin/env bash
# duplicate.sh ABSOLUTE_OUT ABSOLUTE_WINE: run duplicate.c against Wine's built-in dsound.dll, then
# against ABSOLUTE_OUT/dsound.dll. Run it under xvfb-run. It uses a new Wine prefix and a null ALSA
# device, never the caller's prefix or the host's audio.
set -euo pipefail
[[ $# == 2 && $1 == /* && $2 == /* ]] || { echo 'usage: duplicate.sh ABSOLUTE_OUT ABSOLUTE_WINE' >&2; exit 2; }
here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
dll=$1/dsound.dll
wine=$2
[[ -f $dll ]] || { echo "missing $dll: run build.sh first" >&2; exit 2; }
[[ -x $wine ]] || { echo "not executable: $wine" >&2; exit 2; }
[[ -n ${DISPLAY:-} ]] || { echo 'no DISPLAY: run under xvfb-run' >&2; exit 2; }

work=$(cd "$(mktemp -d)" && pwd)
export WINEPREFIX=$work/prefix
cleanup() {
    local server
    server=$(dirname "$wine")/wineserver
    if [[ -x $server ]]; then
        timeout -k 5 30 "$server" -k || :
        timeout -k 5 30 "$server" -w || :
    elif [[ -d $WINEPREFIX ]]; then
        timeout -k 5 30 "$wine" wineboot --kill || :
    fi >/dev/null 2>&1
    rm -rf "$work"
}
trap cleanup EXIT

export XAUTHORITY=${XAUTHORITY:-${HOME:-}/.Xauthority} # Before HOME changes
export HOME=$work/home XDG_RUNTIME_DIR=$work/runtime TMPDIR=$work
mkdir -m 700 "$HOME" "$XDG_RUNTIME_DIR" "$work/builtin" "$work/local"
cat > "$work/asound.conf" <<'EOF'
pcm.default {
    type asym
    playback.pcm { type null }
    hint { show on description "Null playback (isolated)" }
}
EOF
export ALSA_CONFIG_PATH=$work/asound.conf PULSE_SERVER=unix:$work/no-pulse
export WINEARCH=win64 WINEDEBUG=${WINEDEBUG:--all}
overrides='mscoree,mshtml,winemenubuilder.exe,winepulse.drv,wineoss.drv,winemidi.drv,winemac.drv='

# The same executable twice, with our DLL beside only one of them
x86_64-w64-mingw32-gcc -std=gnu17 -O2 -Wall -Wextra -Werror \
    "$here/duplicate.c" -o "$work/builtin/duplicate.exe" -ldsound -ldxguid
cp "$work/builtin/duplicate.exe" "$work/local/"
cp "$dll" "$work/local/dsound.dll"

# run SECONDS LOAD_ORDER PROGRAM [ARGUMENT...]
run() {
    local seconds=$1 order=$2
    shift 2
    WINEDLLOVERRIDES="$overrides;dsound=$order" timeout -k 5 "$seconds" "$wine" "$@" </dev/null
}
cd "$work"
run 180 b wineboot -i
run 60 b reg add 'HKCU\Software\Wine\Drivers' /v Audio /d alsa /f >/dev/null

# The built-in goes first: if it fails, the environment or the expectations are wrong, not our DLL.
status=0
run 90 b "$work/builtin/duplicate.exe" builtin || status=$?
[[ $status == 0 ]] || { echo "duplicate.sh: Wine's built-in dsound.dll failed ($status)" >&2; exit 1; }
run 90 n "$work/local/duplicate.exe" local || status=$?
[[ $status == 0 ]] || { echo "duplicate.sh: $dll failed ($status)" >&2; exit 1; }

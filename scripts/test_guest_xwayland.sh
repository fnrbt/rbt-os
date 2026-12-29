#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
for tool in gcc dotnet xwayland-satellite Xwayland xmessage xdpyinfo pgrep; do
    command -v "$tool" >/dev/null || { echo "missing $tool" >&2; exit 77; }
done
work=$(mktemp -d)
cleanup() {
    if [[ -n ${host:-} ]]; then kill "$host" 2>/dev/null || true; fi
    rm -rf "$work"
}
trap cleanup EXIT
export XDG_RUNTIME_DIR="$work" PATH="$work:$PATH"
flags=(-std=c11 -O2 -Wall -Wextra -Werror -pedantic)
gcc "${flags[@]}" user/linux-guest/rbt_wl_shim.c -o "$work/rbt-wl-shim"
gcc "${flags[@]}" user/linux-guest/rbt_guest_launch.c -o "$work/rbt-guest-launch"
DISPLAY=:99 rbt-guest-launch -- sh -ec 'test -z "${DISPLAY+x}" && test -S "$XDG_RUNTIME_DIR/$WAYLAND_DISPLAY"'
test ! -e "$work/wayland-0"
timeout 25 dotnet fsi scripts/test_guest_xwayland.fsx &
host=$!
for _ in {1..300}; do
    [[ -S $work/host ]] && break
    kill -0 "$host" || exit 1
    sleep .05
done
test -S "$work/host"
number=$((1000 + RANDOM))
timeout -k 2 12 rbt-guest-launch --display "$number" --host-unix "$work/host" -- bash -ec '
    test -S "/tmp/.X11-unix/X${DISPLAY#:}"
    if pgrep -P "$PPID" -f "^xwayland-satellite "; then exit 1; fi
    xdpyinfo >/dev/null
    pgrep -P "$PPID" -f "^xwayland-satellite " >/dev/null
    xmessage -title rbt-X11 "RWL1 test" &
    client=$!
    for _ in {1..100}; do
        if [[ -f $XDG_RUNTIME_DIR/mapped ]]; then kill "$client"; exit 0; fi
        kill -0 "$client" || exit 1
        sleep .05
    done
    exit 1
'
test ! -e "/tmp/.X11-unix/X$number"
test ! -e "$work/wayland-0"
wait "$host"
host=

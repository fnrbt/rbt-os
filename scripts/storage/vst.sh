#!/usr/bin/env bash
# Daily helper for the dedicated VST desktop; see --help.
set -euo pipefail

host=vst
vm=/var/lib/rbt-os-dev/vm/vm
service=rbt-os-dev-vm.service
desktop=/var/lib/rbt-os-dev/vm/desktop.sock

usage() {
    cat <<'EOF'
Usage: scripts/storage/vst.sh [COMMAND [IP]]

  open     Start the VM if it is not running, then view its desktop (default)
  view     View the desktop of a running VM; never starts it
  web IP   Start the VM if needed and serve http://IP:8787/ until Ctrl-C
           IP must be VST's private LAN/WireGuard IPv4 (or 127.0.0.1 for tests).
           No login or encryption for HTTP/WebSocket: anyone who can reach
           this address can control the VM. Use a trusted network only.
           WebRTC uses UDP 8788. Run instead of the graphical viewer.
  start    Start the VM without a viewer
  ready    Run the launcher's readiness check
  status   Show VM status
  stop     Cut the VM's power. Save your work first.
  reboot   Cut the VM's power and boot again. Save your work first.

Reconnect: closing the viewer leaves the VM running; run open or view again.

Update: in a fresh desktop with no windows covering it,
  1. In another local terminal, run: python3 scripts/storage/dev_lan.py
  2. Update from the desktop's own UI.
  3. After it succeeds, choose Restart... in the popup, then Restart now.
  4. Stop the server with Ctrl-C.
EOF
}

die() { echo "vst: $*" >&2; exit 1; }

running() {
    local rc=0
    ssh "$host" systemctl is-active --quiet "$service" || rc=$?
    (( rc != 255 )) || die "cannot reach $host over SSH"
    return "$rc"
}

find_viewer() {
    [[ -n ${DISPLAY:-} ]] || die 'DISPLAY is not set; run this from a graphical session'
    local private=$HOME/.local/share/rbt-os-dev/tigervnc/usr
    if viewer=$(type -P xtigervncviewer); then
        viewer_env=()
    elif [[ -x $private/bin/xtigervncviewer ]]; then
        viewer=$private/bin/xtigervncviewer
        viewer_env=(LD_LIBRARY_PATH="$private/lib/x86_64-linux-gnu")
    else
        die "xtigervncviewer is not in PATH or $private/bin"
    fi
}

cleanup() {
    ssh -S "$dir/control" -O exit "$host" 2>/dev/null || true
    rm -rf -- "$dir"
}

view() {
    dir=$(mktemp -d /tmp/vst.XXXXXX)
    trap cleanup EXIT
    # Both ends are Unix sockets, so nothing listens on TCP.
    ssh -M -S "$dir/control" -fNT -o ControlPersist=no -o ExitOnForwardFailure=yes \
        -o ServerAliveInterval=15 -L "$dir/desktop:$desktop" "$host"
    # A throwaway home keeps the viewer from reading or writing the user's VNC settings.
    env "${viewer_env[@]}" XAUTHORITY="${XAUTHORITY:-$HOME/.Xauthority}" HOME="$dir" \
        XDG_CONFIG_HOME="$dir" XDG_DATA_HOME="$dir" XDG_STATE_HOME="$dir" \
        "$viewer" -Shared=1 -SendClipboard=0 -AcceptClipboard=0 -RemoteResize=0 "$dir/desktop"
}

web() {
    local ip=$1 here tmp size remote
    # Only canonical private addresses can enter the remote shell command.
    python3 -I - "$ip" <<'PY' || die 'expected a private VST IPv4 address or 127.0.0.1'
import ipaddress, sys
try:
    ip = ipaddress.IPv4Address(sys.argv[1])
except ValueError:
    sys.exit(1)
nets = ("10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "127.0.0.1/32")
sys.exit(not (str(ip) == sys.argv[1] and any(ip in ipaddress.ip_network(n) for n in nets)))
PY
    here=$(cd "$(dirname "$0")" && pwd)
    mkdir -p "$here/../../.cache"
    tmp=$(mktemp -d "$here/../../.cache/vst-web.XXXXXXXX")
    trap 'rm -rf -- "$tmp"' EXIT
    echo "Building the VST viewer..." >&2
    if ! "$here/../../../rbt-composit/vm-viewer/publish.sh" "$tmp/out" >"$tmp/build.log" 2>&1; then
        cat "$tmp/build.log" >&2
        exit 1
    fi
    echo "Sending viewer to VST. Ctrl-C stops sharing, not the VM." >&2
    tar -C "$tmp/out" -czf "$tmp/bundle.tar.gz" .
    size=$(stat -c %s "$tmp/bundle.tar.gz")

    # One foreground SSH channel: exactly size bytes of bundle, then heartbeats.
    # A broken network may leave sshd alive, so do not depend on SIGHUP alone.
    remote='
        set -euo pipefail
        dir=$(mktemp -d)
        viewer= monitor=
        cleanup() {
            trap "" HUP INT TERM
            if [[ -n $viewer ]]; then
                kill "$viewer" $monitor 2>/dev/null || :
                wait "$viewer" || :
            fi
            rm -rf -- "$dir"
        }
        trap cleanup EXIT
        trap "exit 1" HUP INT TERM
        cd "$dir"
        timeout 300 head -c "$1" | tar --no-same-owner -xzf -
        [[ -x ./Rbt.VmViewer ]]
        if [[ -z $(ip -o -4 addr show up to "$2/32") ]]; then
            echo "vst: $2 is not assigned to an active VST interface" >&2
            exit 1
        fi
        IFS= read -r -t 10 _
        systemctl is-active --quiet "$4" || "$5" start </dev/null
        # Keep the URL visible instead of logging every WebRTC packet.
        DOTNET_EnableDiagnostics=0 timeout -k 3 0 ./Rbt.VmViewer \
            --bind "$2" --port 8787 --rtc-port 8788 --socket "$3" </dev/null \
            > >(grep --line-buffered -Ev "^\[TransportMux\] (Received|Sending) ") 2>&1 &
        viewer=$!
        (while IFS= read -r -t 10 _; do :; done) <&0 &
        monitor=$!
        wait -n "$viewer" "$monitor"
    '
    exec ssh -T -o ClearAllForwardings=yes -o ServerAliveInterval=3 -o ServerAliveCountMax=3 "$host" \
        "bash -c '$remote' web $size $ip '$desktop' '$service' '$vm'" < <(
            trap 'rm -rf -- "$tmp"' EXIT
            cat "$tmp/bundle.tar.gz"
            rm -rf -- "$tmp"
            trap - EXIT
            while printf '\n'; do sleep 2; done
        )
}

if [[ ${1:-} == web ]]; then
    (( $# == 2 )) || { usage >&2; exit 2; }
    web "$2"
    exit
fi

(( $# <= 1 )) || { usage >&2; exit 2; }

case ${1:-open} in
    open)
        find_viewer
        running || ssh "$host" "$vm" start
        view
        ;;
    view)
        find_viewer
        running || die 'the VM is not running; use open or start'
        view
        ;;
    start|ready|status|stop|reboot) ssh "$host" "$vm" "$1" ;;
    -h|--help|help) usage ;;
    *) usage >&2; exit 2 ;;
esac

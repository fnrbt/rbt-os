#!/bin/sh
# Run before the canonical Linux display/flip probe. Read DRM sysfs while
# the KMS client holds master: a forced GETCONNECTOR probe could hide a
# missing HPD interrupt by discovering the cable or EDID change itself.
set -eu
km=/probe-pre-kms/kms_matrix
pid=
stop_hold() {
    if [ -n "$pid" ]; then
        kill "$pid" 2>/dev/null || true
        wait "$pid" 2>/dev/null || true
        pid=
    fi
    rm -f /kms_ready
}
trap stop_hold EXIT
fail() { echo "[dg2-live] FAIL: $*"; exit 1; }

connector=
for path in /sys/class/drm/card0-DP-*; do
    [ -f "$path/status" ] && [ "$(cat "$path/status")" = connected ] || continue
    [ -z "$connector" ] || fail 'more than one connected DP output'
    connector=$path
done
[ -n "$connector" ] || fail 'no connected DP output'
name=${connector##*/card0-}

status_is() { [ "$(cat "$connector/status")" = "$1" ]; }
edid_bytes() { hexdump -v -C <"$connector/edid"; }
edid_changed() { [ "$(edid_bytes)" != "$1" ] && [ "$(wc -c <"$connector/edid")" -ge 128 ]; }
hold_ready() { [ -s /kms_ready ]; }
await() {
    i=0
    until "$@"; do
        i=$((i + 1))
        [ "$i" -lt 300 ] || return 1
        sleep 0.1
    done
}
connector_modes() { "$km" list | grep -F "[km] conn $name status="; }
require_preferred() {
    modes=$(connector_modes) || fail "cannot read the modes on $name"
    echo "$modes"
    printf '%s\n' "$modes" | grep -Eq "status=connected modes=[0-9]+: $1@" || fail "preferred mode is not $1"
}
hold_mode() {
    "$km" hold "$name" "$1" &
    pid=$!
    await hold_ready || fail "no page flip at $1"
    [ "$(cat "$connector/enabled")" = enabled ] || fail "CRTC not enabled at $1"
}

require_preferred 1920x1080
hold_mode 1920x1080
old=$(edid_bytes)
echo '[dg2-live] initial active'

# The host forces a link loss, waits for actual re-training, then disconnects.
await status_is disconnected || fail 'missing disconnect HPD'
stop_hold
"$km" off
modes=$(connector_modes) || fail 'connector disappeared rather than unplugging'
echo "$modes"
case "$modes" in *'status=disconnected modes=0:') ;; *) fail 'old modes survived disconnect';; esac
[ "$(wc -c <"$connector/edid")" -eq 0 ] || fail 'old EDID survived disconnect'
[ "$(cat "$connector/enabled")" = disabled ] || fail 'CRTC survived the off commit'
echo '[dg2-live] disconnected and off'

await status_is connected || fail 'missing reconnect HPD'
require_preferred 1280x720
edid_changed "$old" || fail 'replacement EDID was not read'
hold_mode 1280x720
replacement=$(edid_bytes)
echo '[dg2-live] replacement active'

# Change the monitor's EDID without losing the wire lock. Only the connected
# long pulse should update sysfs; do not force a connector probe before it.
await edid_changed "$replacement" || fail 'connected HPD did not update EDID'
status_is connected || fail 'connected HPD appeared as a disconnect'
stop_hold
require_preferred 1024x768
echo '[dg2-live] live EDID updated'
# The canonical KMS probe now modesets and holds the new preferred mode.

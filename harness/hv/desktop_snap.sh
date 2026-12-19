#!/bin/busybox sh
export DISPLAY=:0
set -o pipefail
# Current X root and its left strip, in row-major RGB24 without the X cursor.
capture() {
    hash=$(desktop-capture | sha256sum) || return 1
    printf 'HV-DESKTOP-SHA256 %s\n' "${hash%% *}" > /dev/ttyS0
    hash=$(desktop-capture --left | sha256sum) || return 1
    printf 'HV-DESKTOP-LEFT-SHA256 %s\n' "${hash%% *}" > /dev/ttyS0
}
(
    sleep 1
    if [ "${1:-}" = --boot ]; then
        capture || echo HV-DESKTOP-SNAP-FAIL > /dev/ttyS0
    elif ! desktop-capture --freeze-cursor | {
        read -r ready && [ "$ready" = ready ] && capture
    }; then
        echo HV-DESKTOP-SNAP-FAIL > /dev/ttyS0
    fi
) </dev/null >/dev/null 2>&1 &

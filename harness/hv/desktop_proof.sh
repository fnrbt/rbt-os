#!/bin/busybox sh
if [ "$#" != 0 ]; then
    case "$#:${2:-}" in
        2:[1-5]) ;;
        *) echo HV-DESKTOP-LIVE-FAIL > /dev/ttyS0; exit 2 ;;
    esac
    # The swatch is drawn by the focused xterm, not by the capture client.
    printf '\033[4%sm%24s\033[0m live %s %s\n' "$2" '' "$1" "$2"
    printf 'HV-DESKTOP-LIVE %s %s %s\n' "$PPID" "$1" "$2" > /dev/ttyS0
    exec snap
fi
printf '%s\n' HV-TYPED-OK | tee /root/desktop-proof > /dev/ttyS0
sync
echo HV-TYPED-OK

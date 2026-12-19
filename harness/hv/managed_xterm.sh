#!/bin/busybox sh
# A real xterm owns the controlling terminal. Only typed input changes the
# application's in-memory cookie; its supervisor never supplies a command.
set -eu
id=$1 boot=$2 gate=$3
exec 3>>"$4"
if ! [ -t 0 ] || ! [ -t 1 ]; then
    printf '<3>HV-MANAGED-FAIL xterm has no PTY\n' >&3
    exit 1
fi
cookie=empty
sequence=0
printf 'Guest %s desktop, boot %s\n' "$id" "$boot"
# Mapping can precede Marco taking control on a fresh X server. Wait until
# Marco has decorated this client before the harness sends real input.
until LC_ALL=C xprop -name 'FSC Desktop Terminal' -notype _NET_FRAME_EXTENTS 2>/dev/null |
      grep -Eq '^_NET_FRAME_EXTENTS = [0-9]+, [0-9]+, [1-9][0-9]*, [0-9]+$'; do
    sleep 0.2
done
printf '<6>HV-XTERM-READY %s %s\n' "$id" "$boot" >&3
while IFS= read -r word; do
    previous=$cookie
    case "$word" in
        hold) [ "$id:$boot" = 1:1 ] || exit 1; : >"$gate" ;;
        go) [ "$id:$boot" != 0:1 ] || exit 1; rm -f "$gate" ;;
        ''|*[!a-z]*) exit 1 ;;
        *) [ "${#word}" -le 8 ] || exit 1; cookie=$word ;;
    esac
    sequence=$((sequence + 1))
    printf '<6>HV-XTERM %s %s %s %s %s\n' "$id" "$boot" "$word" "$previous" "$sequence" >&3
    printf 'previous: %s\n' "$previous"
done

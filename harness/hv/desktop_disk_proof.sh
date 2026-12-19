#!/bin/busybox sh
# Root filesystem PID 1 for the persistence claim, not the desktop's init.
bb=/bin/busybox
export PATH=/bin
boot= nonce= oracle=0
stop() {
    if [ "$oracle" = 1 ]; then "$bb" poweroff -f; else "$bb" halt -f; fi
    exit 1
}
log() { printf '<5>HV-DESKTOP-ROOT-%s\n' "$*" >/dev/kmsg; }
fail() { log "FAIL: $*"; stop; }

for opt in $("$bb" cat /proc/cmdline); do
    case "$opt" in
        hvboot=*) boot=${opt#*=} ;;
        hvroot_nonce=*) nonce=${opt#*=} ;;
        hvroot_oracle=1) oracle=1 ;;
    esac
done
[ "$$" = 1 ] && [ -n "$nonce" ] || fail 'expected PID 1 and a test nonce'
vd=$("$bb" cat /sys/class/block/vda/dev) || fail 'missing virtio disk'
"$bb" awk -v dev="$vd" '
    $3 == dev && $5 == "/" && $6 ~ /(^|,)rw(,|$)/ {
        for (i = 7; i < NF; i++)
            if ($i == "-" && $(i + 1) == "ext4" && $(i + 2) == "/dev/vda") ok = 1
    }
    END { exit !ok }
' /proc/self/mountinfo || fail 'root is not read-write ext4 on /dev/vda'

state=/var/lib/fsc-root-proof
case "$boot" in
    1) [ ! -e "$state" ] || fail 'first boot already has state' ;;
    2) [ "$("$bb" cat "$state")" = "$nonce:1" ] || fail 'first boot write not retained' ;;
    *) fail "unexpected boot $boot" ;;
esac
printf '%s:%s\n' "$nonce" "$boot" >"$state.new" || fail 'write ext4'
"$bb" mv "$state.new" "$state" || fail 'rename ext4 file'
"$bb" sync || fail 'sync ext4'
"$bb" mount -o remount,ro /dev/vda / || fail 'remount ext4 read-only'
if [ "$boot" = 1 ]; then
    log 'WRITTEN boot=1'
    "$bb" reboot -f
    fail reboot
fi
log 'PERSISTED boot=2'
stop

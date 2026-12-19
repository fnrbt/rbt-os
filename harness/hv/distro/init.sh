#!/bin/sh
# The stock Alpine userspace runs as PID 1 after the shared root-switch initrd.
fail() { echo "HV-DISTRO-FAIL: $*"; sync; poweroff -f; exit 1; }
boot=
for arg in $(cat /proc/cmdline); do
    case "$arg" in hvboot=*) boot=${arg#hvboot=} ;; esac
done
case "$boot" in
    1)
        [ ! -e /var/lib/fsc/installed ] || fail 'image is not fresh'
        apk --no-network --no-cache add tree || fail 'offline package installation'
        apk info -e tree >/dev/null || fail 'package database'
        tree --version | grep -q 'v2.2.1' || fail 'installed program'
        echo alpine-tree-2.2.1 > /var/lib/fsc/installed
        sync
        echo 'HV-DISTRO-INSTALLED boot=1'
        reboot -f
        ;;
    2)
        [ "$(cat /var/lib/fsc/installed)" = alpine-tree-2.2.1 ] || fail 'persistent marker'
        apk info -e tree >/dev/null || fail 'persistent package database'
        tree --version | grep -q 'v2.2.1' || fail 'persistent executable'
        sync
        echo 'HV-DISTRO-PERSISTED boot=2'
        poweroff -f
        ;;
    *) fail "invalid boot number $boot" ;;
esac
fail 'power operation returned'

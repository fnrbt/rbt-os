#!/bin/sh
# Installed as /bin/rbt-guest-session by sessions.sh, never run on the host.
set -eu
export HOME=/root
case "$RBT_LINUX_KIND" in
    component)
        test -b /dev/vda
        echo persistent | busybox dd of=/dev/vda bs=512 seek=8 conv=sync,notrunc
        busybox sync
        exec /bin/proof ;;
    ephemeral) exec /bin/proof ;;
    system) ;;
    *) exit 2 ;;
esac

# Build, install and run a small local Flatpak in the isolated guest.
# Its application and runtime are assembled on the build host, not fetched.
mkdir -p /dev/pts /run/dbus /root
mount -t devpts devpts /dev/pts
mount -t tmpfs -o size=1G,mode=0700 tmpfs /root
dbus-uuidgen > /etc/machine-id
dbus-daemon --system --fork
cd /opt/proof
flatpak build-export --runtime repo runtime stable
flatpak build-export repo application stable
flatpak --user remote-add --no-gpg-verify proof file:///opt/proof/repo
flatpak --user install -y --noninteractive proof org.rbt.Proof
exec dbus-run-session -- flatpak run --user --share=ipc --socket=wayland --socket=x11 org.rbt.Proof

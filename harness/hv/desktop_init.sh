#!/bin/busybox sh
export PATH=/bin:/sbin:/usr/bin
export HOME=/root DISPLAY=:0 GSETTINGS_BACKEND=memory LIBGL_ALWAYS_SOFTWARE=1
export PS1='desktop$ '
managed=0
if [ "$#" = 2 ]; then
    managed=1
    id=$1 boot=$2
    fail() { printf '<3>HV-MANAGED-FAIL Xorg guest=%s boot=%s %s\n' "$id" "$boot" "$*" >/dev/kmsg; exit 1; }
    set -e
else
    /bin/busybox --install -s /bin
fi
mkdir -p /root /run /tmp /dev /proc /sys /var/log /var/lib/xkb /etc/X11
if [ "$managed" = 0 ]; then
    mount -t tmpfs -o mode=0755 tmpfs /run
    mount -t tmpfs -o mode=1777 tmpfs /tmp
fi
chmod 1777 /var/lib/xkb
[ -e /proc/self/mounts ] || mount -t proc proc /proc
[ -d /sys/kernel ] || mount -t sysfs sys /sys
[ -c /dev/null ] || mount -t devtmpfs dev /dev
mkdir -p /dev/pts
mount -t devpts devpts /dev/pts
while read -r module; do
    name=${module##*/}; name=${name%.ko}; name=$(echo "$name" | tr - _)
    if ! grep -q "^$name " /proc/modules && ! insmod "$module"; then
        if [ "$managed" = 1 ]; then fail "module $module"; fi
        echo "HV-DESKTOP-MODULE-FAIL $module" >/dev/ttyS0
    fi
done < /etc/desktop-modules
systemd-udevd --daemon
udevadm trigger --subsystem-match=input
udevadm settle
keyboard= mouse=
for event in /sys/class/input/event*; do
    name=$(cat "$event/device/name")
    case "$name" in *Keyboard*|*keyboard*) keyboard=/dev/input/${event##*/} ;; *Mouse*|*mouse*|*Tablet*|*tablet*) mouse=/dev/input/${event##*/} ;; esac
done
if [ "$managed" = 1 ]; then
    [ -n "$keyboard" ] && [ -n "$mouse" ] || fail 'assigned keyboard or tablet not present'
    hsync=10-80
else
    [ -n "$keyboard" ] && desktop-capture --power "$keyboard" &
    hsync=30-80
fi
cat > /etc/X11/xorg.conf <<CONF
Section "ServerFlags"
    Option "AutoAddDevices" "false"
    Option "AllowMouseOpenFail" "true"
EndSection
Section "Device"
    Identifier "Virtio GPU"
    Driver "modesetting"
    Option "AccelMethod" "none"
EndSection
Section "Monitor"
    Identifier "Monitor"
    HorizSync $hsync
    VertRefresh 50-75
EndSection
Section "Screen"
    Identifier "Screen"
    Device "Virtio GPU"
    Monitor "Monitor"
    DefaultDepth 24
    SubSection "Display"
        Depth 24
    EndSubSection
EndSection
Section "InputDevice"
    Identifier "keyboard"
    Driver "libinput"
    Option "Device" "$keyboard"
EndSection
Section "InputDevice"
    Identifier "mouse"
    Driver "libinput"
    Option "Device" "$mouse"
EndSection
Section "ServerLayout"
    Identifier "Desktop"
    Screen "Screen"
    InputDevice "keyboard" "CoreKeyboard"
    InputDevice "mouse" "CorePointer"
EndSection
CONF
Xorg :0 -noreset -nolisten tcp -config /etc/X11/xorg.conf -logfile /var/log/Xorg.0.log > /dev/null 2>&1 &
xpid=$!
while ! xdpyinfo >/dev/null 2>&1; do
    if ! kill -0 "$xpid" 2>/dev/null; then
        cat /var/log/Xorg.0.log >/dev/ttyS0
        if [ "$managed" = 1 ]; then fail 'X server exited'; fi
        echo HV-DESKTOP-XORG-FAIL >/dev/ttyS0
        wait "$xpid"
        exit 1
    fi
    sleep 1
done
if [ "$managed" = 1 ]; then
    case "$id" in 0) color='#e94327' ;; 1) color='#4dc27a' ;; esac
    xsetroot -solid "$color" || fail 'root background'
    marco --no-composite >/var/log/marco.log 2>&1 &
    xterm -title 'FSC Desktop Terminal' -geometry 38x9+40+52 -fn 6x13 \
        -xrm 'XTerm*cursorBlink: false' -e /usr/bin/managed-xterm "$id" "$boot" /run/desktop-held /dev/kmsg \
        >/var/log/xterm.log 2>&1 &
    term=$!
    until desktop-capture --ready; do
        kill -0 "$term" 2>/dev/null || fail 'terminal exited before mapping'
        sleep 0.2
    done
    mkfifo /run/desktop-resize-ready
    desktop-resize --kmsg >/run/desktop-resize-ready &
    read -r resize_ready </run/desktop-resize-ready && [ "$resize_ready" = ready ] || fail 'resize monitor'
    size=$(xdpyinfo | awk '$1 == "dimensions:" { print $2; exit }')
    printf '<6>HV-X-DESKTOP-READY %s %s %s\n' "$id" "$boot" "$size" >/dev/kmsg
    : >/run/desktop-ready
    wait "$term" || fail 'terminal exited unsuccessfully'
    fail 'terminal exited unexpectedly'
fi
xrandr -s 800x600
desktop-capture --background
marco --no-composite > /dev/ttyS0 2>&1 &
xterm -title 'FSC Desktop Terminal' -geometry 90x20+50+320 -fn 6x13 -xrm 'XTerm*cursorBlink: false' -e /bin/sh -i > /dev/ttyS0 2>&1 &
while ! desktop-capture --ready; do sleep 1; done
sleep 2
mkfifo /run/desktop-resize-ready
desktop-resize > /run/desktop-resize-ready &
read -r resize_ready < /run/desktop-resize-ready
rm /run/desktop-resize-ready
[ "$resize_ready" = ready ] || { echo HV-DESKTOP-RESIZE-FAIL > /dev/ttyS0; exit 1; }
desktop-capture --pointer-monitor &
if [ -x /usr/bin/home-devices ] && grep -qw hvhomeproof=1 /proc/cmdline; then
    home-devices >/dev/ttyS0 2>&1 || echo HV-DESKTOP-DEVICES-FAIL >/dev/ttyS0
fi
if [ -x /agent13 ]; then
    ( /agent13 0 || echo HV-DESKTOP-AGENT-FAIL >/dev/ttyS0 ) &
    if [ -x /usr/bin/agent13-oracle ]; then
        dmesg -n 7
        if grep -qw hvhomelocal=1 /proc/cmdline; then
            [ ! -e /sys/class/net/eth0 ] || echo HV-DESKTOP-DEVICES-FAIL >/dev/ttyS0
            ( /usr/bin/agent13-oracle 0 --private-file || echo HV-DESKTOP-EXCHANGE-FAIL >/dev/ttyS0 ) &
        else
            ( /usr/bin/agent13-oracle 0 || echo HV-DESKTOP-EXCHANGE-FAIL >/dev/ttyS0 ) &
        fi
    fi
fi
if [ -f /root/desktop-proof ] && printf 'HV-TYPED-OK\n' | cmp -s /root/desktop-proof -; then echo HV-DESKTOP-PERSIST-OK > /dev/ttyS0; fi
snap --boot
wait

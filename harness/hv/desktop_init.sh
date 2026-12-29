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

# Isolated component session (mkdesktop.sh --agent): one xterm, with the
# clipboard agent and the document portal. It runs as PID 1 and always ends in
# poweroff. The flags only select this route; the host enforces the real grants.
session=0 session_pids=
session_alive() {
    # An unreaped child still accepts kill -0, so look at its state.
    [ -r "/proc/$1/stat" ] && read -r stat_pid stat_name stat_state stat_rest <"/proc/$1/stat" &&
        [ "$stat_state" != Z ]
}
session_pause() { sleep 0.1 2>/dev/null || sleep 1; }
session_end() {
    for pid in $session_pids; do
        if session_alive "$pid"; then kill "$pid"; fi
    done
    tries=30
    for pid in $session_pids; do
        while [ "$tries" -gt 0 ] && session_alive "$pid"; do tries=$((tries - 1)); session_pause; done
    done
    sync
    poweroff -f
    exit 1  # Only if poweroff failed: losing PID 1 also stops the guest.
}
session_fail() {
    echo "HV-SESSION-FAIL $*" >/dev/ttyS0
    session_end
}
if [ "$managed" = 0 ]; then
    cmdline=$(cat /proc/cmdline) || session_fail 'kernel command line'
    flags=' ' count=0
    set -f
    for opt in $cmdline; do
        case "$opt" in
            rbt.component-exchange|rbt.component-exchange=*) session=1 ;;
            rbt.session|rbt.session=*|rbt.kind|rbt.kind=*|rbt.x11|rbt.x11=*) ;;
            *) continue ;;
        esac
        flags="$flags$opt " count=$((count + 1))
    done
    set +f
    if [ "$session" = 1 ]; then
        # Four options, all four present: nothing is repeated or contradicted.
        [ "$count" = 4 ] || session_fail 'missing or repeated session option'
        for opt in rbt.session=1 rbt.kind=component rbt.component-exchange=1 rbt.x11=1; do
            case "$flags" in *" $opt "*) ;; *) session_fail "requires $opt" ;; esac
        done
        [ -x /agent13 ] && [ -x /usr/bin/rbt-portal-shim ] && [ ! -e /usr/bin/agent13-oracle ] ||
            session_fail 'requires a mkdesktop.sh --agent image'
    fi
fi

while read -r module; do
    name=${module##*/}; name=${name%.ko}; name=$(echo "$name" | tr - _)
    if ! grep -q "^$name " /proc/modules && ! insmod "$module"; then
        if [ "$managed" = 1 ]; then fail "module $module"; fi
        if [ "$session" = 1 ]; then session_fail "module $module"; fi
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
elif [ "$session" = 1 ]; then
    [ -n "$keyboard" ] && [ -n "$mouse" ] || session_fail 'keyboard or tablet not present'
    # Guest power button: reads key events only, with no X or clipboard access.
    desktop-capture --power "$keyboard" >/dev/ttyS0 2>&1 &
    session_pids=$!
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
session_pids="$xpid $session_pids" xtries=60
while ! xdpyinfo >/dev/null 2>&1; do
    if ! kill -0 "$xpid" 2>/dev/null; then
        cat /var/log/Xorg.0.log >/dev/ttyS0
        if [ "$managed" = 1 ]; then fail 'X server exited'; fi
        if [ "$session" = 1 ]; then session_fail 'X server exited'; fi
        echo HV-DESKTOP-XORG-FAIL >/dev/ttyS0
        wait "$xpid"
        exit 1
    fi
    if [ "$session" = 1 ]; then
        xtries=$((xtries - 1))
        [ "$xtries" -gt 0 ] || session_fail 'X server not ready'
    fi
    sleep 1
done
if [ "$session" = 1 ]; then
    export XDG_RUNTIME_DIR=/run/rbt
    # /run is a new tmpfs, so an existing directory is not ours.
    mkdir -m 0700 "$XDG_RUNTIME_DIR" || session_fail 'private runtime directory'
    [ -c /dev/vsock ] || session_fail 'vsock device not present'
    portal=$XDG_RUNTIME_DIR/rbt-portal.sock
    /usr/bin/rbt-portal-shim --listen "$portal" >/dev/ttyS0 2>&1 &
    shim=$!
    session_pids="$shim $session_pids"
    # The socket appears at bind(). Wait for listen() (__SO_ACCEPTCON), without
    # consuming a connection.
    portal_ready() {
        [ -S "$portal" ] || return 1
        while read -r u_num u_refs u_proto u_flags u_type u_state u_inode u_path; do
            if [ "$u_flags" = 00010000 ] && [ "$u_path" = "$portal" ]; then return 0; fi
        done </proc/net/unix
        return 1
    }
    tries=50
    until portal_ready; do
        session_alive "$shim" || session_fail 'document portal exited'
        tries=$((tries - 1))
        [ "$tries" -gt 0 ] || session_fail 'document portal not ready'
        session_pause
    done
    marco --no-composite >/dev/ttyS0 2>&1 &
    wm=$!
    session_pids="$wm $session_pids"
    # Approved copy and paste only: no proof files, clipboard seed, or app launch.
    /agent13 0 --paste </dev/null >/dev/ttyS0 2>&1 &
    agent=$!
    session_pids="$agent $session_pids"
    # The agent replays an approved Ctrl+C or Ctrl+V to the focused window, so
    # xterm must act on those keys itself. Ctrl+C therefore does not interrupt.
    RBT_PORTAL_SOCKET=$portal LC_ALL=C.UTF-8 xterm -u8 -title 'Terminal' -geometry 80x24+20+40 \
        -fn '-misc-fixed-medium-r-semicondensed--13-120-75-75-c-60-iso10646-1' \
        -xrm 'XTerm*cursorBlink: false' \
        -xrm 'XTerm*VT100.translations: #override ~Shift Ctrl<Key>c: copy-selection(CLIPBOARD) \n ~Shift Ctrl<Key>v: insert-selection(CLIPBOARD)' \
        -e /bin/sh -i >/dev/ttyS0 2>&1 &
    term=$!
    session_pids="$term $session_pids"
    while session_alive "$term"; do
        session_alive "$xpid" || session_fail 'X server exited'
        session_alive "$shim" || session_fail 'document portal exited'
        session_alive "$wm" || session_fail 'window manager exited'
        session_alive "$agent" || session_fail 'clipboard agent exited'
        sleep 1
    done
    wait "$term" || session_fail "terminal exited with status $?"
    session_end
fi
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
            ( /usr/bin/agent13-oracle 0 --home-private || echo HV-DESKTOP-EXCHANGE-FAIL >/dev/ttyS0 ) &
        elif grep -qw hvhomeproof=1 /proc/cmdline; then
            ( /usr/bin/agent13-oracle 0 --home || echo HV-DESKTOP-EXCHANGE-FAIL >/dev/ttyS0 ) &
        else
            ( /usr/bin/agent13-oracle 0 || echo HV-DESKTOP-EXCHANGE-FAIL >/dev/ttyS0 ) &
        fi
    fi
fi
if [ -f /root/desktop-proof ] && printf 'HV-TYPED-OK\n' | cmp -s /root/desktop-proof -; then echo HV-DESKTOP-PERSIST-OK > /dev/ttyS0; fi
snap --boot
wait

#!/bin/busybox sh
set -eu
bytes=65536
mac=$(cat /sys/class/net/eth0/address)
case "$mac" in
    52:54:00:12:34:56) id=0; subnet=100; other=101
        tx=0123456789abcde; rx=fedcba987654321 ;;
    52:54:00:12:34:57) id=1; subnet=101; other=100
        tx=ABCDEF012345678; rx=876543210FEDCBA ;;
    *) echo "HVNET-GUEST-MAC-FAIL mac=$mac"; exit 1 ;;
esac
if [ "$0" = /bin/hvnet-peer ]; then
    # stdin/stdout are a real TCP socket passed to us by Linux netcat.
    dd of=/tmp/hvnet.in bs=4096 count=16 iflag=fullblock status=none
    yes "$tx" | head -c "$bytes" > /tmp/hvnet.expected
    if ! cmp -s /tmp/hvnet.in /tmp/hvnet.expected; then
        echo "HVNET-GUEST-TCP-FAIL vm=$id" >/dev/ttyS0
        exit 1
    fi
    yes "$rx" | head -c "$bytes"
    # Wait for the OS's FIN before closing our half of the connection.
    test -z "$(head -c 1)"
    echo "HVNET-GUEST-TCP-OK vm=$id" >/dev/ttyS0
    exit 0
fi

ip link set eth0 up
ln -s /hvtest.sh /bin/hvnet-peer
timeout 30 nc -l -p 1977 -e /bin/hvnet-peer &
peer=$!
# Do not expose the address before netcat is actually listening. Otherwise a
# native client can see the new route and get RST before the guest gets CPU.
tries=0
while ! grep -qiE ':07b9[[:space:]]+[0-9a-f]+:0000[[:space:]]+0a[[:space:]]' /proc/net/tcp /proc/net/tcp6 2>/dev/null; do
    tries=$((tries + 1))
    if [ "$tries" -ge 100 ]; then
        cat /proc/net/tcp
        if [ -r /proc/net/tcp6 ]; then cat /proc/net/tcp6; fi
        echo "HVNET-GUEST-LISTEN-FAIL vm=$id"
        exit 1
    fi
    sleep 0.05
done
ip addr add "10.0.$subnet.2/24" dev eth0
if ip route show | grep -q '^default '; then exit 1; fi
if ping -c 2 -W 2 "10.0.$subnet.1"; then echo "HVNET-GUEST-PING-OK vm=$id"
else echo "HVNET-GUEST-PING-FAIL vm=$id"; fi
if ! wait "$peer"; then echo "HVNET-GUEST-TCP-FAIL vm=$id"; exit 1; fi

# Force an on-link probe rather than relying on the absent default route.
# In dual mode the host verified that both TCP connections were live first.
ip route add "10.0.$other.2/32" dev eth0
if ping -c 1 -W 2 "10.0.$other.2"; then
    echo "HVNET-GUEST-ISOLATION-FAIL vm=$id"
    exit 1
fi
ip route del "10.0.$other.2/32" dev eth0

# A guest may configure any address locally, but cannot transmit using the
# other guest's IPv4 identity on this port.
ip addr add "10.0.$other.2/32" dev eth0
if ping -c 1 -W 2 -I "10.0.$other.2" "10.0.$subnet.1"; then
    echo "HVNET-GUEST-SPOOF-FAIL vm=$id"
    exit 1
fi
ip addr del "10.0.$other.2/32" dev eth0
echo "HVNET-GUEST-ISOLATED vm=$id"

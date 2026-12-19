#!/bin/busybox sh
set -eu

if [ "$0" = /bin/hvegress-lease ]; then
    case "$1" in
        bound)
            # Assert the lease values before applying them; no static fallback.
            [ "$ip" = "$lease_ip" ] && [ "$subnet" = 255.255.255.0 ] &&
                [ "$router" = "$lease_router" ] && [ "$dns" = 10.0.201.53 ] || exit 1
            ip addr add "$ip/24" dev "$interface"
            ip route add default via "$router" dev "$interface"
            printf 'nameserver %s\n' "$dns" >/etc/resolv.conf
            touch /tmp/hvegress-bound
            ;;
    esac
    exit 0
fi

trap 'rc=$?; if [ "$rc" -ne 0 ]; then echo "HVEGRESS-FAIL stage=$stage rc=$rc"; fi' EXIT
stage=link
ip link set lo up
ip link set eth0 up
if grep -qw 'hvegress=peer' /proc/cmdline; then
    stage=peer
    ip addr add 10.0.200.1/24 dev eth0
    ip addr add 10.0.201.53/32 dev lo
    ip addr add 10.0.201.2/32 dev lo
    ip addr add 10.0.202.2/32 dev lo
    cat >/tmp/udhcpd.conf <<'CONF'
start 10.0.200.2
end 10.0.200.2
interface eth0
lease_file /tmp/udhcpd.leases
pidfile /tmp/udhcpd.pid
option subnet 255.255.255.0
option router 10.0.200.1
option dns 10.0.201.53
CONF
    udhcpd /tmp/udhcpd.conf
    /hv-egress-peer
    exit 0
fi

if grep -qw 'hvegress=oracle' /proc/cmdline; then
    lease_ip=10.0.200.2 lease_router=10.0.200.1
else
    lease_ip=10.0.100.2 lease_router=10.0.100.1
fi
export lease_ip lease_router
stage=dhcp
ln -s /hvtest.sh /bin/hvegress-lease
udhcpc -i eth0 -f -q -n -t 15 -T 1 -s /bin/hvegress-lease
[ -f /tmp/hvegress-bound ]
ip route get 10.0.201.53 | grep -F "via $lease_router "
echo "HVEGRESS-DHCP-OK ip=$lease_ip router=$lease_router dns=10.0.201.53"

stage=dns
response=$(timeout 12 nslookup -type=A egress.fsc.test)
resolved=$(printf '%s\n' "$response" | awk '/^Name:/ {answer=1} answer && /^Address:/ {print $2}')
[ "$resolved" = 10.0.201.2 ]
echo "HVEGRESS-DNS-OK $resolved"

if [ "$lease_router" = 10.0.100.1 ]; then
    stage=scope
    # An actual private listener lies beyond the forwarding allowlist. Keep
    # nc's stdin open so success requires a connection, not just local EOF.
    if { sleep 2; } | timeout 2 nc 10.0.202.2 1977; then exit 1; fi
    echo HVEGRESS-SCOPE-OK
fi

stage=tcp
bytes=65536
yes 0123456789abcde | head -c "$bytes" >/tmp/hvegress.out
yes fedcba987654321 | head -c "$bytes" >/tmp/hvegress.expected
# Keep stdin open until the peer closes its half; BusyBox nc is not required
# to preserve the socket after observing EOF on its input.
{ cat /tmp/hvegress.out; sleep 2; } | timeout 15 nc "$resolved" 1977 >/tmp/hvegress.in
cmp /tmp/hvegress.expected /tmp/hvegress.in
echo "HVEGRESS-TCP-OK bytes=$bytes/$bytes"

#!/bin/busybox sh
set -eu
export PATH=/bin

log() { printf '<6>%s\n' "$*" >/dev/kmsg; }
fail() { log "HVISO-FAIL $*"; exit 1; }

listener() {
    /probe listen "$1" "$2" >"/tmp/listen-$1-$2" 2>&1 &
    p=$!
    for delay in $(seq 1 50); do
        if grep -Fxq "HVISO-LISTEN $1:$2" "/tmp/listen-$1-$2"; then
            log "HVISO-LISTEN $1:$2"
            return
        fi
        kill -0 "$p" 2>/dev/null || break
        sleep .05
    done
    fail "listener $1:$2"
}

client() {
    id=$1
    my=10.0.$((100 + id))
    other=10.0.$((101 - id))
    ip link set lo up
    ip link set eth0 up
    ip addr add "$my.2/24" dev eth0
    listener "$my.2" 1977
    # Force each negative test onto the wire even on the guest without DHCP.
    ip route add default via "$my.1" dev eth0
    ping -q -c 1 -W 3 "$my.1" >/dev/null || fail "local gateway id=$id"
    if [ "$id" = 0 ]; then
        for attempt in 1 2 3; do
            if /probe echo 10.0.201.2 1977; then break; fi
            [ "$attempt" != 3 ] || fail 'granted TCP service unreachable'
        done
        log 'HVISO-GRANT id=0 bytes=4096/4096'
        /probe deny 10.0.201.2 1978 || fail 'different port reachable'
        /probe deny 10.0.201.3 1977 || fail 'different address reachable'
        log 'HVISO-TUPLE id=0'
    else
        /probe deny 10.0.201.2 1977 || fail 'ungranted guest reached service'
        log 'HVISO-NO-GRANT id=1'
    fi
    /probe deny "$other.2" 1977 || fail "routed peer reachable id=$id"
    /probe deny "$other.1" 1977 || fail "foreign gateway reachable id=$id"
    ip route add "$other.2/32" dev eth0
    /probe deny "$other.2" 1977 || fail "on-link peer reachable id=$id"
    ip route del "$other.2/32" dev eth0
    ip addr add "$other.2/32" dev eth0
    if ping -q -c 1 -W 1 -I "$other.2" "$my.1" >/dev/null; then
        fail "foreign IPv4 source answered id=$id"
    fi
    ip addr del "$other.2/32" dev eth0
    ping -q -c 1 -W 2 "$my.1" >/dev/null || fail "restored gateway id=$id"
    log "HVISO-PASS id=$id"
    [ "${2:-}" != once ] || return 0
    # The manager runs pause/reset/destroy while both endpoints remain live.
    while :; do
        log 'HV-HEARTBEAT 1'
        /probe deny "$other.2" 1977 || fail "routed peer reachable id=$id"
        log "HV-NET-ISOLATED id=$id"
    done
}

service() {
    ip link set lo up
    ip link set eth0 up
    ip addr add 10.0.200.1/24 dev eth0
    ip addr add 10.0.201.2/32 dev lo
    ip addr add 10.0.201.3/32 dev lo
    listener 10.0.201.2 1977
    listener 10.0.201.2 1978
    listener 10.0.201.3 1977
    if [ "${1:-}" = oracle ]; then return; fi
    cat >/tmp/udhcpd.conf <<'CONF'
start 10.0.200.2
end 10.0.200.2
interface eth0
lease_file /tmp/udhcpd.leases
pidfile /tmp/udhcpd.pid
option subnet 255.255.255.0
option router 10.0.200.1
CONF
    udhcpd /tmp/udhcpd.conf
    log HVISO-READY
    # Relay every accepted socket, not just the expected one.
    tail -n +2 -f /tmp/listen-10.0.201.2-1977 /tmp/listen-10.0.201.2-1978 /tmp/listen-10.0.201.3-1977
}

if [ "$#" -gt 0 ]; then
    case "$1" in
        client) client "$2" once ;;
        service) service oracle ;;
        *) exit 2 ;;
    esac
    exit
fi
trap 'rc=$?; if [ "$rc" -ne 0 ]; then log "HVISO-FAIL init rc=$rc"; halt -f; fi' EXIT
/bin/busybox --install -s /bin
mount -t proc proc /proc
mount -t sysfs sysfs /sys
mount -t devtmpfs devtmpfs /dev
dmesg -n 8
echo on >/proc/sys/kernel/printk_devkmsg
if grep -qw hviso=oracle /proc/cmdline; then
    /oracle/run
    halt -f
elif grep -qw hviso=service /proc/cmdline; then
    service
else
    case $(cat /sys/class/net/eth0/address) in
        52:54:00:12:34:56) client 0 ;;
        52:54:00:12:34:57) client 1 ;;
        *) fail 'unexpected VM MAC' ;;
    esac
fi

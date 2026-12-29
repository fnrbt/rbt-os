# shellcheck shell=bash
# vnet: QEMU virtio-net-pci (legacy/transitional 1af4:1000) at 00:06.0 on its
# own user-net 10.0.4.0/24 (nic is 10.0.2, nic2 10.0.3, VM links 10.0.100+).
# Linux: virtio_net (built in): link, DHCP, ping, content-checked TCP bulk
# both ways against the fakenic bulk peer.
# OS: the fsc OS virtio-net netdev driver (drivers/network/vnet.fs) + netdev test client
# print "[ND<n>:virtio] ..." lines; SKIP until they exist.
DEV_SLOT=06.0
DEV_KSITE='virtio_net|virtio[0-9]|eth[0-9]|enp0s6'
VNET_TREE="$ROOT/fakenic"
VNET_MAC=52:54:00:10:00:06
VNET_NET=10.0.4

dev_check_available() { return 0; }
dev_prepare() {
    local port
    port=$(python3 -I -c 'import socket;s=socket.socket();s.bind(("127.0.0.1",0));print(s.getsockname()[1])') || return 1
    echo "$port" >"$DEV_DIR/port"
    setsid nohup python3 -I "$VNET_TREE/harness/bulk_peer.py" "$port" "$DEV_DIR/bulk_peer.log" \
        >/dev/null 2>&1 </dev/null &
    echo $! >"$DEV_DIR/peer.pid"
    echo "bulk peer pid $(cat "$DEV_DIR/peer.pid") port $port"
}
dev_qemu_args() {
    printf '%s\n' -netdev "user,id=mvnet,net=$VNET_NET.0/24" \
        -device "virtio-net-pci,netdev=mvnet,mac=$VNET_MAC,addr=$DEV_ADDR,romfile="
}
dev_os_qemu_args() {
    dev_qemu_args
    # ND_SMP=N: boot the OS on N CPUs (multi.sh pins -smp 1; the later -smp wins).
    # ND_KVM=1: KVM instead of TCG (run under B_KVM=1 so b vm takes a KVM slot).
    [[ -n "${ND_SMP:-}" ]] && printf '%s\n' -smp "$ND_SMP"
    [[ "${ND_KVM:-0}" = 1 ]] && printf '%s\n' -accel kvm -cpu host
    printf '%s\n' -fw_cfg "name=opt/fsc/nd_port_virtio,string=$(cat "$DEV_DIR/port")"
    # netdev UNREGISTER self-test (dummy vmnet driver: register, unregister, again)
    printf '%s\n' -fw_cfg "name=opt/fsc/nd_unreg_test,string=1"
}
dev_os_done() { echo '\[ND\] (ALL PASS|FAIL)'; }
dev_os_env() { printf '%s\n' ICOUNT=off POST_READY_MAX=90; }
dev_kmods() { :; }
dev_files() {
    echo "$VNET_TREE/rtl8125/harness/udhcpc.script /bin/udhcpc.script"
    [[ -r "$DEV_DIR/port" ]] && echo "$DEV_DIR/port /etc/vnet_port"
}
_vnet_stop_peer() {
    [[ -r "$DEV_DIR/peer.pid" ]] && kill "$(cat "$DEV_DIR/peer.pid")" 2>/dev/null
    rm -f "$DEV_DIR/peer.pid"
}
# bulk lines "[vnet] bulk out_sha A in_sha B bytes N got N" against the peer's
# "recv_sha A sent_sha B"
_vnet_bulk_ok() {  # $1 = log with the guest's bulk lines
    local out in n got ok=0
    while read -r out in n got; do
        [[ "$n" = "$got" ]] || return 1
        grep -q "recv_sha $out sent_sha $in" "$DEV_DIR/bulk_peer.log" || return 1
        ok=1
    done < <(grep -oP 'bulk out_sha \K\w+ in_sha \w+ bytes \d+ got \d+' "$1" | sed 's/ in_sha / /; s/ bytes / /; s/ got / /')
    (( ok == 1 ))
}
dev_linux_check() {
    _vnet_stop_peer
    local G="$DEV_GUEST_LOG" fail=0
    grep -q '\[vnet\] iface' "$G" || { echo "no vnet guest output"; return 1; }
    grep -qE '\[vnet\] iface \S+ driver=virtio_net' "$G" || { echo "FAIL: not bound to virtio_net"; fail=1; }
    grep -qE '\[vnet\] carrier up' "$G" || { echo "FAIL: no carrier"; fail=1; }
    grep -qE "\[dhcp\] lease ip=$VNET_NET\." "$G" || { echo "FAIL: no DHCP lease on $VNET_NET"; fail=1; }
    grep -qE '\[vnet\] ping 5/5' "$G" || { echo "FAIL: ping"; fail=1; }
    _vnet_bulk_ok "$G" || { echo "FAIL: TCP bulk mismatch or missing"; fail=1; }
    grep -E 'virtio_net|virtio[0-9]' "$DMESG" 2>/dev/null | grep -iE 'error|fail|timeout|BUG|WARNING' && { echo "FAIL: virtio_net dmesg errors"; fail=1; }
    (( fail == 0 )) || { echo "Linux virtio-net: FAIL"; return 1; }
    echo "Linux virtio-net: DHCP $(grep -oP "lease ip=\K$VNET_NET\.\d+" "$G" | head -1), ping 5/5, TCP bulk verified"
}
dev_os_check() {
    _vnet_stop_peer
    grep -a '\[ND[0-9]*:virtio\]\|\[VNET\]\|\[ND\] ' "$SERIAL_LOG" | tr -d '\r' >"$DEV_DIR/os-vnet.log"
    grep -q 'virtio\]' "$DEV_DIR/os-vnet.log" || { echo "no fsc OS virtio netdev output"; return 77; }
    cat "$DEV_DIR/os-vnet.log"
    local L="$DEV_DIR/os-vnet.log" fail=0
    grep -qE '\[ND[0-9]+:virtio\] link up' "$L" || { echo "FAIL: no link"; fail=1; }
    grep -qE "\[ND[0-9]+:virtio\] dhcp lease $VNET_NET\." "$L" || { echo "FAIL: no DHCP lease on $VNET_NET"; fail=1; }
    grep -qE '\[ND[0-9]+:virtio\] ping summary [34]/4' "$L" || { echo "FAIL: ping"; fail=1; }
    grep -qE '\[ND[0-9]+:virtio\] (FAIL|warn)|\[VNET\] warn' "$L" && { echo "FAIL: driver/test reported FAIL/warn"; fail=1; }
    grep -qE '\[ND[0-9]+:virtio\] TEST PASS' "$L" || { echo "FAIL: no TEST PASS"; fail=1; }
    grep -qE '\[ND\] unregister test .* ok$' "$L" || { echo "FAIL: netdev unregister/slot reuse"; fail=1; }
    local n want got
    n=$(grep -oP '\[ND\d+:virtio\] tcp bulk sent=\K\d+' "$L" | tail -1)
    if [[ -n "$n" ]]; then
        want=$(python3 -I -c 'import hashlib,sys; n=int(sys.argv[1]); print(hashlib.sha256(bytes((((i*0x7E3779B1)>>16)^(i>>8))&0xFF for i in range(n))).hexdigest())' "$n")
        got=$(grep -oP 'recv_sha \K\w+' "$DEV_DIR/bulk_peer.log" 2>/dev/null | tail -1)
        [[ "$want" = "$got" ]] || { echo "FAIL: peer received sha $got, expected $want"; fail=1; }
    else
        echo "FAIL: no tcp bulk result"; fail=1
    fi
    (( fail == 0 )) || { echo "OS virtio-net: FAIL"; return 1; }
    echo "OS virtio-net: $(grep -oh 'link up.*' "$L" | head -1), lease, ping, tcp ${n}B each way verified, unregister+reuse ok"
}

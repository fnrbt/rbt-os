# shellcheck shell=bash
# nic: emulated Intel I226-V (fakenic model on fsc-pci-model) at 00:05.0 with
# its own QEMU user-net backend.  Linux: igc probes, link 2500/Full, ethtool
# (info, offline self-test, statistics), ping and a content-checked TCP bulk
# transfer in both directions against a host peer; judged by
# models/nic/harness/igc_verdict.py (strict dmesg).  OS: the fsc OS igc driver
# (drivers/network/igc.fs, "[I226] ..." lines) registers with netdev and the generic
# netdev client (harness/probes/ndtest.fs, "[ND<n>:igc] ..." lines) tests it.
DEV_SLOT=05.0
DEV_KSITE='igc|enp0s5|eth[0-9]'
# b run pins the model (native:models/nic/Native) into $ROOT/models/nic/Native/out.
NIC_TREE="$ROOT/fakenic"
NIC_SO="${FAKENIC_SO:-$NIC_TREE/Native/out/libfakenic_igc.so}"
NIC_TESTS="${NIC_TESTS:-link ethtool net bulk selftest stats}"
NIC_MAC=52:54:00:12:34:05

dev_check_available() {
    [[ -r "$NIC_SO" ]] || { echo "model not built: $NIC_SO (dotnet publish models/nic/Native)"; return 1; }
    [[ "$MODE" = os ]] || [[ -r $MOD_DIR/kernel/drivers/net/ethernet/intel/igc/igc.ko.zst || -r $MOD_DIR/kernel/drivers/net/ethernet/intel/igc/igc.ko ]] ||
        { echo "no igc module for $KVER"; return 1; }
}
dev_prepare() {
    cp "$NIC_SO" "$DEV_DIR/model.so" || return 1      # immutable private copy
    cp "$NIC_TREE/harness/igc_verdict.py" "$DEV_DIR/" || return 1
    local port
    port=$(python3 -I -c 'import socket;s=socket.socket();s.bind(("127.0.0.1",0));print(s.getsockname()[1])') || return 1
    echo "$port" >"$DEV_DIR/port"
    setsid nohup python3 -I "$NIC_TREE/harness/bulk_peer.py" "$port" "$DEV_DIR/bulk_peer.log" \
        >/dev/null 2>&1 </dev/null &
    echo $! >"$DEV_DIR/peer.pid"
    echo "bulk peer pid $(cat "$DEV_DIR/peer.pid") port $port"
}
dev_qemu_args() {
    printf '%s\n' -netdev user,id=mnic0 -device
    python3 -I -c 'import json,sys; print(json.dumps({"driver":"fsc-pci-model","model":sys.argv[1],
        "netdev":"mnic0","mac":sys.argv[4],"log":sys.argv[3],"romfile":"","addr":sys.argv[2],"args":"--hw-lint"}))' \
        "$DEV_DIR/model.so" "$DEV_ADDR" "$DEV_DIR/model.log" "$NIC_MAC"
}
# OS boot: same device, plus the bulk peer's port for the netdev test client
dev_os_qemu_args() {
    dev_qemu_args
    printf '%s\n' -fw_cfg "name=opt/fsc/nd_port_igc,string=$(cat "$DEV_DIR/port")"
    # driver self-test before interrupts: one 40000-byte TSO super-frame
    # through MAC loopback, every segment checked (csum, seq, payload, PSH,
    # RSS queue = RETA[hash])
    printf '%s\n' -fw_cfg "name=opt/fsc/igc_selftest,string=1"
    if [[ -n ${NIC_IRQMAX:-} ]]; then
        printf '%s\n' -fw_cfg "name=opt/fsc/igc_irq,string=$NIC_IRQMAX"
    fi
    # 1: lost interrupt, 2: TX timeout, 3: hardware reset interrupt.
    case ${NIC_FAULT:-0} in
        0) ;;
        1|2|3) printf '%s\n' -fw_cfg "name=opt/fsc/igc_fault,string=$NIC_FAULT" ;;
        *) echo "invalid NIC_FAULT" >&2; return 1 ;;
    esac
}
# The netdev test client finishes asynchronously, after "[fsc] Ready."
dev_os_done() { echo '\[ND\] (ALL PASS|FAIL)'; }
# Workaround until the OS halts when idle (L): under icount the OS's PAUSE
# spins crawl virtual time and the native procs starve.
dev_os_env() { printf '%s\n' ICOUNT=off POST_READY_MAX=90; }
dev_kmods() { echo igc; }
dev_files() {
    echo "$NIC_TREE/harness/igc_guest.sh /bin/igc_guest.sh"
    [[ -r "$DEV_DIR/port" ]] && echo "$DEV_DIR/port /etc/igc_port"
    echo "/usr/sbin/ethtool /bin/ethtool"
    local lib
    for lib in $(ldd /usr/sbin/ethtool | awk '/=>/ {print $3} /ld-linux/ {print $1}'); do
        echo "$lib ${lib#/}"
    done
}
_nic_stop_peer() {
    [[ -r "$DEV_DIR/peer.pid" ]] && kill "$(cat "$DEV_DIR/peer.pid")" 2>/dev/null
    rm -f "$DEV_DIR/peer.pid"
}
dev_linux_check() {
    _nic_stop_peer
    rm -f "$DEV_DIR/model.so"
    grep -a "\[fsc-pci-model\|fakenic\|libfakenic" "$QEMU_STDERR" >"$DEV_DIR/qemu-model.log" 2>/dev/null
    python3 -I "$DEV_DIR/igc_verdict.py" --guest-log "$DEV_GUEST_LOG" --dmesg "$DMESG" \
        --peer-log "$DEV_DIR/bulk_peer.log" --model-log "$DEV_DIR/model.log" --bdf "$DEV_PCI" \
        --tests "$NIC_TESTS" --json "$DEV_DIR/verdict.json"
}
# OS boot: the fsc OS igc driver (drivers/network/igc.fs: probe, MAC, irq, link) and the
# netdev test client (harness/probes/ndtest.fs: DHCP lease, ARP, ping, TCP bulk, stats).
dev_os_check() {
    _nic_stop_peer
    rm -f "$DEV_DIR/model.so"
    grep -a '\[I226\|\[ND[0-9]*:igc\]\|\[ND\] ' "$SERIAL_LOG" | tr -d '\r' >"$DEV_DIR/os-i226.log"
    grep -q '\[I226\]' "$DEV_DIR/os-i226.log" || { echo "no fsc OS I226 driver output"; return 77; }
    cat "$DEV_DIR/os-i226.log"
    local L="$DEV_DIR/os-i226.log" fail=0
    grep -qE '\[ND[0-9]+:igc\]' "$L" || { echo "FAIL: the igc device never reached the netdev client"; fail=1; }
    local irq queues=1
    case ${NIC_IRQMAX:-2} in
        0) irq='intx pin=' ;;
        1) irq='msi rx/tx ring' ;;
        2) irq='msix vectors=5 rxq=4'; queues=4 ;;
        *) echo "FAIL: invalid NIC_IRQMAX"; return 1 ;;
    esac
    grep -Fq "[I226] irq $irq" "$L" || { echo "FAIL: missing interrupt mode $irq"; fail=1; }
    grep -Fq "[I226] selftest tso ok segs=28 bytes=40000 rxq=$queues" "$L" || { echo "FAIL: TSO loopback on $queues queues"; fail=1; }
    # Both modes must complete and validate the same deterministic transfer.
    local bulk_bytes=262144 bulk want got
    bulk=$(grep -E '\[ND[0-9]+:igc\] tcp bulk sent=' "$L" | tail -1)
    [[ "$bulk " == *" tcp bulk sent=$bulk_bytes recv=$bulk_bytes errors=0 "* ]] ||
        { echo "FAIL: expected tcp bulk sent=$bulk_bytes recv=$bulk_bytes errors=0; got ${bulk:-no result}"; fail=1; }
    want=$(python3 -I -c 'import hashlib,sys; n=int(sys.argv[1]); print(hashlib.sha256(bytes((((i*0x7E3779B1)>>16)^(i>>8))&0xFF for i in range(n))).hexdigest())' "$bulk_bytes")
    got=$(grep -oP 'recv_sha \K\w+' "$DEV_DIR/bulk_peer.log" 2>/dev/null | tail -1)
    [[ -n "$want" && "$want" = "$got" ]] || { echo "FAIL: peer received sha ${got:-missing}, expected $want"; fail=1; }
    if grep -a 'HWLINT' "$DEV_DIR/model.log"; then
        echo "FAIL: model HWLINT under the OS driver"; fail=1
    elif [[ $? != 1 ]]; then
        echo "FAIL: could not check model log for HWLINT"; fail=1
    fi
    local lost=0
    if [[ ${NIC_FAULT:-0} = 2 || ${NIC_FAULT:-0} = 3 ]]; then
        local cause='withholding TX tail'
        [[ $NIC_FAULT = 3 ]] && cause='asserting DRSTA'
        grep -Fxq "[I226] fault: $cause" "$L" || { echo "FAIL: no $cause"; fail=1; }
        [[ $(grep -Fxc '[I226] MAC recovered' "$L") = 1 ]] || { echo "FAIL: expected one MAC recovery"; fail=1; }
        grep -Fxq '[ND] buffer ownership PASS' "$L" || { echo "FAIL: ownership audit"; fail=1; }
    fi
    if [[ "${NIC_FAULT:-0}" = 1 ]]; then
        lost=1
        grep -q '\[I226\] fault: dropping one unmask' "$L" || { echo "FAIL: fault not injected"; fail=1; }
        grep -q '\[I226\] warn: lost interrupt .* lost=1$' "$L" || { echo "FAIL: watchdog did not report the lost interrupt"; fail=1; }
        if [[ "${NIC2_FAULT:-0}" != 1 ]]; then
            grep -qE '\[ND[0-9]+:igc\] driver rx=.* lost=1$' "$L" || { echo "FAIL: stats do not show lost=1"; fail=1; }
            grep -qE '\[ND[0-9]+:igc\] TEST FAIL' "$L" || { echo "FAIL: test did not fail on the lost interrupt"; fail=1; }
            grep -qE '\[ND[0-9]+:igc\] ping summary [34]/4' "$L" || { echo "FAIL: ping did not recover"; fail=1; }
            (( fail == 0 )) || { echo "OS igc fault self-test: FAIL"; return 1; }
            echo "OS igc fault self-test: dropped unmask caught (lost=1, TEST FAIL), tcp ${bulk_bytes}B each way verified"
            return 0
        fi
        grep -Fxq '[ND] ALL PASS' "$L" || { echo "FAIL: concurrent recovery did not pass"; fail=1; }
    fi
    grep -q '\[I226\] link up 2500 Mbps full' "$L" || { echo "FAIL: no 2500/full link"; fail=1; }
    grep -qE '\[ND[0-9]+:igc\] dhcp lease 10\.0\.2\.' "$L" || { echo "FAIL: no DHCP lease"; fail=1; }
    grep -qE '\[ND[0-9]+:igc\] ping summary [34]/4' "$L" || { echo "FAIL: ping"; fail=1; }
    local warnings
    warnings=$(grep -E '\[I226\] (FAIL|warn)|\[ND[0-9]+:igc\] (FAIL|warn)' "$L")
    if (( lost == 1 )); then warnings=$(grep -vE '\[I226\] warn: lost interrupt .* lost=1$' <<<"$warnings"); fi
    [[ -z "$warnings" ]] || { echo "FAIL: driver/test reported FAIL/warn"; fail=1; }
    grep -qE '\[ND[0-9]+:igc\] TEST PASS' "$L" || { echo "FAIL: no TEST PASS"; fail=1; }
    grep -qE "\[ND[0-9]+:igc\] driver rx=.* irqs=[1-9][0-9]* lost=$lost$" "$L" || { echo "FAIL: unexpected interrupt stats"; fail=1; }
    (( fail == 0 )) || { echo "OS igc: FAIL"; return 1; }
    echo "OS igc: $(grep -oh 'link up.*' "$L" | head -1), lease, ping, tcp ${bulk_bytes}B each way verified"
}

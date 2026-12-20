# shellcheck shell=bash
# nic2: Realtek RTL_CHIP=8125b (default) or 8168h (fakenic rtl8125 model on
# fsc-pci-model) at 00:07.0 with its own QEMU user-net (10.0.3.0/24, so it
# can sit next to nic's I226 on 10.0.2.0/24).  Linux: r8169 + the realtek
# PHY driver probe, the corresponding real firmware, full duplex link,
# ethtool, DHCP, ping and a content-checked TCP bulk both ways;
# judged by fakenic/rtl8125/harness/r8169_verdict.py (strict dmesg).
# OS: the fsc OS rtl8125 driver + netdev test client (os/ndtest.fs) print
# "[ND<n>:rtl8125] ..." lines for either generation.
DEV_SLOT=07.0
DEV_KSITE='r8169|realtek|NBASE-T|enp0s7|eth[0-9]'
# b run pins the model (native:fakenic/NativeRtl8125) into $ROOT/fakenic/NativeRtl8125/out.
NIC2_TREE="$ROOT/fakenic"
NIC2_SO="${FAKENIC_RTL_SO:-$NIC2_TREE/NativeRtl8125/out/libfakenic_rtl8125.so}"
NIC2_TESTS="${NIC2_TESTS:-probe link ethtool net dhcp bulk offload stats}"
NIC2_MAC=52:54:00:81:25:07
NIC2_NET=10.0.3
NIC2_KO="$MOD_DIR/kernel/drivers/net"      # multi.sh sourced scripts/hostfiles.sh
RTL_CHIP=${RTL_CHIP:-8125b}
NIC2_FW="$FW_DIR/rtl_nic/rtl$RTL_CHIP-2.fw.zst"

dev_check_available() {
    [[ $RTL_CHIP = 8168h || $RTL_CHIP = 8125b ]] || { echo "unsupported RTL_CHIP=$RTL_CHIP"; return 1; }
    [[ -r "$NIC2_SO" ]] || { echo "model not built: $NIC2_SO (native:fakenic/NativeRtl8125)"; return 1; }
    [[ "$MODE" = os ]] && return 0
    [[ -r "$NIC2_KO/ethernet/realtek/r8169.ko.zst" || -r "$NIC2_KO/ethernet/realtek/r8169.ko" ]] ||
        { echo "no r8169 module for $KVER"; return 1; }
    [[ -r "$NIC2_FW" ]] || { echo "no $NIC2_FW"; return 1; }
}
dev_prepare() {
    cp "$NIC2_SO" "$DEV_DIR/model.so" || return 1      # immutable private copy
    cp "$NIC2_TREE/rtl8125/harness/r8169_verdict.py" "$DEV_DIR/" || return 1
    local port
    port=$(python3 -I -c 'import socket;s=socket.socket();s.bind(("127.0.0.1",0));print(s.getsockname()[1])') || return 1
    echo "$port" >"$DEV_DIR/port"
    setsid nohup python3 -I "$NIC2_TREE/harness/bulk_peer.py" "$port" "$DEV_DIR/bulk_peer.log" \
        >/dev/null 2>&1 </dev/null &
    echo $! >"$DEV_DIR/peer.pid"
    echo "bulk peer pid $(cat "$DEV_DIR/peer.pid") port $port"
}
dev_qemu_args() {
    printf '%s\n' -netdev "user,id=mnic2,net=$NIC2_NET.0/24" -device
    python3 -I -c 'import json,sys; print(json.dumps({"driver":"fsc-pci-model","model":sys.argv[1],
        "netdev":"mnic2","mac":sys.argv[4],"log":sys.argv[3],"romfile":"","addr":sys.argv[2],
        "args":"--hw-lint --device-id 0x"+sys.argv[5][:4]}))' \
        "$DEV_DIR/model.so" "$DEV_ADDR" "$DEV_DIR/model.log" "$NIC2_MAC" "$RTL_CHIP"
}
# OS boot: same device, plus the bulk peer's port for the netdev test client
dev_os_qemu_args() {
    dev_qemu_args
    # ND_SMP=N: boot the OS on N CPUs (multi.sh pins -smp 1; the later -smp wins).
    # ND_KVM=1: KVM instead of TCG (run under B_KVM=1 so b vm takes a KVM slot).
    [[ -n "${ND_SMP:-}" ]] && printf '%s\n' -smp "$ND_SMP"
    [[ "${ND_KVM:-0}" = 1 ]] && printf '%s\n' -accel kvm -cpu host
    printf '%s\n' -fw_cfg "name=opt/fsc/nd_port_rtl8125,string=$(cat "$DEV_DIR/port")"
    # Offload comparison in KiB each way, including after interrupt recovery.
    printf '%s\n' -fw_cfg "name=opt/fsc/nd_perf_kb,string=${NIC2_PERF_KB:-1024}"
    # NIC2_IRQMAX=0|1|2: select INTx, MSI or MSI-X and require that mode.
    if [[ -n "${NIC2_IRQMAX:-}" ]]; then
        printf '%s\n' -fw_cfg "name=opt/fsc/rtl_irq,string=$NIC2_IRQMAX"
    fi
    # NIC2_FAULT=1: drop one IMR re-enable. The dual-fault test requires
    # positive recovery; standalone injection remains a negative self-test.
    # NIC2_FAULT=2: stall the first TX poll until the MAC watchdog fires.
    case ${NIC2_FAULT:-0} in
        0) ;;
        1|2) printf '%s\n' -fw_cfg "name=opt/fsc/rtl_fault,string=$NIC2_FAULT" ;;
        *) echo "invalid NIC2_FAULT" >&2; return 1 ;;
    esac
}
dev_os_done() { echo '\[ND\] (ALL PASS|FAIL)'; }
dev_os_env() { printf '%s\n' ICOUNT=off POST_READY_MAX=90; }
# order matters: r8169 needs phylink; the PHY driver must be there before r8169 probes
dev_kmods() { printf '%s\n' phylink realtek r8169 8021q; }
dev_files() {
    echo "$NIC2_TREE/rtl8125/harness/r8125_guest.sh /bin/r8125_guest.sh"
    echo "$NIC2_TREE/rtl8125/harness/udhcpc.script /bin/udhcpc.script"
    echo "$NIC2_FW lib/firmware/rtl_nic/${NIC2_FW##*/}"
    [[ -r "$DEV_DIR/port" ]] && echo "$DEV_DIR/port /etc/r8125_port"
    echo "/usr/sbin/ethtool /bin/ethtool"
    local lib
    for lib in $(ldd /usr/sbin/ethtool | awk '/=>/ {print $3} /ld-linux/ {print $1}'); do
        echo "$lib ${lib#/}"
    done
}
_nic2_stop_peer() {
    [[ -r "$DEV_DIR/peer.pid" ]] && kill "$(cat "$DEV_DIR/peer.pid")" 2>/dev/null
    rm -f "$DEV_DIR/peer.pid"
}
dev_linux_check() {
    _nic2_stop_peer
    rm -f "$DEV_DIR/model.so"
    python3 -I "$DEV_DIR/r8169_verdict.py" --guest-log "$DEV_GUEST_LOG" --dmesg "$DMESG" \
        --peer-log "$DEV_DIR/bulk_peer.log" --model-log "$DEV_DIR/model.log" --bdf "$DEV_PCI" \
        --chip "$RTL_CHIP" --irq msix --machine "${MACHINE:-q35}" --tests "$NIC2_TESTS" --json "$DEV_DIR/verdict.json"
}
_nic2_bulk_sha() {
    python3 -I -c 'import hashlib,sys; n=int(sys.argv[1]); print(hashlib.sha256(bytes((((i*0x7E3779B1)>>16)^(i>>8))&0xFF for i in range(n))).hexdigest())' "$1"
}

dev_os_check() {
    _nic2_stop_peer
    rm -f "$DEV_DIR/model.so"
    grep -a '\[ND[0-9]*:rtl8125\]\|\[RTL8125\|\[ND\] ' "$SERIAL_LOG" | tr -d '\r' >"$DEV_DIR/os-rtl8125.log"
    grep -q 'rtl8125\]' "$DEV_DIR/os-rtl8125.log" || { echo "no fsc OS rtl8125 netdev output"; return 77; }
    cat "$DEV_DIR/os-rtl8125.log"
    local L="$DEV_DIR/os-rtl8125.log" fail=0 irq=
    # The standalone fault intentionally fails the NIC test, not ownership.
    grep -Fxq '[ND] buffer ownership PASS' "$L" || { echo "FAIL: strict buffer ownership audit did not pass"; fail=1; }
    case "${NIC2_IRQMAX:-}" in
        '') ;;
        0) irq='intx gsi=' ;;
        1) irq='msi rings ' ;;
        2) irq='msix rings ' ;;
        *) echo "FAIL: NIC2_IRQMAX must be 0, 1 or 2"; fail=1 ;;
    esac
    if [[ -n "$irq" ]] && ! grep -qE "\[RTL8125\.[0-9]+\] irq $irq" "$L"; then
        echo "FAIL: requested IRQ mode not active ($irq)"; fail=1
    fi
    # Both verdicts require the full deterministic transfer: the guest
    # checks the echo, and the peer log supplies the upload digest.
    local bulk_bytes=262144 bulk want perf= kb="${NIC2_PERF_KB:-1024}"
    bulk=$(grep -m1 -E '\[ND[0-9]+:rtl8125\] tcp bulk sent=' "$L")
    [[ "$bulk " == *" tcp bulk sent=$bulk_bytes recv=$bulk_bytes errors=0 "* ]] ||
        { echo "FAIL: expected tcp bulk sent=$bulk_bytes recv=$bulk_bytes errors=0; got ${bulk:-no result}"; fail=1; }
    want=$(_nic2_bulk_sha "$bulk_bytes")
    [[ -n "$want" ]] && grep -q "^conn 1 len $bulk_bytes recv_sha $want " "$DEV_DIR/bulk_peer.log" ||
        { echo "FAIL: peer upload mismatch for baseline transfer"; fail=1; }
    if [[ ! "$kb" =~ ^(0|[1-9][0-9]{0,5})$ ]]; then
        echo "FAIL: NIC2_PERF_KB must be a nonnegative KiB count"; fail=1
    elif (( kb > 0 )); then
        local bytes=$((kb * 1024)) mode conn=2
        want=$(_nic2_bulk_sha "$bytes")
        for mode in off on; do
            grep -qE "\[ND[0-9]+:rtl8125\] perf offload=$mode .* bytes=$bytes .* ok=1$" "$L" ||
                { echo "FAIL: offload=$mode transfer or counters did not pass"; fail=1; }
            [[ -n "$want" ]] && grep -q "^conn $conn len $bytes recv_sha $want " "$DEV_DIR/bulk_peer.log" ||
                { echo "FAIL: peer upload mismatch for offload=$mode"; fail=1; }
            (( conn += 1 ))
        done
        perf=", offloads off/on (${bytes}B each way) verified"
    fi
    if grep -a 'HWLINT' "$DEV_DIR/model.log"; then
        echo "FAIL: model HWLINT under the OS driver"; fail=1
    elif [[ $? != 1 ]]; then
        echo "FAIL: could not check model log for HWLINT"; fail=1
    fi
    local lost=0
    if [[ ${NIC2_FAULT:-0} = 2 ]]; then
        grep -qE '\[RTL8125\.[0-9]+\] fault: withholding TX poll$' "$L" || { echo "FAIL: TX did not stall"; fail=1; }
        [[ $(grep -cE '\[RTL8125\.[0-9]+\] MAC recovered$' "$L") = 1 ]] || { echo "FAIL: expected one MAC recovery"; fail=1; }
    fi
    if [[ "${NIC2_FAULT:-0}" = 1 ]]; then
        lost=1
        grep -q 'fault: IMR re-enable dropped' "$L" || { echo "FAIL: fault not injected"; fail=1; }
        grep -qE '\[RTL8125\.[0-9]+\] warn: lost interrupt .* lost=1$' "$L" || { echo "FAIL: watchdog did not report the lost interrupt"; fail=1; }
        if [[ "${NIC_FAULT:-0}" != 1 ]]; then
            grep -qE '\[ND[0-9]+:rtl8125\] driver rx=.* lost=1$' "$L" || { echo "FAIL: stats do not show lost=1"; fail=1; }
            grep -qE '\[ND[0-9]+:rtl8125\] TEST FAIL' "$L" || { echo "FAIL: test did not fail on the lost interrupt"; fail=1; }
            grep -qE '\[ND[0-9]+:rtl8125\] ping summary [34]/4' "$L" || { echo "FAIL: ping did not recover"; fail=1; }
            (( fail == 0 )) || { echo "OS rtl8125 fault self-test: FAIL"; return 1; }
            echo "OS rtl8125 fault self-test: dropped unmask caught (lost=1, TEST FAIL), tcp ${bulk_bytes}B each way verified${perf}"
            return 0
        fi
        grep -Fxq '[ND] ALL PASS' "$L" || { echo "FAIL: concurrent recovery did not pass"; fail=1; }
    fi
    local speed=2500 xid=0641
    if [[ $RTL_CHIP = 8168h ]]; then speed=1000; xid=0541; fi
    grep -qiE "\[RTL8125\.[0-9]+\] probe .* XID $xid " "$L" || { echo "FAIL: no XID $xid"; fail=1; }
    grep -qE "\[ND[0-9]+:rtl8125\] link up mbps=$speed$" "$L" || { echo "FAIL: no $speed link"; fail=1; }
    grep -qE "\[ND[0-9]+:rtl8125\] dhcp lease $NIC2_NET\." "$L" || { echo "FAIL: no DHCP lease on $NIC2_NET"; fail=1; }
    grep -qE '\[ND[0-9]+:rtl8125\] ping summary [34]/4' "$L" || { echo "FAIL: ping"; fail=1; }
    local warnings
    warnings=$(grep -E '\[ND[0-9]+:rtl8125\] (FAIL|warn)|\[RTL8125\.[0-9]+\] warn' "$L")
    if (( lost == 1 )); then warnings=$(grep -vE '\[RTL8125\.[0-9]+\] warn: lost interrupt .* lost=1$' <<<"$warnings"); fi
    [[ -z "$warnings" ]] || { echo "FAIL: driver/test reported FAIL/warn"; fail=1; }
    grep -qE '\[ND[0-9]+:rtl8125\] TEST PASS' "$L" || { echo "FAIL: no TEST PASS"; fail=1; }
    grep -qE "\[ND[0-9]+:rtl8125\] driver rx=.* irqs=[1-9][0-9]* lost=$lost$" "$L" || { echo "FAIL: unexpected interrupt stats"; fail=1; }
    (( fail == 0 )) || { echo "OS rtl8125: FAIL"; return 1; }
    echo "OS rtl8125: $(grep -oh 'link up.*' "$L" | head -1), lease, ping, tcp ${bulk_bytes}B each way verified${perf}"
}

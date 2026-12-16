# shellcheck shell=bash
# nic2: emulated Realtek RTL8125B 2.5GbE (fakenic rtl8125 model on
# fsc-pci-model) at 00:07.0 with its own QEMU user-net (10.0.3.0/24, so it
# can sit next to nic's I226 on 10.0.2.0/24).  Linux: r8169 + the realtek
# PHY driver probe, the real rtl8125b-2.fw is loaded into the chip, link
# 2500/Full, ethtool, DHCP, ping and a content-checked TCP bulk both ways;
# judged by fakenic/rtl8125/harness/r8169_verdict.py (strict dmesg).
# OS: the fsc OS rtl8125 driver + netdev test client (os/ndtest.fs) print
# "[ND<n>:rtl8125] ..." lines; SKIP until they exist.
DEV_SLOT=07.0
DEV_KSITE='r8169|realtek|NBASE-T|enp0s7|eth[0-9]'
# b run pins the model (native:fakenic/NativeRtl8125) into $ROOT/fakenic/NativeRtl8125/out.
NIC2_TREE="$ROOT/fakenic"
NIC2_SO="${FAKENIC_RTL_SO:-$NIC2_TREE/NativeRtl8125/out/libfakenic_rtl8125.so}"
NIC2_TESTS="${NIC2_TESTS:-probe link ethtool net dhcp bulk offload stats}"
NIC2_MAC=52:54:00:81:25:07
NIC2_NET=10.0.3
NIC2_KO="$MOD_DIR/kernel/drivers/net"      # multi.sh sourced scripts/hostfiles.sh
NIC2_FW="$FW_DIR/rtl_nic/rtl8125b-2.fw.zst"

dev_check_available() {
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
        "netdev":"mnic2","mac":sys.argv[4],"log":sys.argv[3],"romfile":"","addr":sys.argv[2],"args":"--hw-lint"}))' \
        "$DEV_DIR/model.so" "$DEV_ADDR" "$DEV_DIR/model.log" "$NIC2_MAC"
}
# OS boot: same device, plus the bulk peer's port for the netdev test client
dev_os_qemu_args() {
    dev_qemu_args
    # ND_SMP=N: boot the OS on N CPUs (multi.sh pins -smp 1; the later -smp wins).
    # ND_KVM=1: KVM instead of TCG (run under B_KVM=1 so b vm takes a KVM slot).
    [[ -n "${ND_SMP:-}" ]] && printf '%s\n' -smp "$ND_SMP"
    [[ "${ND_KVM:-0}" = 1 ]] && printf '%s\n' -accel kvm -cpu host
    printf '%s\n' -fw_cfg "name=opt/fsc/nd_port_rtl8125,string=$(cat "$DEV_DIR/port")"
    # offload perf pass (KiB each way, offloads off then on); NIC2_PERF_KB=0 skips
    [[ "${NIC2_FAULT:-0}" = 1 ]] || printf '%s\n' -fw_cfg "name=opt/fsc/nd_perf_kb,string=${NIC2_PERF_KB:-1024}"
    # NIC2_FAULT=1: the driver drops one IMR re-enable; its lost-interrupt
    # watchdog must catch it (the OS check then expects lost>=1 + TEST FAIL)
    [[ "${NIC2_FAULT:-0}" = 1 ]] && printf '%s\n' -fw_cfg "name=opt/fsc/rtl_fault,string=1"
}
dev_os_done() { echo '\[ND\] (ALL PASS|FAIL)'; }
dev_os_env() { printf '%s\n' ICOUNT=off POST_READY_MAX=90; }
# order matters: r8169 needs phylink; the PHY driver must be there before r8169 probes
dev_kmods() { printf '%s\n' phylink realtek r8169 8021q; }
dev_files() {
    echo "$NIC2_TREE/rtl8125/harness/r8125_guest.sh /bin/r8125_guest.sh"
    echo "$NIC2_TREE/rtl8125/harness/udhcpc.script /bin/udhcpc.script"
    echo "$NIC2_FW lib/firmware/rtl_nic/rtl8125b-2.fw.zst"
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
        --irq msix --machine "${MACHINE:-q35}" --tests "$NIC2_TESTS" --json "$DEV_DIR/verdict.json"
}
dev_os_check() {
    _nic2_stop_peer
    rm -f "$DEV_DIR/model.so"
    grep -a '\[ND[0-9]*:rtl8125\]\|\[RTL8125\|\[ND\] ' "$SERIAL_LOG" | tr -d '\r' >"$DEV_DIR/os-rtl8125.log"
    grep -q 'rtl8125\]' "$DEV_DIR/os-rtl8125.log" || { echo "no fsc OS rtl8125 netdev output"; return 77; }
    cat "$DEV_DIR/os-rtl8125.log"
    local L="$DEV_DIR/os-rtl8125.log" fail=0
    if [[ "${NIC2_FAULT:-0}" = 1 ]]; then
        # fault self-test: detection must fire and fail the test, and the
        # watchdog's service must keep the transfer going.  The fault drops one
        # unmask; on an overloaded host at -smp 4 a vCPU holding the MSI can
        # stall past two 100 ms ticks, which the watchdog (rightly) also
        # serves, so lost >= 1, not exactly 1
        grep -q 'fault: IMR re-enable dropped' "$L" || { echo "FAIL: fault not injected"; fail=1; }
        grep -qE '\[RTL8125\.[0-9]\] warn: lost interrupt' "$L" || { echo "FAIL: watchdog did not report the lost interrupt"; fail=1; }
        grep -qE '\[ND[0-9]+:rtl8125\] driver rx=.* lost=[1-9][0-9]*$' "$L" || { echo "FAIL: stats do not show lost>=1"; fail=1; }
        grep -qE '\[ND[0-9]+:rtl8125\] TEST FAIL' "$L" || { echo "FAIL: test did not fail on the lost interrupt"; fail=1; }
        grep -qE '\[ND[0-9]+:rtl8125\] ping summary [34]/4' "$L" || { echo "FAIL: ping did not recover"; fail=1; }
        (( fail == 0 )) || { echo "OS rtl8125 fault self-test: FAIL"; return 1; }
        echo "OS rtl8125 fault self-test: dropped unmask caught (lost>=1, TEST FAIL), traffic recovered"
        return 0
    fi
    grep -qE '\[ND[0-9]+:rtl8125\] link up mbps=2500' "$L" || { echo "FAIL: no 2500 link"; fail=1; }
    grep -qE "\[ND[0-9]+:rtl8125\] dhcp lease $NIC2_NET\." "$L" || { echo "FAIL: no DHCP lease on $NIC2_NET"; fail=1; }
    grep -qE '\[ND[0-9]+:rtl8125\] ping summary [34]/4' "$L" || { echo "FAIL: ping"; fail=1; }
    grep -qE '\[ND[0-9]+:rtl8125\] (FAIL|warn)|\[RTL8125\.[0-9]\] warn' "$L" && { echo "FAIL: driver/test reported FAIL/warn"; fail=1; }
    grep -qE '\[ND[0-9]+:rtl8125\] TEST PASS' "$L" || { echo "FAIL: no TEST PASS"; fail=1; }
    local n want got
    n=$(grep -oP '\[ND\d+:rtl8125\] tcp bulk sent=\K\d+' "$L" | tail -1)
    if [[ -n "$n" ]]; then
        want=$(python3 -I -c 'import hashlib,sys; n=int(sys.argv[1]); print(hashlib.sha256(bytes((((i*0x7E3779B1)>>16)^(i>>8))&0xFF for i in range(n))).hexdigest())' "$n")
        got=$(grep -oP 'recv_sha \K\w+' "$DEV_DIR/bulk_peer.log" 2>/dev/null | tail -1)
        [[ "$want" = "$got" ]] || { echo "FAIL: peer received sha $got, expected $want"; fail=1; }
    else
        echo "FAIL: no tcp bulk result"; fail=1
    fi
    grep -a 'HWLINT' "$DEV_DIR/model.log" && { echo "FAIL: model HWLINT under the OS driver"; fail=1; }
    local perf=""
    if [[ "${NIC2_PERF_KB:-1024}" != 0 ]]; then
        grep -qE '\[ND[0-9]+:rtl8125\] perf offload=off .* ok=1$' "$L" || { echo "FAIL: no offload=off perf run"; fail=1; }
        grep -qE '\[ND[0-9]+:rtl8125\] perf offload=on .* ok=1$' "$L" || { echo "FAIL: no offload=on perf run"; fail=1; }
        # the hardware paths really ran: TSO segments and RX checksum verdicts from the chip
        local tso rxc
        tso=$(grep -oP '\[ND\d+:rtl8125\] offload stats tso_segs=\K\d+' "$L" | tail -1)
        rxc=$(grep -oP '\[ND\d+:rtl8125\] offload stats .*rx_csum_ok=\K\d+' "$L" | tail -1)
        (( ${tso:-0} > 0 )) || { echo "FAIL: TSO never used (tso_segs=${tso:-none})"; fail=1; }
        (( ${rxc:-0} > 0 )) || { echo "FAIL: no RX checksum verdicts (rx_csum_ok=${rxc:-none})"; fail=1; }
        perf=", $(grep -oP 'perf offload=off .*?tx_mbps=\d+ rx_mbps=\d+' "$L" | head -1 | sed 's/ features=0x[0-9a-f]*//') / $(grep -oP 'perf offload=on .*?tx_mbps=\d+ rx_mbps=\d+' "$L" | head -1 | sed 's/ features=0x[0-9a-f]*//'), tso_segs=${tso:-0}"
    fi
    (( fail == 0 )) || { echo "OS rtl8125: FAIL"; return 1; }
    echo "OS rtl8125: $(grep -oh 'link up.*' "$L" | head -1), lease, ping, tcp ${n}B each way verified${perf}"
}

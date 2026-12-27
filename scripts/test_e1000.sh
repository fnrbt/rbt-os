#!/usr/bin/env bash
# Same NIC, subnet, MAC, and content-checked TCP transfer in both guests.
# E1000_MODEL=e1000 (82540EM), e1000-82544gc, e1000-82545em, e1000e (82574L).
# i219-lm / i219-v: set I219_SO to the published models/nic/NativeI219
# libfakenic_i219.so and QEMU_BIN to QEMU with fsc-pci-model.
#   bash scripts/test_e1000.sh linux VMLINUZ DRIVER.KO[.zst] STATIC_BUSYBOX
#   OVMF_CODE=... OVMF_VARS=... bash scripts/test_e1000.sh os BOOTX64.EFI
# E1000_RECOVERY=1..9: cycle carrier after the lease, then verify traffic.
# E1000_MID_FLAP=1..9: Linux only; remove carrier *during* active bulk TCP
#   transfer, reacquire DHCP lease, retry and SHA-256 verify on each reconnect
#   (approximating t460_acceptance.py `ethernet`; 5 rounds matches T460 spec).
# E1000_TRANSFER_BYTES: bulk payload size (default 262144; 1048576 w/ MID_FLAP).
# E1000_MID_FLAP_DELAY_MS: delay before cutting carrier mid-transfer (def 100).
# E1000_ACCEL=auto|kvm|tcg (default auto: uses KVM if /dev/kvm is R/W, else TCG).
# E1000_TIMEOUT: serial wait timeout in seconds.
# E1000_FAULT=1 or 2: OS only; withhold TDT until the TX watchdog resets
# the NIC, on the first transmission or after TX wrap during TCP bulk.
# Set QEMU_BIN to select a QEMU binary with user networking.
set -euo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
mode=${1:-}
if ! [[ ($mode = linux && $# = 4) || ($mode = os && $# = 2) ]]; then
    echo "usage: [E1000_MODEL=e1000|e1000-82544gc|e1000-82545em|e1000e|i219-lm|i219-v] $0 linux VMLINUZ DRIVER.KO[.zst] STATIC_BUSYBOX | os BOOTX64.EFI" >&2
    exit 2
fi
model=${E1000_MODEL:-e1000}
recovery=${E1000_RECOVERY:-0}
mid_flap=${E1000_MID_FLAP:-0}
mid_flap_delay_ms=${E1000_MID_FLAP_DELAY_MS:-100}
fault=${E1000_FAULT:-0}
accel=${E1000_ACCEL:-auto}
if [[ ! $recovery =~ ^[0-9]$ || ! $fault =~ ^[012]$ || ($mode = linux && $fault != 0) ]]; then
    echo "E1000_RECOVERY must be 0..9, E1000_FAULT 0..2 (OS only)" >&2
    exit 2
fi
if [[ ! $mid_flap =~ ^[0-9]$ || ($mode = os && $mid_flap != 0) ]]; then
    echo "E1000_MID_FLAP must be 0..9 (linux only; OS uses E1000_RECOVERY)" >&2
    exit 2
fi
if [[ ! $mid_flap_delay_ms =~ ^[0-9]+$ ]] || (( mid_flap_delay_ms > 5000 )); then
    echo "E1000_MID_FLAP_DELAY_MS must be 0..5000" >&2
    exit 2
fi
if [[ $accel = auto ]]; then
    if [[ -r /dev/kvm && -w /dev/kvm ]]; then accel=kvm; else accel=tcg; fi
fi
if [[ $accel != kvm && $accel != tcg ]]; then
    echo "E1000_ACCEL must be auto, kvm, or tcg" >&2
    exit 2
fi
default_bytes=262144
if (( mid_flap )); then default_bytes=1048576; fi
transfer_bytes=${E1000_TRANSFER_BYTES:-$default_bytes}
if [[ ! $transfer_bytes =~ ^[1-9][0-9]*$ ]]; then
    echo "E1000_TRANSFER_BYTES must be a positive integer" >&2
    exit 2
fi
if [[ $mode = os && $transfer_bytes != 262144 ]]; then
    echo "E1000_TRANSFER_BYTES override is linux only (OS nettest uses 262144)" >&2
    exit 2
fi
default_timeout=90
if [[ $accel = tcg ]]; then default_timeout=180; fi
if (( mid_flap )); then default_timeout=$(( default_timeout > 300 ? default_timeout : 300 )); fi
timeout_s=${E1000_TIMEOUT:-$default_timeout}
if [[ ! $timeout_s =~ ^[1-9][0-9]*$ ]]; then
    echo "E1000_TIMEOUT must be a positive integer" >&2
    exit 2
fi
driver=e1000
case $model in
    e1000)  chip=82540EM; id=100e ;;
    e1000-82544gc) chip=82544GC; id=100c ;;
    e1000-82545em) chip=82545EM; id=100f ;;
    e1000e) chip=82574L; id=10d3; driver=e1000e ;;
    i219-lm) chip=I219; id=156f; driver=e1000e ;;
    i219-v) chip=I219; id=1570; driver=e1000e ;;
    *) echo "unknown E1000_MODEL: $model" >&2; exit 2 ;;
esac
work=$(mktemp -d "${TMPDIR:-/tmp}/$model-$mode.XXXXXXXX")
cleanup() {
    local status=$?
    for pid in ${vm_pid:-} ${peer_pid:-}; do
        kill "$pid" 2>/dev/null || :
        wait "$pid" 2>/dev/null || :
    done
    if (( status )) || [[ ${KEEP:-0} = 1 ]]; then
        echo "$model logs: $work" >&2
    else
        rm -rf "$work"
    fi
}
trap cleanup EXIT
mac=52:54:00:${id:0:2}:${id:2:2}:07
device=$model
if [[ $chip = I219 ]]; then
    cp "${I219_SO:?set I219_SO}" "$work/model.so"
    device="fsc-pci-model,model=$work/model.so,log=$work/model.log,args=--hw-lint --device-id 0x$id"
fi
cpu=host
if [[ $accel = tcg ]]; then cpu=qemu64; fi
args=(-machine "q35,accel=$accel" -cpu "$cpu" -smp 2 -m 1024 -display none -monitor none -serial stdio -no-reboot
      -netdev user,id=lan,net=10.0.2.0/24 -device "$device,id=nic,netdev=lan,addr=07.0,romfile=,mac=$mac")
if (( recovery || mid_flap )); then
    args+=(-qmp "unix:$work/qmp,server=on,wait=off")
fi

set_link() {
    python3 -I - "$work/qmp" "$1" <<'PY'
import json, socket, sys
with socket.socket(socket.AF_UNIX) as sock:
    sock.settimeout(5)
    sock.connect(sys.argv[1])
    stream = sock.makefile('rb')
    if 'QMP' not in json.loads(stream.readline()):
        sys.exit('missing QMP greeting')

    def command(op, **args):
        sock.sendall(json.dumps({'execute': op, 'arguments': args}).encode() + b'\n')
        while True:
            reply = json.loads(stream.readline())
            if 'event' not in reply:
                if 'return' not in reply:
                    sys.exit(f'{op}: {reply}')
                return

    command('qmp_capabilities')
    command('set_link', name='nic', up=sys.argv[2] == 'up')
PY
}

# Let the peer reserve the ephemeral port. Its first log record is the ready signal.
mkfifo "$work/peer"
exec {peer_fd}<>"$work/peer"
python3 -I "$root/models/nic/harness/bulk_peer.py" 0 "$work/peer" &
peer_pid=$!
read -r -t 5 -u "$peer_fd" state address
[[ $state = listening ]]
port=${address##*:}
python3 -I - "$work" "$mode" "$transfer_bytes" <<'PY'
from hashlib import sha256
from pathlib import Path
import sys
w = Path(sys.argv[1])
n = int(sys.argv[3])
payload = bytes((((i * 0x7E3779B1) >> 16) ^ (i >> 8)) & 255 for i in range(n))
a = sha256(payload).hexdigest()
b = sha256(bytes(x ^ 0x5A for x in payload)).hexdigest()
(w / 'expected').write_text(f'len {n} recv_sha {a} sent_sha {b}\n')
if sys.argv[2] == 'linux':
    (w / 'initrd').mkdir()
    (w / 'initrd/request').write_bytes(f'{n:016x}'.encode() + payload)
    (w / 'initrd/check').write_text(f'{b}  /reply\n')
PY
if [[ $mode = linux ]]; then
    dir=$work/initrd
    mkdir "$dir"/{bin,proc,sys,dev}
    install -m755 "$4" "$dir/bin/busybox"
    ln -s busybox "$dir/bin/sh"
    case $3 in
        *.zst) zstd -dq -c "$3" > "$dir/$driver.ko" ;;
        *) cp "$3" "$dir/$driver.ko" ;;
    esac
    echo "$port" > "$dir/port"
    echo "$driver 0x$id $mac $recovery $mid_flap" > "$dir/nic"
    cat > "$dir/lease" <<'SH'
#!/bin/sh
set -e
if [ "$1" = bound ]; then
    [ "$ip" = 10.0.2.15 ] && [ "$router" = 10.0.2.2 ] || exit 1
    ip addr add "$ip/24" dev "$interface"
    echo "[Linux eth0] dhcp lease $ip/24 router $router" > /lease.log
fi
SH
    cat > "$dir/init" <<'SH'
#!/bin/sh
set -e
export PATH=/bin
/bin/busybox --install -s /bin
mount -t proc proc /proc
mount -t sysfs sysfs /sys
mount -t devtmpfs devtmpfs /dev
read -r model id mac recovery mid_flap < /nic
insmod "/$model.ko"
net=/sys/class/net/eth0
[ "$(basename "$(readlink "$net/device/driver")")" = "$model" ]
[ "$(cat "$net/device/vendor")" = 0x8086 ]
[ "$(cat "$net/device/device")" = "$id" ]
[ "$(cat "$net/address")" = "$mac" ]
wait_carrier() {
    n=0
    while read -r state < "$net/carrier" && [ "$state" != "$1" ]; do
        [ "$n" -lt 150 ] || { echo "carrier timeout waiting for $1"; exit 1; }
        usleep 100000
        n=$((n+1))
    done
    [ "$state" = "$1" ]
    if [ "$1" = 1 ]; then
        [ "$(cat "$net/speed")" = 1000 ]
        [ "$(cat "$net/duplex")" = full ]
        echo "[Linux eth0] link up mbps=1000 duplex=full"
    else
        echo "[Linux eth0] link down"
    fi
}
ip link set eth0 up
wait_carrier 1
echo "$model 8086:${id#0x} mac $mac link 1000/full"
udhcpc -i eth0 -s /lease -T 2 -t 5 -n -q
cat /lease.log
round=0
while [ "$round" -lt "$recovery" ]; do
    round=$((round+1))
    echo "[Linux eth0] recovery ready $round"
    wait_carrier 0
    echo "[Linux eth0] recovery offline $round"
    wait_carrier 1
    ip addr flush dev eth0
    udhcpc -i eth0 -s /lease -T 2 -t 5 -n -q
    cat /lease.log
    ping -c 1 -W 3 10.0.2.2 >/dev/null
done
mround=0
while [ "$mround" -lt "$mid_flap" ]; do
    mround=$((mround+1))
    rm -f /reply
    nc -w 10 10.0.2.2 "$(cat /port)" < /request > /reply &
    nc_pid=$!
    echo "[Linux eth0] mid-flap transfer start $mround"
    wait_carrier 0
    kill "$nc_pid" 2>/dev/null || :
    wait "$nc_pid" 2>/dev/null || :
    echo "[Linux eth0] mid-flap offline $mround"
    wait_carrier 1
    ip addr flush dev eth0
    udhcpc -i eth0 -s /lease -T 2 -t 5 -n -q
    cat /lease.log
    ping -c 1 -W 3 10.0.2.2 >/dev/null
    rm -f /reply
    nc -w 15 10.0.2.2 "$(cat /port)" < /request > /reply
    sha256sum -c /check
    echo "[Linux eth0] mid-flap retry ok $mround"
done
ping -c 4 -i 0.2 -w 5 10.0.2.2 > /ping.log
cat /ping.log
grep -q '4 packets received' /ping.log
ip neigh show dev eth0 | grep '^10\.0\.2\.2 .*lladdr '
nc -w 15 10.0.2.2 "$(cat /port)" < /request > /reply
sha256sum -c /check
[ "$(cat "$net/statistics/rx_errors")" = 0 ]
[ "$(cat "$net/statistics/tx_errors")" = 0 ]
echo "Linux $model PASS"
poweroff -f
SH
    chmod +x "$dir"/{init,lease}
    (cd "$dir"; find . -print0 | cpio -o --quiet -0 -H newc) > "$work/initramfs"
    args+=(-kernel "$2" -initrd "$work/initramfs" -append 'console=ttyS0 net.ifnames=0 panic=-1 loglevel=6')
else
    install -Dm644 "$2" "$work/esp/EFI/BOOT/BOOTX64.EFI"
    cp "${OVMF_VARS:?set OVMF_VARS}" "$work/vars.fd"
    args+=(-drive "if=pflash,format=raw,readonly=on,file=${OVMF_CODE:?set OVMF_CODE}"
           -drive "if=pflash,format=raw,file=$work/vars.fd" -drive "format=raw,file=fat:rw:$work/esp"
           -fw_cfg "name=opt/fsc/nd_port_e1000,string=$port"
           -fw_cfg "name=opt/fsc/nd_recovery,string=$recovery"
           -fw_cfg "name=opt/fsc/e1000_fault,string=$fault")
fi
coproc VM { exec "${QEMU_BIN:-qemu-system-x86_64}" "${args[@]}"; }
vm_pid=$VM_PID
serial=${VM[0]}
end=$((SECONDS + timeout_s))
log=$work/serial.log
carrier='[NET nd0]'
if [[ $mode = linux ]]; then carrier='[Linux eth0]'; fi
phase=initial
cycles=0
mid_cycles=0
expect_phase() {
    if [[ $phase != "$1" ]]; then
        echo "Expected $1, got $phase at: $line" >&2
        exit 1
    fi
}
while (( SECONDS < end )) && IFS= read -r -t "$((end - SECONDS))" -u "$serial" line; do
    line=${line%$'\r'}
    printf '%s\n' "$line" >> "$log"
    if (( recovery || mid_flap )); then
        case $line in
            *"$carrier link up mbps=1000"*)
                if [[ $phase != initial ]]; then expect_phase reconnecting; fi
                phase=connected ;;
            *"$carrier dhcp lease 10.0.2.15/24 router 10.0.2.2"*)
                expect_phase connected
                phase=traffic ;;
            *"recovery ready $((cycles + 1))")
                expect_phase traffic
                set_link down
                phase=disconnected ;;
            *"mid-flap transfer start $((mid_cycles + 1))")
                expect_phase traffic
                python3 -I -c 'import sys, time; time.sleep(int(sys.argv[1]) / 1000.0)' "$mid_flap_delay_ms"
                set_link down
                phase=disconnected ;;
            *"$carrier link down"*)
                # A watchdog MAC reset can force one autonegotiation
                # before the first lease. It isn't a QMP cable cycle.
                if (( fault == 1 && !cycles && !mid_cycles )) && [[ $phase = connected ]]; then
                    phase=initial
                else
                    expect_phase disconnected
                    phase=down
                fi ;;
            *"recovery offline $((cycles + 1))")
                expect_phase down
                set_link up
                cycles=$((cycles+1))
                phase=reconnecting ;;
            *"mid-flap offline $((mid_cycles + 1))")
                expect_phase down
                set_link up
                mid_cycles=$((mid_cycles+1))
                phase=reconnecting ;;
            *'[ND0:e1000] arp gateway '*|*'[ND0:e1000] ping '*|*'[ND0:e1000] tcp connect '*|\
            *'mid-flap retry ok '*|*'packets received'*|*'/reply: OK'*)
                expect_phase traffic ;;
        esac
    fi
    case $line in
        *"Linux $driver PASS"*|*'[ND] ALL PASS'*) break ;;
        *'Kernel panic'*|*'[PANIC]'*|*'sync timeout test failed'*|*'[ND] FAIL'*|*'[ND] no network devices'*) break ;;
    esac
done
if [[ $mode = linux ]]; then
    grep -aE 'e1000|Linux eth0|carrier timeout|dhcp lease|packets received|lladdr|reply:' "$log"
    grep -aqF "Linux $driver PASS" "$log"
else
    grep -aE '\[E1000\]|\[ND|\[NET nd0\]' "$log"
    grep -aqE "\\[E1000\\] $chip irq (intx|msi)" "$log"
    grep -aiqF "mac $mac" "$log"
    for marker in 'link up mbps=1000' 'dhcp lease 10.0.2.15 router 10.0.2.2' 'arp gateway ' \
                  'ping summary 4/4' "tcp connect 10.0.2.2:$port" 'tcp bulk sent=262144 recv=262144 errors=0 ' 'TEST PASS'; do
        grep -aqF "[ND0:e1000] $marker" "$log"
    done
    # Both hardware rings must have wrapped, with no dropped frames.
    awk '/\[ND0:e1000\] driver rx=/ {split($3,r,"="); split($4,t,"=");
         if (r[2]+0 > 128 && t[2]+0 > 128 && $5 == "rxdrop=0" && $7 == "lost=0") ok=1}
         END {exit !ok}' "$log"
    if (( fault )); then
        grep -aqF '[E1000] fault: withholding TX tail' "$log"
        [[ $(grep -acF '[E1000] TX watchdog recovered' "$log") = 1 ]]
        if (( fault == 2 )); then
            awk '/\[ND0:e1000\] tcp connect / {state=1}
                 /\[E1000\] fault: withholding TX tail after wrap/ && state==1 {state=2}
                 /\[E1000\] TX watchdog recovered/ && state==2 {state=3}
                 /\[ND0:e1000\] tcp bulk sent=.* retrans=[1-9]/ && state==3 {state=4}
                 END {exit state!=4}' "$log"
            grep -aqF "[ND0:e1000] stats link_flaps=$recovery nd_txdrop=0" "$log"
        else
            grep -aqE '\[ND0:e1000\] stats link_flaps=[0-9]+ nd_txdrop=0$' "$log"
        fi
    else
        grep -aqF "[ND0:e1000] stats link_flaps=$recovery nd_txdrop=0" "$log"
    fi
    if (( recovery )); then grep -aqF "[ND0:e1000] recovery pass $recovery" "$log"; fi
    grep -aqF '[ND] ALL PASS' "$log"
fi
if (( recovery || mid_flap )); then expect_phase traffic; [[ $cycles = "$recovery" && $mid_cycles = "$mid_flap" ]]; fi
if (( mid_flap )); then
    [[ $(grep -acF '[Linux eth0] mid-flap retry ok ' "$log") = "$mid_flap" ]]
    expected_body=$(<"$work/expected")
    verified=0
    while read -r -t 5 -u "$peer_fd" transfer; do
        echo "$transfer"
        if [[ $transfer = "conn "*" $expected_body host_s "* ]]; then
            verified=$((verified + 1))
        elif [[ $transfer != "conn "*" error "* ]]; then
            echo "Unexpected peer transfer record: $transfer" >&2
            exit 1
        fi
    done
    if (( verified < mid_flap + 1 )); then
        echo "Expected >= $((mid_flap + 1)) verified transfers, got $verified" >&2
        exit 1
    fi
else
    read -r -t 5 -u "$peer_fd" transfer
    echo "$transfer"
    [[ $transfer = "conn 1 $(<"$work/expected") host_s "* ]]
fi
if [[ $chip = I219 ]]; then
    kill "$vm_pid" 2>/dev/null || :
    wait "$vm_pid" || :
    vm_pid=
    grep -E "I219 8086:$id |PASS resets=|FAIL |HWLINT" "$work/model.log"
    grep -Eq 'PASS resets=[1-9][0-9]* mdio=[1-9][0-9]* .*tx=[1-9][0-9]* rx=[1-9][0-9]* .*lint=0' "$work/model.log"
    grep -Eq ' flash=[1-9][0-9]* ' "$work/model.log"
    if [[ $mode = os ]] && (( fault == 2 )); then
        grep -Fq ' flush=1 ' "$work/model.log"
    fi
    if grep -Eq 'HWLINT|FAIL |failed:' "$work/model.log"; then exit 1; fi
fi
echo "PASS: $mode $chip accel=$accel bytes=$transfer_bytes carrier cycles=$recovery mid_flap=$mid_flap fault=$fault DHCP, ARP, ping and verified TCP transfers"

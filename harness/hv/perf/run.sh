#!/usr/bin/env bash
# tools/build/b run bash harness/hv/perf/run.sh
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/../../.." && pwd)
cd "$ROOT"
: "${B_PIN_DIR:?run under tools/build/b run}" "${B_PIN_EFI:?native EFI required}" "${WORKDIR:?set an absolute scratch WORKDIR}"
[[ $WORKDIR == /* ]] || { echo 'WORKDIR must be absolute' >&2; exit 2; }
source scripts/hostfiles.sh
mkdir -p "$WORKDIR"
if [[ ${1:-} != --vm ]]; then
    exec "$ROOT/tools/build/b" vm --kvm --mem 2048 --weight 3 --tag hv-perf -- bash "$0" --vm
fi
W=$WORKDIR
qemu=${QEMU_BIN:-$ROOT/models/gpu/qemu/prefix/bin/qemu-system-x86_64}
TMPDIR=$W cc -static -O2 -Wall -Wextra -Werror harness/hv/perf/guest.c -o "$W/guest"
HV_INIT_SCRIPT=$ROOT/harness/hv/perf/init.sh HV_EGRESS_PEER=$W/guest bash harness/hv/mkinitrd.sh "$W/initrd.gz"
truncate -s 8M "$W/oracle-disk.img"
common=(-enable-kvm -cpu host -display none -vga none -nic none -monitor none -no-reboot)
# The oracle uses a QEMU file-backed disk; nested uses FSC's default RAM disk.
# Both expose 8 MiB virtio block devices and run the identical direct-I/O payload.
timeout 120 "$qemu" "${common[@]}" -machine q35 -m 512 -smp 2 \
    -kernel "$VMLINUZ" -initrd "$W/initrd.gz" -append 'console=ttyS0 rdinit=/init quiet' \
    -drive "file=$W/oracle-disk.img,if=none,id=disk,format=raw,cache=writeback" \
    -device virtio-blk-pci,drive=disk -serial "file:$W/oracle.log" >"$W/oracle.qemu" 2>&1
if grep -aq 'PERF FAIL' "$W/oracle.log" || ! grep -aq 'PERF DONE' "$W/oracle.log"; then
    echo 'oracle failed' >&2; exit 1
fi
mkdir -p "$W/esp/EFI/BOOT"
# The build cache is read-only, but QEMU's writable FAT backend must be
# able to update the staged file when OVMF mounts the ESP.
install -m 0644 "$B_PIN_EFI" "$W/esp/EFI/BOOT/BOOTX64.EFI"
sock="$(sock_dir "$W")/perf-qmp.sock"
: >"$W/nested.log"
timeout 180 "$qemu" "${common[@]}" -machine q35 -m 2048 -smp 3 \
    -drive "if=pflash,format=raw,readonly=on,file=$OVMF_CODE" \
    -drive "format=raw,file=fat:rw:$W/esp" -serial "file:$W/nested.log" \
    -qmp "unix:$sock,server=on,wait=off" \
    -fw_cfg name=opt/fsc/hv,string=linux -fw_cfg name=opt/fsc/hv/smp,string=2 \
    -fw_cfg name=opt/fsc/hv/boots,string=1 -fw_cfg name=opt/fsc/hv/pci,string=1 \
    -fw_cfg 'name=opt/fsc/hv/cmdline,string=quiet hvpower=1' \
    -fw_cfg "name=opt/fsc/hv/kernel,file=$VMLINUZ" \
    -fw_cfg "name=opt/fsc/hv/initrd,file=$W/initrd.gz" >"$W/nested.qemu" 2>&1 &
pid=$!
trap 'kill "$pid" 2>/dev/null || true; wait "$pid" 2>/dev/null || true' EXIT
export QMP_PID=$pid
python3 -I scripts/qmp_drive.py "$sock" "$W/nested.log" "$W" 'wait:(?m)^\[HV\] teardown: free pages .* OK:180' quit
wait "$pid"
trap - EXIT
if grep -aq 'PERF FAIL' "$W/nested.log" || ! grep -aq 'PERF DONE' "$W/nested.log"; then
    echo 'nested workload failed' >&2; exit 1
fi
python3 -I - "$W/oracle.log" "$W/nested.log" <<'PY'
import re
import sys
from pathlib import Path

patterns = [
    r'PERF idle requested_ns=1000000000 elapsed_ns=([0-9]+) process_cpu_ns=([0-9]+)',
    r'PERF pipe cpus=0,1 roundtrips=1000 elapsed_ns=(\d+) p50_ns=(\d+) p99_ns=(\d+) max_ns=(\d+)',
    r'PERF block_write bytes=524288 operations=128 fsync=1 elapsed_ns=([0-9]+)',
    r'PERF block_read_verify bytes=524288 operations=128 elapsed_ns=([0-9]+)',
    r'PERF DONE',
]
for name, path in zip(('oracle', 'nested'), sys.argv[1:]):
    log = Path(path).read_text(errors='replace').replace('\r', '')
    if re.search(r'PERF FAIL|Kernel panic|\[PANIC\]|\[HV\] stop:', log, re.I):
        sys.exit(f'{name}: guest or host failure')
    lines = [line[line.index('PERF '):] for line in log.splitlines() if 'PERF ' in line]
    if len(lines) != len(patterns):
        sys.exit(f'{name}: missing or duplicate measurements: {lines}')
    for line, pattern in zip(lines, patterns):
        match = re.fullmatch(pattern, line)
        if not match or any(int(value) <= 0 for value in match.groups()):
            sys.exit(f'{name}: invalid measurement: {line}')
        if line.startswith('PERF pipe '):
            elapsed, median, p99, maximum = map(int, match.groups())
            if not median <= p99 <= maximum <= elapsed:
                sys.exit(f'{name}: inconsistent latencies: {line}')
    print(f'=== {name} ===')
    print('\n'.join(lines))
    if name == 'nested':
        if not re.search(r'^\[HV\] VM stopped state=1 ', log, re.M):
            sys.exit('nested: guest did not power off cleanly')
        # HX_HLT is reason 1. A workload with both vCPUs polling would not
        # exercise the sleep/wakeup path even with the affinity constraints.
        halts = re.findall(r'^\[HV\] exit reasons vm=0 vcpu=(\d+) 1=0x([0-9a-fA-F]+)\b', log, re.M)
        if [cpu for cpu, _ in halts] != ['0', '1'] or not all(int(n, 16) for _, n in halts):
            sys.exit('nested: missing HLT exits on one or both vCPUs')
        print('HLT exits: ' + ', '.join(f'cpu{cpu}={int(n, 16)}' for cpu, n in halts))
PY
rm -rf "$W/esp" "$W/oracle-disk.img" "$W/initrd.gz" "$W/guest"

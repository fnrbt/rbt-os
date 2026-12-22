#!/usr/bin/env bash
# R5 claim: socket helpers keep UNIX socket paths under the 108-byte limit (12-16).
set -u
cd "$(dirname "$0")/.."
rc=0
for f in scripts/hostfiles.sh harness/multi/multi.sh models/gpu/multi/_fgpu.sh harness/multi/devices/acpi/host.sh \
         scripts/run_fake_gpu_vfio_user.sh scripts/probe_linux_gpu_vfio_user.sh models/nic/rtl8125/harness/run_r8125.sh \
         models/nic/harness/os_soak.sh; do
    bash -n "$f" || { echo "FAIL: syntax $f"; rc=1; }
done
# shellcheck disable=SC1091
source scripts/hostfiles.sh
deep="$PWD/models/gpu/runs/multi-1216-000000-1234567/linux/fgpu0/a/very/deep/directory/for/testing"
d=$(sock_dir "$deep")
echo "B_SOCK_DIR=${B_SOCK_DIR:-unset} sock_dir -> $d (${#d} bytes)"
[[ -d "$d" ]] || { echo "FAIL: $d not created"; rc=1; }
(( ${#d} + 20 < 108 )) || { echo "FAIL: $d too long"; rc=1; }
[[ "$(sock_dir "$deep")" == "$d" ]] || { echo "FAIL: not stable"; rc=1; }
python3 -I -c 'import socket,sys; s=socket.socket(socket.AF_UNIX); s.bind(sys.argv[1]+"/qmp.sock"); s.close()' "$d" \
    || { echo "FAIL: bind in $d"; rc=1; }
rm -f "$d/qmp.sock"
[[ $rc = 0 ]] && echo "PASS: sock_dir"
exit $rc

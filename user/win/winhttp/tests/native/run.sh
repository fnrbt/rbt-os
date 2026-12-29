#!/usr/bin/env bash
# Compile the provider with rbtc: its core to run here, and all of it, with WebLaunch.fs and TLS,
# against the OS layers it needs. Outputs are outside the source tree.
set -euo pipefail
cd "$(dirname "$0")/../../../../.."
out=${OUT:-/var/tmp/ntweb/native}
mkdir -p "$out"
rbtc=${RBTC:-$PWD/../rbt-compiler-shared/rbtc/bin/Debug/net10.0/rbtc}
here=user/win/winhttp
mapfile -t tls < <(grep '^../rbt-tls/' os/files_desktop.txt)
http=(../rbt-http/src/{BufferPipe,Encoding,Headers,Http1Core}.fs)

"$rbtc" --shared --target x86_64-linux --define RBT --define HOST_TEST -o "$out/http.so" "${tls[@]}" "${http[@]}" \
    user/win/winsock/TcpGrant.fs user/win/crypt32/NtTrust.fs $here/WebGrant.fs $here/tests/native/Http.fs \
    > "$out/http.log" 2>&1 & core=$!

mapfile -t layers < <(awk '/^os\// {print} $1 == "os/rt.fs" {exit}' os/files_desktop.txt)
kernel=0
"$rbtc" --kernel --entry main --define ADDR64 --define RBT --preempt-poll -o "$out/kernel.rbo" \
    os/rbt_prelude.fs "${layers[@]}" os/pci_enum.fs drivers/virtio/virtio.fs os/{ipc,rbo,rt_heap,proc,log_crash,addr_k}.fs \
    lib/crypto/crypto.fs lib/protocols/acpi_client.fs services/network/{netdev,net}.fs os/um_section.fs \
    user/win/winsock/TcpGrant.fs user/win/resources/NtResources.fs "${tls[@]}" "${http[@]}" \
    user/win/crypt32/{NtTrust,NtTrustNative,NtTrustBoot}.fs $here/{WebConfig,WebCrypto,WebGrant,WebLaunch}.fs \
    $here/tests/native/Kernel.fs > "$out/kernel.log" 2>&1 || kernel=$?

status=0
if [[ $kernel == 0 ]]; then echo "PASS: kernel compile ($(grep -o 'text=[0-9]*' "$out/kernel.log" | head -1))"
else grep -v jit-codegen "$out/kernel.log" | tail -20; echo 'FAIL: kernel compile'; status=1; fi
if wait "$core"; then
    python3 -I -c '
import ctypes, sys
run = ctypes.CDLL(sys.argv[1]).NativeHttpRun
run.restype, run.argtypes = ctypes.c_int64, [ctypes.c_int64]
for i in range(20):
    failed = run(0)
    if failed: sys.exit(f"FAIL: native HTTP, check {failed}")
print("PASS: native HTTP")' "$out/http.so" || status=1
else grep -v jit-codegen "$out/http.log" | tail -20; echo 'FAIL: native core compile'; status=1; fi
exit "$status"

#!/usr/bin/env bash
# check.sh: build crypt32.dll and the guest programs, and run the DLL's own objects natively, under
# SDK consumers, against the real trust service (service.fsx). All output goes to /var/tmp.
# With CHECK_NATIVE=1, also compile NtTrustProvider.fs with the native compiler and the OS layers;
# with CHECK_NATIVE=only, do nothing else.
set -euo pipefail
[[ $# == 0 ]] || { echo 'usage: check.sh' >&2; exit 2; }
if [[ $(uname -s) != Linux || $(uname -m) != x86_64 ]]; then
    echo 'warning: crypt32 test NOT RUN: it needs native x86-64 Linux' >&2
    exit 77
fi
# shellcheck disable=SC1091
if [[ -f /tmp/rbt-d3d-tools/env ]]; then source /tmp/rbt-d3d-tools/env; fi
cd "$(dirname "$0")"
root=$(cd ../../../../.. && pwd)
work=$(mktemp -d /var/tmp/rbt-crypt32.XXXXXXXX)
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work

native() {
    local rbtc=${RBTC:-$root/../rbt-compiler-shared/rbtc/bin/Debug/net10.0/rbtc} tls=$root/../rbt-tls/src layers
    mkdir "$work/native"
    cat > "$work/native/probe.fs" <<'FS'
module NtTrustProbe
open Addr
let main () : int64 =
    match NtTrustNative.create (fun () -> 1L) (Array.zeroCreate<byte[]> 0) with
    | None -> 0L
    | Some grant ->
        let provider = NtTrustProvider.create grant
        let result = provider.Call 1L kptrNull 0L
        provider.Close ()
        result
FS
    # Everything up to the crypto primitives that NtTrustNative.fs uses.
    mapfile -t layers < <(awk -v root="$root/" '/^(os|drivers\/virtio|lib\/crypto)\// {print root $1} $1 == "lib/crypto/crypto.fs" {exit}' "$root/os/files.txt")
    (cd "$work/native" && "$rbtc" --kernel --define ADDR64 --define RBT -o probe.rbo --entry main \
        "$root/os/rbt_prelude.fs" "${layers[@]}" "$root/os/um_section.fs" \
        "$root/user/win/resources/NtResources.fs" \
        "$tls"/{Bytes,Der,Constants,Crypto,X509}.fs "$root/user/win/crypt32"/{NtTrust,NtTrustNative,NtTrustProvider}.fs \
        probe.fs) > "$work/native/log" 2>&1 ||
        { grep -v jit-codegen "$work/native/log" | tail -30; echo 'FAIL: native compile' >&2; return 1; }
    echo 'PASS: NtTrustProvider.fs compiles natively'
}

if [[ ${CHECK_NATIVE:-0} == only ]]; then
    native
    exit
fi

bash fixtures.sh "$work/fixtures"
mv "$work/fixtures/a" "$work/fixtures/b" "$work/"
ln -s ../a ../b "$work/fixtures/"
bash ../../build.sh "$work/dll" > "$work/build.log" 2>&1 & build=$!
bash ../guest/guest.sh "$work" & guest=$!
clang -std=gnu2x -O2 -pthread -Wall -Wextra -Werror host.c -o "$work/host"
wait "$guest"
wait "$build" || { cat "$work/build.log" >&2; exit 1; }

sdk=$(ZIG_GLOBAL_CACHE_DIR=$work/zig zig env | python3 -I -c 'import json,sys; print(json.load(sys.stdin)["lib_dir"])')/libc/include
compile() { # SOURCE NAME GUEST
    clang --target=x86_64-w64-windows-gnu -std=c23 -O2 -ffreestanding -fno-builtin -fno-stack-protector \
        -fno-unwind-tables -fno-asynchronous-unwind-tables -fms-extensions -Wall -Wextra -Werror -Wno-inconsistent-dllimport \
        -D_WIN32_WINNT=0x0601 -DWINVER=0x0601 "-DGUEST=$3" \
        -isystem "$sdk/x86_64-windows-gnu" -isystem "$sdk/any-windows-any" -c "$1" -o "$work/$2.obj"
}
compile consumer.c consumer 0
compile kernel32.c kernel32 0
compile kernel32.c kernel32-guest 1
# 4217 and noref: see ../../../dinput8/tests/check.sh. transport.obj is left out for kernel32.c's.
link() { # NAME OBJECTS
    local name=$1
    shift
    lld-link /machine:x64 /subsystem:windows /nodefaultlib /fixed /nxcompat /timestamp:0 /ignore:4217 /opt:noref \
        /entry:TestMain /base:0x8000000000 /out:"$work/$name.exe" "$@" "$work"/dll/obj/crypt32-{abi,fs}.obj
}
link consumer "$work/consumer.obj" "$work/kernel32.obj"
link trustguest "$work/obj/trustguest.obj" "$work/kernel32-guest.obj"
link trustdeny "$work/obj/trustdeny.obj" "$work/kernel32-guest.obj"

probe=
if [[ ${CHECK_NATIVE:-0} == 1 ]]; then
    native & probe=$!
fi
status=0
timeout -s KILL 300 dotnet fsi --define:HOST_TEST --exec service.fsx "$work" || status=$?
if [[ -n $probe ]]; then wait "$probe" || status=1; fi
exit "$status"

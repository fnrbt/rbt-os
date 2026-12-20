#!/usr/bin/env bash
# Build the archive for the high-address, libc-free browser ELF. No ambient
# trust: the image builder must explicitly delegate a PEM CA bundle.
set -euo pipefail
[[ $# == 2 && -s $2 ]] || { echo 'usage: build.sh OUTPUT.a CA-BUNDLE.pem' >&2; exit 2; }
here=$(cd "$(dirname "$0")" && pwd)
out=$(realpath -m "$1")
roots=$(realpath "$2")
pin=7bea48e5e850ab4cafbe68d3765cdaba13a86d6f
digest=ed397832b1613582737d9c1ce01c1af74ad6a9e9c52a341e24433987cda0f372
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
archive=${BEARSSL_TARBALL:-$work/bearssl.tar.gz}
if [[ -z ${BEARSSL_TARBALL:-} ]]; then
    curl -fsSL --max-time 60 "https://www.bearssl.org/gitweb/?p=BearSSL;a=snapshot;h=$pin;sf=tgz" -o "$archive"
fi
printf '%s  %s\n' "$digest" "$archive" | sha256sum --check --quiet
tar xzf "$archive" --strip-components=1 -C "$work"
cd "$work"
# brssl runs only at build time, linked against the same BearSSL objects as
# the image. The guest injects its own getrandom seed and UTC time per socket.
flags=(-std=gnu11 -Os -ffreestanding -fno-stack-protector -fno-pie -mcmodel=large
       -U_FORTIFY_SOURCE -D_FORTIFY_SOURCE=0 -DBR_RDRAND=0 -DBR_USE_GETENTROPY=0
       -DBR_USE_URANDOM=0 -DBR_USE_UNIX_TIME=0)
make -s -j2 tools CC=gcc CFLAGS="${flags[*]}" LDFLAGS=-no-pie
build/brssl ta "$roots" > roots.h
# A directly trusted leaf can bypass ordinary certificate checks in BearSSL.
# Require a CA anchor for every input certificate, not direct key trust.
count=$(grep -c '^-----BEGIN CERTIFICATE-----' "$roots")
[[ $count -gt 0 && $(grep -c BR_X509_TA_CA roots.h) == "$count" ]] || {
    echo 'TLS trust store must contain only CA certificates' >&2; exit 1;
}
echo "_Static_assert(TAs_NUM == $count, \"unexpected TLS trust anchor\");" >> roots.h
gcc "${flags[@]}" -Wall -Wextra -Werror -Iinc -I. -c "$here/tls.c" "$here/memory.c"
ar rcs build/libbearssl.a tls.o memory.o
mv build/libbearssl.a "$out"

#!/usr/bin/env bash
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
cache=${REACTOS_MODULE_CACHE:-${XDG_CACHE_HOME:-$HOME/.cache}/fsc-reactos-modules/57f246028d7c0d0c4d31742f81d1becc991ff727}
mkdir -p .cache
work=$(mktemp -d "$PWD/.cache/nt-host.XXXXXXXX")
trap 'rm -rf -- "$work"' EXIT
export TMPDIR=$work
ulimit -c 0
(cd "$cache/src" && sha256sum --check --quiet - <<'EOF'
7a45c179cac766baaa98f6ca0f76abe07632a1ce2e8d747ca5d6b35e7e4fa5cb  ntoskrnl/include/sysfuncs.h
8cf0c71e0b8e541ec84e451d4f8a0ff018eb3f520c9b54af7e024c358619fa95  win32ss/w32ksvc64.h
EOF
)
bash "$here/executive/test.sh" "$cache" "$work/executive"
cc -std=gnu11 -Wall -Wextra -Werror -O2 -fPIE -pie -pthread -Wl,-z,text \
    -I"$cache/src/ntoskrnl/include" -I"$cache/src/win32ss" \
    "$here/binding.c" "$here/call.S" "$here/fault.c" "$here/probe.c" "$work/executive/nt.o" \
    $(pkg-config --cflags --libs libffi) -o "$work/probe"
timeout 10 "$work/probe"
bash "$here/memory/test.sh" "$cache" "$work/memory"
bash "$here/cpu/test.sh" "$cache" "$work/cpu"
bash "$here/paging/test.sh" "$cache" "$work/paging"
bash "$here/roots/test.sh" "$cache" "$work/roots"
bash "$here/demand/test.sh" "$cache" "$work/demand"

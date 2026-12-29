#!/usr/bin/env bash
# Run a waveOut consumer natively against the real winmm.c and Wave.fs. Only
# KERNEL32 and the device are simulated (host/). No built DLL is needed.
set -euo pipefail
[[ $# == 0 ]] || { echo 'usage: check.sh' >&2; exit 2; }
if [[ $(uname -s) != Linux || $(uname -m) != x86_64 ]]; then
    echo 'warning: winmm consumer tests NOT RUN: they need native x86-64 Linux' >&2
    exit 77
fi
rbtc=${RBTC:-}
if [[ $rbtc == */* && $rbtc != /* ]]; then rbtc=$PWD/$rbtc; fi
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
export TMPDIR=$work
cd "$(dirname "$0")"
rbtc=${rbtc:-$PWD/../../../../../rbt-compiler-shared/rbtc/bin/Debug/net10.0/rbtc}

"$rbtc" --shared --no-heap --target x86_64-linux -o "$work/libwave.so" ../Wave.fs
"${CC:-cc}" -std=gnu23 -O1 -g -fsanitize=address -fshort-wchar -pthread -Wall -Wextra -Werror -Ihost \
    consumer.c host/kernel32.c ../winmm.c "$work/libwave.so" -Wl,-rpath,"$work" -lm -o "$work/consumer"
timeout -s KILL 120 "$work/consumer"

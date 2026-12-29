#!/usr/bin/env bash
# check.sh [wave|timers]: run a waveOut consumer, a timer consumer, or by default both,
# natively against the real winmm.c, timer.c and Wave.fs. Only KERNEL32 and the device
# are simulated (host/). No built DLL is needed.
set -euo pipefail
case $#:${1-} in
    0:) tests=(timers wave) ;;
    1:wave | 1:timers) tests=("$1") ;;
    *) echo 'usage: check.sh [wave|timers]' >&2; exit 2 ;;
esac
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
for test in "${tests[@]}"; do
    if [[ $test == wave ]]; then sources=(consumer.c); else sources=(timers.c ../timer.c); fi
    "${CC:-cc}" -std=gnu2x -O1 -g -fsanitize=address -fshort-wchar -pthread -Wall -Wextra -Werror -Ihost \
        "${sources[@]}" host/kernel32.c ../winmm.c "$work/libwave.so" -Wl,-rpath,"$work" -lm -o "$work/$test"
    timeout -s KILL 120 "$work/$test"
done

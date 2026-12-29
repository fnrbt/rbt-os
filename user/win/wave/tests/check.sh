#!/usr/bin/env bash
# check.sh [wave|timers|absent]: run a waveOut consumer, a timer consumer, a consumer of
# the absent waveIn and MCI devices, or by default all, natively against the real C
# sources and Wave.fs. Only KERNEL32 and the device are simulated (host/). No built DLL
# is needed.
set -euo pipefail
case $#:${1-} in
    0:) tests=(timers absent wave) ;;
    1:wave | 1:timers | 1:absent) tests=("$1") ;;
    *) echo 'usage: check.sh [wave|timers|absent]' >&2; exit 2 ;;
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
    case $test in
        wave) sources=(consumer.c) ;;
        timers) sources=(timers.c ../timer.c) ;;
        absent) sources=(absent.c ../wavein.c ../mci.c) ;;
    esac
    "${CC:-cc}" -std=gnu2x -O1 -g -fsanitize=address -fshort-wchar -pthread -Wall -Wextra -Werror -Ihost \
        "${sources[@]}" host/kernel32.c ../winmm.c "$work/libwave.so" -Wl,-rpath,"$work" -lm -o "$work/$test"
    timeout -s KILL 120 "$work/$test"
done

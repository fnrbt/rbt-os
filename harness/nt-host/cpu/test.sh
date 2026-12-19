#!/usr/bin/env bash
set -euo pipefail
ulimit -c 0
here=$(cd -- "$(dirname -- "$0")" && pwd)
cache=$(realpath -- "$1")
mkdir -p -- "$2"
work=$(realpath -- "$2")

if [[ $(uname -s)/$(uname -m) != Linux/x86_64 ]]; then
    printf '%s\n' 'cpu experiment requires Linux x86-64' >&2
    exit 1
fi

objects=()
for unit in ke/thrdschd.c ke/thrdobj.c ke/wait.c ke/queue.c ke/eventobj.c \
            ke/timerobj.c ke/dpc.c ke/clock.c ke/spinlock.c ke/amd64/stubs.c \
            ke/amd64/usercall.c ke/amd64/usercall_asm.S \
            ex/exintrin.c experiment.c; do
    bash "$here/../unit.sh" "$cache" "$work" "$here/platform.h" "$unit"
    objects+=("$work/$unit.o")
done
ld -r --gc-sections -u HostRun -u NtDelayExecution "${objects[@]}" -o "$work/kernel.o"
cc -O2 -Wall -Wextra -Werror -ffunction-sections -fPIE -pie -Wl,--gc-sections,-z,text \
    -I"$cache/src/ntoskrnl/include" -I"$cache/src/win32ss" \
    "$here/linux.c" "$here/../binding.c" "$here/../fault.c" "$here/../call.S" \
    "$work/kernel.o" $(pkg-config --cflags --libs libffi) -o "$work/dispatcher"
for mode in local protected; do
    timeout 5s "$work/dispatcher" "$mode"
done

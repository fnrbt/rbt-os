#!/usr/bin/env bash
set -euo pipefail
here=$(cd -- "$(dirname -- "$0")" && pwd)
cache=$(realpath -- "$1")
mkdir -p -- "$2"
work=$(realpath -- "$2")
export PATH="$cache/tools/usr/bin:$PATH"

# Use the pinned SDK's processor offsets. Remap its kernel shared-data alias
# at compile time; neither the executive services nor their callers change.
awk '/^(PcCurrentThread|PbCurrentThread|PbNumber|ThPreviousMode|UsSystemTime|StLowTime|StHigh1Time|StHigh2Time) = / {print "#define",$1,$3}' \
    "$cache/out/sdk/include/asm/ksamd64.inc" > "$work/layout.h"
echo '#define HOST_SHARED_DATA 0x7ffe0000ULL' >> "$work/layout.h"
cat > "$work/platform.h" <<'EOF'
#include <ntoskrnl.h>
#include "layout.h"
#undef KI_USER_SHARED_DATA
#define KI_USER_SHARED_DATA HOST_SHARED_DATA
EOF
objects=()
for unit in ex/time.c ex/harderr.c ex/sysinfo.c ke/clock.c ke/time.c; do
    bash "$here/../unit.sh" "$cache" "$work" "$work/platform.h" "$unit"
    objects+=("$work/$unit.o")
done
cc -std=c11 -O2 -Wall -Wextra -Werror -fPIE -pthread -I "$work" \
    -c "$here/host.c" -o "$work/host.o"
ld -r --gc-sections -u NtQuerySystemTime -u NtGetCurrentProcessorNumber -u NtQueryTimerResolution \
    -u executive_init -u executive_time "${objects[@]}" "$work/host.o" -o "$work/nt.o"

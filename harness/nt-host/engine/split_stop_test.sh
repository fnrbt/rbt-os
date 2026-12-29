#!/usr/bin/env bash
# Host regression test of how a stopped desktop client is charged and its faults handled:
# desktop_charge, desktop_charge_at and RbtSplitFault from split_desktop.inc and resolve
# from split.c, extracted as they stand and built both with RBT_NT_ASYNC and without.
# Needs only a C compiler: no engine build and no cache.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

# cut FILE FIRST LAST: the lines from the first match of FIRST up to the next match of
# LAST. Fails if either is gone, so that a moved function cannot drop out unnoticed.
cut_between() {
    awk -v first="$2" -v last="$3" '
        !on && !done && $0 ~ first { on = 1; print; next }
        on { print; if ($0 ~ last) { on = 0; done = 1 } }
        END { if (!done) { print "split_stop_test: not found: " first " .. " last > "/dev/stderr"; exit 1 } }' "$1"
}

{
    cut_between "$here/split.c" '^typedef struct [{]$' '^} SPLIT_FRAME;'
    cut_between "$here/split.c" '^enum [{] REASON_SYSCALL' '^$'
} > "$work/types.inc"
{
    cut_between "$here/split.c" '^#define FAULT_PRESENT' '^#define FAULT_USER'
    cut_between "$here/split.c" '^static NTSTATUS resolve[(]' '^}'
    cut_between "$here/split_desktop.inc" '^#define REASON_QUANTUM' '^#define TRAP_NO_TICKET'
    cut_between "$here/split_desktop.inc" '^static VOID desktop_charge[(]' '^}'
    cut_between "$here/split_desktop.inc" '^static VOID desktop_charge_at[(]' '^}'
    cut_between "$here/split_desktop.inc" '^/[*] In probe_fast[.]S, on the immutable page' '^#endif'
    cut_between "$here/split_desktop.inc" '^VOID NTAPI RbtSplitFault[(]' '^}'
} > "$work/production.inc"

for async in 0 1; do
    "${CC:-gcc}" -std=gnu11 -O1 -g -Wall -Wextra -Werror \
        -fsanitize=undefined -fno-sanitize-recover=all -DRBT_NT_ASYNC=$async \
        -I"$work" -o "$work/split_stop_test_$async" "$here/split_stop_test.c"
    "$work/split_stop_test_$async"
done

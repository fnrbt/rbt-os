#!/usr/bin/env bash
# Host regression test of the connected desktop's clock, pump and idle wait, over NT's
# own clock interrupt:
#   REACTOS_MODULE_CACHE=CACHE bash desktop_sched_test.sh
# The scheduler is extracted from boot.c as it stands, and the clock interrupt from the
# pinned ReactOS ke/time.c. Needs a C compiler and that one source: no engine build.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
if [[ -z ${REACTOS_MODULE_CACHE:-} ]]; then
    echo 'desktop_sched_test.sh: REACTOS_MODULE_CACHE must name the pinned module cache' >&2
    exit 2
fi
clock=$(realpath "$REACTOS_MODULE_CACHE")/src/ntoskrnl/ke/time.c
echo "ed9a83f52e22dec861972391364175de8859eaf84b1b2dbe5428e3efe93d4a37  $clock" | sha256sum -c --quiet
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

awk '
    /^LONG KiTickOffset;/ { on = 1 }
    on { print }
    END { if (!on) { print "desktop_sched_test: no KiTickOffset in time.c" > "/dev/stderr"; exit 1 } }
' "$clock" > "$work/nt_clock.inc"

# Everything from the clock's declaration up to phase one, but for the external program's
# events: from the first RBT_NT_EXTERNAL to the #endif that follows application_release.
awk '
    /^extern VOID FASTCALL KeUpdateSystemTime/ { on = 1 }
    on && /^VOID NTAPI RbtPhaseOne/ { done = 1; exit }
    !on { next }
    !omitted && /^#ifdef RBT_NT_EXTERNAL/ { skip = 1 }
    skip {
        if (/^static VOID application_release/) last = 1
        if (last && /^#endif/) { skip = 0; omitted = 1 }
        next
    }
    { print }
    END {
        if (!done || !omitted) {
            print "desktop_sched_test: scheduler boundaries not found in boot.c" > "/dev/stderr"
            exit 1
        }
    }
' "$here/boot.c" > "$work/scheduler.inc"

for async in 0 1; do
    # NT reads its 64-bit times through casts, as its own build allows.
    "${CC:-gcc}" -std=gnu11 -O2 -g -Wall -Wextra -Werror -fno-strict-aliasing \
        -DRBT_NT_EXTERNAL -DRBT_NT_ASYNC=$async \
        -I"$work" -o "$work/desktop_sched_test.$async" "$here/desktop_sched_test.c"
    "$work/desktop_sched_test.$async"
done

#!/usr/bin/env bash
# Host regression test of desktop GPU readback, app syscall 0x71000006, and of plain and
# deferred submissions, 0x71000002. The pieces under test are extracted from the sources as
# they stand: the executive's services from split_desktop.inc, split.c and rbtcap.c, then
# the host's and pager's from os/usermode.fs over the real user/render.fs, with their
# syscall metrics. The MODELED lines it prints compare synchronous and deferred frames on
# a simulated clock. Needs a C compiler and dotnet: no engine build and no cache.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/../../.." && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

# cut FILE FIRST LAST: the lines from the first match of FIRST up to the next match of
# LAST. Fails if either is gone, so that a moved function cannot drop out unnoticed.
cut_between() {
    awk -v first="$2" -v last="$3" '
        !on && !done && $0 ~ first { on = 1; print; next }
        on { print; if ($0 ~ last) { on = 0; done = 1 } }
        END { if (!done) { print "render_readback_test: not found: " first " .. " last > "/dev/stderr"; exit 1 } }' "$1"
}

{
    cut_between "$here/split.c" '^static BOOLEAN client_range' '^}'
    cut_between "$here/split.c" '^static BOOLEAN admit' '^}'
    cut_between "$here/rbtcap.c" '^#define RENDER_MIN_BYTES' '^#define RENDER_MAX_ROOT'
    cut_between "$here/rbtcap.c" '^typedef BOOLEAN .NTAPI .RL_RESOLVE_GPU' ';$'
    cut_between "$here/rbtcap.c" '^NTSTATUS NTAPI RbtDesktopRender' '^}'
    cut_between "$here/split_desktop.inc" '^#define DESKTOP_DOORBELL' '^#define READBACK_MOST'
    cut_between "$here/split_desktop.inc" '^static ULONG64 render_submit' '^}'
    cut_between "$here/split_desktop.inc" '^static ULONG64 NTAPI desktop_render' '^}'
    cut_between "$here/split_desktop.inc" '^static ULONG64 NTAPI desktop_readback' '^}'
    echo 'static PVOID select_service(ULONG service)'
    echo '{'
    echo '    switch (service) {'
    cut_between "$here/split_desktop.inc" '^    case DESKTOP_DOORBELL:' '^    }'
    echo '    return NULL;'
    echo '}'
} > "$work/production.inc"
# No address sanitizer: its shadow covers the fixed address of the GPU resolver.
"${CC:-gcc}" -std=gnu11 -O1 -g -Wall -Wextra -Werror \
    -fsanitize=undefined -fno-sanitize-recover=all \
    -I"$work" -o "$work/render_readback_test" "$here/render_readback_test.c"
"$work/render_readback_test"

um=$root/os/usermode.fs
{
    cat "$here/render_readback_doubles.fsx"
    # The real allocator's rounding, which the deferred budget charges.
    cut_between "$root/os/ipc.fs" '^let bufOrderOf ' '^$'
    echo 'module Render ='
    # Without moving lanes and the lane factory, which readback does not use.
    sed '1d; /^let move /,/^$/d; /^\/\/ ---- factory/,$d; s/^/    /' "$root/user/render.fs"
    {
        cut_between "$um" '^let private engineExtended ' '^    .index >= 10 '
        cut_between "$um" '^let private appRenderCall ' '^let private readbackMaxOutput '
        cut_between "$um" '^let private appParkCall ' '^let private legacyDoorbellCall '
        cut_between "$um" '^type private EngineThread =' '^$'
        cut_between "$um" '^type private AppMode ' '^$'
        cut_between "$um" '^type private NtExecMetrics =' '^    if due then metricsReport '
        cut_between "$um" '^type private EngineApp =' '^$'
        cut_between "$um" '^type private EngineApps =' '^$'
        cut_between "$um" '^let private windowIndex ' '^$'
        cut_between "$um" '^let private appAddress ' '^$'
        cat <<'FS'
let appCreate (_: UserProcess.DelegatedSupervisor) (_: KPtr) (_: NtExecMetrics option) : EngineApp option =
    failwith "a render call created an application"
let appAlias (_: EngineApp) (_: bool) = ()
let appCloseLink (_: UserProcess.DelegatedChild) (_: RingLink.End) (_: RingLink.End) = ()
// The fields of the worker's record that counting its parks uses.
type EngineAsync = { AsyncPage: KPtr; AsyncApp: EngineApp option; mutable AsyncParksSeen: int64 }

FS
        cut_between "$um" '^let private appRetire ' '^$'
        cut_between "$um" '^let private appDestroy ' '^$'
        cut_between "$um" '^let private appFor ' '^$'
        cut_between "$um" '^let private appCountStop ' '^$'
        cut_between "$um" '^let private appByTicket ' '^$'
        cut_between "$um" '^let private appServiceStop ' '^$'
        cut_between "$um" '^let private appSerial ' '^$'
        cut_between "$um" '^let private appMetricsOf ' '^$'
        cut_between "$um" '^let private asyncParkCalls ' '^let private asyncTimerSlices '
        cut_between "$um" '^let private asyncCountParks ' '^$'
        cut_between "$um" '^let private renderCall ' '^$'
        cut_between "$um" '^let private componentLeaf ' '^$'
        cut_between "$um" '^let private childPage ' '^$'
        cut_between "$um" '^let private childBufferValid ' '^$'
        cut_between "$um" '^let private childRangeWritable ' '^$'
        cut_between "$um" '^let private renderSnapshot ' '^$'
        cut_between "$um" '^let private renderPause ' '^$'
        cut_between "$um" '^let private renderDrain ' '^$'
        cut_between "$um" '^let private renderDefer ' '^$'
        cut_between "$um" '^let private renderRun ' '^$'
        cut_between "$um" '^let private renderPresent ' '^$'
        cut_between "$um" '^let private readbackPublish ' '^$'
        cut_between "$um" '^let private renderReadback ' '^$'
        cat <<'FS'
// The state of serveEngine that its local functions close over.
type EngineSpace = { Token: int; Tables: KPtr; Delegation: int64 }
let spaces : EngineSpace option[] = Array.create 3 None
let renders : Render.Deferred option[] = Array.create 3 None
let exited : int[] = Array.zeroCreate 3
let mutable active = 0
let mutable screen : DesktopScreen option = Some { Client = 1 }
let target = 1
let renderPage = page ()
FS
        cut_between "$um" '^    let find token =' '^        i$' | sed 's/^    //'
        cut_between "$um" '^    let detachRender ' '^        [|] _ -> [(][)]' | sed 's/^    //'
        cut_between "$um" '^    let liveSpace ' '^            [|] _ -> None' | sed 's/^    //'
        cut_between "$um" '^    let submitRender ' '^        [|] _ -> false' | sed 's/^    //'
    } | sed 's/^let private /let /; s/^type private /type /'
    cat "$here/render_readback_test.fsx"
} > "$work/readback.fsx"
TMPDIR=$work dotnet fsi --nologo --quiet --warnaserror+:25 "$work/readback.fsx"

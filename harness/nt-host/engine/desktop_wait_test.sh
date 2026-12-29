#!/usr/bin/env bash
# Host test of the desktop wait trace (opt/fsc/nt-wait-profile): its spans, its categories
# and its records. The code under test is extracted from os/usermode.fs as it stands, and
# runs on a simulated clock. With --trace, it prints only a small trace that this code
# wrote, as a fixture for analyzers. Needs only dotnet.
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
        END { if (!done) { print "desktop_wait_test: not found: " first " .. " last > "/dev/stderr"; exit 1 } }' "$1"
}

um=$root/os/usermode.fs
{
    cat <<'FS'
// Doubles: memory, the TSC, the scheduler, ring 3, the pager and the console.
[<Measure>] type bytes
[<Measure>] type kva
[<Measure>] type userva
[<Measure>] type tsc
type KPtr = int64<kva>
type UserVa = int64<userva>
let kptrNull = 0L<kva>
let memory = Array.zeroCreate<byte> 16384
let kRd64 (p: KPtr) (off: int<bytes>) = System.BitConverter.ToInt64(memory, int p + int off)
let kWr64 (p: KPtr) (off: int<bytes>) (value: int64) = System.BitConverter.GetBytes(value).CopyTo(memory, int p + int off)

/// The TSC, which costs step per read, and what has been read.
let mutable now = 0L
let mutable step = 0L
let mutable reads = 0
let spend ticks = now <- now + ticks
let cycles () : int64<tsc> =
    reads <- reads + 1
    spend step
    now * 1L<tsc>
let tscPerUs = 3

let mutable pid = 5
let selfPid () = pid
let mutable snapshots = 0
let mutable dispatches = 40L
/// Time that this proc did not run.
let mutable away = 0L
type ProcSchedStats = { Dispatches: int64; RunTicks: int64<tsc> }
let rtProcSchedSnapshot (p: int) : ProcSchedStats =
    if p <> pid then failwith "sampled another proc"
    snapshots <- snapshots + 1
    { Dispatches = dispatches; RunTicks = (now - away) * 1L<tsc> }

// The console as in os/base.fs: a line buffer that is split when full, and a serial queue
// that replaces what does not fit with a marker. The serial worker sends when the host
// yields. There is no lock, queue state or wait here, so a report that uses one of those
// does not compile.
let lineCap = 248
let queueCap = 65536
let gap = "\r\n[UART] dropped output\r\n"
let wire = System.Text.StringBuilder()
let line = System.Text.StringBuilder()
let mutable queued = 0
let mutable peak = 0
let mutable splits = 0
let mutable dropping = false
/// What the serial worker sends per yield.
let mutable drained = 512
let commit () =
    let whole = line.Length + gap.Length <= queueCap - queued
    let text = if whole then line.ToString() elif dropping then "" else gap
    dropping <- not whole
    wire.Append(text) |> ignore
    queued <- queued + text.Length
    peak <- max peak queued
    line.Clear() |> ignore
let putc (c: char) =
    line.Append(c) |> ignore
    if c = '\n' then commit ()
    elif line.Length >= lineCap then
        splits <- splits + 1
        commit ()
let putS (text: string) = String.iter putc text
let putdU (value: int64) = putS (string value)
let nl () = putS "\r\n"

let mutable yieldCost = 0L
let mutable yields = 0
let yield_ () =
    if line.Length > 0 then failwith "yielded inside a record"
    yields <- yields + 1
    queued <- queued - min drained queued
    spend yieldCost
    away <- away + yieldCost
    dispatches <- dispatches + 1L

type Ring3Gate = { Ring3State: KPtr }
let mutable execCost = 0L
let mutable execReason = 1
let umResumeWithTls (_: Ring3Gate) (_: KPtr) (_: UserVa) (_: UserVa) (_: int64<tsc>) : int =
    spend execCost
    execReason
type UmCall = { Port: int }
let mutable callCost = 0L
let umCall (_: UmCall) (word: int64) : int64 =
    spend callCost
    word + 1L
type EngineApp = { Name: string }
let mutable prepCost = 0L
let appPrepare (_: EngineApp) (_: int64) = spend prepCost
let mutable syncCost = 0L
let addressSpaceCurrent () = 0L
let kvaOfPaddr (p: int64) : KPtr = p * 1L<kva>
let umSyncSupervisorMappings (_: KPtr) (_: KPtr) = spend syncCost

FS
    {
        cut_between "$um" '^type private AppMode ' '^$'
        cut_between "$um" '^let private metricsItem ' '^$'
        cut_between "$um" '^// ---- desktop wait attribution ' '^let rec umNativeHostLoop ' | sed '$d'
    } | sed 's/^let private /let /; s/^type private /type /'
    cat "$here/desktop_wait_test.fsx"
} > "$work/wait.fsx"
TMPDIR=$work timeout 300 dotnet fsi --nologo --quiet "$work/wait.fsx" "$@"

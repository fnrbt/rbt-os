#!/usr/bin/env bash
# Host test of a synchronous desktop client's slices: its budget, its clock page and the
# record of its stops. The code under test is extracted from os/usermode.fs and os/time.fs
# as it stands, and runs over the real os/user_process.fs. Needs only dotnet.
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
        END { if (!done) { print "desktop_slice_test: not found: " first " .. " last > "/dev/stderr"; exit 1 } }' "$1"
}

um=$root/os/usermode.fs
time=$root/os/time.fs
{
    echo "#load \"$root/os/user_process.fs\""
    cat <<'FS'
// Doubles: memory, page tables, the TSC and ring 3.
[<Measure>] type bytes
[<Measure>] type kva
[<Measure>] type paddr
[<Measure>] type userva
[<Measure>] type us
[<Measure>] type ms
[<Measure>] type tsc
type KPtr = int64<kva>
type PAddr = int64<paddr>
type UserVa = int64<userva>
let kptrNull = 0L<kva>
let memory = Array.zeroCreate<byte> (8 <<< 20)
let kAdd (p: KPtr) (off: int<bytes>) : KPtr = p + int64 off * 1L<kva>
let at p off = int (kAdd p off)
let kRd64 p off = System.BitConverter.ToInt64(memory, at p off)
let kRd32 p off = System.BitConverter.ToInt32(memory, at p off)
let kWr64 p off (value: int64) = System.BitConverter.GetBytes(value).CopyTo(memory, at p off)
let kWr32 p off (value: int) = System.BitConverter.GetBytes(value).CopyTo(memory, at p off)
let kCopy (dst: KPtr) (src: KPtr) (n: int<bytes>) = System.Array.Copy(memory, int src, memory, int dst, int n)
let paddrOf (raw: int64) : PAddr = raw * 1L<paddr>
let kvaOfPaddr (p: PAddr) : KPtr = int64 p * 1L<kva>
let spinLockK (_: KPtr) = ()
let spinUnlockK (_: KPtr) = ()
let mutable nextPage = 4096L<kva>
/// A zeroed page, never next to another one.
let page () : KPtr =
    let fresh = nextPage
    nextPage <- nextPage + 8192L<kva>
    fresh

let umPageAddressMask = 0x000FFFFFFFFFF000L
let umNx = 1L <<< 63
let umLoan = 0x200L
let umUserWindowBase = 0x8000000000L<userva>
let leaves = System.Collections.Generic.Dictionary<struct (KPtr * int64), KPtr>()
let umLeafSlot (root: KPtr) (va: UserVa) : KPtr =
    match leaves.TryGetValue(struct (root, int64 va &&& ~~~4095L)) with
    | true, slot -> slot
    | _ -> kptrNull
let mapFrame root (va: int64) (frame: KPtr) flags =
    let slot = page ()
    leaves.[struct (root, va &&& ~~~4095L)] <- slot
    kWr64 slot 0<bytes> (int64 frame ||| flags)

let mutable lyrTimeTscPerUs = 3L
let mutable lyrTimeTsc0 = 1000L
let mutable counter = 1000L
let rdtsc () = counter
let lyrTimePanic () : unit = failwith "the clock has no rate"
let usToMsFloor (t: int64<us>) : int64<ms> = int64 t / 1000L * 1L<ms>
let msToUs (t: int64<ms>) : int64<us> = int64 t * 1000L * 1L<us>
let mutable cpu = 0
let cpuIndex () = cpu
let mutable cr4 = 0L
let hwReadCr4 () = cr4

type Ring3Gate = { Ring3State: KPtr }
type UmHost = { State: KPtr; Gate: Ring3Gate }
type NtAppMetrics = int
module RingLink =
    type End = int
/// The client: runs for at most the given time and returns why it stopped.
let mutable client : int64<tsc> -> int = fun _ -> failwith "nothing to run"
let mutable slices = 0
let umSupervisedSlice (_: Ring3Gate) (_: KPtr) (_: KPtr) (_: UserVa) (remaining: int64<tsc>) : int =
    slices <- slices + 1
    client remaining
/// The register pages, which os/user_process.fs has only in the kernel.
let states = System.Collections.Generic.Dictionary<UserProcess.DelegatedThread, KPtr>(HashIdentity.Reference)
let delegatedThreadState (thread: UserProcess.DelegatedThread) : KPtr = states.[thread]
/// Whether the pager supplies the page of an image fault.
let mutable pager : unit -> bool = fun () -> false

FS
    {
        cut_between "$time" '^let lyrTimeRate ' '^        if r > 0L<us> then r else'
        cut_between "$time" '^let cycles ' '^let usToCycles '
        cut_between "$um" '^let private umNativeFaultOff ' '^let private faultError '
        cut_between "$um" '^let private appLinkVa ' '^let private appThreadLimit '
        cut_between "$um" '^type private EngineThread =' '^$'
        cut_between "$um" '^type private AppMode ' '^$'
        cut_between "$um" '^type private EngineApp =' '^$'
        cat <<'FS'
let appAlias (_: EngineApp) (_: bool) = ()
let appCountStop (_: EngineApp) (_: EngineThread) (_: int) = ()
let retryAppImage (_: UmHost) (_: EngineApp) (_: UserVa) (_: int64) = pager ()

FS
        cut_between "$um" '^let private windowIndex ' '^$'
        cut_between "$um" '^let private clockSequenceOff ' '^            kWr32 clock clockVersionOff clockVersion$'
        cut_between "$um" '^let private appRetire ' '^$'
        cut_between "$um" '^let private appFrameAt ' '^$'
        cut_between "$um" '^let private appNextTicket ' '^$'
        cut_between "$um" '^let private appStopped ' '^$'
        cut_between "$um" '^let private appImageFault ' '^$'
        cut_between "$um" '^type private AppRun =' '^    over$'
    } | sed 's/^let private /let /; s/^type private /type /; s/UserProcess\.delegatedThreadState/delegatedThreadState/g'
    cat "$here/desktop_slice_test.fsx"
} > "$work/slice.fsx"
TMPDIR=$work timeout 300 dotnet fsi --nologo --quiet --define:HOST_TEST "$work/slice.fsx"

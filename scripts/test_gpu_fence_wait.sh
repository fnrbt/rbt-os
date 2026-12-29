#!/usr/bin/env bash
# Run the virtio-gpu command wait over a host used ring, virtual clock and IRQ.
set -eu
cd "$(dirname "$0")/.."
testfile=$(mktemp --suffix=.fsx)
trap 'rm -f "$testfile"' EXIT
{
cat <<'FS'
[<Measure>] type bytes
[<Measure>] type ms
[<Measure>] type irqwait
type KPtr = int
type MmioBase = int64
type Event = WaitIrq of int<irqwait>
let check condition msg = if not condition then failwith msg
let memory = Array.zeroCreate<byte> (24 * 4096)
let kptrNull = 0
let mmioOf (a: int64) : MmioBase = a
let kAdd (p: KPtr) (off: int<bytes>) : KPtr = p + int off
let kRd16 p off = int (System.BitConverter.ToUInt16(memory, kAdd p off))
let kRd32 p off = System.BitConverter.ToInt32(memory, kAdd p off)
let kRd64 p off = System.BitConverter.ToInt64(memory, kAdd p off)
let kRdPtr p off : KPtr = int (kRd64 p off)
let kWr16 p off (value: int) = System.BitConverter.GetBytes(uint16 value).CopyTo(memory, kAdd p off)
let kWr32 p off (value: int) = System.BitConverter.GetBytes(value).CopyTo(memory, kAdd p off)
let kWr64 p off (value: int64) = System.BitConverter.GetBytes(value).CopyTo(memory, kAdd p off)
let dmaRmb () = ()
let putS (_: string) = ()
let putd (_: int) = ()
let putx32 (_: int) = ()
let nl () = ()
let mutable now = 0L // microseconds
let deadlineNever = System.Int64.MaxValue
let deadlineInMs (d: int64<ms>) = now + int64 d * 1000L
let deadlinePassed (d: int64) = d <> deadlineNever && now >= d
let deadlineEarliest (a: int64) (b: int64) = min a b
let mutable pid = 1
let getMyPid () = pid
module V =
FS
sed -n '/^let complete /s/^/    /p' lib/protocols/VirtioGpuWire.fs
echo 'module D ='
sed -n '/^let completed /,/^$/s/^/    /p' lib/driver/Device.fs
sed -n '/^let vqDescNextOff /p; /^let vqUsedElemOff /p; /^let vqCtxStride /,/^let vqfLastLen /p
/^let vqCtxK /,/^let vqSetI /p; /^let vqFreeDescQ /,/^$/p; /^let mutable vqLastUsedLen /,/^\/\/ ====/p' drivers/virtio/virtio.fs
sed -nE '/^let (mutable )?(private )?(vgpuCommon|vgpuNotify|vgpuNotifyMul|vgpuQI|vgpuCmdRespOff|vgpuCmdBuf|vgpuControlLive|vgpuVirgl|vgpuUsesVirgl|vgpuFenceId|vgpuCommandWake|vgpuHead|vgpuTail|vgpuExpires|vgpuOk|vgpuEntry)\b/p
/^let private vgpuFault /,/^$/p' drivers/graphics/VirtioHost.fs
cat <<'FS'
let vgpuCall key status = if key = V.complete && status = vgpuOk then 1 else 0
let wake = 9<irqwait>
let usedRing = 22 * 4096
let mutable wakes : (int64 * bool) list = [] // time, and whether the command finishes
let mutable waits = 0
let mutable fenceNotify = 0 // the extra notification that finds the fence done; 0 = none
let notified = ResizeArray<int64>()

// The device answers the outstanding command and publishes its descriptor.
let finishCommand () =
    let reply = kAdd vgpuCmdBuf vgpuCmdRespOff
    kWr32 reply 0<bytes> vgpuOk
    kWr32 reply 4<bytes> (kRd32 vgpuCmdBuf 4<bytes>)
    kWr64 reply 8<bytes> (kRd64 vgpuCmdBuf 8<bytes>)
    kWr32 reply 16<bytes> (kRd32 vgpuCmdBuf 16<bytes>)
    kWr32 usedRing 4<bytes> vgpuHead
    kWr32 usedRing 8<bytes> 24
    kWr16 usedRing 2<bytes> 1
let deliver limit =
    match wakes with
    | (at, finishes) :: rest when at <= limit ->
        now <- max now at
        wakes <- rest
        if finishes then finishCommand ()
        true
    | _ -> false
let syncUntil event limit =
    waits <- waits + 1
    check (event = WaitIrq wake) "waited for another owner's interrupt"
    check (limit <= vgpuExpires) "interrupt wait outlives the command deadline"
    check (waits <= 16) "interrupt wait is spinning"
    if deliver limit then 1
    else
        now <- max now limit
        0
let cpuPause () =
    now <- now + 100L
    deliver now |> ignore
let vqNotifyModernM (_: MmioBase) (_: MmioBase) (_: int) queue =
    check (queue = 0) "notified the wrong queue"
    notified.Add now
    if notified.Count = fenceNotify then wakes <- [now + 50L, true]
FS
sed -n '/^let private vgpuFinish /,/^let private vgpuCmd /{ /^let private vgpuCmd /!p; }' drivers/graphics/VirtioHost.fs
cat <<'FS'
let t0 = 7000L
// One posted command; notifications counted from here are extra ones.
let post virgl flags =
    System.Array.Clear(memory, 0, memory.Length)
    now <- t0
    wakes <- []
    waits <- 0
    fenceNotify <- 0
    notified.Clear()
    pid <- 1
    vgpuCommandWake <- wake
    vgpuControlLive <- true
    vgpuVirgl <- virgl
    vgpuCmdBuf <- 4096
    vgpuFenceId <- 42L
    vgpuHead <- 3
    vgpuTail <- 4
    kWr32 vgpuCmdBuf 0<bytes> 0x207
    kWr32 vgpuCmdBuf 4<bytes> flags
    kWr64 vgpuCmdBuf 8<bytes> vgpuFenceId
    kWr32 vgpuCmdBuf 16<bytes> 1
    vqCtxBase <- 20 * 4096
    vqSetI vgpuQI vqfDescBase (21 * 4096)
    vqSetI vgpuQI vqfUsedBase usedRing
    vqSetI vgpuQI vqfSize 8
    vqSetI vgpuQI vqfFreeHead 0xFFFF
    vgpuExpires <- deadlineInMs 2000L<ms>
let wait () = vgpuWait 24<bytes>
let succeeds name =
    check (wait () = 0x1100 && vgpuControlLive && vgpuHead = -1) (name + ": command did not complete")
let quiet name = check (notified.Count = 0) (name + ": unexpected extra notification")

post true 1
wakes <- [t0 + 200L, false]
fenceNotify <- 1
succeeds "notified fence"
check (notified.Count = 1 && notified.[0] >= t0 + 1000L && notified.[0] < t0 + 2000L) "first nudge is not about 1 ms after the wait began"
check (now < t0 + 2000L) "serviced fence was not reaped promptly"

post true 1
fenceNotify <- 2
succeeds "slower fence"
check (notified.Count = 2 && now < t0 + 10000L) "second nudge did not beat the device's 10 ms timer"

post true 1
wakes <- [t0 + 500L, true]
succeeds "early completion"
quiet "early completion"

post true 1
finishCommand ()
succeeds "already complete"
quiet "already complete"
check (waits = 0) "waited for a completed command"

// A silent device fails at its original deadline, whatever the nudges do.
for budget in [500L; 1500L; 2000000L] do
    post true 1
    let expires = t0 + budget
    vgpuExpires <- expires
    check (wait () = 0 && not vgpuControlLive) "silent device did not fail"
    check (now = expires && vgpuExpires = expires) "timeout moved"
    check (notified.Count <= 2 && Seq.forall (fun at -> at < expires) notified) "too many or late notifications"
    check (vgpuHead = 3) "timeout recycled a device-owned descriptor"

post true 1
kWr16 usedRing 0<bytes> 1 // VIRTQ_USED_F_NO_NOTIFY
wakes <- [t0 + 11000L, true]
succeeds "NO_NOTIFY"
quiet "NO_NOTIFY"

for name, virgl, flags in ["unfenced", true, 0; "2D fence", false, 1; "Venus fence", true, 3] do
    post virgl flags
    wakes <- [t0 + 11000L, true]
    succeeds name
    quiet name

for name, bootPid, bootWake in ["boot process", 0, wake; "no command interrupt", 1, 0<irqwait>] do
    post true 1
    pid <- bootPid
    vgpuCommandWake <- bootWake
    wakes <- [t0 + 11000L, true]
    succeeds name
    quiet name
    check (waits = 0) (name + ": slept on an interrupt")
printfn "PASS: fence nudges, early completion, bounded timeout, NO_NOTIFY and unaffected paths"
FS
} > "$testfile"
dotnet fsi --exec "$testfile"

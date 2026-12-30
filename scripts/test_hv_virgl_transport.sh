#!/usr/bin/env bash
# Drive the real virtio-mmio transport over host memory, as a guest GPU driver does:
# register reads and writes in, worker messages out. No VM or GPU is needed.
set -euo pipefail
cd "$(dirname "$0")/.."
testfile=$(mktemp --suffix=.fsx)
trap 'rm -f "$testfile"' EXIT
{
cat <<'FS'
open System
open System.Collections.Generic
[<Measure>] type bytes
[<Measure>] type ms
FS
sed -n '/^let VM_PAGES = /p; /^let private VM_RAM_AUTH = /p; /^let VM_STATE = /p; /^let VM_VIRTIO = /p' \
    services/virtualization/hv_dev.fs
sed -n '/^let RING_CLOSED = /p; /^let NOT_READY = /p' os/ipc.fs
sed -n '/^let hvM32 = /p' os/vmx.fs
cat <<'FS'
let unexpected (name: string) : 'a = failwithf "unexpected service call: %s" name

// One VM block of its real size, then the messages. Only the block and the payload of
// a live message may be touched, so a write past either end fails.
type KPtr = int
let vm : KPtr = 0x10000
let vmBytes = VM_PAGES * 4096
let messageBase = vm + vmBytes + 4096
let messageStride = 256
let messageLimit = 64
let memory = Array.zeroCreate<byte> (messageBase + messageStride * messageLimit)
let messages = Dictionary<int, struct (KPtr * int)>()
let at (p: KPtr) (off: int<bytes>) (size: int) =
    let first = int64 p + int64 off
    let inside (start: KPtr) (length: int) =
        size >= 0 && first >= int64 start && first + int64 size <= int64 start + int64 length
    if not (inside vm vmBytes || messages.Values |> Seq.exists (fun (struct (start, length)) -> inside start length)) then
        failwithf "access of %d bytes at 0x%X is outside the VM block and every live message" size first
    int first
let kptrNull : KPtr = 0
let kIsNull (p: KPtr) = p = 0
let kAdd (p: KPtr) (off: int<bytes>) : KPtr = p + int off
let kZero (p: KPtr) (n: int<bytes>) = Array.Clear(memory, at p 0<bytes> (int n), int n)
let kRd8 (p: KPtr) (off: int<bytes>) = int memory.[at p off 1]
let kRd16 (p: KPtr) (off: int<bytes>) = int (BitConverter.ToUInt16(memory, at p off 2))
let kRd32 (p: KPtr) (off: int<bytes>) = BitConverter.ToInt32(memory, at p off 4)
let kRd64 (p: KPtr) (off: int<bytes>) = BitConverter.ToInt64(memory, at p off 8)
let kWr8 (p: KPtr) (off: int<bytes>) (value: int) = memory.[at p off 1] <- byte value
let kWr16 (p: KPtr) (off: int<bytes>) (value: int) = BitConverter.GetBytes(uint16 value).CopyTo(memory, at p off 2)
let kWr32 (p: KPtr) (off: int<bytes>) (value: int) = BitConverter.GetBytes(value).CopyTo(memory, at p off 4)
let kWr64 (p: KPtr) (off: int<bytes>) (value: int64) = BitConverter.GetBytes(value).CopyTo(memory, at p off 8)

// Scoped messages: zeroed, never reused, and gone once released.
let mutable allocated = 0
let msgAllocScoped (size: int) =
    if size <= 0 || size > messageStride || allocated = messageLimit then failwithf "message allocation of %d bytes" size
    let handle = 0x10001 + allocated
    messages.Add(handle, struct (messageBase + allocated * messageStride, size))
    allocated <- allocated + 1
    handle
let msgPayloadK (m: int) : KPtr =
    let struct (start, _) = messages.[m]
    start
let msgSize (m: int) =
    let struct (_, size) = messages.[m]
    size
let msgWriteI64 (m: int) (off: int) (value: int) = kWr64 (msgPayloadK m) (off * 1<bytes>) (int64 value)
let msgRelease (m: int) = if not (messages.Remove m) then failwithf "message 0x%X released twice" m
let msgGeneration () = 0L

// Like the kernel's rings, one slot always stays empty.
let ringSlots = 16
let rings = Dictionary<int, Queue<int>>()
let ringCreate () =
    let ring = rings.Count + 1
    rings.Add(ring, Queue<int>())
    ring
let ringCapacity (ring: int) = if rings.ContainsKey ring then ringSlots else failwithf "unknown ring %d" ring
let ringUsed (ring: int) = rings.[ring].Count
let ringTryWriteWake (ring: int) (value: int) =
    if ringUsed ring = ringCapacity ring - 1 then 0
    else
        rings.[ring].Enqueue value
        1
let ringTryRead (ring: int) = if ringUsed ring = 0 then NOT_READY else rings.[ring].Dequeue()

type Event =
    | Recv of int
    | RingReadable of int
    | Send of int * int
    | MessagesChanged of int64
    | RingWritable of int
    | Never
    | Choose of Event * Event
    | Wrap of Event * (int -> int)
let rec trySync event =
    match event with
    | Recv ring -> ringTryRead ring
    | RingReadable ring -> if ringUsed ring > 0 then 1 else NOT_READY
    | Send (ring, value) -> if ringTryWriteWake ring value = 1 then value else NOT_READY
    | RingWritable ring -> if ringUsed ring < ringCapacity ring - 1 then 1 else NOT_READY
    | Choose (a, b) ->
        let r = trySync a
        if r <> NOT_READY then r else trySync b
    | Wrap (inner, f) ->
        let r = trySync inner
        if r <> NOT_READY then f r else NOT_READY
    | Never -> NOT_READY
    | MessagesChanged _ -> unexpected "MessagesChanged"
// Time stands still. A wait gives the workers one turn, and must then succeed.
type Deadline = int64
let deadlineInMs (_: int64<ms>) : Deadline = 0L
let deadlinePassed (_: Deadline) = false
let mutable workers : unit -> unit = fun () -> unexpected "a wait before any worker exists"
let syncUntil event (_: Deadline) =
    let r = trySync event
    if r <> NOT_READY then r
    else
        workers ()
        let r = trySync event
        if r = NOT_READY then failwith "the transport would wait forever"
        r

// Nothing here raises an interrupt, formats text or reports a failure.
let vIoapicPulse (_: KPtr) (_: int) : unit = unexpected "vIoapicPulse"
let strByteLen (_: string) : int<bytes> = unexpected "strByteLen"
let strCopyBytes (_: string) (_: KPtr) (_: int<bytes>) : int<bytes> = unexpected "strCopyBytes"
let strCharUnchecked (_: string) (_: int) : int = unexpected "strCharUnchecked"
let putS (text: string) : unit = failwithf "the transport reported: %s" text
let putd (_: int) : unit = unexpected "putd"
let putx (_: int) : unit = unexpected "putx"
let nl () : unit = unexpected "nl"
let bufMe () = 7
FS
# The real ring words, DMA types and ticket lookup.
sed -n -e '/^let hvRingPack /p; /^let hvRingUnpack /,/^$/p' \
    -e '/^\[<Measure>\] type guestpa$/,/^let hvGuestDmaWriteView /{ /^let hvGuestDmaWriteView /!p; }' \
    -e '/^let hvGuestDmaWriteView /,/^$/p' \
    -e '/^let private vmDmaSlotCount = /p; /^let private vmDmaGrants = /p; /^let private vmDmaStop = /p' \
    -e '/^let private vmRamOwner /,/^$/p; /^let hvGuestMemPublish /,/^$/p; /^let hvGuestDmaForSlot /,/^$/p' \
    services/virtualization/hv_dev.fs
# The whole transport, up to the workers' queue code.
sed -n '/^let VIO_SLOT = /,/^let BQ_SIZE = /{ /^let BQ_SIZE = /!p; }' services/virtualization/hv_virtio.fs
cat <<'FS'
let expect want got what = if got <> want then failwithf "%s:\n  got  %A\n  want %A" what got want

// What a worker receives, in order. A setup is every 64-bit word of its message:
// queue, size, descriptors, available, used, DMA ticket, accepted features.
type Traffic =
    | Setup of int64 list
    | Notify of int
    | Reset
type Device = { Slot: int; Down: int; Up: int; Ticket: int64; Seen: List<Traffic> }
let devices = List<Device>()
workers <- fun () ->
    for d in devices do
        while ringUsed d.Down > 0 do
            let x = ringTryRead d.Down
            let m = hvRingUnpack x
            if m <> 0 then
                let size = msgSize m
                if size % 8 <> 0 then failwithf "setup message of %d bytes" size
                d.Seen.Add(Setup [ for i in 0 .. size / 8 - 1 -> kRd64 (msgPayloadK m) (i * 8<bytes>) ])
                msgRelease m
            elif x = VIO_CODE_RESET then
                d.Seen.Add Reset
                if ringTryWriteWake d.Up (VIO_CODE_RESET_DONE ||| d.Slot) <> 1 then failwith "reply ring is full"
            elif x &&& 0xF000 = VIO_CODE_NOTIFY then d.Seen.Add(Notify (x &&& 0xFFF))
            else failwithf "unexpected worker command 0x%X" x

if not (hvGuestMemPublish vm) then failwith "the VM block has another owner"
let attach slot device queues features ticket =
    let d = { Slot = slot; Down = ringCreate (); Up = ringCreate (); Ticket = ticket; Seen = List<Traffic>() }
    vioAdd vm slot device (slot + 5) queues features d.Down d.Up
    kWr64 vm (vmDmaGrants + slot * 8<bytes>) ticket
    devices.Add d
    d
// One turn of the VMM loop, then what this device's worker got since the last look.
let received d =
    match vioFlush vm with
    | Never -> ()
    | _ -> failwith "the transport left work unsent"
    workers ()
    let seen = List.ofSeq d.Seen
    d.Seen.Clear()
    seen

// ---- the guest driver: virtio-mmio registers only ----
let read d off = vioMmioRead vm d.Slot off
let write d off (value: int64) = vioMmioWrite vm d.Slot off value
let status d = read d 0x070
let offered d =
    let word (select: int64) =
        write d 0x014 select
        read d 0x010
    let low = word 0L
    low ||| (word 1L <<< 32)
let writeWords d words =
    for select, value in words do
        write d 0x024 select
        write d 0x020 value
let writeFeatures d (features: int64) =
    writeWords d [ 0L, features &&& 0xFFFFFFFFL; 1L, (features >>> 32) &&& 0xFFFFFFFFL ]
let startDriver d =
    write d 0x070 1L
    write d 0x070 3L
let negotiate d features =
    startDriver d
    writeFeatures d features
    write d 0x070 11L
let queueReady d queue =
    write d 0x030 queue
    read d 0x044
let write64 d off (value: int64) =
    write d off (value &&& 0xFFFFFFFFL)
    write d (off + 4) ((value >>> 32) &&& 0xFFFFFFFFL)
let enableQueue d queue (size: int64, descriptors: int64, available: int64, used: int64) =
    write d 0x030 queue
    write d 0x038 size
    write64 d 0x080 descriptors
    write64 d 0x090 available
    write64 d 0x0A0 used
    write d 0x044 1L
let reset d what =
    write d 0x070 0L
    expect [ Reset ] (received d) (what + ": worker traffic at reset")
    expect 0L (status d) (what + ": status after reset")
    expect 0L (queueReady d 0L) (what + ": queue 0 after reset")
let setup d queue (size, descriptors, available, used) features =
    Setup [ queue; size; descriptors; available; used; d.Ticket; features ]

// Every field differs from every other, in both halves of each address.
let control = 64L, 0x0000000111111000L, 0x0000000222222200L, 0x0000000333333300L
let cursor = 16L, 0x0000000444444000L, 0x0000000555555500L, 0x0000000666666600L
let again = 128L, 0x0000000777777000L, 0x0000000888888800L, 0x0000000999999900L
let VERSION_1 = 0x100000000L

let gpu = attach 2 16 2 3L 0x0000002B00000015L
let legacy = attach 3 16 2 2L 0x0000003C00000016L
let block = attach 4 2 1 1L 0x0000004D00000017L

// ---- an accelerated GPU ----
expect 0x100000003L (offered gpu) "accelerated GPU offer"
for name, words in
    [ "bit 2", [ 0L, 7L; 1L, 1L ]
      "bit 31", [ 0L, 0x80000003L; 1L, 1L ]
      "bit 33", [ 0L, 3L; 1L, 3L ]
      "bit 63", [ 0L, 3L; 1L, 0x80000001L ]
      "no VERSION_1", [ 0L, 3L; 1L, 0L ]
      "VERSION_1 without VIRGL", [ 0L, 2L; 1L, 1L ]
      "VERSION_1 in word 2", [ 0L, 3L; 2L, 1L ]
      "no features", [] ] do
    startDriver gpu
    writeWords gpu words
    write gpu 0x070 11L
    expect 3L (status gpu) (name + ": FEATURES_OK")
    write gpu 0x070 15L
    expect 3L (status gpu) (name + ": DRIVER_OK")
    enableQueue gpu 0L control
    write gpu 0x050 0L
    expect 0L (queueReady gpu 0L) (name + ": queue ready")
    expect [] (received gpu) (name + ": worker traffic")
    reset gpu name

// Good features are not enough before FEATURES_OK, and acceptance does not revive a
// queue which the driver enabled too early.
startDriver gpu
writeFeatures gpu 0x100000003L
enableQueue gpu 0L cursor
write gpu 0x050 0L
expect 0L (queueReady gpu 0L) "queue ready before FEATURES_OK"
expect [] (received gpu) "worker traffic before FEATURES_OK"
write gpu 0x070 11L
expect 11L (status gpu) "all offered features"
expect [] (received gpu) "worker traffic at FEATURES_OK"

// A smaller set would be valid by itself, so only the lock can keep it out. The
// driver cannot open that lock by writing a status without FEATURES_OK.
writeFeatures gpu (VERSION_1 ||| 1L)
write gpu 0x070 3L
expect 11L (status gpu) "FEATURES_OK cleared without a reset"
writeFeatures gpu (VERSION_1 ||| 1L)
write gpu 0x070 11L
enableQueue gpu 0L control
expect 1L (queueReady gpu 0L) "queue 0 ready"
expect [ setup gpu 0L control 0x100000003L ] (received gpu) "control queue setup"
write gpu 0x070 15L
expect 15L (status gpu) "DRIVER_OK"
writeFeatures gpu 0L
enableQueue gpu 1L cursor
write gpu 0x050 1L
expect [ setup gpu 1L cursor 0x100000003L; Notify 1 ] (received gpu) "cursor queue setup"

// Reset forgets the accepted set.
reset gpu "running GPU"
expect 0x100000003L (offered gpu) "offer after reset"
startDriver gpu
write gpu 0x070 11L
expect 3L (status gpu) "FEATURES_OK from before the reset"
enableQueue gpu 0L control
expect [] (received gpu) "worker traffic without renegotiation"
reset gpu "GPU without renegotiation"
negotiate gpu (VERSION_1 ||| 1L)
expect 11L (status gpu) "a subset of the offer"
enableQueue gpu 0L again
expect [ setup gpu 0L again 0x100000001L ] (received gpu) "queue setup after renegotiation"

// ---- a GPU without acceleration ----
expect 0x100000002L (offered legacy) "legacy GPU offer"
negotiate legacy 0x100000002L
expect 11L (status legacy) "legacy GPU features"
enableQueue legacy 0L control
expect [ setup legacy 0L control 0x100000002L ] (received legacy) "legacy GPU queue setup"
reset legacy "legacy GPU"
negotiate legacy 0x100000003L
enableQueue legacy 0L control
match received legacy with
| [] -> ()
| [ Setup words ] when words.Length = 7 && words.[6] &&& 1L = 0L -> ()
| other -> failwithf "a legacy GPU's worker was told of VIRGL: %A" other

// ---- another device which offers bit 0 keeps the lenient transport ----
enableQueue block 0L cursor
expect [ setup block 0L cursor 0L ] (received block) "block queue setup without FEATURES_OK"

for d in devices do
    expect [] (received d) "late worker traffic"
    expect 0 (ringUsed d.Up) "unread worker replies"
expect 0 messages.Count "live messages"
expect 0L (kRd64 vm (VM_STATE * 1<bytes>)) "VM state"
printfn "Virgl feature negotiation, queue gating, feature lock, reset, setup snapshot and legacy devices passed"
FS
} > "$testfile"
dotnet fsi --exec "$testfile"

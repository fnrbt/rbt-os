// dotnet fsi scripts/test_arm64_blk.fsx
// The real block and split-queue code, with the boot launcher's seeded bytes, entirely in RAM.
#load "../tools/hostbuild/layer/HostPrelude.fs" "../os/rc_attrs.fs" "../os/units.fs" "../tools/hostbuild/layer/HostMem.fs" "../tools/hostbuild/layer/VirtualClock.fs" "../tools/hostbuild/layer/HostIrq.fs" "../tools/hostbuild/layer/Raw.fs" "../os/addr.fs" "../os/arch/arm64/platform.fs" "../os/arch/arm64/FdtRanges.fs" "../os/arch/arm64/hal.fs" "../os/arch/arm64/hw.fs" "../os/mem.fs" "../os/arch/arm64/abi.fs" "../drivers/virtio/SplitRing.fs" "../os/arch/arm64/virtio.fs" "../os/arch/arm64/io.fs" "ArmVirtioDevice.fs"

open System
open System.Diagnostics
open HostLayer
open ArmVirtioDevice

let check name condition = if not condition then failwith name
let nonce = 0x83452671ABCDEF09UL

// Reuse the independent host oracle, not a second F# implementation of its byte patterns.
let seed, expected =
    let command = ProcessStartInfo("python3", WorkingDirectory = __SOURCE_DIRECTORY__, RedirectStandardOutput = true)
    for arg in [ "-B"; "-c"; "import sys, arm64_blk as b; n=int(sys.argv[1]); sys.stdout.buffer.write(b._image(n, False) + b._words(n, b.WRITE_TAG))"; string nonce ] do
        command.ArgumentList.Add arg
    use child = Process.Start command
    let image = Array.zeroCreate<byte> (2048 * 512)
    let result = Array.zeroCreate<byte> 512
    child.StandardOutput.BaseStream.ReadExactly image
    child.StandardOutput.BaseStream.ReadExactly result
    child.WaitForExit()
    check "host fixture generator failed" (child.ExitCode = 0)
    image, result

let sector index = Array.sub seed (512 * index) 512

type Machine =
    { Device: Device; Dev: uint64; Page: uint64
      mutable Capacity: uint64; mutable Generation: int64
      mutable Staged: byte[]; mutable Flushed: byte[] }

let machine limit =
    HostMem.reset ()
    let device = Device(0UL, NumMax = limit, OfferLow = 0x200u)
    let regs = HostMem.mmioMap (HostMem.addWindow 0x200L device) 0x200L
    let page = HostMem.physToKva (HostMem.allocPhys 8192L)
    for offset in 0L .. 8L .. 8184L do HostMem.write (page + offset) 8 -1L
    let m = { Device = device; Dev = uint64 regs; Page = uint64 page; Capacity = 2048UL; Generation = 1L
              Staged = [||]; Flushed = [||] }
    device.Config <- function
        | 0xfc -> m.Generation
        | 0x100 -> int64 (m.Capacity &&& 0xffffffffUL)
        | 0x104 -> int64 (m.Capacity >>> 32)
        | off -> failwithf "bad configuration read %x" off
    device.Respond <- fun chain sent writable ->
        let layout = chain |> List.map (fun item -> item.Size, item.Flags)
        let lba = BitConverter.ToUInt64(sent, 8)
        // The upper half of this word is reserved and must be zero on every reuse.
        match BitConverter.ToUInt64(sent, 0) with
        | 0UL ->
            check "read chain" (layout = [16u,1us; 512u,3us; 1u,2us] && writable = 513)
            check "read beyond device" (lba < m.Capacity)
            let data = if lba = 7UL && m.Flushed.Length > 0 then m.Flushed else sector (int lba)
            Array.append data [|0uy|]
        | 1UL ->
            check "write chain" (layout = [16u,1us; 512u,1us; 1u,2us] && writable = 1)
            check "unauthorized or repeated write" (lba = 7UL && m.Staged.Length = 0 && m.Flushed.Length = 0)
            check "write without FLUSH" (device.Accepted = [0x200u; 1u])
            m.Staged <- sent.[16..]
            [|0uy|]
        | 4UL ->
            check "flush chain" (layout = [16u,1us; 1u,2us] && writable = 1 && lba = 0UL)
            check "missing write before flush" (m.Staged.Length = 512)
            m.Flushed <- m.Staged
            m.Staged <- [||]
            [|0uy|]
        | op -> failwithf "bad block header %x" op
    m

let start m = ArmIo.openReader m.Dev m.Page
let stop m = ArmIo.stop m.Dev m.Page
let read m lba = ArmIo.readSector m.Dev m.Page lba
let fixture m token = ArmIo.fixture m.Dev m.Page token
let stopped m = m.Device.Status = 0u && m.Device.Ready = 0u && m.Device.AddressWrites = 0
let noWrite m = m.Staged.Length = 0 && m.Flushed.Length = 0
let verify m index =
    let p = read m (uint64 index)
    check "missing read" (p <> kptrNull)
    let data = Array.init 512 (fun i -> byte (kRd8 p (i * 1<bytes>)))
    check (sprintf "stale or wrong sector %d" index) (data = sector index)

// A larger device limit must not enlarge the eight-entry ring. A dirty page is reused after reset.
for maximum in [8u; 16u; 256u] do
    let m = machine maximum
    m.Device.OfferLow <- 0x20u // read-only, no flush
    for pass in 1..2 do
        check "open read-only without flush" (start m = 2048UL && m.Device.Num = 8u)
        let count = m.Device.Requests.Count
        check "out-of-range read" (read m 2048UL = kptrNull && read m UInt64.MaxValue = kptrNull)
        check "bad LBA notified device" (m.Device.Requests.Count = count)
        for i in 0..24 do verify m ((2047 - 31*i) / pass)
        check "wrong device accepted" (ArmIo.readSector (m.Dev + 4UL) m.Page 3UL = kptrNull)
        check "release" (stop m && stopped m)
        check "stale session" (read m 3UL = kptrNull && not (stop m))
        check "unexpected request count" (m.Device.Requests.Count = count + 25 && noWrite m)

for limit in [0u; 4u; 7u] do
    let m = machine limit
    check "undersized queue accepted" (start m = 0UL && m.Device.AddressWrites = 0 && stop m && stopped m)

let good = machine 8u
check "write, flush and reopen" (fixture good nonce && stopped good && good.Flushed = expected)
let operations = good.Device.Requests |> Seq.map (fun req -> BitConverter.ToUInt64(req.Sent, 0), BitConverter.ToUInt64(req.Sent, 8)) |> List.ofSeq
check "unexpected request order" (operations = [0UL,3UL; 1UL,7UL; 4UL,0UL; 0UL,7UL; 0UL,3UL; 0UL,7UL])
check "no fresh negotiation" (good.Device.StatusWrites |> Seq.filter ((=) 15u) |> Seq.length = 2)

for token in [0UL; nonce + 1UL] do
    let m = machine 8u
    check "unbound fixture" (not (fixture m token) && noWrite m && stopped m)

// Mutate the device in response to a particular request, before publishing its used index.
let intercept m index change =
    let respond = m.Device.Respond
    m.Device.Respond <- fun chain sent count ->
        let reply = respond chain sent count
        if m.Device.Requests.Count = index then change reply else reply

for index in 0..5 do
    let m = machine 8u
    intercept m index (fun reply -> reply.[reply.Length-1] <- 1uy; reply)
    check (sprintf "status failure ignored at %d" index) (not (fixture m nonce) && stopped m && m.Device.Requests.Count = index + 1)

let changed = machine 8u
intercept changed 0 (fun reply -> changed.Generation <- 2L; reply)
check "changed geometry authorized write" (not (fixture changed nonce) && noWrite changed && stopped changed)
let resized = machine 8u
intercept resized 0 (fun reply -> resized.Capacity <- 0x100000800UL; reply)
check "silent resize authorized write" (not (fixture resized nonce) && noWrite resized && stopped resized)

let droppedStatus = machine 8u
droppedStatus.Device.Completion <- { honest with LenOf = fun _ -> 513u }
intercept droppedStatus 0 (fun reply -> reply.[..511])
check "untouched status credited" (not (fixture droppedStatus nonce) && noWrite droppedStatus && stopped droppedStatus)

let refused = machine 8u
intercept refused 3 (fun reply -> refused.Device.RejectFeatures <- true; reply)
check "rejected renegotiation credited" (not (fixture refused nonce) && stopped refused && refused.Device.Requests.Count = 4)

let stale = machine 8u
intercept stale 5 (fun reply -> reply.[511] <- reply.[511] ^^^ 1uy; reply)
check "corruption after reset credited" (not (fixture stale nonce) && stopped stale)

let large = machine 8u
large.Capacity <- 0x100000800UL
check "truncated capacity" (start large = large.Capacity && stop large && not (fixture large nonce) && noWrite large)

for name, corrupt in
    [ "short", { honest with LenOf = fun size -> size - 1u }
      "duplicate", { honest with Step = 2us }
      "wrong descriptor", { honest with IdOf = fun _ -> 1u } ] do
    let m = machine 8u
    check "initial open" (start m = 2048UL)
    verify m 3
    m.Device.Completion <- corrupt
    check name (read m 4UL = kptrNull && read m 5UL = kptrNull && m.Device.Requests.Count = 2)
    check "stop broken queue" (stop m && stopped m)
    m.Device.Completion <- honest
    check "reopen broken queue" (start m = 2048UL)
    verify m 5
    check "stop recovered queue" (stop m)

for last in [3; 5] do
    let stuck = machine 8u
    intercept stuck last (fun reply -> stuck.Device.RefuseReset <- true; reply)
    check "failed teardown credited" (not (fixture stuck nonce) && stuck.Device.Requests.Count = last + 1)
    check "reused DMA before reset" (read stuck 7UL = kptrNull && stuck.Device.Requests.Count = last + 1)
    stuck.Device.RefuseReset <- false
    check "late reset acknowledgement" (stop stuck && stopped stuck)
printfn "PASS arm64 block: bounded ring reuse, status, generation, write/flush, teardown and fresh readback"

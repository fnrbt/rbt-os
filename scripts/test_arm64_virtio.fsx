// AArch64 virtio-mmio transport (os/arch/arm64/virtio.fs) against a simulated version 2 device.
//   dotnet fsi scripts/test_arm64_virtio.fsx
// The device knows only what the driver tells it: it finds the rings through the queue address
// registers and does its DMA through HostMem, where bus addresses lie above 4 GiB and differ from
// kernel addresses. A CPU address given to the device, or any access outside a mapping, faults.
#load "../tools/hostbuild/layer/HostPrelude.fs" "../os/rc_attrs.fs" "../os/units.fs" "../tools/hostbuild/layer/HostMem.fs" "../tools/hostbuild/layer/VirtualClock.fs" "../tools/hostbuild/layer/HostIrq.fs" "../tools/hostbuild/layer/Raw.fs" "../os/addr.fs" "../os/arch/arm64/platform.fs" "../os/arch/arm64/FdtRanges.fs" "../os/arch/arm64/hal.fs" "../os/arch/arm64/hw.fs" "../os/mem.fs" "../drivers/virtio/SplitRing.fs" "../os/arch/arm64/virtio.fs"

#load "ArmVirtioDevice.fs"

open System
open HostLayer
open ArmVirtioDevice

let queue = 3UL

// ---- Harness ----

let mutable checks = 0
let failures = ResizeArray<string>()
let expect name actual expected =
    checks <- checks + 1
    if actual <> expected then failures.Add(sprintf "%s: expected %A, got %A" name expected actual)
let case name body =
    try body () with error -> failures.Add(sprintf "%s: threw %O" name error)

type Machine = { Device: Device; Regs: uint64; Page: uint64; Buffers: int64 }
/// A machine with one device, a dirty queue page and three contiguous buffer pages (physical).
let machine (configure: Device -> unit) =
    HostMem.reset ()
    let device = Device(queue)
    configure device
    let regs = HostMem.mmioMap (HostMem.addWindow 0x200L device) 0x200L
    let page = HostMem.physToKva (HostMem.allocPhys 4096L)
    for at in 0L .. 8L .. 4088L do HostMem.write (page + at) 8 0xA5A5A5A5A5A5A5A5L
    { Device = device; Regs = uint64 regs; Page = uint64 page; Buffers = HostMem.allocPhys 12288L }
let flush = 0x200UL
let live () =
    let m = machine ignore
    if not (ArmVirtio.negotiate m.Regs flush && ArmVirtio.setup m.Regs queue m.Page && ArmVirtio.start m.Regs) then
        failwith "a good device did not start"
    m

let kva phys = uint64 (HostMem.physToKva phys)
let put phys (bytes: byte[]) = bytes |> Array.iteri (fun i b -> HostMem.write (HostMem.physToKva phys + int64 i) 1 (int64 b))
let get phys count = Array.init count (fun i -> byte (HostMem.read (HostMem.physToKva phys + int64 i) 1))

let failed = UInt64.MaxValue
let submit m head = ArmVirtio.submit m.Regs queue m.Page head
let wait m head low high = ArmVirtio.waitUsed m.Regs m.Page head low high

/// Header, data and status as (slot, physical address, length, flags, next). The data crosses a
/// page and the status is the last mapped byte.
let blockChain m head outgoing =
    let second, third = (head + 1UL) % 8UL, (head + 2UL) % 8UL
    [ head, m.Buffers + 16L, 16, 1UL, second
      second, m.Buffers + 3996L, 512, (if outgoing then 1UL else 3UL), third
      third, m.Buffers + 12287L, 1, 2UL, 0UL ]
let fill m chain =
    chain |> List.forall (fun (slot, phys, size, flags, next) -> ArmVirtio.desc m.Page slot (kva phys) (uint64 size) flags next)

/// One complete block-style request, checked from both sides.
let exchange name m head outgoing =
    let serial = m.Device.Requests.Count
    let chain = blockChain m head outgoing
    let isWrite (_, _, _, flags, _) = flags &&& 2UL <> 0UL
    let fresh salt = Array.init 512 (fun i -> byte (serial * 11 + i * 3 + salt))
    for _, phys, size, _, _ in chain do put phys (Array.truncate size (fresh (int phys)))
    let readable = chain |> List.filter (isWrite >> not) |> List.map (fun (_, phys, size, _, _) -> get phys size) |> Array.concat
    let written = chain |> List.filter isWrite |> List.sumBy (fun (_, _, size, _, _) -> size)
    expect (name + ": descriptors") (fill m chain) true
    expect (name + ": submit") (submit m head) true
    expect (name + ": request count") m.Device.Requests.Count (serial + 1)
    let seen = m.Device.Requests.[serial]
    expect (name + ": bus addresses, lengths and links") seen.Chain
        (chain |> List.map (fun (_, phys, size, flags, next) ->
            { Addr = HostMem.physToDma phys; Size = uint32 size; Flags = uint16 flags; Next = uint16 next }))
    expect (name + ": data read by the device") seen.Sent readable
    expect (name + ": used length") (wait m head (uint64 written) (uint64 written)) (uint64 written)
    let received = chain |> List.filter isWrite |> List.map (fun (_, phys, size, _, _) -> get phys size) |> Array.concat
    expect (name + ": data written by the device") received (Array.init written (filler serial))

// ---- Negotiation ----

case "negotiate" (fun () ->
    let m = machine ignore
    expect "setup before negotiate" (ArmVirtio.setup m.Regs queue m.Page) false
    expect "negotiate" (ArmVirtio.negotiate m.Regs flush) true
    expect "only the required features are accepted" m.Device.Accepted [ 0x200u; 1u ]
    expect "setup" (ArmVirtio.setup m.Regs queue m.Page) true
    expect "submit before start" (fill m (blockChain m 0UL false) && submit m 0UL) false
    expect "start" (ArmVirtio.start m.Regs) true
    expect "status sequence" (List.ofSeq m.Device.StatusWrites) [ 0u; 1u; 3u; 11u; 15u ])

for name, configure in
    [ "no VERSION_1", (fun (d: Device) -> d.OfferHigh <- 4u)
      "no FLUSH", (fun d -> d.OfferLow <- 0x44u)
      "FEATURES_OK rejected", (fun d -> d.RejectFeatures <- true) ] do
    case name (fun () ->
        let m = machine configure
        expect (name + ": negotiate") (ArmVirtio.negotiate m.Regs flush) false
        expect (name + ": setup") (ArmVirtio.setup m.Regs queue m.Page) false
        expect (name + ": start") (ArmVirtio.start m.Regs) false
        expect (name + ": DRIVER_OK stays clear") (m.Device.Status &&& 4u) 0u
        expect (name + ": no queue address given") m.Device.AddressWrites 0)

// ---- Queue setup ----

case "queue areas" (fun () ->
    let m = live ()
    let page = HostMem.physToDma (HostMem.kvaToPhys (int64 m.Page))
    let areas = [ 0x80, 128L, 16L; 0x90, 22L, 2L; 0xA0, 70L, 4L ]
                |> List.map (fun (register, size, align) -> m.Device.Area register, size, align)
    expect "queue size" (m.Device.Num, m.Device.Ready) (8u, 1u)
    for start, size, align in areas do
        expect (sprintf "area 0x%x is aligned, inside the page and above 4 GiB" start)
            (start % align = 0L && start >= page && start + size <= page + 4096L && start >>> 32 <> 0L) true
    for (a, aSize, _), (b, _, _) in List.pairwise (List.sort areas) do
        expect (sprintf "areas 0x%x and 0x%x are disjoint" a b) (a + aSize <= b) true)

for name, configure, index, offset in
    [ "queue too short", (fun (d: Device) -> d.NumMax <- 4u), queue, 0UL
      "queue busy", (fun d -> d.Ready <- 1u), queue, 0UL
      "queue absent", ignore, queue + 1UL, 0UL
      "queue index out of range", ignore, 0x10000UL + queue, 0UL
      "queue page misaligned", ignore, queue, 16UL ] do
    case name (fun () ->
        let m = machine ignore
        expect (name + ": negotiate") (ArmVirtio.negotiate m.Regs flush) true
        configure m.Device                               // after the reset, which clears Ready
        expect (name + ": setup") (ArmVirtio.setup m.Regs index (m.Page + offset)) false
        expect (name + ": no queue address given") m.Device.AddressWrites 0)

// ---- Requests ----

case "ring reuse" (fun () ->
    let m = live ()
    for round in 0 .. 19 do
        exchange (sprintf "request %d" round) m (uint64 (round * 3 % 8)) (round % 2 = 1))

case "one outstanding" (fun () ->
    let m = live ()
    expect "wait with nothing submitted" (wait m 0UL 0UL 513UL) failed
    expect "first submit" (fill m (blockChain m 0UL false) && submit m 0UL) true
    expect "second submit" (submit m 0UL) false
    expect "second submit is not published" (m.Device.Requests.Count, m.Device.AvailIdx) (1, 1us)
    expect "first completes" (wait m 0UL 513UL 513UL) 513UL
    expect "its completion is consumed" (wait m 0UL 513UL 513UL) failed
    exchange "next request" m 0UL true)

// Only the descriptor is examined: submitting it would make the device move 4 GiB.
case "maximum descriptor length" (fun () ->
    let m = live ()
    expect "maximum length: accepted" (ArmVirtio.desc m.Page 6UL (kva m.Buffers) 0xFFFFFFFFUL 3UL 5UL) true
    expect "maximum length: descriptor table bytes" (dmaBytes (m.Device.Area 0x80) 128)
        (Array.concat
            [ Array.zeroCreate 96
              BitConverter.GetBytes(HostMem.physToDma m.Buffers)
              [| 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy; 3uy; 0uy; 5uy; 0uy |]
              Array.zeroCreate 16 ]))

// Descriptors as (slot, kernel address, length, flags, next); 1 is NEXT, 2 is WRITE.
// Whether desc or submit refuses, the device must see nothing and the queue must still work.
for name, head, build in
    [ "zero length", 0UL, (fun (at: uint64) (_: uint64) -> [ 0UL, at, 0UL, 2UL, 0UL ])
      "zero length later in the chain", 0UL, (fun at _ -> [ 0UL, at, 16UL, 1UL, 1UL; 1UL, at, 0UL, 2UL, 0UL ])
      "length above 32 bits", 0UL, (fun at _ -> [ 0UL, at, 0x100000010UL, 2UL, 0UL ])
      "null buffer", 0UL, (fun _ _ -> [ 0UL, 0UL, 16UL, 2UL, 0UL ])
      "buffer wraps", 0UL, (fun _ _ -> [ 0UL, 0xFFFFFFFFFFFFF000UL, 0x2000UL, 2UL, 0UL ])
      "buffer in the queue page", 0UL, (fun _ page -> [ 0UL, page + 64UL, 16UL, 2UL, 0UL ])
      "link to itself", 0UL, (fun at _ -> [ 0UL, at, 16UL, 1UL, 0UL ])
      "cycle", 0UL, (fun at _ -> [ 0UL, at, 16UL, 1UL, 1UL; 1UL, at, 16UL, 1UL, 0UL ])
      "readable after writable", 0UL, (fun at _ -> [ 0UL, at, 16UL, 3UL, 1UL; 1UL, at, 16UL, 0UL, 0UL ])
      "link to an unused slot", 0UL, (fun at _ -> [ 0UL, at, 16UL, 1UL, 5UL ])
      "slot out of range", 0UL, (fun at _ -> [ 0UL, at, 16UL, 0UL, 0UL; 8UL, at, 16UL, 2UL, 0UL ])
      "next out of range", 0UL, (fun at _ -> [ 0UL, at, 16UL, 1UL, 8UL ])
      "head out of range", 8UL, (fun at _ -> [ 0UL, at, 16UL, 2UL, 0UL ]) ] do
    case name (fun () ->
        let m = live ()
        let filled =
            build (kva m.Buffers) m.Page
            |> List.forall (fun (slot, at, size, flags, next) -> ArmVirtio.desc m.Page slot at size flags next)
        expect (name + ": refused") (filled && submit m head) false
        expect (name + ": nothing published") (m.Device.Requests.Count, m.Device.AvailIdx) (0, 0us)
        exchange (name + ": then a good request") m 0UL false)

case "wrong queue" (fun () ->
    let m = live ()
    expect "submit to another queue"
        (fill m (blockChain m 0UL false) && ArmVirtio.submit m.Regs (queue + 1UL) m.Page 0UL) false
    expect "another queue: nothing published" (m.Device.Requests.Count, m.Device.AvailIdx) (0, 0us))

// ---- Bad completions ----

// Each follows a good request, so stale ring contents cannot make the driver right by accident.
for name, completion in
    [ "used ID of another slot", { honest with IdOf = fun head -> head + 1u }
      "used ID out of range", { honest with IdOf = fun head -> head + 8u }
      "used ID with high bits", { honest with IdOf = fun head -> head ||| 0x10000u }
      "short length", { honest with LenOf = fun size -> size - 1u }
      "overlong length", { honest with LenOf = fun size -> size + 1u }
      "huge length", { honest with LenOf = fun _ -> UInt32.MaxValue }
      "used index jumps ahead", { honest with Step = 2us }
      "used index jumps a whole ring", { honest with Step = 9us }
      "used index goes back", { honest with Step = 0xFFFFus } ] do
    case name (fun () ->
        let m = live ()
        exchange (name + ": good request") m 0UL false
        m.Device.Completion <- completion
        expect (name + ": submit") (fill m (blockChain m 2UL false) && submit m 2UL) true
        expect (name + ": rejected") (wait m 2UL 513UL 513UL) failed
        // The device may still own the buffers, so the queue must stay closed.
        expect (name + ": no further submit") (submit m 2UL) false
        expect (name + ": no further DMA") m.Device.Requests.Count 2)

// ---- Result ----

if failures.Count > 0 then
    for failure in Seq.truncate 40 failures do eprintfn "FAIL: %s" failure
    eprintfn "%d failures, %d checks" failures.Count checks
    exit 1
printfn "arm64 virtio: %d checks passed" checks

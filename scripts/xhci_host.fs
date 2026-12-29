/// Runs drivers/usb/xhci.fs itself on the host. This file stands in for the os/
/// layer below the driver: memory, DMA, time, endpoints and register access. The
/// controller behind the registers is scripts/xhci_model.fs.
///
/// Nothing here waits. When the driver has nothing left to do, syncUntil moves
/// the clock to its next deadline or, if there is none, calls Host.idle.
[<AutoOpen>]
module Kernel

open System
open System.Collections.Generic
open System.Reflection

// The kernel compiler views memory through [<Struct; RawOverlay>] records, whose
// fields are the memory. The test compiles them as classes, so that a view keeps
// its identity; Memory below keeps its fields and bytes equal.
type RawOverlayAttribute() = inherit Attribute()
type ImmutableAttribute() = inherit Attribute()
type BitsAttribute(width: int) =
    inherit Attribute()
    member _.Width = width

[<Measure>] type kva
[<Measure>] type dma
[<Measure>] type paddr
[<Measure>] type mmio
[<Measure>] type bufh
[<Measure>] type dmabuf
[<Measure>] type bar
[<Measure>] type bdf
[<Measure>] type deadline
[<Measure>] type irqwait
[<Measure>] type endpointctl
[<Measure>] type sendendpoint
[<Measure>] type recvendpoint
[<Measure>] type procidentity
[<Measure>] type pid

type KPtr = int64<kva>
type DmaAddr = int64<dma>
type PAddr = int64<paddr>
type MmioBase = int64<mmio>
type BufH = int<bufh>
type DmaBuf = int<dmabuf>
type Bdf = int<bdf>
type Deadline = int64<deadline>
type IrqWait = int<irqwait>
type SendEndpoint = int64<sendendpoint>
type RecvEndpoint = int64<recvendpoint>

type Event =
    | Never
    | WaitIrq of IrqWait
    | Wrap of Event * (int -> int)
    | Choose of Event * Event
    | EndpointRecv of RecvEndpoint
    | EndpointReadable of RecvEndpoint
    | EndpointWritable of SendEndpoint * int
    | EndpointReceiverInstalled of SendEndpoint
    | RingReadable of int
    | BuffersChanged of int64

exception Finished
let kernelPanic (reason: string) : unit = failwith ("kernel panic: " + reason)

// --- memory -----------------------------------------------------------------
module Memory =
    let bytes : byte[] = Array.zeroCreate (64 * 1024 * 1024)
    let private flags = BindingFlags.Public ||| BindingFlags.NonPublic

    type Field = { Property: PropertyInfo; Bit: int; Width: int }
    type View = { Address: int64; Size: int; Object: obj; Fields: Field[] }
    let private layouts = Dictionary<Type, Field[] * int>()
    let private views = Dictionary<int64, List<View>>()

    let private layout (t: Type) =
        match layouts.TryGetValue t with
        | true, known -> known
        | _ ->
            let mutable bit = 0
            let fields =
                FSharp.Reflection.FSharpType.GetRecordFields (t, flags)
                |> Array.map (fun p ->
                    if p.PropertyType <> typeof<int> then failwithf "%s.%s is not an int" t.Name p.Name
                    let width =
                        match p.GetCustomAttributes (typeof<BitsAttribute>, false) with
                        | [| :? BitsAttribute as b |] -> b.Width
                        | _ -> 32
                    let field = { Property = p; Bit = bit; Width = width }
                    bit <- bit + width
                    field)
            if bit % 32 <> 0 then failwithf "%s is not whole words" t.Name
            layouts.[t] <- (fields, bit / 8)
            fields, bit / 8

    let private word (address: int64) = BitConverter.ToUInt32 (bytes, int address)
    let private setWord (address: int64) (value: uint32) =
        BitConverter.TryWriteBytes (Span<byte> (bytes, int address, 4), value) |> ignore
    let private load (v: View) =
        for f in v.Fields do
            let raw = word (v.Address + int64 (f.Bit / 32 * 4))
            let value = if f.Width = 32 then int raw else int ((raw >>> (f.Bit % 32)) &&& ((1u <<< f.Width) - 1u))
            f.Property.SetValue (v.Object, box value)
    let private store (v: View) =
        for f in v.Fields do
            let at = v.Address + int64 (f.Bit / 32 * 4)
            let value = uint32 (unbox<int> (f.Property.GetValue v.Object))
            if f.Width = 32 then setWord at value
            else
                let mask = ((1u <<< f.Width) - 1u) <<< (f.Bit % 32)
                setWord at ((word at &&& ~~~mask) ||| ((value <<< (f.Bit % 32)) &&& mask))

    let private overlapping (address: int64) (length: int) action =
        if length > 0 then
            for page in (address >>> 12) .. ((address + int64 length - 1L) >>> 12) do
                match views.TryGetValue page with
                | true, list ->
                    for v in list do
                        if v.Address < address + int64 length && address < v.Address + int64 v.Size then action v
                | _ -> ()

    let private check (address: int64) length =
        if address < 4096L || address + int64 length > int64 bytes.Length then
            failwithf "access outside memory: %x + %d" address length
    /// Before the bytes are read or partly written.
    let sync address length =
        check address length
        overlapping address length store
    /// After the bytes were written.
    let changed address length = overlapping address length load

    let view<'T> (address: int64) : 'T =
        let fields, size = layout typeof<'T>
        check address size
        let page = address >>> 12
        if not (views.ContainsKey page) then views.[page] <- List()
        match views.[page] |> Seq.tryFind (fun v -> v.Address = address && v.Object :? 'T) with
        | Some v -> unbox<'T> v.Object
        | None ->
            sync address size
            let o = Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject typeof<'T>
            let v = { Address = address; Size = size; Object = o; Fields = fields }
            load v
            views.[page].Add v
            unbox<'T> o
    /// A register block: written through the returned object only.
    let registers<'T> () : 'T =
        let o = Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject typeof<'T>
        unbox<'T> o
    let field (o: obj) name = unbox<int> (o.GetType().GetProperty(name, flags ||| BindingFlags.Instance).GetValue o)

    let read (address: int64) length : byte[] =
        sync address length
        Array.sub bytes (int address) length
    let write (address: int64) (data: byte[]) =
        sync address data.Length
        Array.blit data 0 bytes (int address) data.Length
        changed address data.Length

    // Freed pages are reused at once, most recent first, and are filled with
    // junk: whatever still refers to them shows.
    let private free = Dictionary<int, Stack<int64>>()
    let private live = Dictionary<int64, int>()
    let mutable private next = 0x10000L
    let livePages () = Seq.sum live.Values
    let allocate pages =
        let address =
            match free.TryGetValue pages with
            | true, stack when stack.Count > 0 -> stack.Pop ()
            | _ ->
                let at = next
                next <- next + int64 pages * 4096L
                at
        live.[address] <- pages
        write address (Array.create (pages * 4096) 0xA5uy)
        address
    let release address =
        match live.TryGetValue address with
        | true, pages ->
            live.Remove address |> ignore
            write address (Array.create (pages * 4096) 0x5Auy)
            if not (free.ContainsKey pages) then free.[pages] <- Stack()
            free.[pages].Push address
        | _ -> failwithf "free of unallocated memory %x" address
    let isLive address = live.Keys |> Seq.exists (fun a -> address >= a && address < a + int64 live.[a] * 4096L)

let kptrNull : KPtr = 0L<kva>
let kIsNull (k: KPtr) = k = kptrNull
let kptrOf (raw: int64) : KPtr = raw * 1L<kva>
let kAdd (k: KPtr) (off: int<bytes>) : KPtr = (int64 k + int64 off) * 1L<kva>
let kDiff (a: KPtr) (b: KPtr) : int64<bytes> = (int64 a - int64 b) * 1L<bytes>
let kRd8 (k: KPtr) (off: int<bytes>) = int (Memory.read (int64 (kAdd k off)) 1).[0]
let kRd16 (k: KPtr) (off: int<bytes>) = int (BitConverter.ToUInt16 (Memory.read (int64 (kAdd k off)) 2, 0))
let kRd32 (k: KPtr) (off: int<bytes>) = BitConverter.ToInt32 (Memory.read (int64 (kAdd k off)) 4, 0)
let kRd64 (k: KPtr) (off: int<bytes>) = BitConverter.ToInt64 (Memory.read (int64 (kAdd k off)) 8, 0)
let kWr8 (k: KPtr) (off: int<bytes>) (v: int) = Memory.write (int64 (kAdd k off)) [| byte v |]
let kWr32 (k: KPtr) (off: int<bytes>) (v: int) = Memory.write (int64 (kAdd k off)) (BitConverter.GetBytes v)
let kWr64 (k: KPtr) (off: int<bytes>) (v: int64) = Memory.write (int64 (kAdd k off)) (BitConverter.GetBytes v)
let kRdPtr k off = kptrOf (kRd64 k off)
let kWrPtr k off (v: KPtr) = kWr64 k off (int64 v)
let kZero (k: KPtr) (n: int<bytes>) = Memory.write (int64 k) (Array.zeroCreate (int n))
let kCopy (target: KPtr) (source: KPtr) (n: int<bytes>) = Memory.write (int64 target) (Memory.read (int64 source) (int n))
let kStruct<'T> (k: KPtr) : 'T = Memory.view<'T> (int64 k)
let be32 (k: KPtr) off = Buffers.Binary.BinaryPrimitives.ReverseEndianness (kRd32 k off)

let pageAllocK () : KPtr = kptrOf (Memory.allocate 1)
let pageAllocContiguousK count : KPtr = kptrOf (Memory.allocate count)
let pageFreeK (k: KPtr) = Memory.release (int64 k)
let pageFreeContiguousK (k: KPtr) (_: int<pages>) = Memory.release (int64 k)
let paddrOf (raw: int64) : PAddr = raw * 1L<paddr>
let pageAllocContiguousP count : PAddr = paddrOf (Memory.allocate count)
let pageFreeP (p: PAddr) = Memory.release (int64 p)
let kvaOfPaddr (p: PAddr) : KPtr = kptrOf (int64 p)

// Device addresses differ from kernel ones, so neither can pass for the other.
let dmaOffset = 0x700000000L
let dmaOfDevice (raw: int64) : DmaAddr = raw * 1L<dma>
let dmaRaw (d: DmaAddr) = int64 d
let dmaOfKva (k: KPtr) : DmaAddr = dmaOfDevice (int64 k + dmaOffset)
let dmaOfPaddr (p: PAddr) : DmaAddr = dmaOfDevice (int64 p + dmaOffset)
let dmaAdd (d: DmaAddr) (n: int64<bytes>) : DmaAddr = dmaOfDevice (int64 d + int64 n)
let dmaLo32 (d: DmaAddr) = int (int64 d &&& 0xFFFFFFFFL)
let dmaHi32 (d: DmaAddr) = int (int64 d >>> 32)
let dmaWmb () = ()
let dmaRmb () = ()

let private dmaBuffers = Dictionary<int, int64>()
let mutable private nextDmaBuffer = 1
let dmaPagesTry (n: int<pages>) : DmaBuf =
    let address = Memory.allocate (int n)
    Memory.write address (Array.zeroCreate (int n * 4096))
    let id = nextDmaBuffer
    nextDmaBuffer <- id + 1
    dmaBuffers.[id] <- address
    id * 1<dmabuf>
let dmaBufValid (d: DmaBuf) = int d > 0
let dmaBufK (d: DmaBuf) : KPtr = kptrOf dmaBuffers.[int d]
let dmaBufDma d : DmaAddr = dmaOfKva (dmaBufK d)
let dmaFree (d: DmaBuf) =
    if dmaBufValid d then
        Memory.release dmaBuffers.[int d]
        dmaBuffers.Remove (int d) |> ignore
let ringSlotK (d: DmaBuf) (size: int<bytes>) i : KPtr = kAdd (dmaBufK d) (size * i)
let ringSlotDma (d: DmaBuf) (size: int<bytes>) i : DmaAddr = dmaOfKva (ringSlotK d size i)
let dmaWrAddrAt (d: DmaBuf) index (a: DmaAddr) = kWr64 (dmaBufK d) (index * 8<bytes>) (int64 a)

// --- time and scheduling ----------------------------------------------------
module Host =
    let mutable clock = 1000000L // us
    let mutable ticks = 0L
    let mutable interrupted = false
    /// Waits since the driver was last idle: a scenario settles long before this.
    let mutable waits = 0
    let mutable idle : unit -> unit = ignore
    let log = Text.StringBuilder()
    let mutable readRegister : int -> int = fun _ -> -1
    let mutable writeRegister : int -> int -> unit = fun _ _ -> ()

    /// One direction of an endpoint; records stay whole.
    type Channel() =
        member val Records = Queue<int[]>()
        /// Records the receiver has room for.
        member val Room = Int32.MaxValue with get, set
        member val Closed = false with get, set
    let channels = List<Channel>()
    let send id (record: int[]) =
        let c = channels.[int id - 1]
        if c.Closed then -2
        elif c.Records.Count >= c.Room then 0
        else
            c.Records.Enqueue record
            1
    let receive id =
        let c = channels.[int id - 1]
        if c.Records.Count > 0 then Some (c.Records.Dequeue ()) else None

let deadlineNever : Deadline = Int64.MaxValue * 1L<deadline>
let deadlineIsNever (d: Deadline) = d = deadlineNever
let deadlineInUs (d: int64<us>) : Deadline = (Host.clock + int64 d) * 1L<deadline>
let deadlineInMs (d: int64<ms>) = deadlineInUs (msToUs d)
let deadlinePassed (d: Deadline) = int64 d <= Host.clock
let deadlineEarliest (a: Deadline) (b: Deadline) = min a b
let kRdDeadline k off : Deadline = kRd64 k off * 1L<deadline>
let kWrDeadline k off (d: Deadline) = kWr64 k off (int64 d)
let nowMs () = usToMsFloor (Host.clock * 1L<us>)
let cycles () : int64<tsc> =
    Host.ticks <- Host.ticks + 1L
    (Host.clock * 1000L + Host.ticks) * 1L<tsc>
let cyclesToNs (c: int64<tsc>) : int64<ns> = int64 c * 1L<ns>
let cpuRelax () = Host.clock <- Host.clock + 10L
let cpuPause = cpuRelax
let ioWait = cpuRelax
let yield_ () = ()

let trySync (_: Event) = -1
let syncUntil (_: Event) (deadline: Deadline) =
    Host.waits <- Host.waits + 1
    if Host.waits > 100000 then failwith "the driver never becomes idle"
    if Host.interrupted then Host.interrupted <- false
    elif deadlineIsNever deadline then
        Host.waits <- 0
        Host.idle ()
    else Host.clock <- max Host.clock (int64 deadline)
    1
let sync event (_: int) = syncUntil event deadlineNever

// --- endpoints, rings, buffers and messages ---------------------------------
let ENDPOINT_CLOSED = -2
let RING_CLOSED = -2
let endpointCreate (_: int) =
    Host.channels.Add (Host.Channel())
    let id = int64 Host.channels.Count
    struct (id * 1L<endpointctl>, id * 1L<sendendpoint>, id * 1L<recvendpoint>)
let endpointMoveSend (tx: SendEndpoint) (_: int64<procidentity>) (_: bool) = tx
let endpointMoveRecv (rx: RecvEndpoint) (_: int64<procidentity>) (_: bool) = rx
let endpointReceiverForSend (tx: SendEndpoint) = if Host.channels.[int tx - 1].Closed then 0 else 9
let endpointSenderForRecv (_: RecvEndpoint) = 9
let endpointSendRoom (tx: SendEndpoint) =
    let c = Host.channels.[int tx - 1]
    if c.Closed then ENDPOINT_CLOSED else 4 * max 0 (min 1000 (c.Room - c.Records.Count))
let endpointTrySend4 (tx: SendEndpoint) a b c d = Host.send tx [| a; b; c; d |]
let endpointTrySend (tx: SendEndpoint) value = Host.send tx [| value |]
let endpointTrySendTo tx (_: int) value = endpointTrySend tx value
let endpointTryRecv (rx: RecvEndpoint) = match Host.receive rx with Some r -> r.[0] | None -> -1
let endpointTryRecv4 (rx: RecvEndpoint) =
    match Host.receive rx with
    | Some r -> struct (r.[0], r.[1], r.[2], r.[3])
    | None -> struct (-1, 0, 0, 0)
let endpointTryRead3 (_: RecvEndpoint) = struct (-1, 0, 0, 0)
let endpointCloseSend (_: SendEndpoint) = true
let endpointCloseRecv (_: RecvEndpoint) = true
let endpointRecvEvent rx = EndpointRecv rx

let currentProcIdentity () = 1L<procidentity>
let procIdentityForSerial (serial: int) = int64 serial * 1L<procidentity>
let procIdentityPid (_: int64<procidentity>) = 1<pid>
type HeapSize = HeapSize of int64<bytes>
let heapSize n = HeapSize n
let spawnWithEndpointWiring (_: string) (_: int) (_: HeapSize) (_: int64<bytes>) wire (entry: 'R -> unit) =
    match wire (currentProcIdentity ()) with
    | Some root ->
        entry root
        currentProcIdentity ()
    | None -> failwith "endpoint wiring"

// Class drivers are only offered devices here; they never send a request.
let mutable private nextHandle = 100
let private handle () =
    nextHandle <- nextHandle + 1
    nextHandle
let private buffers = Dictionary<int, KPtr * int>()
let bufH (h: int) : BufH = h * 1<bufh>
let bufRaw (h: BufH) = int h
let bufAlloc n =
    let h = handle ()
    buffers.[h] <- (pageAllocContiguousK (n / 4096 + 1), n)
    h
let bufAtK (h: BufH) off (_: int) = kAdd (fst buffers.[int h]) (off * 1<bytes>)
let bufLen h = snd buffers.[h]
let bufCap = bufLen
let bufSetLen h n = buffers.[h] <- (fst buffers.[h], n)
let bufRelease (_: int) = ()
let bufShareTo (_: int) (_: int) = 1
let bufTakeFrom (_: int) (_: int) = 1
let bufCancelGrant (_: int) (_: int) = ()
let bufGeneration () = 0L
let bufIsContig (_: int) = 1
let bufDmaK h off n = dmaOfKva (bufAtK h off n)
let ringCreateBoundMessages (_: int) (_: int64<procidentity>) (_: int64<procidentity>) = handle ()
let ringBoundReaderIdentity (_: int) = 1L<procidentity>
let ringBoundWriterIdentity (_: int) = 1L<procidentity>
let ringStopBoundWriter (_: int) = true
let ringTryRead (_: int) = -1
let ringTryWriteWake (_: int) (_: int) = 1
let ringFree (_: int) = ()
let msgAllocScoped (_: int) = handle ()
let msgPayloadK (_: int) : KPtr = failwith "no class requests on the host"
let msgSize (_: int) = 0
let msgRelease (_: int) = ()

// --- registers and interrupts -----------------------------------------------
let mmioOf (raw: int64) : MmioBase = raw * 1L<mmio>
let barMap (_: int<bar>) = mmioOf 0x1000L
let private registerOf (m: MmioBase) (off: int<regoff>) = int m - 0x1000 + int off
let regSub (m: MmioBase) (off: int<regoff>) = mmioOf (int64 m + int64 off)
let regRd32 m off = Host.readRegister (registerOf m off)
let regWr32 m off value = Host.writeRegister (registerOf m off) value
let regRd8 (_: MmioBase) (_: int<regoff>) = 0
let regWr8 (_: MmioBase) (_: int<regoff>) (_: int) = ()
let regWrDmaFlagsHalves m off (d: DmaAddr) flags =
    regWr32 m off (dmaLo32 d ||| flags)
    regWr32 m (off + 4<regoff>) (dmaHi32 d)
let regWrDmaHalves m off d = regWrDmaFlagsHalves m off d 0
let mutable interrupter : obj = null
let regStruct<'T> (m: MmioBase) : 'T =
    let r = Memory.registers<'T> ()
    interrupter <- box r
    r
let regFindExtCap (_: MmioBase) (_: int<regoff>) (_: int) = 0<regoff>
let isOnes32 value = value = -1
let pciEnable (_: Bdf) (_: bool) (_: bool) (_: bool) = ()
let pciIntxDisable (_: Bdf) = ()
let pciRd16 (_: Bdf) (_: int<regoff>) = 0
let pciWr16 (_: Bdf) (_: int<regoff>) (_: int) = ()
let pciCapFind (_: Bdf) (_: int) = 0<regoff>
let mutable bspLapicId = 0
let msixOn (_: Bdf) = true
let msixSetVector (_: Bdf) (_: int) (_: int<vector>) (_: int) = ()
let msiProgram (_: Bdf) (_: int<vector>) (_: int) = true
let irqWaitAlloc () = 1<irqwait>
let irqWaitVector (_: IrqWait) = 1<vector>
let irqWaitFree (_: IrqWait) (_: bool) = true
let ioapicBindIntx (_: int) (_: IrqWait) = false
let ioapicUnbindIntx (_: int) (_: IrqWait) = ()
let ioapicRearmIntx (_: int) (_: IrqWait) = ()

// --- the rest ---------------------------------------------------------------
let rtAreaGet () = kptrNull
let rtLock (_: KPtr) = ()
let rtUnlock (_: KPtr) = ()
let fwcfgPresent () = 0
let fwcfgSel (_: int) = ()
let fwcfgBE (_: int) = 0
let fwcfgNameIs (_: string) = 0
let fwcfgByte () = 0

/// The boot HID driver runs isolated: an actor with one entry point.
type ActorInstance = { Entry: int64 -> int64; mutable Open: bool }
let mutable actorCreate : unit -> (int64 -> int64) = fun () -> failwith "no actor"
let mutable actorsOpen = 0
let rtActorOpen (_: int) =
    actorsOpen <- actorsOpen + 1
    Some { Entry = actorCreate (); Open = true }
let rtActorCall instance word =
    if not instance.Open then failwith "call of a closed actor"
    Some (instance.Entry word)
let rtActorClose instance =
    if not instance.Open then failwith "actor closed twice"
    instance.Open <- false
    actorsOpen <- actorsOpen - 1

let putS (s: string) = Host.log.Append s |> ignore
let putc (c: int) = Host.log.Append (char c) |> ignore
let putd (n: int) = Host.log.Append n |> ignore
let putx (n: int) = Host.log.Append (n.ToString "x") |> ignore
let putxL (n: int64) = Host.log.Append (n.ToString "x") |> ignore
let outHex = putxL
let nl () = putc 10

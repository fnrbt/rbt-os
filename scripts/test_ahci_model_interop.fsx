// End-to-end interop test between the REAL unmodified kernel driver `drivers/storage/ahci.fs`
// and the `models/ahci/Core/AhciController.fs` AHCI 1.3.1 hardware model.
//
// Run:
//   dotnet fsi --define:HOST_TEST scripts/test_ahci_model_interop.fsx

open System
open System.Diagnostics
open System.IO

let private repoRoot = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, ".."))
let private coreDir = Path.Combine(repoRoot, "models", "ahci", "Core")
let private osAhciPath = Path.Combine(repoRoot, "drivers", "storage", "ahci.fs")

let private hostShimCode = """
[<AutoOpen>]
module AhciHostShim

open System
open System.Collections.Generic
open FakeAhci
open FakeAhci.AhciRegs

[<Measure>] type regoff
[<Measure>] type ms
[<Measure>] type us
[<Measure>] type bytes
[<Measure>] type pages
[<Measure>] type dmabuf
[<Measure>] type dma
[<Measure>] type irqwait
[<Measure>] type procidentity

type KPtr = int64
type MmioBase = int64
type DmaAddr = int64<dma>
type DmaBuf = int<dmabuf>
type Bdf = int
type IoDomain = int64
type IrqWait = int<irqwait>
type Deadline = int64

let pageBytes : int<bytes> = 4096<bytes>
let inline pagesToBytes (p: int<pages>) : int<bytes> = (int p * 4096) * 1<bytes>
let inline bytesI64 (b: int<bytes>) : int64<bytes> = int64 (int b) * 1L<bytes>
let inline bytesToPagesCeil (b: int64<bytes>) : int<pages> =
    let n = int64 b
    int ((n + 4095L) / 4096L) * 1<pages>

let inline isOnes32 (v: int) : bool = v = -1
let inline u32ToI64 (v: int) : int64 = int64 (uint32 v)

// Simulated kernel heap memory blocks indexed by fake KVA/DMA address.
let mutable private nextPtr = 0x100000L
let private memBlocks = Dictionary<int64, byte[]>()

let kptrNull : KPtr = 0L
let kIsNull (p: KPtr) : bool = p = 0L

let allocBuf (size: int) : KPtr =
    let p = nextPtr
    let aligned = max 4096 (((size + 4095) / 4096) * 4096)
    nextPtr <- nextPtr + int64 aligned
    memBlocks.[p] <- Array.zeroCreate<byte> aligned
    p

let resolveBuf (p: KPtr) : byte[] * int =
    let mutable found = false
    let mutable arr = [||]
    let mutable off = 0
    for kv in memBlocks do
        if not found && p >= kv.Key && p < kv.Key + int64 kv.Value.Length then
            found <- true
            arr <- kv.Value
            off <- int (p - kv.Key)
    if not found then failwithf "Invalid simulated kernel pointer: 0x%x" p
    (arr, off)

let pageAllocK () : KPtr = allocBuf 4096
let pageFreeK (p: KPtr) : unit = memBlocks.Remove p |> ignore
let pageFreeP (p: int64) : unit = memBlocks.Remove p |> ignore
let paddrOfKva (p: KPtr) : int64 = p

let kAdd (p: KPtr) (off: int<bytes>) : KPtr = p + int64 (int off)

let kZero (p: KPtr) (len: int<bytes>) : unit =
    let (arr, off) = resolveBuf p
    Array.fill arr off (int len) 0uy

let kCopy (dst: KPtr) (src: KPtr) (len: int<bytes>) : unit =
    let (dArr, dOff) = resolveBuf dst
    let (sArr, sOff) = resolveBuf src
    Buffer.BlockCopy(sArr, sOff, dArr, dOff, int len)

let kEq (a: KPtr) (b: KPtr) (len: int<bytes>) : bool =
    let (aArr, aOff) = resolveBuf a
    let (bArr, bOff) = resolveBuf b
    let mutable eq = true
    let mutable i = 0
    while eq && i < int len do
        if aArr.[aOff + i] <> bArr.[bOff + i] then eq <- false
        i <- i + 1
    eq

let kFill32 (p: KPtr) (count: int) (v: int) : unit =
    let (arr, bOff) = resolveBuf p
    for i in 0 .. count - 1 do
        let off = bOff + i * 4
        arr.[off] <- byte (v &&& 0xFF)
        arr.[off + 1] <- byte ((v >>> 8) &&& 0xFF)
        arr.[off + 2] <- byte ((v >>> 16) &&& 0xFF)
        arr.[off + 3] <- byte ((v >>> 24) &&& 0xFF)

let kRd8 (p: KPtr) (off: int<bytes>) : int =
    let (arr, bOff) = resolveBuf p
    int arr.[bOff + int off]

let kRd16 (p: KPtr) (off: int<bytes>) : int =
    let (arr, bOff) = resolveBuf p
    let i = bOff + int off
    int arr.[i] ||| (int arr.[i + 1] <<< 8)

let kRd32 (p: KPtr) (off: int<bytes>) : int =
    let (arr, bOff) = resolveBuf p
    let i = bOff + int off
    int arr.[i]
    ||| (int arr.[i + 1] <<< 8)
    ||| (int arr.[i + 2] <<< 16)
    ||| (int arr.[i + 3] <<< 24)

let kRd64 (p: KPtr) (off: int<bytes>) : int64 =
    let lo = uint64 (uint32 (kRd32 p off))
    let hi = uint64 (uint32 (kRd32 p (off + 4<bytes>)))
    int64 (lo ||| (hi <<< 32))

let kWr8 (p: KPtr) (off: int<bytes>) (v: int) : unit =
    let (arr, bOff) = resolveBuf p
    arr.[bOff + int off] <- byte (v &&& 0xFF)

let kWr32 (p: KPtr) (off: int<bytes>) (v: int) : unit =
    let (arr, bOff) = resolveBuf p
    let i = bOff + int off
    arr.[i] <- byte (v &&& 0xFF)
    arr.[i + 1] <- byte ((v >>> 8) &&& 0xFF)
    arr.[i + 2] <- byte ((v >>> 16) &&& 0xFF)
    arr.[i + 3] <- byte ((v >>> 24) &&& 0xFF)

let kWr64 (p: KPtr) (off: int<bytes>) (v: int64) : unit =
    kWr32 p off (int (v &&& 0xFFFFFFFFL))
    kWr32 p (off + 4<bytes>) (int (uint64 v >>> 32))

let kRdPtr (p: KPtr) (off: int<bytes>) : KPtr = kRd64 p off
let kWrPtr (p: KPtr) (off: int<bytes>) (v: KPtr) : unit = kWr64 p off v
let kWrDma (p: KPtr) (off: int<bytes>) (v: DmaAddr) : unit = kWr64 p off (int64 v)
let kRdDeadline (p: KPtr) (off: int<bytes>) : Deadline = kRd64 p off
let kWrDeadline (p: KPtr) (off: int<bytes>) (v: Deadline) : unit = kWr64 p off v

let mmioOf (v: int64) : MmioBase = v
let dmaOfDevice (v: int64) : DmaAddr = v * 1L<dma>
let dmaOfKva (p: KPtr) : DmaAddr = p * 1L<dma>
let dmaRaw (d: DmaAddr) : int64 = int64 d

// DMA buffers
let mutable private nextDmaId = 1
let private dmaMap = Dictionary<int, KPtr * int>()

let dmaPagesTry (p: int<pages>) : DmaBuf =
    let id = nextDmaId
    nextDmaId <- nextDmaId + 1
    let size = int p * 4096
    let ptr = allocBuf size
    dmaMap.[id] <- (ptr, size)
    id * 1<dmabuf>

let dmaPages (p: int<pages>) : DmaBuf = dmaPagesTry p
let dmaBufValid (b: DmaBuf) : bool = int b > 0 && dmaMap.ContainsKey(int b)
let dmaBufK (b: DmaBuf) : KPtr = fst dmaMap.[int b]
let dmaBufDma (b: DmaBuf) : DmaAddr = (fst dmaMap.[int b]) * 1L<dma>
let dmaBufAt (b: DmaBuf) (off: int64<bytes>) : DmaAddr = (int64 (dmaBufDma b) + int64 off) * 1L<dma>
let dmaFree (b: DmaBuf) : unit =
    match dmaMap.TryGetValue(int b) with
    | true, (ptr, _) ->
        dmaMap.Remove(int b) |> ignore
        memBlocks.Remove ptr |> ignore
    | _ -> ()

let dmaWmb () : unit = ()
let dmaRmb () : unit = ()

// Simulated IOMMU domain with strict read/write permission tracking.
let mutable private nextDomId = 1L
type SimIoMapping = { Kva: KPtr; CanRead: bool; CanWrite: bool }
type SimIoDomain() =
    let pages = Dictionary<int64, SimIoMapping>()
    let faults = HashSet<int64 * bool>() // (iovaPage, isWrite)
    member _.Map(iovaBase: int64, kvaBase: KPtr, pageCount: int, canRead: bool, canWrite: bool) =
        for i in 0 .. pageCount - 1 do
            pages.[iovaBase + int64 i * 4096L] <- { Kva = kvaBase + int64 i * 4096L; CanRead = canRead; CanWrite = canWrite }
    member _.Revoke(iovaBase: int64, pageCount: int) =
        for i in 0 .. pageCount - 1 do
            pages.Remove(iovaBase + int64 i * 4096L) |> ignore
    member _.Denied(iovaPage: int64, isWrite: bool) =
        faults.Contains(iovaPage, isWrite)
    member _.Translate(iova: uint64, len: int, isWrite: bool) : (byte[] * int) option =
        let pageBase = int64 (iova &&& 0xFFFFFFFFFFFFF000UL)
        let pageOff = int (iova &&& 0xFFFUL)
        if pageOff + len > 4096 then
            faults.Add(pageBase, isWrite) |> ignore
            None
        else
            match pages.TryGetValue pageBase with
            | true, m when (if isWrite then m.CanWrite else m.CanRead) ->
                let (arr, bOff) = resolveBuf m.Kva
                Some (arr, bOff + pageOff)
            | _ ->
                faults.Add(pageBase, isWrite) |> ignore
                None

let private ioDomains = Dictionary<int64, SimIoDomain>()
let createIoDomain () : IoDomain =
    let id = nextDomId
    nextDomId <- nextDomId + 1L
    ioDomains.[id] <- SimIoDomain()
    id

let mutable activeIoDomain : IoDomain = 0L

let ioSlot (p: int<pages>) : DmaAddr = (0x00000001_00000000L + int64 (int p) * 4096L) * 1L<dma>
let ioLoadDomain (h: KPtr) (off: int<bytes>) : IoDomain = kRd64 h off
let ioBindDomain (h: KPtr) (off: int<bytes>) (_b: Bdf) (d: IoDomain) : unit = kWr64 h off d
let ioDomainPresent (d: IoDomain) : bool = d <> 0L && ioDomains.ContainsKey d
let ioDomainAmd (_d: IoDomain) : bool = false
let ioDomainMap (d: IoDomain) (iova: DmaAddr) (kva: KPtr) (p: int<pages>) (deviceWrites: bool) : DmaAddr =
    // When deviceWrites=true, device gets write-only permission (matches ahciIsolationTest).
    // When deviceWrites=false, device gets read-only permission.
    ioDomains.[d].Map(int64 iova, kva, int p, not deviceWrites, deviceWrites)
    iova
let ioDomainMapBidirectional (d: IoDomain) (iova: DmaAddr) (kva: KPtr) (p: int<pages>) : DmaAddr =
    ioDomains.[d].Map(int64 iova, kva, int p, true, true)
    iova
let ioDomainFlush (_d: IoDomain) : unit = ()
let ioDomainRevoke (d: IoDomain) (iova: DmaAddr) (p: int<pages>) : unit =
    ioDomains.[d].Revoke(int64 iova, int p)
let ioDomainDenied (d: IoDomain) (iova: DmaAddr) (isWrite: bool) : bool =
    ioDomains.[d].Denied(int64 iova &&& 0xFFFFFFFFFFFFF000L, isWrite)
let ioMoveDomain (_d: IoDomain) (_id: int64<procidentity>) : unit = ()
let ioStopMaster (_b: Bdf) : unit = ()

// Active controller registry for MMIO dispatch
let mutable activeCtrl : AhciController = Unchecked.defaultof<AhciController>
let mutable irqTransitions = 0
let mutable lastIrqLevel = false

let private simHost =
    { new IAhciHost with
        member _.DmaRead(addr, dst, off, len) =
            if activeIoDomain <> 0L && addr >= 0x00000001_00000000UL then
                match ioDomains.[activeIoDomain].Translate(addr, len, false) with
                | Some (arr, bOff) ->
                    Buffer.BlockCopy(arr, bOff, dst, off, len)
                    true
                | None -> false
            else
                try
                    let (arr, bOff) = resolveBuf (int64 addr)
                    if bOff + len > arr.Length then false
                    else
                        Buffer.BlockCopy(arr, bOff, dst, off, len)
                        true
                with _ -> false

        member _.DmaWrite(addr, src, off, len) =
            if activeIoDomain <> 0L && addr >= 0x00000001_00000000UL then
                match ioDomains.[activeIoDomain].Translate(addr, len, true) with
                | Some (arr, bOff) ->
                    Buffer.BlockCopy(src, off, arr, bOff, len)
                    true
                | None -> false
            else
                try
                    let (arr, bOff) = resolveBuf (int64 addr)
                    if bOff + len > arr.Length then false
                    else
                        Buffer.BlockCopy(src, off, arr, bOff, len)
                        true
                with _ -> false

        member _.IrqSetLevel(asserted) =
            irqTransitions <- irqTransitions + 1
            lastIrqLevel <- asserted

        member _.ClockNowNs() = 0L
        member _.Log(_) = () }

let makeSimHost () = simHost

let regSub (m: MmioBase) (off: int<regoff>) : MmioBase = m + int64 (int off)
let regRd32 (m: MmioBase) (off: int<regoff>) : int =
    int (activeCtrl.Read32(uint64 (m + int64 (int off))))
let regWr32 (m: MmioBase) (off: int<regoff>) (v: int) : unit =
    activeCtrl.Write32(uint64 (m + int64 (int off)), uint32 v)
let regWrDmaHalves (m: MmioBase) (off: int<regoff>) (v: DmaAddr) : unit =
    let raw = int64 v
    regWr32 m off (int (raw &&& 0xFFFFFFFFL))
    regWr32 m (off + 4<regoff>) (int (uint64 raw >>> 32))
let regRd64Halves (m: MmioBase) (off: int<regoff>) : int64 =
    let lo = uint64 (uint32 (regRd32 m off))
    let hi = uint64 (uint32 (regRd32 m (off + 4<regoff>)))
    int64 (lo ||| (hi <<< 32))

// Timing (deterministic virtual clock for tests)
let mutable private simClockUs = 0L
let deadlineInUs (u: int64<us>) : Deadline = simClockUs + int64 u
let deadlineInMs (m: int64<ms>) : Deadline = simClockUs + int64 m * 1000L
let deadlinePassed (d: Deadline) : bool = simClockUs >= d
let deadlineNever : Deadline = System.Int64.MaxValue
let deadlineEarliest (a: Deadline) (b: Deadline) = min a b
let getMyPid () = 0 // direct boot probe, no process scheduler
let spinUs (u: int64<us>) : unit = simClockUs <- simClockUs + int64 u

// Logging & panic
let putS (_s: string) = ()
let putd (_n: int) = ()
let putx (_n: int) = ()
let putx16 (_n: int) = ()
let putx32 (_n: int) = ()
let putxL (_n: int64) = ()
let putc (_c: int) = ()
let nl () = ()
let kernelPanic (msg: string) : 'a = failwith ("kernelPanic: " + msg)

// PCI / MSI stubs
let bdfOf (b: int) (d: int) (f: int) : Bdf = (b <<< 8) ||| (d <<< 3) ||| f
let bdfBus (b: Bdf) = (b >>> 8) &&& 0xFF
let bdfDev (b: Bdf) = (b >>> 3) &&& 0x1F
let bdfFn (b: Bdf) = b &&& 0x7
let pciEnable (_b: Bdf) (_mem: bool) (_io: bool) (_bm: bool) = ()
let pciCapFind (_b: Bdf) (_capId: int) : int<regoff> = 0x50<regoff>
let pciRd16 (_b: Bdf) (_off: int<regoff>) : int = 0
let pciWr16 (_b: Bdf) (_off: int<regoff>) (_v: int) : unit = ()
let pciIntxDisable (_b: Bdf) : unit = ()
let pciIntxRoute _ (_b: Bdf) = -1 // MSI controller, no IOAPIC
let ioapicBindIntx _ (_w: IrqWait) = false
let ioapicRearmIntx _ (_w: IrqWait) = failwith "unexpected INTx rearm"
let ioapicUnbindIntx _ (_w: IrqWait) = failwith "unexpected INTx release"
let pciBarOf (_b: Bdf) (_idx: int) : int64 = 0L
let barIsMem (_bar: int64) : bool = false
let barMap (_bar: int64) : MmioBase = 0L
let msiProgram (_b: Bdf) (_vec: int) (_apic: int) : bool = true
let rtLapicId () : int = 0

// IRQ wait stubs
let mutable private nextIrqWait = 1
let irqWaitAlloc () : IrqWait =
    let w = nextIrqWait
    nextIrqWait <- nextIrqWait + 1
    w * 1<irqwait>
let irqWaitFree (_w: IrqWait) (_ok: bool) : bool = true
let irqWaitVector (w: IrqWait) : int = 32 + int w
let irqWaitCount (_w: IrqWait) : int = 0

// Ring stubs
let mutable private nextRingId = 1
let private rings = Dictionary<int, Queue<int>>()
let ringCreate (_cap: int) : int =
    let id = nextRingId
    nextRingId <- nextRingId + 1
    rings.[id] <- Queue<int>()
    id
let ringFree (id: int) : unit = rings.Remove id |> ignore
let ringTryWrite (id: int) (v: int) : int =
    rings.[id].Enqueue v
    1
let ringTryWriteWake (id: int) (v: int) : int = ringTryWrite id v
let ringTryRead (id: int) : int =
    if rings.[id].Count > 0 then rings.[id].Dequeue() else 0
let ringSetReaderSerial (_id: int) (_s: int) : unit = ()

// Bdev & request message stubs
let BDEV_AHCI = 2
let BDEV_READ = 1
let BDEV_WRITE = 2
let BDEV_FLUSH = 3
let BDEV_EINVAL = -22
let BDEV_EBOUNDS = -27
let BDEV_ENOMEM = -12
let BDEV_ETIMEDOUT = -110

let REQ_OP = 0
let REQ_UNIT = 8
let REQ_LBA = 16
let REQ_CNT = 24
let REQ_BUF = 32
let REQ_BOFF = 40

type RegBdev = { Kind: int; Ring: int; Port: int; BlockSize: int; Sectors: int64; MaxSectors: int; CtrlIdx: int; Ready: int }
let registeredBdevs = ResizeArray<RegBdev>()
let bdevRegister64 (kind: int) (ring: int) (port: int) (bs: int) (sectors: int64) (maxSec: int) (ctrlIdx: int) (ready: int) : int =
    let idx = registeredBdevs.Count
    registeredBdevs.Add { Kind = kind; Ring = ring; Port = port; BlockSize = bs; Sectors = sectors; MaxSectors = maxSec; CtrlIdx = ctrlIdx; Ready = ready }
    idx

let mutable private nextMsgId = 1
let private msgPayloads = Dictionary<int, KPtr>()
let msgCompletions = Dictionary<int, int>()
let private bufMap = Dictionary<int, KPtr * int>()
let mutable private nextBufId = 1

let allocUserBuf (size: int) : int * KPtr =
    let id = nextBufId
    nextBufId <- nextBufId + 1
    let ptr = allocBuf size
    bufMap.[id] <- (ptr, size)
    (id, ptr)

let makeBdevMsg (op: int) (port: int) (lba: int64) (cnt: int64) (bufId: int) (boff: int64) : int =
    let m = nextMsgId
    nextMsgId <- nextMsgId + 1
    let p = allocBuf 256
    kWr64 p (REQ_OP * 1<bytes>) (int64 op)
    kWr64 p (REQ_UNIT * 1<bytes>) (int64 port)
    kWr64 p (REQ_LBA * 1<bytes>) lba
    kWr64 p (REQ_CNT * 1<bytes>) cnt
    kWr64 p (REQ_BUF * 1<bytes>) (int64 bufId)
    kWr64 p (REQ_BOFF * 1<bytes>) boff
    msgPayloads.[m] <- p
    m

let msgPayloadK (m: int) : KPtr = msgPayloads.[m]
let bdevReqLba64 (m: int) : int64 = kRd64 (msgPayloadK m) (REQ_LBA * 1<bytes>)
let bdevAccept (_m: int) (_size: int) : int = 0
let bufAddrPtr (id: int) : KPtr =
    match bufMap.TryGetValue id with
    | true, (p, _) -> p
    | _ -> 0L
let bdevReqAddrK (m: int) : KPtr =
    let p = msgPayloadK m
    let bufId = int (kRd64 p (REQ_BUF * 1<bytes>))
    let boff = kRd64 p (REQ_BOFF * 1<bytes>)
    bufAddrPtr bufId + boff
let bdevComplete (m: int) (st: int) : unit = msgCompletions.[m] <- st

// Unused power/process stubs required for drivers/storage/ahci.fs compilation
type RecvEndpoint = int
type SendEndpoint = int
type SyncEvent =
    | Never
    | Recv of int
    | WaitIrq of IrqWait
    | Choose of SyncEvent * SyncEvent
    | Wrap of SyncEvent * (int -> int)
let ENDPOINT_CLOSED = -999
let bufCapStrict () = ()
let bufTakeGrant (_b: int) = 1
let bufIsContig (_b: int) = 1
let bufCap (_b: int) = 4096
let bufRelease (_b: int) = ()
let endpointTrySend (_ep: SendEndpoint) (_v: int) = 1
let endpointRecvEvent (_ep: RecvEndpoint) = Recv 0
let endpointTryRead3 (_ep: RecvEndpoint) = struct (1, 0, 0, 0)
let sync (_ev: SyncEvent) (_t: int) = 0
let syncUntil (_ev: SyncEvent) (_dl: Deadline) = 0
let heapSize (n: int64<bytes>) = n
let procIdentityPid (id: int64<procidentity>) = id
let procSerialOf (pid: int) = pid
module Rt =
    let spawnWithIdentity (_name: string) (_a: int) (_h: int64<bytes>) (_s: int64<bytes>) (_arg: 'T) (_fn: 'T -> unit) : int64<procidentity> = 0L<procidentity>
"""

let private runnerCode = """
open System
open FakeAhci
open FakeAhci.AhciRegs

let mutable private passed = 0
let mutable private failed = 0

let private check (name: string) (cond: bool) =
    if cond then
        passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s" name

let private checkEq (name: string) (actual: 'a) (expected: 'a) =
    if actual = expected then
        passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s (expected %A, got %A)" name expected actual

let private fillPattern (ptr: KPtr) (seed: byte) (len: int) =
    let (arr, off) = resolveBuf ptr
    for i in 0 .. len - 1 do
        arr.[off + i] <- byte ((int seed + i * 31) &&& 0xFF)

let private readBytes (ptr: KPtr) (len: int) : byte[] =
    let (arr, off) = resolveBuf ptr
    let dst = Array.zeroCreate<byte> len
    Buffer.BlockCopy(arr, off, dst, 0, len)
    dst

let private makeHba (ctrl: AhciController) (ioDom: IoDomain) =
    activeCtrl <- ctrl
    activeIoDomain <- ioDom
    registeredBdevs.Clear()
    msgCompletions.Clear()
    let h = pageAllocK ()
    kZero h 4096<bytes>
    ahSet h AH_IDX 0
    ahSetMmio h AH_ABAR 0L
    ahSet h AH_RING (ringCreate 64)
    if ioDom <> 0L then
        ioBindDomain h (AH_IOMMU * 1<bytes>) 0 ioDom
    h

let private runNonTranslatedInterop () =
    let cfg = { AhciConfig.Default with PortCount = 3; DefaultDiskSectors = 4096UL; DefaultSerialPrefix = "INTRP" }
    let ctrl = AhciController(makeSimHost (), cfg)
    // Detach port 2 to ensure drivers/storage/ahci.fs skips empty ports cleanly.
    check "Detach empty port 2" (ctrl.DetachDisk 2)

    let h = makeHba ctrl 0L
    let nPorts = ahciInitHba h false
    checkEq "ahciInitHba found 2 active SATA ports" nPorts 2
    checkEq "BOHC handoff cleared BOS" (ctrl.Read32(uint64 HbaBohc) &&& BohcBos) 0u
    checkEq "BOHC handoff set OOS" (ctrl.Read32(uint64 HbaBohc) &&& BohcOos) BohcOos
    checkEq "HBA reset ran once" ctrl.Stats.HbaResets 1UL
    checkEq "bdevRegister64 called twice" registeredBdevs.Count 2
    checkEq "bdev0 sectors match disk" registeredBdevs.[0].Sectors 4096L
    checkEq "bdev0 block size = 512" registeredBdevs.[0].BlockSize 512
    checkEq "bdev1 sectors match disk" registeredBdevs.[1].Sectors 4096L

    // Verify FIS delivery happened during real ahciIdentify
    let p0 = ahGetPtr h AH_PORTS
    let p1 = ahGetPtr h (AH_PORTS + 8)
    let pioFis0 = ctrl.LastPioSetupFis 0
    let d2hFis0 = ctrl.LastD2hFis 0
    checkEq "Port 0 PIO Setup FIS delivered (0x5F)" pioFis0.[0] FisTypePioSetup
    checkEq "Port 0 D2H FIS delivered (0x34)" d2hFis0.[0] FisTypeD2h
    checkEq "Port 0 D2H FIS status ready (0x50)" d2hFis0.[2] AtaStReady

    // Enable GHC.IE so IRQ gating is exercised end-to-end
    ctrl.Write32(uint64 HbaGhc, GhcAe ||| GhcIe)
    check "IRQ quiet after init" (not ctrl.IrqAsserted)

    // Single-sector WRITE + READ on port 0 via real ahciAccept / ahciStartNext / ahciCheck
    let (wBufId, wPtr) = allocUserBuf 512
    let (rBufId, rPtr) = allocUserBuf 512
    fillPattern wPtr 0x55uy 512
    let mW = makeBdevMsg BDEV_WRITE 0 10L 1L wBufId 0L
    ahciAccept h mW
    ahciStartNext p0
    check "IRQ asserted after port 0 WRITE completes" ctrl.IrqAsserted
    checkEq "HBA.IS bit 0 set" (ctrl.Read32(uint64 HbaIs)) 1u
    ahciCheck p0
    checkEq "WRITE completed with status 0" msgCompletions.[mW] 0
    check "IRQ deasserted after ahciAck" (not ctrl.IrqAsserted)
    checkEq "HBA.IS cleared after ahciAck" (ctrl.Read32(uint64 HbaIs)) 0u

    let mR = makeBdevMsg BDEV_READ 0 10L 1L rBufId 0L
    ahciAccept h mR
    ahciStartNext p0
    ahciCheck p0
    checkEq "READ completed with status 0" msgCompletions.[mR] 0
    checkEq "1-sector round-trip matches" (readBytes rPtr 512) (readBytes wPtr 512)

    // Multi-sector (16 sectors = 8 KiB) WRITE + READ round-trip
    let (mwId, mwPtr) = allocUserBuf 8192
    let (mrId, mrPtr) = allocUserBuf 8192
    fillPattern mwPtr 0xA3uy 8192
    let mMw = makeBdevMsg BDEV_WRITE 0 200L 16L mwId 0L
    ahciAccept h mMw
    ahciStartNext p0
    ahciCheck p0
    checkEq "16-sector WRITE ok" msgCompletions.[mMw] 0

    let mMr = makeBdevMsg BDEV_READ 0 200L 16L mrId 0L
    ahciAccept h mMr
    ahciStartNext p0
    ahciCheck p0
    checkEq "16-sector READ ok" msgCompletions.[mMr] 0
    checkEq "16-sector round-trip matches" (readBytes mrPtr 8192) (readBytes mwPtr 8192)

    // FLUSH CACHE EXT
    let mF = makeBdevMsg BDEV_FLUSH 0 0L 0L 0 0L
    ahciAccept h mF
    ahciStartNext p0
    ahciCheck p0
    checkEq "FLUSH completed with status 0" msgCompletions.[mF] 0
    checkEq "Disk flush count = 1" ctrl.Stats.Flushes 1UL

    // Multi-port parallel execution via ahciRetire
    let (p0wId, p0wPtr) = allocUserBuf 1024
    let (p1wId, p1wPtr) = allocUserBuf 1024
    let (p0rId, p0rPtr) = allocUserBuf 1024
    let (p1rId, p1rPtr) = allocUserBuf 1024
    fillPattern p0wPtr 0x11uy 1024
    fillPattern p1wPtr 0x77uy 1024
    let m0w = makeBdevMsg BDEV_WRITE 0 500L 2L p0wId 0L
    let m1w = makeBdevMsg BDEV_WRITE 1 500L 2L p1wId 0L
    ahciAccept h m0w
    ahciAccept h m1w
    let busyStart = ahciStartPass h
    checkEq "Both ports in flight concurrently" busyStart 2
    checkEq "HBA.IS has bits 0 and 1" (ctrl.Read32(uint64 HbaIs)) 3u
    let busyAfter = ahciRetire h
    checkEq "Both ports retired cleanly" busyAfter 0
    checkEq "Port 0 parallel write ok" msgCompletions.[m0w] 0
    checkEq "Port 1 parallel write ok" msgCompletions.[m1w] 0
    check "IRQ deasserted after both ports retired" (not ctrl.IrqAsserted)

    let m0r = makeBdevMsg BDEV_READ 0 500L 2L p0rId 0L
    let m1r = makeBdevMsg BDEV_READ 1 500L 2L p1rId 0L
    ahciAccept h m0r
    ahciAccept h m1r
    ahciStartPass h |> ignore
    ahciRetire h |> ignore
    checkEq "Port 0 data isolated" (readBytes p0rPtr 1024) (readBytes p0wPtr 1024)
    checkEq "Port 1 data isolated" (readBytes p1rPtr 1024) (readBytes p1wPtr 1024)

    // Out-of-range request rejected by ahciStartNext with BDEV_EBOUNDS
    let mOob = makeBdevMsg BDEV_READ 0 4095L 2L rBufId 0L
    ahciAccept h mOob
    ahciStartNext p0
    checkEq "OOB read rejected with BDEV_EBOUNDS" msgCompletions.[mOob] BDEV_EBOUNDS

    // Hardware-level out-of-range LBA + ahciRecover COMRESET + revalidation
    let rawBuf = dmaPages 1<pages>
    ahciBuild p0 0x25 4096L 1 (dmaBufDma rawBuf) 512<bytes> 0
    ahciIssue p0
    let stOob = ahciPoll p0
    check "ahciPoll reports error on OOB LBA" (stOob > 0 && (stOob &&& 0x20000) <> 0 && (stOob &&& 0x01) <> 0)
    ahciAck p0
    check "ahciRecover succeeds via COMRESET" (ahciRecover p0)
    checkEq "COMRESET recorded in controller stats" ctrl.Stats.ComResets 1UL
    checkEq "ahciIdentify revalidates disk after COMRESET" (ahciIdentify p0 false) 1

    // Hardware-level invalid ATA command (0xFE) + ahciRecover
    ahciBuild p0 0xFE 0L 1 (dmaBufDma rawBuf) 512<bytes> 0
    ahciIssue p0
    let stBad = ahciPoll p0
    check "ahciPoll reports error on invalid cmd" (stBad > 0 && (stBad &&& 0x01) <> 0)
    ahciAck p0
    check "ahciRecover succeeds after invalid cmd" (ahciRecover p0)
    dmaFree rawBuf

    // Disk data survives COMRESET cleanly
    let (postId, postPtr) = allocUserBuf 512
    let mPost = makeBdevMsg BDEV_READ 0 10L 1L postId 0L
    ahciAccept h mPost
    ahciStartNext p0
    ahciCheck p0
    checkEq "Data intact after COMRESET recovery" (readBytes postPtr 512) (readBytes wPtr 512)

    // Hotplug identity change detected by ahciIdentify
    let otherDisk = SataDisk(2048UL, "NEWDISK0001", "Replacement Drive", "2.0", 0x50014EE000009999UL)
    check "Swap disk on port 0" (ctrl.AttachDisk(0, otherDisk))
    checkEq "ahciIdentify detects changed identity" (ahciIdentify p0 false) 0

let private runIommuTranslatedInterop () =
    let cfg = { AhciConfig.Default with PortCount = 1; DefaultDiskSectors = 1024UL; DefaultSerialPrefix = "IOMMU" }
    let ctrl = AhciController(makeSimHost (), cfg)
    let dom = createIoDomain ()
    let h = makeHba ctrl dom

    // test=true executes drivers/storage/ahci.fs's real ahciIsolationTest against fakeahci!
    let nPorts = ahciInitHba h true
    checkEq "IOMMU ahciInitHba succeeded" nPorts 1
    let p0 = ahGetPtr h AH_PORTS

    // Partial-page (512B bounce buffer) translated WRITE + READ
    let (wId, wPtr) = allocUserBuf 512
    let (rId, rPtr) = allocUserBuf 512
    fillPattern wPtr 0xE7uy 512
    let mW = makeBdevMsg BDEV_WRITE 0 5L 1L wId 0L
    ahciAccept h mW
    ahciStartNext p0
    ahciCheck p0
    checkEq "IOMMU partial-page WRITE ok" msgCompletions.[mW] 0

    let mR = makeBdevMsg BDEV_READ 0 5L 1L rId 0L
    ahciAccept h mR
    ahciStartNext p0
    ahciCheck p0
    checkEq "IOMMU partial-page READ ok" msgCompletions.[mR] 0
    checkEq "IOMMU partial-page round-trip matches" (readBytes rPtr 512) (readBytes wPtr 512)

    // Full-page (4096B zero-copy) translated WRITE + READ
    let (fwId, fwPtr) = allocUserBuf 4096
    let (frId, frPtr) = allocUserBuf 4096
    fillPattern fwPtr 0x2Buy 4096
    let mFw = makeBdevMsg BDEV_WRITE 0 32L 8L fwId 0L
    ahciAccept h mFw
    ahciStartNext p0
    ahciCheck p0
    checkEq "IOMMU full-page WRITE ok" msgCompletions.[mFw] 0

    let mFr = makeBdevMsg BDEV_READ 0 32L 8L frId 0L
    ahciAccept h mFr
    ahciStartNext p0
    ahciCheck p0
    checkEq "IOMMU full-page READ ok" msgCompletions.[mFr] 0
    checkEq "IOMMU full-page round-trip matches" (readBytes frPtr 4096) (readBytes fwPtr 4096)

runNonTranslatedInterop ()
runIommuTranslatedInterop ()

printfn "AHCI model interop: %d passed, %d failed (total %d)" passed failed (passed + failed)
if failed <> 0 then exit 1
"""

let private tmpDir = Path.Combine(Path.GetTempPath(), "ahci_interop_" + Guid.NewGuid().ToString("N"))
Directory.CreateDirectory tmpDir |> ignore

try
    let shimPath = Path.Combine(tmpDir, "HostShim.fs")
    let runnerPath = Path.Combine(tmpDir, "InteropRunner.fsx")
    File.WriteAllText(shimPath, hostShimCode)
    let driverScript =
        sprintf "#load @\"%s\"\n#load @\"%s\"\n#load @\"%s\"\n#load @\"%s\"\n%s"
            (Path.Combine(coreDir, "AhciRegs.fs"))
            (Path.Combine(coreDir, "AhciController.fs"))
            shimPath
            osAhciPath
            runnerCode
    File.WriteAllText(runnerPath, driverScript)

    let psi = ProcessStartInfo("dotnet")
    psi.ArgumentList.Add("fsi")
    psi.ArgumentList.Add("--define:HOST_TEST")
    psi.ArgumentList.Add(runnerPath)
    psi.UseShellExecute <- false
    psi.RedirectStandardOutput <- true
    psi.RedirectStandardError <- true
    use proc = Process.Start(psi)
    let stdout = proc.StandardOutput.ReadToEnd()
    let stderr = proc.StandardError.ReadToEnd()
    proc.WaitForExit()
    printf "%s" stdout
    if not (String.IsNullOrEmpty stderr) then
        eprintf "%s" stderr
    if proc.ExitCode <> 0 then
        exit proc.ExitCode
finally
    try
        if Directory.Exists tmpDir then
            Directory.Delete(tmpDir, true)
    with _ -> ()

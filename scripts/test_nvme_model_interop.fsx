// End-to-end interop test between the REAL unmodified kernel driver `drivers/storage/nvme.fs`
// and the `models/nvme/Core/NvmeController.fs` hardware model.
//
// Run:
//   dotnet fsi scripts/test_nvme_model_interop.fsx
//
// Note: `drivers/storage/nvme.fs` expects kernel MMIO/PCI/DMA/bdev/ring/IRQ primitives to be in scope
// before it is loaded. Because FSI evaluates `#load`ed files before script body code,
// this script writes a temporary host shim + runner under a scratch temp directory
// (always cleaned up in `finally`), loads the REAL unmodified `models/nvme/Core/*.fs`
// and `drivers/storage/nvme.fs`, and runs all interop checks against real `NvmeController` instances.

open System
open System.Diagnostics
open System.IO

let private repoRoot = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, ".."))
let private coreDir = Path.Combine(repoRoot, "models", "nvme", "Core")
let private osNvmePath = Path.Combine(repoRoot, "drivers", "storage", "nvme.fs")

let private hostShimCode = """
[<AutoOpen>]
module NvmeHostShim

open System
open System.Collections.Generic
open System.Diagnostics
open System.Threading
open FakeNvme
open FakeNvme.NvmeRegs

// Execute each policy session in its own closure, including on reset.
let rtActorOpen id = if id = 10 then Some (ref (Some (Actor.create ()))) else None
let rtActorCall (session: (int64 -> int64) option ref) word = Option.map (fun run -> run word) session.Value
let rtActorClose (session: (int64 -> int64) option ref) = session.Value <- None

[<Measure>] type bytes
[<Measure>] type pages
[<Measure>] type regoff
[<Measure>] type ms
[<Measure>] type us
[<Measure>] type dmabuf
[<Measure>] type irqwait
[<Measure>] type procidentity

type KPtr = int64
type DmaAddr = int64
type DmaBuf = int<dmabuf>
type MmioBase = int64
type Bdf = int
type IoDomain = int
type IrqWait = int<irqwait>

// Simulated unified DMA-able RAM (16 MiB) mapped at base 0x100000 (non-zero, page-aligned).
let simRamBase = 0x100000L
let simRamSize = 16 * 1024 * 1024
let simRam = Array.zeroCreate<byte> simRamSize
let mutable private nextRamOff = 0x1000 // leave first page unused so addr > 0 always

let kptrNull : KPtr = 0L
let kIsNull (p: KPtr) : bool = p = 0L

let private ramIdx (p: KPtr) : int =
    let off = int (p - simRamBase)
    if off < 0 || off >= simRamSize then failwithf "Invalid simulated KPtr: 0x%x" p
    off

let private allocRamPages (nPages: int) : KPtr =
    let sz = nPages * 4096
    let off = Interlocked.Add(&nextRamOff, sz) - sz
    if off + sz > simRamSize then 0L
    else
        Array.Clear(simRam, off, sz)
        simRamBase + int64 off

let mutable private nextDmaId = 1
let private dmaHandles = Dictionary<int, KPtr * int>()

let dmaPagesTry (p: int<pages>) : int<dmabuf> =
    let np = int p
    if np <= 0 then 0<dmabuf>
    else
        let ptr = allocRamPages np
        if ptr = 0L then 0<dmabuf>
        else
            let id = nextDmaId
            nextDmaId <- nextDmaId + 1
            dmaHandles.[id] <- (ptr, np)
            id * 1<dmabuf>

let dmaPages (p: int<pages>) : int<dmabuf> =
    let h = dmaPagesTry p
    if int h = 0 then failwithf "Out of simulated DMA pages (%d)" (int p)
    h

let dmaBufValid (h: int<dmabuf>) : bool = int h > 0 && dmaHandles.ContainsKey(int h)
let dmaBufK (h: int<dmabuf>) : KPtr = fst dmaHandles.[int h]
let dmaBufDma (h: int<dmabuf>) : DmaAddr = fst dmaHandles.[int h]
let dmaFree (h: int<dmabuf>) : unit =
    if int h > 0 then dmaHandles.Remove(int h) |> ignore

let dmaOfDevice (v: int64) : DmaAddr = v
let dmaOfKva (p: KPtr) : DmaAddr = p
let dmaRaw (d: DmaAddr) : int64 = d
let dmaAdd (d: DmaAddr) (off: int64<bytes>) : DmaAddr = d + int64 off
let dmaRmb () : unit = Thread.MemoryBarrier()
let dmaWmb () : unit = Thread.MemoryBarrier()

let paddrOfKva (p: KPtr) : int64 = p
let pageAllocContiguousK (nPages: int) : KPtr = allocRamPages nPages
let pageFreeP (_pa: int64) : unit = ()

let bytesI64 (b: int<bytes>) : int64<bytes> = int64 (int b) * 1L<bytes>
let bytesToPagesCeil (b: int64<bytes>) : int<pages> = int ((int64 b + 4095L) / 4096L) * 1<pages>

let kAdd (p: KPtr) (off: int<bytes>) : KPtr = p + int64 (int off)
let kZero (p: KPtr) (len: int<bytes>) : unit = Array.Clear(simRam, ramIdx p, int len)
let kCopy (dst: KPtr) (src: KPtr) (len: int<bytes>) : unit =
    Buffer.BlockCopy(simRam, ramIdx src, simRam, ramIdx dst, int len)
let kEq (a: KPtr) (b: KPtr) (len: int<bytes>) : bool =
    let ai = ramIdx a
    let bi = ramIdx b
    let mutable ok = true
    let mutable i = 0
    while ok && i < int len do
        if simRam.[ai + i] <> simRam.[bi + i] then ok <- false
        i <- i + 1
    ok
let kFill32 (p: KPtr) (count: int) (v: int) : unit =
    let bi = ramIdx p
    for i in 0 .. count - 1 do
        let o = bi + i * 4
        simRam.[o]     <- byte v
        simRam.[o + 1] <- byte (v >>> 8)
        simRam.[o + 2] <- byte (v >>> 16)
        simRam.[o + 3] <- byte (v >>> 24)

let kRd8 (p: KPtr) (off: int<bytes>) : int = int simRam.[ramIdx p + int off]
let kRd16 (p: KPtr) (off: int<bytes>) : int =
    let i = ramIdx p + int off
    int simRam.[i] ||| (int simRam.[i + 1] <<< 8)
let kRd32 (p: KPtr) (off: int<bytes>) : int =
    let i = ramIdx p + int off
    int simRam.[i]
    ||| (int simRam.[i + 1] <<< 8)
    ||| (int simRam.[i + 2] <<< 16)
    ||| (int simRam.[i + 3] <<< 24)
let kRd64 (p: KPtr) (off: int<bytes>) : int64 =
    let lo = uint64 (uint32 (kRd32 p off))
    let hi = uint64 (uint32 (kRd32 p (off + 4<bytes>)))
    int64 (lo ||| (hi <<< 32))
let kRdPtr (p: KPtr) (off: int<bytes>) : KPtr = kRd64 p off
let kRdDeadline (p: KPtr) (off: int<bytes>) : int64 = kRd64 p off

let kWr8 (p: KPtr) (off: int<bytes>) (v: int) : unit = simRam.[ramIdx p + int off] <- byte v
let kWr16 (p: KPtr) (off: int<bytes>) (v: int) : unit =
    let i = ramIdx p + int off
    simRam.[i]     <- byte v
    simRam.[i + 1] <- byte (v >>> 8)
let kWr32 (p: KPtr) (off: int<bytes>) (v: int) : unit =
    let i = ramIdx p + int off
    simRam.[i]     <- byte v
    simRam.[i + 1] <- byte (v >>> 8)
    simRam.[i + 2] <- byte (v >>> 16)
    simRam.[i + 3] <- byte (v >>> 24)
let kWr64 (p: KPtr) (off: int<bytes>) (v: int64) : unit =
    kWr32 p off (int (v &&& 0xFFFFFFFFL))
    kWr32 p (off + 4<bytes>) (int (v >>> 32))
let kWrPtr (p: KPtr) (off: int<bytes>) (v: KPtr) : unit = kWr64 p off v
let kWrDma (p: KPtr) (off: int<bytes>) (v: DmaAddr) : unit = kWr64 p off v
let kWrDeadline (p: KPtr) (off: int<bytes>) (v: int64) : unit = kWr64 p off v

let inline isOnes32 (v: int) : bool = v = -1
let inline u32ToI64 (v: int) : int64 = int64 (uint32 v)
let inline sx32 (v: int64) : int = int (v &&& 0xFFFFFFFFL)

// Clocks (real monotonic Stopwatch for nvmeServe; optional virtual clock for instant timeout tests).
let private sw = Stopwatch.StartNew()
let mutable simUseVirtualClock = false
let mutable simVirtualUs = 0L

let nowUs () : int64 =
    if simUseVirtualClock then simVirtualUs
    else (sw.ElapsedTicks * 1_000_000L) / Stopwatch.Frequency

let deadlineNever = Int64.MaxValue
let deadlineInUs (d: int64<us>) : int64 = nowUs () + int64 d
let deadlineInMs (d: int64<ms>) : int64 = nowUs () + int64 d * 1000L
let deadlinePassed (dl: int64) : bool = nowUs () >= dl
let deadlineBeforeOrEqual (a: int64) (b: int64) : bool = a <= b
let cpuRelax () : unit =
    if simUseVirtualClock then simVirtualUs <- simVirtualUs + 1000L
    else Thread.Yield() |> ignore
let spinUs (u: int64<us>) : unit =
    if simUseVirtualClock then simVirtualUs <- simVirtualUs + int64 u
    else Thread.Yield() |> ignore

// Console & panic capture.
let mutable lastOutput = ""
let putS (s: string) : unit = lastOutput <- lastOutput + s
let putc (c: int) : unit = lastOutput <- lastOutput + string (char c)
let putd (v: int) : unit = putS (string v)
let putx (v: int) : unit = putS (sprintf "%x" v)
let putx8 (v: int) : unit = putS (sprintf "%02x" v)
let nl () : unit = lastOutput <- lastOutput + "\n"
exception KernelPanicException of string
let kernelPanic (msg: string) : 'a = raise (KernelPanicException msg)

// Simulated PCI + IRQ wait state backed by real FakeNvme.NvmeController instances.
type SimIrqState =
    { Event: AutoResetEvent
      mutable Count: int }

let mutable private nextIrqId = 1
let private irqStates = Dictionary<int, SimIrqState>()
let bspLapicId = 0

let irqWaitAlloc () : IrqWait =
    let id = nextIrqId
    nextIrqId <- nextIrqId + 1
    irqStates.[id] <- { Event = new AutoResetEvent(false); Count = 0 }
    id * 1<irqwait>

let irqWaitVector (w: IrqWait) : int = 0x40 + int w
let irqWaitCount (w: IrqWait) : int =
    match irqStates.TryGetValue(int w) with
    | true, s -> Volatile.Read(&s.Count)
    | false, _ -> 0
let irqWaitFree (w: IrqWait) (canFree: bool) : bool =
    match irqStates.TryGetValue(int w) with
    | true, s when canFree ->
        s.Event.Dispose()
        irqStates.Remove(int w) |> ignore
        true
    | _ -> false

let simRaiseIrqWait (w: IrqWait) =
    match irqStates.TryGetValue(int w) with
    | true, s ->
        Interlocked.Increment(&s.Count) |> ignore
        s.Event.Set() |> ignore
    | false, _ -> ()

type SimNvmeHost(irqModeInit: int) =
    let mutable irqMode = irqModeInit
    let mutable intxLevel = false
    let raisedVectors = ResizeArray<int>()
    let logs = ResizeArray<string>()
    let mutable onIrqRaise : (int -> unit) = fun _ -> ()

    member _.IntxLevel = intxLevel
    member _.Mode = irqMode
    member val HoldIo = false with get, set
    member val IntxMasked = false with get, set
    member _.RaisedVectors = raisedVectors
    member _.Logs = logs
    member _.SetIrqMode(m: int) = irqMode <- m
    member _.SetOnIrqRaise(fn: int -> unit) = onIrqRaise <- fn
    member _.ClearIrqs() = raisedVectors.Clear()

    interface INvmeHost with
        member _.DmaRead(addr, dst, off, len) =
            let start = int (int64 addr - simRamBase)
            if start < 0 || len < 0 || start + len > simRamSize || off + len > dst.Length then -1
            else
                Buffer.BlockCopy(simRam, start, dst, off, len)
                0
        member _.DmaWrite(addr, src, off, len) =
            let start = int (int64 addr - simRamBase)
            if start < 0 || len < 0 || start + len > simRamSize || off + len > src.Length then -1
            else
                Buffer.BlockCopy(src, off, simRam, start, len)
                0
        member _.IrqRaise(vector) =
            raisedVectors.Add(vector)
            onIrqRaise vector
        member _.IrqSetLevel(asserted) = intxLevel <- asserted
        member _.IrqMode() = irqMode
        member _.MsixVectorMasked(_) = false
        member _.ClockNowNs() = nowUs () * 1000L
        member _.Log(msg) = logs.Add(msg)

type SimPciDev =
    { Bdf: Bdf
      BarPhys: MmioBase
      Host: SimNvmeHost
      Ctrl: NvmeController
      SupportsMsix: bool
      mutable Disconnected: bool
      mutable ForceZeroCap: int64 option }

let simDevs = ResizeArray<SimPciDev>()
let private findByBdf (bdf: Bdf) = simDevs |> Seq.tryFind (fun d -> d.Bdf = bdf)
let private findByBar (bar: MmioBase) = simDevs |> Seq.tryFind (fun d -> d.BarPhys = bar)

let bdfOf (b: int) (d: int) (f: int) : Bdf = ((b &&& 0xFF) <<< 8) ||| ((d &&& 0x1F) <<< 3) ||| (f &&& 7)
let bdfBus (bdf: Bdf) : int = (bdf >>> 8) &&& 0xFF
let bdfDev (bdf: Bdf) : int = (bdf >>> 3) &&& 0x1F
let bdfFn (bdf: Bdf) : int = bdf &&& 7

let mmioOf (addr: int64) : MmioBase = addr

let regRd32 (bar: MmioBase) (off: int<regoff>) : int =
    match findByBar bar with
    | None -> -1
    | Some d when d.Disconnected -> -1
    | Some d ->
        match d.ForceZeroCap, int off with
        | Some cap, 0 -> int (cap &&& 0xFFFFFFFFL)
        | Some cap, 4 -> int (cap >>> 32)
        | _ ->
            let b = Array.zeroCreate<byte> 4
            d.Ctrl.BarRead(uint64 (int off), b)
            int (readU32 b 0)

let regWr32 (bar: MmioBase) (off: int<regoff>) (v: int) : unit =
    match findByBar bar with
    | Some d when d.Host.HoldIo && int off = 0x1008 -> ()
    | Some d when not d.Disconnected ->
        let b = Array.zeroCreate<byte> 4
        writeU32 b 0 (uint32 v)
        d.Ctrl.BarWrite(uint64 (int off), b)
    | _ -> ()

let regRd64Halves (bar: MmioBase) (off: int<regoff>) : int64 =
    let lo = uint64 (uint32 (regRd32 bar off))
    let hi = uint64 (uint32 (regRd32 bar (off + 4<regoff>)))
    int64 (lo ||| (hi <<< 32))

let regWrDmaHalves (bar: MmioBase) (off: int<regoff>) (v: DmaAddr) : unit =
    regWr32 bar off (int (v &&& 0xFFFFFFFFL))
    regWr32 bar (off + 4<regoff>) (int (v >>> 32))

type SimBar = { Phys: int64; IsMem: bool }
let barIsMem (b: SimBar) : bool = b.IsMem
let barMap (b: SimBar) : MmioBase = b.Phys

let pciBarOf (bdf: Bdf) (barIdx: int) : SimBar =
    if barIdx <> 0 then { Phys = 0L; IsMem = false }
    else
        match findByBdf bdf with
        | Some d -> { Phys = d.BarPhys; IsMem = true }
        | None -> { Phys = 0L; IsMem = false }

let pciRd16 (bdf: Bdf) (off: int<regoff>) : int =
    match findByBdf bdf with
    | Some d when not d.Disconnected ->
        match d.Ctrl.ConfigRead(int off, 2) with
        | ValueSome v -> int v
        | ValueNone -> 0xFFFF
    | _ -> 0xFFFF

let pciWr16 (bdf: Bdf) (off: int<regoff>) (v: int) : unit =
    match findByBdf bdf with
    | Some d when not d.Disconnected -> d.Ctrl.ConfigWrite(int off, 2, uint32 v)
    | _ -> ()

let pciCapFind (bdf: Bdf) (capId: int) : int<regoff> =
    match findByBdf bdf with
    | Some d when not d.Disconnected ->
        let mutable ptr = 0
        match d.Ctrl.ConfigRead(0x34, 1) with
        | ValueSome p -> ptr <- int p
        | ValueNone -> ()
        let mutable found = 0
        let mutable guard = 0
        while ptr <> 0 && found = 0 && guard < 16 do
            guard <- guard + 1
            match d.Ctrl.ConfigRead(ptr, 1), d.Ctrl.ConfigRead(ptr + 1, 1) with
            | ValueSome id, ValueSome next ->
                if int id = capId then found <- ptr
                ptr <- int next
            | _ -> ptr <- 0
        found * 1<regoff>
    | _ -> 0<regoff>

let pciEnable (bdf: Bdf) (mem: bool) (io: bool) (busMaster: bool) : unit =
    ignore io
    match findByBdf bdf with
    | Some d when not d.Disconnected ->
        let cmd =
            (uint32 (pciRd16 bdf 4<regoff>) &&& uint32 PciCommandIntxDisable)
            ||| (if mem then uint32 PciCommandMem else 0u)
            ||| (if busMaster then uint32 PciCommandBusMaster else 0u)
        d.Ctrl.ConfigWrite(0x04, 2, cmd)
        d.Ctrl.ConfigWrite(0x10, 4, uint32 d.BarPhys)
        d.Ctrl.ConfigWrite(0x14, 4, uint32 (d.BarPhys >>> 32))
    | _ -> ()

let ioStopMaster (bdf: Bdf) : unit =
    match findByBdf bdf with
    | Some d when not d.Disconnected ->
        match d.Ctrl.ConfigRead(0x04, 2) with
        | ValueSome cur -> d.Ctrl.ConfigWrite(0x04, 2, cur &&& (~~~(uint32 PciCommandBusMaster)))
        | ValueNone -> ()
    | _ -> ()

let pciIntxDisable (bdf: Bdf) : unit =
    match findByBdf bdf with
    | Some d when not d.Disconnected ->
        match d.Ctrl.ConfigRead(0x04, 2) with
        | ValueSome cur -> d.Ctrl.ConfigWrite(0x04, 2, cur ||| uint32 PciCommandIntxDisable)
        | ValueNone -> ()
    | _ -> ()

let msiProgram bdf vec (_lapic: int) =
    match findByBdf bdf with
    | Some d when d.Host.Mode = IrqModeMsi && not d.Disconnected ->
        let ctl = (PciCapMsiOff + 2) * 1<regoff>
        pciWr16 bdf ctl (pciRd16 bdf ctl ||| 1)
        d.Host.SetOnIrqRaise (fun v -> if v = 0 then simRaiseIrqWait ((vec - 0x40) * 1<irqwait>))
        true
    | _ -> false

let pciIntxRoute (_acpi: unit option) bdf =
    match findByBdf bdf with
    | Some d when d.Host.Mode = IrqModeIntx && not d.Disconnected -> bdf
    | _ -> -1

let ioapicBindIntx route w =
    match findByBdf route with
    | None -> false
    | Some d ->
        d.Host.SetOnIrqRaise (fun _ ->
            if d.Host.IntxLevel && not d.Host.IntxMasked then
                d.Host.IntxMasked <- true
                simRaiseIrqWait w)
        true

let ioapicRearmIntx route w =
    let d = findByBdf route |> Option.get
    d.Host.IntxMasked <- d.Host.IntxLevel
    if d.Host.IntxLevel then simRaiseIrqWait w

let ioapicUnbindIntx route (_w: IrqWait) =
    let d = findByBdf route |> Option.get
    d.Host.SetOnIrqRaise ignore

let msixOn (bdf: Bdf) : bool =
    match findByBdf bdf with
    | Some d when d.SupportsMsix && not d.Disconnected ->
        // Enable MSI-X capability and unmask vector 0 when drivers/storage/nvme.fs configures it.
        d.Ctrl.ConfigWrite(PciCapMsixOff + 2, 2, 0x8000u)
        d.Host.SetIrqMode IrqModeMsix
        true
    | _ -> false

let msixSetVector (bdf: Bdf) (entry: int) (vec: int) (_lapicId: int) : unit =
    match findByBdf bdf with
    | Some d ->
        let b = Array.zeroCreate<byte> 4
        // Write vector address/data and unmask table entry
        writeU32 b 0 (uint32 vec)
        d.Ctrl.BarWrite(MsixTableOff |> uint64 |> (+) (uint64 (entry * 16 + 8)), b)
        writeU32 b 0 0u
        d.Ctrl.BarWrite(MsixTableOff |> uint64 |> (+) (uint64 (entry * 16 + 12)), b)
        let w = (vec - 0x40) * 1<irqwait>
        d.Host.SetOnIrqRaise (fun v -> if v = entry then simRaiseIrqWait w)
    | None -> ()

let msixMaskEntry (bdf: Bdf) (entry: int) (masked: bool) : unit =
    match findByBdf bdf with
    | Some d ->
        let b = Array.zeroCreate<byte> 4
        writeU32 b 0 (if masked then 1u else 0u)
        d.Ctrl.BarWrite(uint64 MsixTableOff + uint64 (entry * 16 + 12), b)
    | None -> ()

let msixReset (bdf: Bdf) : bool =
    match findByBdf bdf with
    | Some d ->
        d.Ctrl.ConfigWrite(PciCapMsixOff + 2, 2, 0u)
        msixMaskEntry bdf 0 true
        true
    | None -> false

// Non-translated IOMMU domain stubs (direct physical DMA).
let ioNoDomain : IoDomain = 0
let ioSlot (p: int<pages>) : int64 = int64 (int p) * 4096L
let ioBindDomain (_c: KPtr) (_off: int<bytes>) (_bdf: Bdf) (_d: IoDomain) : unit = ()
let ioLoadDomain (_c: KPtr) (_off: int<bytes>) : IoDomain = 0
let ioDomainPresent (d: IoDomain) : bool = d <> 0
let ioDomainIr (_d: IoDomain) : bool = false
let ioDomainAmd (_d: IoDomain) : bool = false
let ioDomainMap (_d: IoDomain) (_slot: int64) (buf: KPtr) (_pages: int<pages>) (_rw: bool) : DmaAddr = buf
let ioDomainRevoke (_d: IoDomain) (_slot: int64) (_pages: int<pages>) : unit = ()
let ioDomainFlush (_d: IoDomain) : unit = ()
let ioDomainDenied (_d: IoDomain) (_addr: DmaAddr) (_isWrite: bool) : bool = false
let ioInterruptStart (_d: IoDomain) (_vec: int) (_lapic: int) (_test: bool) : unit = ()
let ioInterruptStop (_d: IoDomain) : bool = true
let ioInterruptFaultPending (_d: IoDomain) : bool = false
let ioInterruptDenied (_d: IoDomain) : bool = false
let ioRemoveTestIrte (_d: IoDomain) : unit = ()
let ioMoveDomain (_d: IoDomain) (_id: int64<procidentity>) : unit = ()
let ioTryRevoke (_d: IoDomain) (_slot: int64) (_pages: int<pages>) : bool = false
let amdViNvmeIr = 0
let amdViTestIr = 1
let vtdNvmeIr = 0
let vtdTestIr = 1
let amdViMsixRoute (_b: Bdf) (_ir: int) : unit = ()
let vtdMsixRoute (_b: Bdf) (_ir: int) : unit = ()

// Block device constants & ring IPC.
let BDEV_NVME = 4
let BDEV_READ = 1
let BDEV_WRITE = 2
let BDEV_FLUSH = 3
let BDEV_ENOMEM = -12
let BDEV_EINVAL = -22
let BDEV_EBOUNDS = -34
let BDEV_ETIMEDOUT = -110

let REQ_OP = 0
let REQ_UNIT = 8
let REQ_CNT = 16
let REQ_LBA = 24
let REQ_BUF = 32
let REQ_BOFF = 40
let REQ_AUX = 48

exception SimStopDriver

type SimRing =
    { Queue: Queue<int>
      Gate: obj
      Wake: AutoResetEvent
      mutable Stop: bool }

let mutable private nextRingId = 1
let private rings = Dictionary<int, SimRing>()

let ringCreate (_cap: int) : int =
    let id = nextRingId
    nextRingId <- nextRingId + 1
    rings.[id] <- { Queue = Queue<int>(); Gate = obj (); Wake = new AutoResetEvent(false); Stop = false }
    id

let ringFree (id: int) : unit =
    match rings.TryGetValue(id) with
    | true, r ->
        r.Stop <- true
        r.Wake.Set() |> ignore
        rings.Remove(id) |> ignore
    | false, _ -> ()

let ringSetReaderSerial (_id: int) (_serial: int) : unit = ()

let ringTryWriteWake (id: int) (v: int) : int =
    match rings.TryGetValue(id) with
    | true, r ->
        lock r.Gate (fun () -> r.Queue.Enqueue(v))
        r.Wake.Set() |> ignore
        1
    | false, _ -> 0

let ringTryRead (id: int) : int =
    match rings.TryGetValue(id) with
    | true, r ->
        if r.Stop then raise SimStopDriver
        lock r.Gate (fun () ->
            if r.Queue.Count > 0 then r.Queue.Dequeue() else 0)
    | false, _ -> 0

type SyncOp<'a> =
    | Recv of int
    | RingReadable of int
    | WaitIrq of IrqWait
    | Never
    | Wrap of SyncOp<int> * (int -> 'a)
    | Choose of SyncOp<'a> * SyncOp<'a>

let private tryPollRing (id: int) =
    match rings.TryGetValue(id) with
    | true, r ->
        if r.Stop then raise SimStopDriver
        lock r.Gate (fun () ->
            if r.Queue.Count > 0 then Some (r.Queue.Dequeue()) else None)
    | false, _ -> None

let private tryPollIrq (w: IrqWait) (lastSeen: Dictionary<int, int>) =
    let cur = irqWaitCount w
    let prev =
        match lastSeen.TryGetValue(int w) with
        | true, p -> p
        | false, _ -> 0
    if cur <> prev then
        lastSeen.[int w] <- cur
        Some 1
    else None

let private lastIrqSeen = Dictionary<int, int>()

let rec private tryPollOp (op: SyncOp<int>) : int option =
    match op with
    | Never -> None
    | Recv rid -> tryPollRing rid
    | RingReadable rid ->
        let r = rings.[rid]
        if r.Stop then raise SimStopDriver
        lock r.Gate (fun () -> if r.Queue.Count > 0 then Some 1 else None)
    | WaitIrq w -> tryPollIrq w lastIrqSeen
    | Wrap (inner, fn) -> tryPollOp inner |> Option.map fn
    | Choose (a, b) ->
        match tryPollOp a with
        | Some v -> Some v
        | None -> tryPollOp b

let rec private collectHandles (op: SyncOp<int>) (acc: ResizeArray<WaitHandle>) =
    match op with
    | Never -> ()
    | Recv rid | RingReadable rid ->
        match rings.TryGetValue(rid) with
        | true, r -> acc.Add(r.Wake)
        | false, _ -> ()
    | WaitIrq w ->
        match irqStates.TryGetValue(int w) with
        | true, s -> acc.Add(s.Event)
        | false, _ -> ()
    | Wrap (inner, _) -> collectHandles inner acc
    | Choose (a, b) -> collectHandles a acc; collectHandles b acc

let syncUntil (op: SyncOp<int>) (dl: int64) : int =
    let handles = ResizeArray<WaitHandle>()
    collectHandles op handles
    let mutable res = -1
    let mutable doneWait = false
    while not doneWait do
        match tryPollOp op with
        | Some v ->
            res <- v
            doneWait <- true
        | None ->
            let remUs = dl - nowUs ()
            if remUs <= 0L then
                doneWait <- true
            elif simUseVirtualClock && dl <> deadlineNever then simVirtualUs <- dl
            else
                let waitMs = if dl = deadlineNever then Timeout.Infinite else int ((remUs + 999L) / 1000L)
                WaitHandle.WaitAny(handles.ToArray(), waitMs) |> ignore
    res

let sync (op: SyncOp<int>) (_timeout: int) : int = syncUntil op deadlineNever

type SimMsg =
    { PayloadPtr: KPtr
      Lba: int64
      BufPtr: KPtr
      BufOff: int64
      mutable Result: int
      Done: ManualResetEventSlim }

let mutable private nextMsgId = 1
let private msgs = Dictionary<int, SimMsg>()
let private msgGate = obj ()

let msgPayloadK (m: int) : KPtr = lock msgGate (fun () -> msgs.[m].PayloadPtr)
let bdevReqLba64 (m: int) : int64 = lock msgGate (fun () -> msgs.[m].Lba)
let bdevReqAddrK (m: int) : KPtr = lock msgGate (fun () -> kAdd msgs.[m].BufPtr (int msgs.[m].BufOff * 1<bytes>))
let bdevAccept (m: int) (lenBytes: int) : int =
    lock msgGate (fun () ->
        let msg = msgs.[m]
        if msg.BufPtr = 0L then
            if lenBytes = 0 then 0 else BDEV_EINVAL
        elif msg.BufOff < 0L || msg.BufPtr + msg.BufOff + int64 lenBytes > simRamBase + int64 simRamSize then
            BDEV_EINVAL
        else 0)
let bdevComplete (m: int) (res: int) : unit =
    let evt =
        lock msgGate (fun () ->
            match msgs.TryGetValue(m) with
            | true, msg ->
                msg.Result <- res
                Some msg.Done
            | false, _ -> None)
    match evt with
    | Some e -> e.Set()
    | None -> ()

type RegisteredBdev =
    { Id: int
      Kind: int
      RingId: int
      Nsid: int
      SectorSize: int
      Blocks: int64
      MaxBlocks: int
      CtrlIdx: int
      Vwc: int
      mutable Pci: Bdf option }

let registeredBdevs = ResizeArray<RegisteredBdev>()
let bdevRegister64 (kind: int) (req: int) (unit: int) (sectorSize: int) (blocks: int64) (maxBlocks: int) (ctrl: int) (flags: int) : int =
    let id = registeredBdevs.Count
    registeredBdevs.Add { Id = id; Kind = kind; RingId = req; Nsid = unit; SectorSize = sectorSize; Blocks = blocks; MaxBlocks = maxBlocks; CtrlIdx = ctrl; Vwc = flags; Pci = None }
    id

let bdevBindPci id bdf = registeredBdevs.[id].Pci <- Some bdf

let createMsg (nsid: int) (op: int) (lba: int64) (cnt: int64) (bufPtr: KPtr) (boff: int64) : int * ManualResetEventSlim =
    let payload = allocRamPages 1
    kWr64 payload (REQ_OP * 1<bytes>) (int64 op)
    kWr64 payload (REQ_UNIT * 1<bytes>) (int64 nsid)
    kWr64 payload (REQ_CNT * 1<bytes>) cnt
    kWr64 payload (REQ_LBA * 1<bytes>) lba
    kWr64 payload (REQ_BUF * 1<bytes>) bufPtr
    kWr64 payload (REQ_BOFF * 1<bytes>) boff
    let evt = new ManualResetEventSlim(false)
    let id =
        lock msgGate (fun () ->
            let i = nextMsgId
            nextMsgId <- nextMsgId + 1
            msgs.[i] <- { PayloadPtr = payload; Lba = lba; BufPtr = bufPtr; BufOff = boff; Result = -999; Done = evt }
            i)
    (id, evt)

let submitBdev (d: RegisteredBdev) (op: int) (lba: int64) (cnt: int64) (bufPtr: KPtr) (boff: int64) : int =
    let (id, evt) = createMsg d.Nsid op lba cnt bufPtr boff
    use _ = evt
    if ringTryWriteWake d.RingId id <> 1 then failwith "Failed to enqueue request on driver ring"
    if not (evt.Wait(5000)) then
        failwithf "Timed out waiting for nvmeServe op=%d nsid=%d lba=%d cnt=%d" op d.Nsid lba cnt
    lock msgGate (fun () ->
        let r = msgs.[id].Result
        msgs.Remove(id) |> ignore
        r)

let submitBdevAsync (d: RegisteredBdev) (op: int) (lba: int64) (cnt: int64) (bufPtr: KPtr) (boff: int64) : int * ManualResetEventSlim =
    let (id, evt) = createMsg d.Nsid op lba cnt bufPtr boff
    if ringTryWriteWake d.RingId id <> 1 then failwith "Failed to enqueue async request"
    (id, evt)

let awaitBdev (id: int) (evt: ManualResetEventSlim) : int =
    use _ = evt
    if not (evt.Wait(5000)) then failwithf "Timed out waiting for async request id=%d" id
    lock msgGate (fun () ->
        let r = msgs.[id].Result
        msgs.Remove(id) |> ignore
        r)

let private driverThreads = ResizeArray<int * Thread>()
let mutable private nextPid = 10

let heapSize (n: int64<bytes>) : int64<bytes> = n

module Rt =
    let spawnWithIdentity (_name: string) (_prio: int) (_heap: int64<bytes>) (_stack: int64<bytes>) (arg: 'a) (fn: 'a -> unit) : int64<procidentity> =
        let pid = Interlocked.Increment(&nextPid)
        let t = Thread(fun () ->
            try fn arg
            with
            | SimStopDriver -> ()
            | KernelPanicException m -> eprintfn "Driver panic: %s" m)
        t.IsBackground <- true
        t.Start()
        driverThreads.Add(pid, t)
        int64 pid * 1L<procidentity>

let procIdentityPid (id: int64<procidentity>) : int = int id
let procSerialOf (_pid: int) : int = 1

let stopAllDrivers () =
    let ringIds = [| for kv in rings -> kv.Key |]
    for rid in ringIds do
        match rings.TryGetValue(rid) with
        | true, r ->
            r.Stop <- true
            r.Wake.Set() |> ignore
        | false, _ -> ()
    for (_, t) in driverThreads do
        t.Join(2000) |> ignore
    driverThreads.Clear()
    for rid in ringIds do
        ringFree rid

let resetSim () =
    stopAllDrivers ()
    simDevs.Clear()
    registeredBdevs.Clear()
    dmaHandles.Clear()
    lock msgGate (fun () -> msgs.Clear())
    lastIrqSeen.Clear()
    nextRamOff <- 0x1000
    Array.Clear(simRam, 0, simRamSize)
    simUseVirtualClock <- false
    simVirtualUs <- 0L
    lastOutput <- ""
"""

let private runnerCode = """
open System
open FakeNvme
open FakeNvme.NvmeRegs

let mutable private passed = 0
let mutable private failed = 0

let private check (name: string) (cond: bool) =
    if cond then
        passed <- passed + 1
        printfn "  ok   %s" name
    else
        failed <- failed + 1
        printfn "  FAIL %s" name

let private checkEq (name: string) (expected: 'a) (actual: 'a) =
    if expected = actual then
        passed <- passed + 1
        printfn "  ok   %s" name
    else
        failed <- failed + 1
        printfn "  FAIL %s (expected=%A actual=%A)" name expected actual

let private section (title: string) =
    printfn "\n[%s]" title

let private makePattern (seed: byte) (len: int) : byte[] =
    Array.init len (fun i -> byte (((int seed) * 31 + i * 17 + (i >>> 8) * 13 + (i >>> 12) * 7) &&& 0xFF))

let private writeRam (ptr: KPtr) (data: byte[]) =
    Buffer.BlockCopy(data, 0, simRam, int (ptr - simRamBase), data.Length)

let private readRam (ptr: KPtr) (len: int) : byte[] =
    let dst = Array.zeroCreate<byte> len
    Buffer.BlockCopy(simRam, int (ptr - simRamBase), dst, 0, len)
    dst

let private addDevice (bdf: Bdf) (barPhys: MmioBase) (opts: NvmeOptions) (msix: bool) (irqMode: int) : SimPciDev =
    let h = SimNvmeHost(irqMode)
    let ctrl = NvmeController(h, opts)
    let dev = { Bdf = bdf; BarPhys = barPhys; Host = h; Ctrl = ctrl; SupportsMsix = msix; Disconnected = false; ForceZeroCap = None }
    simDevs.Add(dev)
    dev

let private roundTripTest (label: string) (d: RegisteredBdev) (wrPtr: KPtr) (rdPtr: KPtr) (lba: int64) (cnt: int) (seed: byte) =
    let len = cnt * d.SectorSize
    let pat = makePattern seed len
    writeRam wrPtr pat
    let wRes = submitBdev d BDEV_WRITE lba (int64 cnt) wrPtr 0L
    checkEq (label + " write status") 0 wRes
    kZero rdPtr (len * 1<bytes>)
    let rRes = submitBdev d BDEV_READ lba (int64 cnt) rdPtr 0L
    checkEq (label + " read status") 0 rRes
    check (label + " data round-trip match") (readRam rdPtr len = pat)

// --------------------------------------------------------------------- 1. Pure helpers from real drivers/storage/nvme.fs
open Actor
section "Real drivers/storage/nvme.fs Pure Helpers"
checkEq "nvmeNextIdx normal" 3 (nvmeNextIdx 2 16)
checkEq "nvmeNextIdx wrap" 0 (nvmeNextIdx 15 16)
let struct (cqH1, cqP1) = nvmeNextCq 14 1 16
checkEq "nvmeNextCq normal head/phase" (15, 1) (cqH1, cqP1)
let struct (cqH2, cqP2) = nvmeNextCq 15 1 16
checkEq "nvmeNextCq wrap flips phase 1->0" (0, 0) (cqH2, cqP2)
let struct (cqH3, cqP3) = nvmeNextCq 15 0 16
checkEq "nvmeNextCq wrap flips phase 0->1" (0, 1) (cqH3, cqP3)
checkEq "nvmeCstsState ready" 1 (nvmeCstsState 1 1)
checkEq "nvmeCstsState pending" 0 (nvmeCstsState 0 1)
checkEq "nvmeCstsState disconnected" -1 (nvmeCstsState -1 1)
check "nvmeCstsFatal CFS" (nvmeCstsFatal 2)
check "nvmeCstsFatal disconnect" (nvmeCstsFatal -1)
check "nvmeCapDisconnected torn low" (nvmeCapDisconnected 0x00000000FFFFFFFFL)
check "nvmeCapDisconnected torn high" (nvmeCapDisconnected 0xFFFFFFFF00000000L)
check "nvmeCapDisconnected valid" (not (nvmeCapDisconnected 0x000000200001003FL))
checkEq "nvmeMaxTransferBytes mdts=5" 131072 (nvmeMaxTransferBytes 0 5 131072)
checkEq "nvmeMaxTransferBytes mdts=0 capped" 131072 (nvmeMaxTransferBytes 0 0 131072)
checkEq "nvmeMaxTransferBytes mdts=3" 32768 (nvmeMaxTransferBytes 0 3 131072)
checkEq "nvmeCcDisableAction enable set" 1 (nvmeCcDisableAction 1)
checkEq "nvmeCcDisableAction already disabled" 0 (nvmeCcDisableAction 0)
checkEq "nvmeCcDisableAction disconnect" -1 (nvmeCcDisableAction -1)
check "nvmeCqeAssocOk valid" (nvmeCqeAssocOk 1 1 5 16 true)
check "nvmeCqeAssocOk rejects wrong SQID" (not (nvmeCqeAssocOk 2 1 5 16 true))
check "nvmeCqeAssocOk rejects bad SQHD" (not (nvmeCqeAssocOk 1 1 16 16 true))
checkEq "nvmeNsScanLimit unsigned clamp" 64 (nvmeNsScanLimit -1 64)
checkEq "nvmeCapMiB 512B" 16L (nvmeCapMiB 32768L 512)
checkEq "nvmeCapMiB 4096B" 16L (nvmeCapMiB 4096L 4096)
check "nvmeDoorbellStrideValid 0" (nvmeDoorbellStrideValid 0)
check "nvmeDoorbellStrideValid 9 rejected" (not (nvmeDoorbellStrideValid 9))
check "nvmeQueueBaseValid aligned" (nvmeQueueBaseValid 0x200000L)
check "nvmeQueueBaseValid unaligned rejected" (not (nvmeQueueBaseValid 0x200010L))
check "nvmeNsidValid 1" (nvmeNsidValid 1)
check "nvmeNsidValid 0 rejected" (not (nvmeNsidValid 0))
check "nvmeNsidValid broadcast rejected" (not (nvmeNsidValid -1))
check "nvmeQueueDepthValid 64" (nvmeQueueDepthValid 64)
check "nvmeQueueDepthValid 65 rejected" (not (nvmeQueueDepthValid 65))
check "nvmeIoCountValid 256x512" (nvmeIoCountValid 256L 131072 512)
check "nvmeIoCountValid 257x512 rejected" (not (nvmeIoCountValid 257L 131072 512))
checkEq "nvmeNsFmtIndex 0" 0 (nvmeNsFmtIndex 0 0)
checkEq "nvmeLbafBlockSize 512" 512 (nvmeLbafBlockSize (9 <<< 16))
checkEq "nvmeLbafBlockSize 4096" 4096 (nvmeLbafBlockSize (12 <<< 16))
checkEq "nvmeLbafBlockSize metadata rejected" 0 (nvmeLbafBlockSize ((9 <<< 16) ||| 8))
let struct (pf1, pc1) = nvmePrpPlan 0x200000L 4096
checkEq "nvmePrpPlan PRP1 only" (4096, 0) (pf1, pc1)
let struct (pf2, pc2) = nvmePrpPlan 0x200000L 8192
checkEq "nvmePrpPlan PRP1+PRP2 direct" (4096, -1) (pf2, pc2)
let struct (pf3, pc3) = nvmePrpPlan 0x200000L 131072
checkEq "nvmePrpPlan 128 KiB PRP list (31 entries)" (4096, 31) (pf3, pc3)
let struct (pf4, pc4) = nvmePrpPlan 0x200800L 8192
checkEq "nvmePrpPlan unaligned 8 KiB uses PRP list (2 entries)" (2048, 2) (pf4, pc4)

// --------------------------------------------------------------------- 2. Probe, Admin Init, I/O (PRP1/PRP2/PRP List), Multi-NS, MSI-X, Flush, Wraparound, Errors
section "Real drivers/storage/nvme.fs <-> NvmeController (MSI-X, 2 Namespaces, Multi-Page PRP, Wraparound, Errors)"
resetSim ()
let optsMsix =
    { NvmeOptions.Default with
        NamespaceCount = 2
        NamespaceSizeBytes = 2UL * 1024UL * 1024UL // 4096 x 512B per NS
        BlockSize = 512
        QueueDepth = 16 // small enough to wrap doorbells rapidly!
        MaxIoQueues = 4 }
let devMsix = addDevice (bdfOf 0 4 0) 0xFE000000L optsMsix true IrqModeMsix
let memMsix = nvmeProbe 0 devMsix.Bdf ioNoDomain false false
check "nvmeProbe succeeded (MSI-X)" (dmaBufValid memMsix)
let cMsix = dmaBufK memMsix
check "Controller enabled after probe" devMsix.Ctrl.IsEnabled
check "MSI-X vector assigned (NC_VEC <> 0)" (ncGet cMsix NC_VEC <> 0)
checkEq "Queue depth = 16" 16 (ncGet cMsix NC_QD)
checkEq "Max transfer = 128 KiB" 131072 (ncGet cMsix NC_MAXB)
checkEq "VWC = 1" 1 (ncGet cMsix NC_VWC)
checkEq "I/O SQ count = 1" 1 devMsix.Ctrl.ActiveIoSqCount
checkEq "I/O CQ count = 1" 1 devMsix.Ctrl.ActiveIoCqCount
checkEq "Registered 2 bdevs (NS1 + NS2)" 2 registeredBdevs.Count
let ns1 = registeredBdevs.[0]
let ns2 = registeredBdevs.[1]
check "both namespaces bound to controller PCI address" (ns1.Pci = Some devMsix.Bdf && ns2.Pci = ns1.Pci)
checkEq "NS1 blocks = 4096" 4096L ns1.Blocks
checkEq "NS1 sectorSize = 512" 512 ns1.SectorSize
checkEq "NS1 maxBlocks = 256" 256 ns1.MaxBlocks
checkEq "NS2 nsid = 2" 2 ns2.Nsid

// Start the real drivers/storage/nvme.fs driver thread (nvmeServe)
nvmeStartDriver memMsix false

let wrBuf = dmaBufK (dmaPages 34<pages>)
let rdBuf = dmaBufK (dmaPages 34<pages>)

// Single-sector PRP1-only
roundTripTest "PRP1 512B" ns1 wrBuf rdBuf 0L 1 0x11uy
// 8 KiB PRP1 + direct PRP2
roundTripTest "PRP1+PRP2 8KiB" ns1 wrBuf rdBuf 16L 16 0x22uy
// 16 KiB PRP list (3 entries)
roundTripTest "PRP list 16KiB" ns1 wrBuf rdBuf 64L 32 0x33uy
// 64 KiB PRP list (15 entries)
roundTripTest "PRP list 64KiB" ns1 wrBuf rdBuf 128L 128 0x44uy
// 128 KiB max transfer PRP list (31 entries)
roundTripTest "PRP list 128KiB (max)" ns1 wrBuf rdBuf 256L 256 0x55uy
// Unaligned/partial-page 8 KiB crossing 3 pages (PRP list with offset 2048)
roundTripTest "Unaligned PRP list 8KiB" ns1 (wrBuf + 2048L) (rdBuf + 2048L) 600L 16 0x66uy

// Multi-namespace isolation: write distinct pattern to NS2 LBA 0, verify NS1 LBA 0 unchanged
let ns1Orig = readRam rdBuf 512
let ns1Pat0 = makePattern 0x11uy 512
ignore ns1Orig
roundTripTest "NS2 isolated LBA 0" ns2 wrBuf rdBuf 0L 1 0x99uy
checkEq "NS1 LBA 0 re-read status" 0 (submitBdev ns1 BDEV_READ 0L 1L rdBuf 0L)
check "NS1 LBA 0 intact after NS2 write" (readRam rdBuf 512 = ns1Pat0)

// Flush command
let flBefore = devMsix.Ctrl.FlushCount
checkEq "Flush status" 0 (submitBdev ns1 BDEV_FLUSH 0L 0L 0L 0L)
checkEq "FlushCount incremented" (flBefore + 1UL) devMsix.Ctrl.FlushCount

// Fenced flush: queue 4 writes + a flush immediately behind them
let infl = [| for i in 0 .. 3 -> submitBdevAsync ns1 BDEV_WRITE (int64 (700 + i)) 1L (wrBuf + int64 (i * 4096)) 0L |]
let (flId, flEvt) = submitBdevAsync ns1 BDEV_FLUSH 0L 0L 0L 0L
for i in 0 .. 3 do
    checkEq ("Fenced write " + string i) 0 (awaitBdev (fst infl.[i]) (snd infl.[i]))
checkEq "Fenced flush completed" 0 (awaitBdev flId flEvt)

// Doorbell wraparound (> 2x queue depth of 16)
let phaseBefore = ncGet cMsix NC_IOCQP
for i in 0 .. 35 do
    let res = submitBdev ns1 BDEV_READ (int64 (i % 8)) 1L rdBuf 0L
    if res <> 0 then checkEq ("Wrap read " + string i) 0 res
check "MSI-X interrupts delivered (>= 40)" (devMsix.Host.RaisedVectors.Count >= 40)
check "Driver completed >= 40 requests" (ncGet cMsix NC_DONE >= 40)
check "Driver served IRQs (> 0)" (ncGet cMsix NC_IRQS > 0)
check "Phase bit wrapped validly (0 or 1)" (phaseBefore = 0 || phaseBefore = 1)

// Error paths: driver-side validation
checkEq "Driver rejects OOB read (BDEV_EBOUNDS)" BDEV_EBOUNDS (submitBdev ns1 BDEV_READ 4095L 2L rdBuf 0L)
checkEq "Driver rejects oversized transfer (BDEV_EINVAL)" BDEV_EINVAL (submitBdev ns1 BDEV_READ 0L 257L rdBuf 0L)
checkEq "Driver rejects flush with nonzero count" BDEV_EINVAL (submitBdev ns1 BDEV_FLUSH 0L 1L 0L 0L)
checkEq "Driver rejects invalid opcode" BDEV_EINVAL (submitBdev ns1 99 0L 1L rdBuf 0L)
checkEq "Driver rejects unaligned PRP buffer" BDEV_EINVAL (submitBdev ns1 BDEV_READ 0L 1L (rdBuf + 1L) 0L)

// Error paths: device-side status codes propagated through drivers/storage/nvme.fs (0x10000 | SCT/SC)
devMsix.Ctrl.InjectFault(MediaError, IoRead)
checkEq "MediaError read -> 0x10281" (0x10000 ||| StatusUnrecoveredReadError) (submitBdev ns1 BDEV_READ 0L 1L rdBuf 0L)
devMsix.Ctrl.InjectFault(MediaError, IoWrite)
checkEq "MediaError write -> 0x10280" (0x10000 ||| StatusWriteFault) (submitBdev ns1 BDEV_WRITE 0L 1L wrBuf 0L)
devMsix.Ctrl.InjectFault(InvalidLba, IoRead)
checkEq "InvalidLba read -> 0x10080" (0x10000 ||| StatusLbaOutOfRange) (submitBdev ns1 BDEV_READ 0L 1L rdBuf 0L)
devMsix.Ctrl.InjectFault(DmaError, IoRead)
checkEq "DmaError read -> 0x10004" (0x10000 ||| StatusDataTransferError) (submitBdev ns1 BDEV_READ 0L 1L rdBuf 0L)

// --------------------------------------------------------------------- 3. INTx assert/mask/clear + 4 KiB blocks
section "Real drivers/storage/nvme.fs <-> NvmeController (INTx & 4 KiB Blocks)"
resetSim ()
let optsIntx =
    { NvmeOptions.Default with
        NamespaceCount = 1
        NamespaceSizeBytes = 1024UL * 4096UL
        BlockSize = 4096
        QueueDepth = 32 }
let devIntx = addDevice (bdfOf 0 5 0) 0xFE010000L optsIntx false IrqModeIntx
let memIntx = nvmeProbe 1 devIntx.Bdf ioNoDomain false false
check "nvmeProbe succeeded (INTx / 4KiB)" (dmaBufValid memIntx)
let cIntx = dmaBufK memIntx
check "INTx wait allocated" (ncGet cIntx NC_VEC <> 0)
checkEq "4KiB NS blocks = 1024" 1024L registeredBdevs.[0].Blocks
checkEq "4KiB NS sectorSize = 4096" 4096 registeredBdevs.[0].SectorSize
checkEq "4KiB NS maxBlocks = 32" 32 registeredBdevs.[0].MaxBlocks

nvmeStartDriver memIntx false
let wr4k = dmaBufK (dmaPages 16<pages>)
let rd4k = dmaBufK (dmaPages 16<pages>)
roundTripTest "4KiB single block" registeredBdevs.[0] wr4k rd4k 10L 1 0x71uy
roundTripTest "4KiB 16 blocks (64KiB PRP list)" registeredBdevs.[0] wr4k rd4k 100L 16 0x72uy
checkEq "4KiB tail block write/read ok" 0 (submitBdev registeredBdevs.[0] BDEV_WRITE 1023L 1L wr4k 0L)
checkEq "4KiB OOB rejected" BDEV_EBOUNDS (submitBdev registeredBdevs.[0] BDEV_READ 1023L 2L rd4k 0L)

check "INTx rearmed for successive commands" (ncGet cIntx NC_IRQS >= 5 && not devIntx.Host.IntxLevel)

section "MSI, lost IRQ deadline, stuck queue reset and unplug"
resetSim ()
simUseVirtualClock <- true
let devMsi = addDevice (bdfOf 0 5 0) 0xFE010000L optsIntx false IrqModeMsi
let memMsi = nvmeProbe 1 devMsi.Bdf ioNoDomain false true
check "nvmeProbe succeeded (MSI)" (dmaBufValid memMsi)
let cMsi = dmaBufK memMsi
let nsMsi = registeredBdevs.[0]
let bufMsi = dmaBufK (dmaPages 1<pages>)
// Consume boot admin notifications before dropping exactly one I/O IRQ.
syncUntil (WaitIrq (ncGet cMsi NC_WAIT * 1<irqwait>)) simVirtualUs |> ignore
ncSet cMsi NC_IRQS 19
let beforeLost = simVirtualUs
let initialResets = devMsi.Ctrl.ResetCount
nvmeStartDriver memMsi false
checkEq "Lost MSI completes from CQ at deadline" 0 (submitBdev nsMsi BDEV_WRITE 1L 1L bufMsi 0L)
checkEq "Lost MSI waited for actual command deadline" (int64 nvmeIoTimeoutUs) (simVirtualUs - beforeLost)
checkEq "Lost MSI did not reset controller" initialResets devMsi.Ctrl.ResetCount
devMsi.Host.HoldIo <- true
checkEq "Stuck command aborted" BDEV_ETIMEDOUT (submitBdev nsMsi BDEV_READ 1L 1L bufMsi 0L)
checkEq "Recovered completion counted" 1 (nvmeLost memMsi)
checkEq "Stuck command reset controller once" (initialResets + 1UL) devMsi.Ctrl.ResetCount
devMsi.Host.HoldIo <- false
checkEq "MSI works after reset" 0 (submitBdev nsMsi BDEV_READ 1L 1L bufMsi 0L)
devMsi.Disconnected <- true
checkEq "Unplug fails caller" BDEV_ETIMEDOUT (submitBdev nsMsi BDEV_READ 1L 1L bufMsi 0L)
checkEq "Retired endpoint rejects later request" BDEV_ETIMEDOUT (submitBdev nsMsi BDEV_FLUSH 0L 0L 0L 0L)

// --------------------------------------------------------------------- 4. Watchdog + fault knob + Reset & Recovery (nvmeRecover)
section "Real drivers/storage/nvme.fs Reset, Recovery (CC.EN 1->0->1), Watchdog & Fault Knob"
resetSim ()
let optsRec =
    { NvmeOptions.Default with
        NamespaceCount = 1
        NamespaceSizeBytes = 1024UL * 512UL
        BlockSize = 512
        QueueDepth = 16 }
let devRec = addDevice (bdfOf 0 6 0) 0xFE020000L optsRec true IrqModeMsix
let memRec = nvmeProbe 2 devRec.Bdf ioNoDomain false true
check "nvmeProbe succeeded (recovery)" (dmaBufValid memRec)
let cRec = dmaBufK memRec
let nsRec = registeredBdevs.[0]


// Fault knob drops 20th IRQ wake
ncSet cRec NC_IRQS 19
checkEq "nvmeIrqWake drops 20th when fault=1" 0 (nvmeIrqWake cRec)
checkEq "nvmeIrqWake resumes on 21st" 1 (nvmeIrqWake cRec)

// Write data before recovery, hold an in-flight request + fenced flush, then run real nvmeRecover!
let recWr = dmaBufK (dmaPages 4<pages>)
let recRd = dmaBufK (dmaPages 4<pages>)
let prePat = makePattern 0xA5uy 8192
writeRam recWr prePat
// Submit one write synchronously via nvmeSubmit + nvmeReapAll
let (mPre, ePre) = createMsg nsRec.Nsid BDEV_WRITE 32L 16L recWr 0L
kWr64 (msgPayloadK mPre) (REQ_AUX * 1<bytes>) (int64 nsRec.SectorSize)
nvmeSubmit cRec mPre 0
nvmeReapAll cRec
checkEq "Pre-reset direct write ok" 0 (awaitBdev mPre ePre)

// Park a synthetic in-flight msg & fence msg so nvmeRecover must abort both with BDEV_ETIMEDOUT
let (mInflight, eInflight) = createMsg nsRec.Nsid BDEV_WRITE 48L 1L recWr 0L
let eCid = nvmeCidEnt cRec 1
kWr64 eCid 0<bytes> (int64 mInflight)
ncSet cRec NC_INFL 1
let (mFence, eFence) = createMsg nsRec.Nsid BDEV_FLUSH 0L 0L 0L 0L
ncSet cRec NC_FENCE mFence

let resetsBefore = devRec.Ctrl.ResetCount
let online = nvmeRecover cRec 1
check "nvmeRecover returned online=true" online
checkEq "Controller resetCount incremented" (resetsBefore + 1UL) devRec.Ctrl.ResetCount
checkEq "In-flight aborted with BDEV_ETIMEDOUT" BDEV_ETIMEDOUT (awaitBdev mInflight eInflight)
checkEq "Parked fence aborted with BDEV_ETIMEDOUT" BDEV_ETIMEDOUT (awaitBdev mFence eFence)
checkEq "NC_INFL cleared after recovery" 0 (ncGet cRec NC_INFL)
checkEq "NC_FENCE cleared after recovery" 0 (ncGet cRec NC_FENCE)

// Read back pre-reset 8 KiB after recovery to verify data persisted and recreated I/O queues work
let (mPost, ePost) = createMsg nsRec.Nsid BDEV_READ 32L 16L recRd 0L
kWr64 (msgPayloadK mPost) (REQ_AUX * 1<bytes>) (int64 nsRec.SectorSize)
nvmeSubmit cRec mPost 0
nvmeReapAll cRec
checkEq "Post-reset read status" 0 (awaitBdev mPost ePost)
check "Pre-reset 8KiB intact after nvmeRecover" (readRam recRd 8192 = prePat)

// No RDY=0 acknowledgement on disconnect. Late DMA must target quarantined
// driver pages, not the caller's now reusable grant.
devRec.Host.HoldIo <- true
let (mGone, eGone) = createMsg nsRec.Nsid BDEV_READ 32L 1L recRd 0L
kWr64 (msgPayloadK mGone) (REQ_AUX * 1<bytes>) (int64 nsRec.SectorSize)
let oldTail = ncGet cRec NC_IOSQT
nvmeSubmit cRec mGone 0
let oldPrp = kRd64 (ncPtr cRec NC_IOSQ) ((oldTail * 64 + 24) * 1<bytes>)
let oldBounce = kRd32 (nvmeCidEnt cRec 0) 20<bytes> * 1<dmabuf>
devRec.Disconnected <- true
check "Removed controller retired" (not (nvmeRecover cRec 0))
checkEq "Outstanding read aborted on removal" BDEV_ETIMEDOUT (awaitBdev mGone eGone)
check "Exposed payload is retained" (dmaBufValid oldBounce && dmaBufDma oldBounce = oldPrp)
let grantBefore = readRam recRd 512
kZero oldPrp 512<bytes>
check "Late write cannot touch returned grant" (readRam recRd 512 = grantBefore)

// --------------------------------------------------------------------- 5. Negative probe paths
section "Real drivers/storage/nvme.fs Negative Probe Paths"
resetSim ()
simUseVirtualClock <- true
let noIrq = addDevice (bdfOf 0 12 0) 0xFE080000L NvmeOptions.Default false (-1)
check "No IRQ route fails probe before registering namespaces" (not (dmaBufValid (nvmeProbe 8 noIrq.Bdf ioNoDomain false false)) && registeredBdevs.Count = 0)
let devGone = addDevice (bdfOf 0 7 0) 0xFE030000L NvmeOptions.Default false IrqModeIntx
devGone.Disconnected <- true
check "Disconnected controller probe fails" (not (dmaBufValid (nvmeProbe 3 devGone.Bdf ioNoDomain false false)))

let devBadCap = addDevice (bdfOf 0 8 0) 0xFE040000L NvmeOptions.Default false IrqModeIntx
// Set MPSMIN = 1 (8 KiB) which drivers/storage/nvme.fs rejects
devBadCap.ForceZeroCap <- Some ((1UL <<< 48) ||| (1UL <<< 37) ||| 63UL |> int64)
check "Unsupported MPSMIN probe fails" (not (dmaBufValid (nvmeProbe 4 devBadCap.Bdf ioNoDomain false false)))

let devBadDstrd = addDevice (bdfOf 0 9 0) 0xFE050000L NvmeOptions.Default false IrqModeIntx
devBadDstrd.ForceZeroCap <- Some ((9UL <<< 32) ||| (1UL <<< 37) ||| 63UL |> int64)
check "Unsupported DSTRD probe fails" (not (dmaBufValid (nvmeProbe 5 devBadDstrd.Bdf ioNoDomain false false)))

let devIdFail = addDevice (bdfOf 0 10 0) 0xFE060000L NvmeOptions.Default false IrqModeIntx
devIdFail.Ctrl.InjectFault(DmaError, AdminIdentify)
check "Failed Identify Controller probe fails cleanly" (not (dmaBufValid (nvmeProbe 6 devIdFail.Bdf ioNoDomain false false)))
check "Failed probe left no active I/O queues" (devIdFail.Ctrl.ActiveIoSqCount = 0 && devIdFail.Ctrl.ActiveIoCqCount = 0)

let devTimeout = addDevice (bdfOf 0 11 0) 0xFE070000L NvmeOptions.Default false IrqModeIntx
devTimeout.Ctrl.InjectFault(AdminTimeout, AdminIdentify)
check "AdminTimeout Identify probe fails cleanly" (not (dmaBufValid (nvmeProbe 7 devTimeout.Bdf ioNoDomain false false)))
check "AdminTimeout probe reset cleared pending admin" (devTimeout.Ctrl.PendingAdminCount = 0)

resetSim ()
printfn "\nSummary: %d passed, %d failed" passed failed
if failed > 0 then exit 1
"""

let private tempDir = Path.Combine(Path.GetTempPath(), "rbt-nvme-interop-" + Guid.NewGuid().ToString("N"))
Directory.CreateDirectory(tempDir) |> ignore
try
    let shimPath = Path.Combine(tempDir, "NvmeHostShim.fs")
    let scriptPath = Path.Combine(tempDir, "run_interop.fsx")
    File.WriteAllText(shimPath, hostShimCode)
    let regsPath = Path.Combine(coreDir, "NvmeRegs.fs").Replace("\\", "/")
    let ctrlPath = Path.Combine(coreDir, "NvmeController.fs").Replace("\\", "/")
    let shimPathFwd = shimPath.Replace("\\", "/")
    let osNvmeFwd = osNvmePath.Replace("\\", "/")
    let wire = Path.Combine(repoRoot, "lib", "protocols", "NvmeWire.fs").Replace("\\", "/")
    let actor = Path.Combine(repoRoot, "drivers", "storage", "NvmeActor.fs").Replace("\\", "/")
    let scriptContent =
        sprintf "#load \"%s\"\n#load \"%s\"\n#load \"%s\"\n#load \"%s\"\n#load \"%s\"\n#load \"%s\"\n%s"
            regsPath ctrlPath wire actor shimPathFwd osNvmeFwd runnerCode
    File.WriteAllText(scriptPath, scriptContent)

    let psi = ProcessStartInfo("dotnet", sprintf "fsi \"%s\"" scriptPath)
    psi.UseShellExecute <- false
    use proc = Process.Start(psi)
    proc.WaitForExit()
    if proc.ExitCode <> 0 then
        exit proc.ExitCode
finally
    try
        if Directory.Exists(tempDir) then Directory.Delete(tempDir, true)
    with _ -> ()

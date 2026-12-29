// End-to-end interop test between the REAL unmodified kernel driver `drivers/storage/sdhci.fs`
// and the `models/storage/Core/SdhciController.fs` hardware model for BOTH SDHC and eMMC.
//
// Run:
//   dotnet fsi --define:HOST_TEST scripts/test_sdhci_model_interop.fsx
//
// Note: `drivers/storage/sdhci.fs` expects kernel MMIO/PCI/bdev/memory primitives to be in scope
// before it is loaded. Because FSI evaluates `#load`ed files before script body code,
// this script writes a temporary host shim + runner under a scratch temp directory
// (always cleaned up in `finally`), loads the REAL unmodified `models/storage/Core/*.fs`
// and `drivers/storage/sdhci.fs`, and runs all interop checks against real `SdhciController` instances.

open System
open System.Diagnostics
open System.IO

let private repoRoot = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, ".."))
let private coreDir = Path.Combine(repoRoot, "models", "storage", "Core")
let private osSdhciPath = Path.Combine(repoRoot, "drivers", "storage", "sdhci.fs")

let private hostShimCode = """
[<AutoOpen>]
module SdhciHostShim

open System
open System.Collections.Generic
open FakeStorage

[<Measure>] type regoff
[<Measure>] type ms
[<Measure>] type us
[<Measure>] type bytes
[<Measure>] type procidentity
[<Measure>] type irqwait
type IrqWait = int<irqwait>

let u32Mask : int = -1

let inline isOnes32 (v: int) : bool = v = -1
let inline u32ToI64 (v: int) : int64 = int64 (uint32 v)

// Simulated kernel heap memory blocks indexed by fake pointer handle.
let mutable private nextPtr = 0x10000L
let private memBlocks = Dictionary<int64, byte[]>()

let kptrNull : int64 = 0L
let kIsNull (p: int64) : bool = p = 0L

let allocBuf (size: int) : int64 =
    let p = nextPtr
    nextPtr <- nextPtr + int64 (max 4096 (((size + 4095) / 4096) * 4096))
    memBlocks.[p] <- Array.zeroCreate<byte> size
    p

let resolveBuf (p: int64) : byte[] * int =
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

let pageAllocK () : int64 = allocBuf 4096
let pageFreeK (p: int64) : unit = memBlocks.Remove p |> ignore

let kAdd (p: int64) (off: int<bytes>) : int64 = p + int64 (int off)

let kZero (p: int64) (len: int<bytes>) : unit =
    let (arr, off) = resolveBuf p
    Array.fill arr off (int len) 0uy

let kRd8 (p: int64) (off: int<bytes>) : int =
    let (arr, bOff) = resolveBuf p
    int arr.[bOff + int off]

let kRd32 (p: int64) (off: int<bytes>) : int =
    let (arr, bOff) = resolveBuf p
    let i = bOff + int off
    int arr.[i]
    ||| (int arr.[i + 1] <<< 8)
    ||| (int arr.[i + 2] <<< 16)
    ||| (int arr.[i + 3] <<< 24)

let kRd64 (p: int64) (off: int<bytes>) : int64 =
    let lo = uint64 (uint32 (kRd32 p off))
    let hi = uint64 (uint32 (kRd32 p (off + 4<bytes>)))
    int64 (lo ||| (hi <<< 32))

let kWr32 (p: int64) (off: int<bytes>) (v: int) : unit =
    let (arr, bOff) = resolveBuf p
    let i = bOff + int off
    arr.[i]     <- byte (v &&& 0xFF)
    arr.[i + 1] <- byte ((v >>> 8) &&& 0xFF)
    arr.[i + 2] <- byte ((v >>> 16) &&& 0xFF)
    arr.[i + 3] <- byte ((v >>> 24) &&& 0xFF)

let kWr64 (p: int64) (off: int<bytes>) (v: int64) : unit =
    kWr32 p off (int (v &&& 0xFFFFFFFFL))
    kWr32 p (off + 4<bytes>) (int (v >>> 32))

let be32 (p: int64) (off: int<bytes>) : int =
    let (arr, bOff) = resolveBuf p
    let i = bOff + int off
    (int arr.[i] <<< 24)
    ||| (int arr.[i + 1] <<< 16)
    ||| (int arr.[i + 2] <<< 8)
    ||| int arr.[i + 3]

let be64 (p: int64) (off: int<bytes>) : int64 =
    let hi = uint64 (uint32 (be32 p off))
    let lo = uint64 (uint32 (be32 p (off + 4<bytes>)))
    int64 ((hi <<< 32) ||| lo)

// Host controller registry mapped by simulated BAR0 base address.
type SimPciDevice =
    { Bdf: int
      BarPhys: int64
      Ctrl: SdhciController }

let simPciDevices = ResizeArray<SimPciDevice>()

let private findCtrl (host: int64) : SdhciController option =
    simPciDevices
    |> Seq.tryFind (fun d -> d.BarPhys = host)
    |> Option.map (fun d -> d.Ctrl)

// Register MMIO helpers routed directly into FakeStorage.SdhciController.
let regRd8 (host: int64) (off: int<regoff>) : int =
    match findCtrl host with
    | Some c -> int (c.Read8 (int off))
    | None -> 0xFF

let regRd32 (host: int64) (off: int<regoff>) : int =
    match findCtrl host with
    | Some c -> int (c.Read32 (int off))
    | None -> -1

let regWr8 (host: int64) (off: int<regoff>) (v: int) : unit =
    match findCtrl host with
    | Some c -> c.Write8(int off, byte v)
    | None -> ()

let regWr16 (host: int64) (off: int<regoff>) (v: int) : unit =
    match findCtrl host with
    | Some c -> c.Write16(int off, uint16 v)
    | None -> ()

let regWr32 (host: int64) (off: int<regoff>) (v: int) : unit =
    match findCtrl host with
    | Some c -> c.Write32(int off, uint32 v)
    | None -> ()

// Deterministic virtual deadline/poll clock.
let mutable private simClockUs = 0L
let deadlineInMs (d: int64<ms>) : int64 = simClockUs + int64 d * 1000L
let deadlinePassed (limit: int64) : bool = simClockUs >= limit
let cpuRelax () : unit = simClockUs <- simClockUs + 1L
let spinUs (u: int64<us>) : unit = simClockUs <- simClockUs + int64 u

let waitMatched (v: int) : bool = v = 1
let regWait32 (host: int64) (off: int<regoff>) (mask: int) (expected: int) (limit: int64) : int =
    let mutable doneWait = false
    let mutable matched = false
    while not doneWait && not (deadlinePassed limit) do
        let raw = regRd32 host off
        if isOnes32 raw then
            doneWait <- true
        elif (raw &&& mask) = expected then
            doneWait <- true
            matched <- true
        else
            cpuRelax ()
    if matched then 1 else 0

// Simulated PCI enumeration.
type SimBar = { Phys: int64; Bytes: int64; IsMem: bool; Prefetch: bool }
let paddrOf (v: int64) : int64 = v

let pciFindClass (baseClass: int) (subClass: int) (progIf: int) (startIdx: int) : int =
    let mutable found = -1
    let mutable i = max 0 startIdx
    while i < simPciDevices.Count && found < 0 do
        let revClass = simPciDevices.[i].Ctrl.PciRead32 PciCfg.REV_CLASS
        let bc = int ((revClass >>> 24) &&& 0xFFu)
        let sc = int ((revClass >>> 16) &&& 0xFFu)
        let pi = int ((revClass >>> 8) &&& 0xFFu)
        if bc = baseClass && sc = subClass && (progIf < 0 || pi = progIf) then
            found <- i
        i <- i + 1
    found

let pciEntBdf (i: int) : int = simPciDevices.[i].Bdf
let pciRd8 (bdf: int) (off: int<regoff>) : int =
    match simPciDevices |> Seq.tryFind (fun d -> d.Bdf = bdf) with
    | Some d -> int (d.Ctrl.PciRead8 (int off))
    | None -> 0xFF
let pciHdrOf (i: int) : int = int (simPciDevices.[i].Ctrl.PciRead8 PciCfg.HEADER_TYPE)
let pciClassOf (i: int) : int = int (simPciDevices.[i].Ctrl.PciRead32 PciCfg.REV_CLASS >>> 8)
let pciBarOf (bdf: int) (barIdx: int) : SimBar =
    if barIdx <> 0 then { Phys = 0L; Bytes = 0L; IsMem = false; Prefetch = false }
    else
        match simPciDevices |> Seq.tryFind (fun d -> d.Bdf = bdf) with
        | Some d -> { Phys = d.BarPhys; Bytes = int64 SdhciReg.BAR_SIZE; IsMem = true; Prefetch = false }
        | None -> { Phys = 0L; Bytes = 0L; IsMem = false; Prefetch = false }
let barIsMem (b: SimBar) : bool = b.IsMem
let barPrefetch (b: SimBar) : bool = b.Prefetch
let barPhys (b: SimBar) : int64 = b.Phys
let barBytes (b: SimBar) : int64<bytes> = b.Bytes * 1L<bytes>
let barMap (b: SimBar) : int64 = b.Phys
let pciEnable (bdf: int) (mem: bool) (io: bool) (busMaster: bool) : unit =
    ignore io
    match simPciDevices |> Seq.tryFind (fun d -> d.Bdf = bdf) with
    | Some d ->
        let cmd =
            (if mem then PciCfg.CMD_MEM_SPACE else 0us)
            ||| (if busMaster then PciCfg.CMD_BUS_MASTER else 0us)
        d.Ctrl.PciWrite16(PciCfg.COMMAND, cmd)
    | None -> ()
let ioStopMaster (bdf: int) : unit =
    match simPciDevices |> Seq.tryFind (fun d -> d.Bdf = bdf) with
    | Some d ->
        let cur = d.Ctrl.PciRead16 PciCfg.COMMAND
        d.Ctrl.PciWrite16(PciCfg.COMMAND, cur &&& ~~~PciCfg.CMD_BUS_MASTER)
    | None -> ()

// The modeled controller completes commands synchronously. Reflect its
// actual PCI interrupt state and advance virtual time only for a timeout.
let private pciDevice b = (simPciDevices |> Seq.find (fun d -> d.Bdf = b)).Ctrl
let pciRd16 b (off: int<regoff>) = int ((pciDevice b).PciRead16(int off))
let pciWr16 b (off: int<regoff>) (v: int) = (pciDevice b).PciWrite16(int off, uint16 v)
let pciIntxDisable b = pciWr16 b 4<regoff> (pciRd16 b 4<regoff> ||| 0x400)
let pciCapFind b id =
    if pciRd8 b 0x90<regoff> = id then 0x90<regoff> else 0<regoff>
let rtLapicId () = 0
let private vectors = Dictionary<IrqWait, SdhciController>()
let mutable private nextVector = 32<irqwait>
let irqWaitAlloc () =
    nextVector <- nextVector + 1<irqwait>
    nextVector
let irqWaitVector (w: IrqWait) = int w
let irqWaitFree (w: IrqWait) stopped = stopped && vectors.Remove w
let msiProgram b vector cpu =
    let ctrl = pciDevice b
    ctrl.PciWrite32(0x94, 0xFEE00000u ||| (uint32 cpu <<< 12))
    pciWr16 b 0x9C<regoff> vector
    pciWr16 b 0x92<regoff> 1
    vectors.[vector * 1<irqwait>] <- ctrl
    ctrl.IsMsiEnabled
let pciIntxRoute _ b = b
let ioapicBindIntx b w =
    vectors.[w] <- pciDevice b
    true
let ioapicRearmIntx b w =
    if vectors.[w] <> pciDevice b then failwith "invalid INTx subscriber"
let ioapicUnbindIntx b w = ioapicRearmIntx b w

// Simulated fw_cfg (for sdhci write authorization tests).
let fwcfgFiles = Dictionary<string, byte[]>()
let mutable private activeFwcfg = [||]
let mutable private activeFwcfgPos = 0

let fwcfgFind (name: string) : int =
    if fwcfgFiles.ContainsKey name then name.GetHashCode() ||| 1 else 0
let fwcfgSel (key: int) : unit =
    activeFwcfg <- [||]
    activeFwcfgPos <- 0
    for kv in fwcfgFiles do
        if (kv.Key.GetHashCode() ||| 1) = key then
            activeFwcfg <- kv.Value
let fwcfgByte () : int =
    if activeFwcfgPos < activeFwcfg.Length then
        let b = int activeFwcfg.[activeFwcfgPos]
        activeFwcfgPos <- activeFwcfgPos + 1
        b
    else 0
let fwcfgBE (n: int) : int =
    let mutable v = 0
    for _ = 0 to n - 1 do
        v <- (v <<< 8) ||| fwcfgByte ()
    v

// Simulated bdev layer and ring IPC captured from `sdPublish` / `Rt.spawnWithIdentity`.
let REQ_OP = 0
let REQ_UNIT = 8
let REQ_CNT = 16
let REQ_LBA = 24
let REQ_BUF = 32
let REQ_BOFF = 40

let BDEV_READ = 1
let BDEV_WRITE = 2
let BDEV_FLUSH = 3
let BDEV_EINVAL = -22
let BDEV_EROFS = -30
let BDEV_EBOUNDS = -34
let BDEV_SDHCI = 5
let BDEV_READ_ONLY = 1

type SimRing =
    { Queue: Queue<int>
      Gate: obj
      Wake: System.Threading.AutoResetEvent
      mutable Closed: bool }

let mutable private nextRingId = 1
let private rings = Dictionary<int, SimRing>()

type SimMsg =
    { PayloadPtr: int64
      Lba: int64
      BufPtr: int64
      BufOff: int64
      mutable Result: int
      mutable Completed: bool
      Done: System.Threading.ManualResetEventSlim }

let mutable private nextMsgId = 1
let private msgs = Dictionary<int, SimMsg>()

type RegisteredBdev =
    { Id: int
      Kind: int
      RingId: int
      Unit: int
      SectorSize: int
      Blocks: int64
      MaxBlocks: int
      CtrlIdx: int
      Flags: int }

let registeredBdevs = ResizeArray<RegisteredBdev>()
let private serveThreads = ResizeArray<int * System.Threading.Thread>()
let mutable private activeRingId = 0

let ringCreate (_cap: int) : int =
    let id = nextRingId
    nextRingId <- nextRingId + 1
    activeRingId <- id
    rings.[id] <- { Queue = Queue<int>(); Gate = obj (); Wake = new System.Threading.AutoResetEvent(false); Closed = false }
    id
let ringFree (id: int) : unit =
    match rings.TryGetValue id with
    | true, r ->
        r.Closed <- true
        r.Wake.Dispose()
        rings.Remove id |> ignore
    | false, _ -> ()
let ringSetReaderSerial (_id: int) (_serial: int) : unit = ()
let ringTryWriteWake (id: int) (v: int) : bool =
    match rings.TryGetValue id with
    | true, r ->
        lock r.Gate (fun () -> r.Queue.Enqueue v)
        r.Wake.Set() |> ignore
        true
    | false, _ -> false

type RecvOp =
    | Recv of int
    | Never
    | WaitIrq of IrqWait
    | Choose of RecvOp * RecvOp
    | Wrap of RecvOp * (int -> int)

let syncUntil op limit =
    match op with
    | WaitIrq w when vectors.[w].IsIrqAsserted -> 1
    | Never | WaitIrq _ ->
        simClockUs <- max simClockUs limit
        -1
    | _ -> failwith "unexpected timed event"

let private receive ringId =
    match rings.TryGetValue ringId with
    | false, _ -> 0
    | true, r ->
        let mutable got = false
        let mutable msg = 0
        while not got do
            lock r.Gate (fun () ->
                if r.Queue.Count > 0 then
                    msg <- r.Queue.Dequeue()
                    got <- true)
            if not got then
                r.Wake.WaitOne() |> ignore
        msg

let sync op (_timeout: int) =
    match op with
    | Recv ringId -> receive ringId
    | Choose(Wrap(WaitIrq w, f), Recv ringId) ->
        if vectors.[w].IsIrqAsserted then f 1 else receive ringId
    | _ -> failwith "unexpected idle event"

let msgPayloadK (m: int) : int64 = msgs.[m].PayloadPtr
let bdevReqLba64 (m: int) : int64 = msgs.[m].Lba
let bdevReqAddrK (m: int) : int64 = kAdd msgs.[m].BufPtr (int msgs.[m].BufOff * 1<bytes>)
let bdevAccept (m: int) (lenBytes: int) : int =
    let msg = msgs.[m]
    if msg.BufPtr = 0L then BDEV_EINVAL
    else
        let (arr, _) = resolveBuf msg.BufPtr
        if msg.BufOff < 0L || msg.BufOff + int64 lenBytes > int64 arr.Length then BDEV_EINVAL
        else 0
let bdevComplete (m: int) (res: int) : unit =
    let msg = msgs.[m]
    msg.Result <- res
    msg.Completed <- true
    msg.Done.Set()

let bdevRegister64 (kind: int) (req: int) (unit: int) (sectorSize: int) (blocks: int64) (maxBlocks: int) (ctrl: int) (flags: int) : int =
    let id = registeredBdevs.Count
    registeredBdevs.Add { Id = id; Kind = kind; RingId = req; Unit = unit; SectorSize = sectorSize; Blocks = blocks; MaxBlocks = maxBlocks; CtrlIdx = ctrl; Flags = flags }
    id
let bdevNumBlocks64 (d: int) : int64 = registeredBdevs.[d].Blocks
let mutable private nextBufId = 1
let private bufIdToPtr = Dictionary<int, int64>()

let bdevBufAlloc (size: int) : int =
    let p = allocBuf size
    let id = nextBufId
    nextBufId <- nextBufId + 1
    bufIdToPtr.[id] <- p
    id
let bdevBufFree (id: int) : unit =
    match bufIdToPtr.TryGetValue id with
    | true, p ->
        bufIdToPtr.Remove id |> ignore
        pageFreeK p
    | false, _ -> ()
let bufAddrPtr (id: int) : int64 = bufIdToPtr.[id]

let bdevRequest64 (d: int) (op: int) (lba: int64) (count: int) (bufId: int) (boff: int) (_reply: int) : int =
    let payload = allocBuf 64
    let bufPtr = if bufId = 0 then 0L else bufIdToPtr.[bufId]
    kWr64 payload (REQ_OP * 1<bytes>) (int64 op)
    kWr64 payload (REQ_UNIT * 1<bytes>) 0L
    kWr64 payload (REQ_CNT * 1<bytes>) (int64 count)
    kWr64 payload (REQ_LBA * 1<bytes>) lba
    kWr64 payload (REQ_BUF * 1<bytes>) bufPtr
    kWr64 payload (REQ_BOFF * 1<bytes>) (int64 boff)
    let id = nextMsgId
    nextMsgId <- nextMsgId + 1
    use doneEvt = new System.Threading.ManualResetEventSlim(false)
    msgs.[id] <- { PayloadPtr = payload; Lba = lba; BufPtr = bufPtr; BufOff = int64 boff; Result = 0; Completed = false; Done = doneEvt }
    let ringId = registeredBdevs.[d].RingId
    ringTryWriteWake ringId id |> ignore
    if not (doneEvt.Wait(5000)) then
        failwithf "Timed out waiting for sdServe to complete bdevRequest64 op=%d lba=%d" op lba
    let res = msgs.[id].Result
    msgs.Remove id |> ignore
    pageFreeK payload
    res

let shutdownAllServeThreads () =
    for (ringId, t) in serveThreads do
        ringTryWriteWake ringId 0 |> ignore
        t.Join(2000) |> ignore
    serveThreads.Clear()

module Rt =
    let heapSize (n: int64<bytes>) : int64<bytes> = n
    let spawnWithIdentity (_name: string) (_prio: int) (_heap: int64<bytes>) (_stack: int64<bytes>) (arg: 'a) (fn: 'a -> unit) : int64<procidentity> =
        let ringId = activeRingId
        let t = System.Threading.Thread(fun () -> fn arg)
        t.IsBackground <- true
        t.Start()
        serveThreads.Add(ringId, t)
        1L<procidentity>

let procIdentityPid (id: int64<procidentity>) : int = int id
let procSerialOf (_pid: int) : int = 1

// Console output & CRC32 helpers.
let mutable lastOutput = ""
let putS (s: string) : unit = lastOutput <- lastOutput + s
let putSel (c: bool) (t: string) (f: string) : unit = putS (if c then t else f)
let putd (v: int) : unit = putS (string v)
let putdU (v: int64) : unit = putS (string v)
let putxFrom (v: int64) (_shift: int) : unit = putS (sprintf "%x" v)
let nl () : unit = lastOutput <- lastOutput + "\n"

let crc32UpdateK (crc: int) (p: int64) (len: int) : int =
    let (arr, off) = resolveBuf p
    let mutable c = uint32 crc
    for i = 0 to len - 1 do
        c <- c ^^^ uint32 arr.[off + i]
        for _ = 0 to 7 do
            if (c &&& 1u) <> 0u then c <- (c >>> 1) ^^^ 0xEDB88320u
            else c <- c >>> 1
    int c
"""

let private runnerCode = """
open System
open FakeStorage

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
    Array.init len (fun i -> byte (((int seed) * 31 + i * 17 + (i >>> 8) * 13) &&& 0xFF))

let private wrLe16 (buf: byte[]) off (v: uint16) =
    buf.[off]     <- byte (v &&& 0xFFus)
    buf.[off + 1] <- byte (v >>> 8)

let private wrLe32 (buf: byte[]) off (v: uint32) =
    buf.[off]     <- byte (v &&& 0xFFu)
    buf.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    buf.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    buf.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)

let private wrLe64 (buf: byte[]) off (v: uint64) =
    wrLe32 buf off (uint32 (v &&& 0xFFFFFFFFUL))
    wrLe32 buf (off + 4) (uint32 (v >>> 32))

let private writeAdma32Desc (buf: byte[]) off (attr: uint16) (len: uint16) (addr: uint32) =
    wrLe16 buf off attr
    wrLe16 buf (off + 2) len
    wrLe32 buf (off + 4) addr

let private writeAdma64Desc (buf: byte[]) off (attr: uint16) (len: uint16) (addr: uint64) =
    wrLe16 buf off attr
    wrLe16 buf (off + 2) len
    wrLe64 buf (off + 4) addr

let private rdLe32 (buf: byte[]) off =
    uint32 buf.[off]
    ||| (uint32 buf.[off + 1] <<< 8)
    ||| (uint32 buf.[off + 2] <<< 16)
    ||| (uint32 buf.[off + 3] <<< 24)

let private resetSim () =
    shutdownAllServeThreads ()
    simPciDevices.Clear()
    registeredBdevs.Clear()
    fwcfgFiles.Clear()
    lastOutput <- ""

// --------------------------------------------------------------------- 1. Pure helpers from real drivers/storage/sdhci.fs
section "Real drivers/storage/sdhci.fs Pure Helpers"
checkEq "sdClockEncode v3 200MHz -> 400kHz" ((250 <<< 8) ||| 1) (sdClockEncode 2 200000 400)
checkEq "sdClockEncode v3 200MHz -> 25MHz" ((4 <<< 8) ||| 1) (sdClockEncode 2 200000 25000)
checkEq "sdClockEncode v3 200MHz -> 20MHz" ((5 <<< 8) ||| 1) (sdClockEncode 2 200000 20000)
checkEq "sdClockEncode rejects invalid baseKhz" -1 (sdClockEncode 2 0 400)
checkEq "sdWaitState command done cleanly" 1 (sdWaitState 0x00000001 1)
checkEq "sdWaitState pending" 0 (sdWaitState 0x00000000 1)
checkEq "sdWaitState error latched" -1 (sdWaitState 0x00018001 1)
checkEq "sdWaitState card removed" -1 (sdWaitState 0x00000081 1)
checkEq "sdWaitState disconnect (-1)" -1 (sdWaitState -1 1)
check "sdOcrReady accepts ready matching window" (sdOcrReady (int 0xC0FF8000u) 0x00300000)
check "sdOcrReady rejects busy OCR" (not (sdOcrReady 0x00FF8000 0x00300000))
check "sdOcrReady rejects disconnect (-1)" (not (sdOcrReady -1 0x00300000))
check "sdReadRetryable accepts DataCrcError" (sdReadRetryable 0x00208000)
check "sdReadRetryable rejects CARD_REMOVE" (not (sdReadRetryable 0x00208080))
check "sdReadRetryable rejects ADMA error" (not (sdReadRetryable 0x02008000))

// --------------------------------------------------------------------- 2. Real drivers/storage/sdhci.fs sdhciInit() on SDHC card (read-only + retry)
section "Real drivers/storage/sdhci.fs sdhciInit() <-> SdhciController (SDHC Read-Only & Retry)"
resetSim ()
let sdCard = SdCard({ SdCardConfig.defaultSdhc (2L * 1024L * 1024L) with InitBusyPolls = 2 })
let sdPat0 = makePattern 0x12uy 512
let sdPat10 = makePattern 0x34uy 512
let sdPatEnd = makePattern 0x56uy 512
Array.Copy(sdPat0, 0, sdCard.Storage, 0, 512)
Array.Copy(sdPat10, 0, sdCard.Storage, 10 * 512, 512)
Array.Copy(sdPatEnd, 0, sdCard.Storage, 4095 * 512, 512)
let sdRam = RamDmaMemory(64 * 1024)
let sdCtrl = SdhciController({ SdhciConfig.defaultV3 with ClockStablePolls = 2 }, sdRam, SdhciIrqSink.none, sdCard)
simPciDevices.Add { Bdf = 0x10; BarPhys = 0xFEB00000L; Ctrl = sdCtrl }

sdhciInit ()
checkEq "SDHC registered 1 bdev" 1 registeredBdevs.Count
let sdDev = registeredBdevs.[0]
checkEq "SDHC bdev blocks = 4096" 4096L sdDev.Blocks
checkEq "SDHC bdev sector size = 512" 512 sdDev.SectorSize
checkEq "SDHC bdev flags = BDEV_READ_ONLY" BDEV_READ_ONLY sdDev.Flags
check "SDHC console output announces SDHC/SDXC" (lastOutput.Contains "SDHC/SDXC blocks=4096")

let buf = bdevBufAlloc 4096
let readBlockAndGet (d: int) (bufId: int) (lba: int64) (cnt: int) =
    let res = bdevRequest64 d BDEV_READ lba cnt bufId 0 0
    let (arr, off) = resolveBuf (bufAddrPtr bufId)
    (res, arr.[off .. off + cnt * 512 - 1])

let (r0, b0) = readBlockAndGet sdDev.Id buf 0L 1
checkEq "SDHC drivers/storage/sdhci.fs read LBA 0 status" 0 r0
check "SDHC drivers/storage/sdhci.fs read LBA 0 matches" (b0 = sdPat0)

let (r10, b10) = readBlockAndGet sdDev.Id buf 10L 1
checkEq "SDHC drivers/storage/sdhci.fs read LBA 10 status" 0 r10
check "SDHC drivers/storage/sdhci.fs read LBA 10 matches" (b10 = sdPat10)

// Verify drivers/storage/sdhci.fs single-shot retry on injected DataCrcError!
sdCtrl.InjectFault DataCrcError
let (rRetry, bRetry) = readBlockAndGet sdDev.Id buf 4095L 1
checkEq "SDHC drivers/storage/sdhci.fs retries injected DataCrcError and succeeds" 0 rRetry
check "SDHC drivers/storage/sdhci.fs retried LBA 4095 matches" (bRetry = sdPatEnd)

// Verify bounds & read-only enforcement in drivers/storage/sdhci.fs
checkEq "SDHC drivers/storage/sdhci.fs rejects out-of-bounds read" BDEV_EBOUNDS (bdevRequest64 sdDev.Id BDEV_READ 4095L 2 buf 0 0)
checkEq "SDHC drivers/storage/sdhci.fs rejects write when RO" BDEV_EROFS (bdevRequest64 sdDev.Id BDEV_WRITE 4094L 1 buf 0 0)
checkEq "SDHC drivers/storage/sdhci.fs rejects flush when RO" BDEV_EROFS (bdevRequest64 sdDev.Id BDEV_FLUSH 0L 0 0 0 0)
bdevBufFree buf

// --------------------------------------------------------------------- 3. Real drivers/storage/sdhci.fs sdhciInit() on SDHC with authorized tail write
section "Real drivers/storage/sdhci.fs sdhciInit() <-> SdhciController (SDHC Authorized Tail Write)"
resetSim ()
let sdWCard = SdCard(SdCardConfig.defaultSdhc (2L * 1024L * 1024L))
let nonce = Array.init 16 (fun i -> byte (0xA0 + i))
let authKey =
    [| yield! System.Text.Encoding.ASCII.GetBytes("RBTSDW01")
       yield! nonce
       yield! System.Text.Encoding.ASCII.GetBytes("END!") |]
// Write matching authorization record + big-endian block count (4096) at LBA 1.
Array.Copy(authKey, 0, sdWCard.Storage, 512, authKey.Length)
let blocksBe = [| 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0x10uy; 0x00uy |]
Array.Copy(blocksBe, 0, sdWCard.Storage, 512 + 28, 8)
fwcfgFiles.["opt/fsc/sdhci-test"] <- [| 1uy |]
fwcfgFiles.["opt/fsc/sdhci-write-test"] <- authKey
let sdWCtrl = SdhciController(SdhciConfig.defaultV3, RamDmaMemory(64 * 1024), SdhciIrqSink.none, sdWCard)
simPciDevices.Add { Bdf = 0x18; BarPhys = 0xFEB01000L; Ctrl = sdWCtrl }

sdhciInit ()
checkEq "Authorized SDHC registered 1 bdev" 1 registeredBdevs.Count
check "Authorized SDHC console announces test-tail" (lastOutput.Contains "test-tail bdev=")
let wBuf = bdevBufAlloc 2048
let wPat = makePattern 0x77uy 1024
let (wArr, wOff) = resolveBuf (bufAddrPtr wBuf)
Array.Copy(wPat, 0, wArr, wOff, 1024)
checkEq "Authorized SDHC rejects write below tail (LBA 4093)" BDEV_EROFS (bdevRequest64 0 BDEV_WRITE 4093L 2 wBuf 0 0)
checkEq "Authorized SDHC allows write to tail (LBA 4094, 2 sectors)" 0 (bdevRequest64 0 BDEV_WRITE 4094L 2 wBuf 0 0)
checkEq "Authorized SDHC flush succeeds" 0 (bdevRequest64 0 BDEV_FLUSH 0L 0 0 0 0)
Array.fill wArr wOff 1024 0uy
checkEq "Authorized SDHC readback succeeds" 0 (bdevRequest64 0 BDEV_READ 4094L 2 wBuf 0 0)
check "Authorized SDHC readback matches written data" (wArr.[wOff .. wOff + 1023] = wPat)
bdevBufFree wBuf

// --------------------------------------------------------------------- 4. Real drivers/storage/sdhci.fs sdhciInit() on eMMC (embedded slot)
section "Real drivers/storage/sdhci.fs sdhciInit() <-> SdhciController (eMMC Embedded Slot)"
resetSim ()
let emmcBlocks = 8388608u // 4 GiB logical SEC_COUNT (> 4194304L required by drivers/storage/sdhci.fs)
let emmcCard =
    SdCard({ SdCardConfig.defaultMmc (2L * 1024L * 1024L) with
                InitBusyPolls = 2
                ManufacturerId = 0x15uy
                OemId = 0x0045us
                SerialNumber = 0xCAFE1234u
                ExtCsdSectorCount = Some emmcBlocks })
let emmcPat0 = makePattern 0x22uy 512
let emmcPat5 = makePattern 0x44uy 512
Array.Copy(emmcPat0, 0, emmcCard.Storage, 0, 512)
Array.Copy(emmcPat5, 0, emmcCard.Storage, 5 * 512, 512)
let emmcCtrl = SdhciController({ SdhciConfig.defaultEmmcV3 with ClockStablePolls = 2 }, RamDmaMemory(64 * 1024), SdhciIrqSink.none, emmcCard)
simPciDevices.Add { Bdf = 0x20; BarPhys = 0xFEB02000L; Ctrl = emmcCtrl }

sdhciInit ()
checkEq "eMMC embedded registered 1 bdev" 1 registeredBdevs.Count
let emmcDev = registeredBdevs.[0]
checkEq "eMMC embedded blocks match EXT_CSD SEC_COUNT" (int64 emmcBlocks) emmcDev.Blocks
check "eMMC embedded console announces eMMC user blocks" (lastOutput.Contains (sprintf "eMMC user blocks=%u" emmcBlocks))
checkEq "eMMC host-assigned RCA = 0x0001" 0x0001us emmcCard.Rca

let eBuf = bdevBufAlloc 2048
let (er0, eb0) = readBlockAndGet emmcDev.Id eBuf 0L 1
checkEq "eMMC drivers/storage/sdhci.fs read LBA 0 status" 0 er0
check "eMMC drivers/storage/sdhci.fs read LBA 0 matches" (eb0 = emmcPat0)
let (er5, eb5) = readBlockAndGet emmcDev.Id eBuf 5L 1
checkEq "eMMC drivers/storage/sdhci.fs read LBA 5 status" 0 er5
check "eMMC drivers/storage/sdhci.fs read LBA 5 matches" (eb5 = emmcPat5)
checkEq "eMMC drivers/storage/sdhci.fs read-only rejects write" BDEV_EROFS (bdevRequest64 emmcDev.Id BDEV_WRITE 0L 1 eBuf 0 0)
checkEq "eMMC drivers/storage/sdhci.fs read-only rejects flush" BDEV_EROFS (bdevRequest64 emmcDev.Id BDEV_FLUSH 0L 0 0 0 0)
bdevBufFree eBuf

// --------------------------------------------------------------------- 5. Real drivers/storage/sdhci.fs removable-slot eMMC fallback!
section "Real drivers/storage/sdhci.fs sdhciInit() <-> SdhciController (eMMC Removable-Slot Fallback)"
resetSim ()
let remEmmcCard = SdCard({ SdCardConfig.defaultMmc (2L * 1024L * 1024L) with ExtCsdSectorCount = Some 4194305u })
let remEmmcCtrl = SdhciController(SdhciConfig.defaultV3, RamDmaMemory(64 * 1024), SdhciIrqSink.none, remEmmcCard)
simPciDevices.Add { Bdf = 0x28; BarPhys = 0xFEB03000L; Ctrl = remEmmcCtrl }

sdhciInit ()
checkEq "Removable-slot eMMC fallback registered 1 bdev" 1 registeredBdevs.Count
checkEq "Removable-slot eMMC blocks = 4194305" 4194305L registeredBdevs.[0].Blocks

// --------------------------------------------------------------------- 6. Real drivers/storage/sdhci.fs mmcIdentify negative checks (EXT_CSD validation)
section "Real drivers/storage/sdhci.fs mmcIdentify EXT_CSD Validation Rejections"
let checkEmmcRejected (name: string) (secCount: uint32) (mutate: byte[] -> unit) =
    resetSim ()
    let c = SdCard({ SdCardConfig.defaultMmc (2L * 1024L * 1024L) with ExtCsdSectorCount = Some secCount })
    mutate c.ExtCsd
    let ctrl = SdhciController(SdhciConfig.defaultEmmcV3, RamDmaMemory(64 * 1024), SdhciIrqSink.none, c)
    simPciDevices.Add { Bdf = 0x30; BarPhys = 0xFEB04000L; Ctrl = ctrl }
    sdhciInit ()
    checkEq name 0 registeredBdevs.Count

checkEmmcRejected "Rejects EXT_CSD_REV < 2 (byte 192 = 1)" 8388608u (fun ext -> ext.[192] <- 1uy)
checkEmmcRejected "Rejects boot partition enabled (byte 179 = 1)" 8388608u (fun ext -> ext.[179] <- 1uy)
checkEmmcRejected "Rejects 4 KiB native sector size (byte 61 = 1)" 8388608u (fun ext -> ext.[61] <- 1uy)
checkEmmcRejected "Rejects SEC_COUNT <= 4194304" 4194304u ignore

// --------------------------------------------------------------------- 7. ADMA2 32-bit & 64-bit interop on BOTH SDHC and eMMC
section "ADMA2 32-bit & 64-bit Descriptor Interop (SDHC & eMMC)"
let private sendCmd (ctrl: SdhciController) (idx: int) (arg: uint32) (flags: uint16) (trns: uint16) =
    ctrl.Write16(SdhciReg.TRANSFER_MODE, trns)
    ctrl.Write32(SdhciReg.ARGUMENT, arg)
    ctrl.Write16(SdhciReg.COMMAND, SdhciCmd.make idx flags)

let private initReadyForDma (ctrl: SdhciController) (isMmc: bool) =
    ctrl.PciWrite16(PciCfg.COMMAND, PciCfg.CMD_MEM_SPACE ||| PciCfg.CMD_BUS_MASTER)
    ctrl.Write8(SdhciReg.SW_RESET, SdhciReset.ALL)
    ctrl.Write32(SdhciReg.INT_ENABLE, 0x03FF01FFu)
    ctrl.Write8(SdhciReg.POWER_CTRL, SdhciPower.VDD_330 ||| SdhciPower.ON)
    let enc = uint16 (sdClockEncode 2 200000 400)
    ctrl.Write16(SdhciReg.CLOCK_CTRL, enc ||| SdhciClock.CARD_EN)
    let r1 = SdhciCmd.RESP_SHORT ||| SdhciCmd.CRC_CHECK ||| SdhciCmd.INDEX_CHECK
    let r1b = SdhciCmd.RESP_SHORT_BUSY ||| SdhciCmd.CRC_CHECK ||| SdhciCmd.INDEX_CHECK
    let r2 = SdhciCmd.RESP_LONG ||| SdhciCmd.CRC_CHECK
    sendCmd ctrl 0 0u SdhciCmd.RESP_NONE 0us
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE)
    let rca =
        if isMmc then
            sendCmd ctrl 1 0x40300000u SdhciCmd.RESP_SHORT 0us
            ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE)
            sendCmd ctrl 2 0u r2 0us
            ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE)
            let r = 0x00010000u
            sendCmd ctrl 3 r r1 0us
            ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE)
            r
        else
            sendCmd ctrl 8 0x1AAu r1 0us
            ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE)
            sendCmd ctrl 55 0u r1 0us
            ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE)
            sendCmd ctrl 41 0x40300000u SdhciCmd.RESP_SHORT 0us
            ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE)
            sendCmd ctrl 2 0u r2 0us
            ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE)
            sendCmd ctrl 3 0u r1 0us
            let r = ctrl.Read32 SdhciReg.RESPONSE0 &&& 0xFFFF0000u
            ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE)
            r
    sendCmd ctrl 9 rca r2 0us
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE)
    sendCmd ctrl 7 rca r1b 0us
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE ||| SdhciInt.DATA_END)

let testAdma2Card (label: string) (card: SdCard) (cfg: SdhciConfig) =
    let ram = RamDmaMemory(128 * 1024)
    let ctrl = SdhciController(cfg, ram, SdhciIrqSink.none, card)
    initReadyForDma ctrl card.IsMmc
    let r1Data = SdhciCmd.RESP_SHORT ||| SdhciCmd.CRC_CHECK ||| SdhciCmd.INDEX_CHECK ||| SdhciCmd.DATA_PRESENT

    // 32-bit scatter-gather write + read (NOP -> TRAN -> LINK -> TRAN(INT) -> TRAN(END))
    ctrl.Write8(SdhciReg.HOST_CTRL1, SdhciHostCtrl.DMA_ADMA32)
    let payload = makePattern (if card.IsMmc then 0xC1uy else 0xB1uy) 2048
    Array.Copy(payload, 0, ram.Bytes, 0x8000, 512)
    Array.Copy(payload, 512, ram.Bytes, 0x9000, 1024)
    Array.Copy(payload, 1536, ram.Bytes, 0xA000, 512)
    writeAdma32Desc ram.Bytes 0x0100 (Adma2Attr.VALID ||| Adma2Attr.ACT_NOP) 0us 0u
    writeAdma32Desc ram.Bytes 0x0108 (Adma2Attr.VALID ||| Adma2Attr.ACT_TRAN) 512us 0x8000u
    writeAdma32Desc ram.Bytes 0x0110 (Adma2Attr.VALID ||| Adma2Attr.ACT_LINK) 0us 0x0200u
    writeAdma32Desc ram.Bytes 0x0200 (Adma2Attr.VALID ||| Adma2Attr.ACT_TRAN ||| Adma2Attr.INT) 1024us 0x9000u
    writeAdma32Desc ram.Bytes 0x0208 (Adma2Attr.VALID ||| Adma2Attr.ACT_TRAN ||| Adma2Attr.END) 512us 0xA000u

    ctrl.Write32(SdhciReg.ADMA_ADDR_LO, 0x0100u)
    ctrl.Write16(SdhciReg.BLOCK_SIZE, 512us)
    ctrl.Write16(SdhciReg.BLOCK_COUNT, 4us)
    sendCmd ctrl 25 100u r1Data (SdhciTrns.DMA ||| SdhciTrns.MULTI ||| SdhciTrns.BLK_CNT_EN ||| SdhciTrns.AUTO_CMD12)
    check (label + " ADMA2-32 write DATA_END+DMA_END") ((ctrl.Read16 SdhciReg.INT_STATUS &&& (SdhciInt.DATA_END ||| SdhciInt.DMA_END)) = (SdhciInt.DATA_END ||| SdhciInt.DMA_END))
    checkEq (label + " ADMA2-32 write ERR=0") 0us (ctrl.Read16 SdhciReg.ERR_INT_STATUS)
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE ||| SdhciInt.DATA_END ||| SdhciInt.DMA_END)

    writeAdma32Desc ram.Bytes 0x0100 (Adma2Attr.VALID ||| Adma2Attr.ACT_TRAN) 1024us 0xB000u
    writeAdma32Desc ram.Bytes 0x0108 (Adma2Attr.VALID ||| Adma2Attr.ACT_TRAN ||| Adma2Attr.END) 1024us 0xC000u
    ctrl.Write32(SdhciReg.ADMA_ADDR_LO, 0x0100u)
    ctrl.Write16(SdhciReg.BLOCK_SIZE, 512us)
    ctrl.Write16(SdhciReg.BLOCK_COUNT, 4us)
    sendCmd ctrl 18 100u r1Data (SdhciTrns.DMA ||| SdhciTrns.MULTI ||| SdhciTrns.BLK_CNT_EN ||| SdhciTrns.READ ||| SdhciTrns.AUTO_CMD12)
    check (label + " ADMA2-32 read DATA_END") ((ctrl.Read16 SdhciReg.INT_STATUS &&& SdhciInt.DATA_END) <> 0us)
    let rd = Array.concat [ ram.Bytes.[0xB000 .. 0xB3FF]; ram.Bytes.[0xC000 .. 0xC3FF] ]
    check (label + " ADMA2-32 round-trip matches") (rd = payload)
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE ||| SdhciInt.DATA_END)

    if card.IsMmc then
        // Verify CMD8 EXT_CSD over ADMA2-32 matches card.ExtCsd byte-for-byte
        writeAdma32Desc ram.Bytes 0x0300 (Adma2Attr.VALID ||| Adma2Attr.ACT_TRAN ||| Adma2Attr.END) 512us 0xD000u
        ctrl.Write32(SdhciReg.ADMA_ADDR_LO, 0x0300u)
        ctrl.Write16(SdhciReg.BLOCK_SIZE, 512us)
        ctrl.Write16(SdhciReg.BLOCK_COUNT, 1us)
        sendCmd ctrl 8 0u r1Data (SdhciTrns.DMA ||| SdhciTrns.READ)
        check "eMMC ADMA2-32 CMD8 EXT_CSD DATA_END" ((ctrl.Read16 SdhciReg.INT_STATUS &&& SdhciInt.DATA_END) <> 0us)
        check "eMMC ADMA2-32 CMD8 EXT_CSD byte-for-byte match" (ram.Bytes.[0xD000 .. 0xD1FF] = card.ExtCsd)
        ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE ||| SdhciInt.DATA_END)

testAdma2Card "SDHC" (SdCard(SdCardConfig.defaultSdhc (2L * 1024L * 1024L))) SdhciConfig.defaultV3
testAdma2Card "eMMC" (SdCard({ SdCardConfig.defaultMmc (2L * 1024L * 1024L) with ExtCsdSectorCount = Some 8388608u })) SdhciConfig.defaultEmmcV3

// ADMA2 64-bit (>4 GiB physical address) scatter-gather test for BOTH SDHC & eMMC
type RegionMem(regions: (uint64 * byte[]) list) =
    let find (addr: uint64) (count: int) =
        regions |> List.tryFind (fun (b, buf) ->
            count >= 0 && addr >= b && (addr - b) <= uint64 buf.Length && uint64 count <= uint64 buf.Length - (addr - b))
    interface IDmaMemory with
        member _.Read(addr, dest, off, count) =
            match find addr count with
            | Some (b, buf) when off >= 0 && off + count <= dest.Length -> Array.Copy(buf, int (addr - b), dest, off, count); true
            | _ -> false
        member _.Write(addr, src, off, count) =
            match find addr count with
            | Some (b, buf) when off >= 0 && off + count <= src.Length -> Array.Copy(src, off, buf, int (addr - b), count); true
            | _ -> false

let testAdma2_64Card (label: string) (card: SdCard) (cfg: SdhciConfig) =
    let descA = 0x00000001_00000000UL
    let bufA  = 0x00000002_40000000UL
    let bufB  = 0x00000003_80001000UL
    let descBuf = Array.zeroCreate<byte> 64
    let aBuf = makePattern (if card.IsMmc then 0xE2uy else 0xD2uy) 512
    let bBuf = Array.zeroCreate<byte> 512
    let mem = RegionMem [ (descA, descBuf); (bufA, aBuf); (bufB, bBuf) ]
    let ctrl = SdhciController(cfg, mem, SdhciIrqSink.none, card)
    initReadyForDma ctrl card.IsMmc
    let r1Data = SdhciCmd.RESP_SHORT ||| SdhciCmd.CRC_CHECK ||| SdhciCmd.INDEX_CHECK ||| SdhciCmd.DATA_PRESENT
    ctrl.Write8(SdhciReg.HOST_CTRL1, SdhciHostCtrl.DMA_ADMA64)
    writeAdma64Desc descBuf 0 (Adma2Attr.VALID ||| Adma2Attr.ACT_TRAN ||| Adma2Attr.END) 512us bufA
    ctrl.Write32(SdhciReg.ADMA_ADDR_LO, uint32 (descA &&& 0xFFFFFFFFUL))
    ctrl.Write32(SdhciReg.ADMA_ADDR_HI, uint32 (descA >>> 32))
    ctrl.Write16(SdhciReg.BLOCK_SIZE, 512us)
    ctrl.Write16(SdhciReg.BLOCK_COUNT, 1us)
    sendCmd ctrl 24 200u r1Data SdhciTrns.DMA
    check (label + " ADMA2-64 write DATA_END") ((ctrl.Read16 SdhciReg.INT_STATUS &&& SdhciInt.DATA_END) <> 0us)
    ctrl.Write16(SdhciReg.INT_STATUS, SdhciInt.RESPONSE ||| SdhciInt.DATA_END)

    writeAdma64Desc descBuf 0 (Adma2Attr.VALID ||| Adma2Attr.ACT_TRAN ||| Adma2Attr.END) 512us bufB
    ctrl.Write32(SdhciReg.ADMA_ADDR_LO, uint32 (descA &&& 0xFFFFFFFFUL))
    ctrl.Write32(SdhciReg.ADMA_ADDR_HI, uint32 (descA >>> 32))
    ctrl.Write16(SdhciReg.BLOCK_SIZE, 512us)
    ctrl.Write16(SdhciReg.BLOCK_COUNT, 1us)
    sendCmd ctrl 17 200u r1Data (SdhciTrns.DMA ||| SdhciTrns.READ)
    check (label + " ADMA2-64 read DATA_END") ((ctrl.Read16 SdhciReg.INT_STATUS &&& SdhciInt.DATA_END) <> 0us)
    check (label + " ADMA2-64 >4GiB round-trip matches") (bBuf = aBuf)

testAdma2_64Card "SDHC" (SdCard(SdCardConfig.defaultSdhc (2L * 1024L * 1024L))) SdhciConfig.defaultV3
testAdma2_64Card "eMMC" (SdCard(SdCardConfig.defaultMmc (2L * 1024L * 1024L))) SdhciConfig.defaultEmmcV3

shutdownAllServeThreads ()
printfn "\nSummary: %d passed, %d failed (total %d)" passed failed (passed + failed)
if failed <> 0 then exit 1
"""

let private tmpDir = Path.Combine(Path.GetTempPath(), "sdhci_interop_" + Guid.NewGuid().ToString("N"))
Directory.CreateDirectory tmpDir |> ignore

try
    let shimPath = Path.Combine(tmpDir, "HostShim.fs")
    let runnerPath = Path.Combine(tmpDir, "InteropRunner.fsx")
    File.WriteAllText(shimPath, hostShimCode)
    let driverScript =
        sprintf "#load @\"%s\"\n#load @\"%s\"\n#load @\"%s\"\n#load @\"%s\"\n#load @\"%s\"\n%s"
            (Path.Combine(coreDir, "SdhciRegs.fs"))
            (Path.Combine(coreDir, "SdCard.fs"))
            (Path.Combine(coreDir, "SdhciController.fs"))
            shimPath
            osSdhciPath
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

module VirtioRng

// ============================================================================
// Shared Attenuated Modern VirtIO 1.2 PCI Transport + Guest VirtIO-RNG Driver
// (PCI 0x1AF4:0x1044, Device ID 4 — OASIS VirtIO 1.2 §4.1.4 & §5.4).
//
// Architecture compliance (os/ARCHITECTURE.md):
//   - Zero ambient authority: every driver receives an explicit attenuated
//     VirtioTransport capability bound to one PCI device, never scanning the bus.
//   - Zero module globals, zero [<NoAlloc>], zero manual free/bail chains.
//   - All bulk/DMA buffers live off-heap behind cleaner-backed OwnedBuf handles
//     (BufRef via os/ipc.fs in kernel; finalizer-tracked buffers in HOST_TEST).
//   - Speaks Rbt.Contracts (Device.Message) and feeds host hardware entropy
//     directly into RBT-OS's CSPRNG entropy pool.
// ============================================================================

module Transport =

    [<Literal>]
    let VIRTIO_VENDOR_ID = 0x1AF4

    [<Literal>]
    let VIRTIO_F_VERSION_1 = 0x100000000UL // bit 32

    type VirtioResult<'T> =
        | Ok of 'T
        | Err of string

#if HOST_TEST
    /// Finalizer-backed cleaner token for HOST_TEST leak verification
    /// (mirrors os/ipc.fs BufRef heap cleaner semantics without manual frees).
    type HostCleanerToken(onFinalize: unit -> unit) =
        override _.Finalize() = onFinalize ()

    [<NoEquality; NoComparison>]
    type OwnedBuf =
        { Data: byte[]
          Capacity: int
          Cleaner: HostCleanerToken }

    let bufCapacity (b: OwnedBuf) : int = b.Capacity

    let bufZero (b: OwnedBuf) (off: int) (len: int) : unit =
        if off >= 0 && len > 0 && off <= b.Capacity && len <= b.Capacity - off then
            for i = 0 to len - 1 do
                b.Data.[off + i] <- 0uy

    let bufRead8 (b: OwnedBuf) (off: int) : byte =
        if off >= 0 && off < b.Capacity then b.Data.[off] else 0uy

    let bufWrite8 (b: OwnedBuf) (off: int) (v: byte) : unit =
        if off >= 0 && off < b.Capacity then b.Data.[off] <- v

    let bufRead16 (b: OwnedBuf) (off: int) : uint16 =
        if off >= 0 && off + 2 <= b.Capacity then
            uint16 b.Data.[off] ||| (uint16 b.Data.[off + 1] <<< 8)
        else 0us

    let bufWrite16 (b: OwnedBuf) (off: int) (v: uint16) : unit =
        if off >= 0 && off + 2 <= b.Capacity then
            b.Data.[off] <- byte (v &&& 0xFFus)
            b.Data.[off + 1] <- byte ((v >>> 8) &&& 0xFFus)

    let bufRead32 (b: OwnedBuf) (off: int) : uint32 =
        if off >= 0 && off + 4 <= b.Capacity then
            uint32 b.Data.[off]
            ||| (uint32 b.Data.[off + 1] <<< 8)
            ||| (uint32 b.Data.[off + 2] <<< 16)
            ||| (uint32 b.Data.[off + 3] <<< 24)
        else 0u

    let bufWrite32 (b: OwnedBuf) (off: int) (v: uint32) : unit =
        if off >= 0 && off + 4 <= b.Capacity then
            b.Data.[off] <- byte (v &&& 0xFFu)
            b.Data.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
            b.Data.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
            b.Data.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)

    let bufRead64 (b: OwnedBuf) (off: int) : uint64 =
        uint64 (bufRead32 b off) ||| (uint64 (bufRead32 b (off + 4)) <<< 32)

    let bufWrite64 (b: OwnedBuf) (off: int) (v: uint64) : unit =
        bufWrite32 b off (uint32 (v &&& 0xFFFFFFFFUL))
        bufWrite32 b (off + 4) (uint32 (v >>> 32))

    let bufCopyIn (b: OwnedBuf) (dstOff: int) (src: byte[]) (srcOff: int) (len: int) : bool =
        if dstOff < 0 || srcOff < 0 || len < 0 ||
           dstOff > b.Capacity || len > b.Capacity - dstOff ||
           srcOff > src.Length || len > src.Length - srcOff then false
        else
            for i = 0 to len - 1 do
                b.Data.[dstOff + i] <- src.[srcOff + i]
            true

    let bufCopyOut (b: OwnedBuf) (srcOff: int) (dst: byte[]) (dstOff: int) (len: int) : bool =
        if srcOff < 0 || dstOff < 0 || len < 0 ||
           srcOff > b.Capacity || len > b.Capacity - srcOff ||
           dstOff > dst.Length || len > dst.Length - dstOff then false
        else
            for i = 0 to len - 1 do
                dst.[dstOff + i] <- b.Data.[srcOff + i]
            true
#else
    /// Off-heap reference-counted DMA buffer owned by a Cheney-heap cleaner (BufRef).
    /// When this handle goes out of scope or the process exits, rt runs bufRelease.
    [<NoEquality; NoComparison>]
    type OwnedBuf =
        { Ref: BufRef
          Capacity: int }

    let internal ownedBufK (b: OwnedBuf) : KPtr =
        bufAddrK (bufH b.Ref.BufH)

    let bufCapacity (b: OwnedBuf) : int = b.Capacity

    let bufZero (b: OwnedBuf) (off: int) (len: int) : unit =
        if off >= 0 && len > 0 && off <= b.Capacity && len <= b.Capacity - off then
            kZero (kAdd (ownedBufK b) (off * 1<bytes>)) (len * 1<bytes>)

    let bufRead8 (b: OwnedBuf) (off: int) : byte =
        if off >= 0 && off < b.Capacity then byte (kRd8 (ownedBufK b) (off * 1<bytes>) &&& 0xFF)
        else 0uy

    let bufWrite8 (b: OwnedBuf) (off: int) (v: byte) : unit =
        if off >= 0 && off < b.Capacity then kWr8 (ownedBufK b) (off * 1<bytes>) (int v &&& 0xFF)

    let bufRead16 (b: OwnedBuf) (off: int) : uint16 =
        if off >= 0 && off + 2 <= b.Capacity then uint16 (kRd16 (ownedBufK b) (off * 1<bytes>) &&& 0xFFFF)
        else 0us

    let bufWrite16 (b: OwnedBuf) (off: int) (v: uint16) : unit =
        if off >= 0 && off + 2 <= b.Capacity then kWr16 (ownedBufK b) (off * 1<bytes>) (int v &&& 0xFFFF)

    let bufRead32 (b: OwnedBuf) (off: int) : uint32 =
        if off >= 0 && off + 4 <= b.Capacity then uint32 (kRd32 (ownedBufK b) (off * 1<bytes>))
        else 0u

    let bufWrite32 (b: OwnedBuf) (off: int) (v: uint32) : unit =
        if off >= 0 && off + 4 <= b.Capacity then kWr32 (ownedBufK b) (off * 1<bytes>) (int v)

    let bufRead64 (b: OwnedBuf) (off: int) : uint64 =
        if off >= 0 && off + 8 <= b.Capacity then uint64 (kRd64 (ownedBufK b) (off * 1<bytes>))
        else 0UL

    let bufWrite64 (b: OwnedBuf) (off: int) (v: uint64) : unit =
        if off >= 0 && off + 8 <= b.Capacity then kWr64 (ownedBufK b) (off * 1<bytes>) (int64 v)

    let bufCopyIn (b: OwnedBuf) (dstOff: int) (src: byte[]) (srcOff: int) (len: int) : bool =
        if dstOff < 0 || srcOff < 0 || len < 0 ||
           dstOff > b.Capacity || len > b.Capacity - dstOff ||
           srcOff > src.Length || len > src.Length - srcOff then false
        else
            let dst = kAdd (ownedBufK b) (dstOff * 1<bytes>)
            for i = 0 to len - 1 do
                kWr8 dst (i * 1<bytes>) (int src.[srcOff + i] &&& 0xFF)
            true

    let bufCopyOut (b: OwnedBuf) (srcOff: int) (dst: byte[]) (dstOff: int) (len: int) : bool =
        if srcOff < 0 || dstOff < 0 || len < 0 ||
           srcOff > b.Capacity || len > b.Capacity - srcOff ||
           dstOff > dst.Length || len > dst.Length - dstOff then false
        else
            let src = kAdd (ownedBufK b) (srcOff * 1<bytes>)
            for i = 0 to len - 1 do
                dst.[dstOff + i] <- byte (kRd8 src (i * 1<bytes>) &&& 0xFF)
            true
#endif

    let bufWriteAscii (b: OwnedBuf) (off: int) (text: string) : int =
        let n = min text.Length (max 0 (bufCapacity b - off))
        for i = 0 to n - 1 do
            bufWrite8 b (off + i) (byte (int text.[i] &&& 0x7F))
        n

    let bufReadAscii (b: OwnedBuf) (off: int) (len: int) : string =
        let n = min len (max 0 (bufCapacity b - off))
        if n <= 0 then ""
        else
            let chars = Array.zeroCreate<char> n
            for i = 0 to n - 1 do
                chars.[i] <- char (int (bufRead8 b (off + i)))
            System.String(chars)

    /// Typed scatter-gather descriptor segment referencing an off-heap OwnedBuf.
    type BufSeg =
        | ReadSeg of buf: OwnedBuf * offset: int * length: int
        | WriteSeg of buf: OwnedBuf * offset: int * length: int

    /// Explicit attenuated capability for a single VirtIO 1.2 PCI device.
    /// No driver sees raw PCI config space, unrelated BARs, or arbitrary DMA addresses.
    [<NoEquality; NoComparison>]
    type VirtioTransport =
        { DeviceId: int
          MaxQueues: int
          DeviceCfgLen: int
          ShmLen: int64
          Reset: unit -> unit
          NegotiateFeatures: uint64 -> uint64 option
          SetupQueue: int -> int
          SetDriverOk: unit -> unit
          SetFailed: unit -> unit
          ReadConfig8: int -> byte
          ReadConfig16: int -> uint16
          ReadConfig32: int -> uint32
          ReadConfig64: int -> uint64
          WriteConfig32: int -> uint32 -> unit
          ReadConfigGen: unit -> byte
          ReadShm: int64 -> byte[] -> int -> int -> bool
          Submit: int -> BufSeg[] -> int
          Kick: int -> unit
          PollUsed: int -> (int * int) option
          Transact: int -> BufSeg[] -> int -> (int * int) option
          /// Submit a batch of free 4 KiB page frames (PFN, byteLength) as device-writable
          /// descriptors on a reporting virtqueue (OASIS VirtIO 1.2 §5.5.6.4).
          SubmitPfnReport: int -> (uint32 * int)[] -> bool
          AllocBuf: int -> OwnedBuf option
          ImportShared: Wire.SharedBuffer -> OwnedBuf option
          ExportShared: OwnedBuf -> Wire.SharedBuffer }

#if !HOST_TEST
    /// Construct an attenuated VirtIO 1.2 modern PCI transport bound strictly to `bdf`
    /// and owning virtqueue slots `[firstVqSlot .. firstVqSlot + maxQueues - 1]`.
    /// Works identically on x86_64 and ARM64 (both share ArchPci ECAM + Dev + Virtio).
    let openModernPciTransport
        (bdf: Bdf)
        (expectedDeviceId: int)
        (firstVqSlot: int)
        (maxQueues: int)
        : VirtioTransport option =
        let bus = bdfBus bdf
        let dev = bdfDev bdf
        let fn = bdfFn bdf
        let idWord = pciRd32 bdf 0x00<regoff>
        let vendor = idWord &&& 0xFFFF
        let device = (idWord >>> 16) &&& 0xFFFF
        let subsys = (pciRd32 bdf 0x2C<regoff> >>> 16) &&& 0xFFFF
        let virtioId = virtioPciDeviceId vendor device subsys
        if virtioId <> expectedDeviceId || maxQueues <= 0 ||
           firstVqSlot < 0 || firstVqSlot + maxQueues > vqMaxQueues then
            None
        else
            pciEnableMemoryBusMaster bus dev fn
            let common = virtioPciFindCfgM bus dev fn 1
            let notify = virtioPciFindCfgM bus dev fn 2
            let devCfg = virtioPciFindCfgM bus dev fn 4
            let devCfgLen = if devCfg <> mmioOf 0L then virtioPciFindCapLen bdf 4 else 0
            let notifyMul = virtioNotifyMul bus dev fn
            let struct (shmBase, shmLenB) = virtioPciFindShmM bdf 0
            let shmLen = int64 shmLenB
            if common = mmioOf 0L || notify = mmioOf 0L || notifyMul <= 0 then
                None
            else
                let hwQueues = virtioModernNumQueuesM common
                let qCap = min maxQueues (if hwQueues > 0 then hwQueues else maxQueues)
                let qSizes = Array.zeroCreate<int> qCap
                let qNotifies = Array.init qCap (fun _ -> mmioOf 0L)
                // Keep OwnedBuf references pinned per queue head descriptor until used.
                let qInFlight : BufSeg[] option[][] = Array.init qCap (fun _ -> [||])

                let vqSlotOf q = firstVqSlot + q

                let allocBuf (size: int) : OwnedBuf option =
                    let bytes = if size <= 0 then 1 else size
                    let r = bufOwn bytes
                    if r.BufH <= 0 then None
                    else Some { Ref = r; Capacity = bytes }

                let importShared (shared: Wire.SharedBuffer) : OwnedBuf option =
                    let h = WireIpc.handle shared
                    if h <= 0 then None
                    else
                        let cap = bufCap h
                        if cap <= 0 then None
                        else Some { Ref = bufHold h; Capacity = cap }

                let exportShared (b: OwnedBuf) : Wire.SharedBuffer =
                    WireIpc.share b.Ref.BufH

                let setupQueue (q: int) : int =
                    if q < 0 || q >= qCap then 0
                    else
                        let slot = vqSlotOf q
                        kZero (vqCtxK slot) vqCtxStride
                        let sz = vqInitQueueModernM slot common q
                        if sz > 0 then
                            qSizes.[q] <- sz
                            qNotifies.[q] <- vqSelectedNotifyM common notify notifyMul
                            qInFlight.[q] <- Array.init sz (fun _ -> None)
                        sz

                let segValid (s: BufSeg) : bool =
                    match s with
                    | ReadSeg (b, off, len)
                    | WriteSeg (b, off, len) ->
                        off >= 0 && len > 0 && off <= b.Capacity && len <= b.Capacity - off

                let submit (q: int) (segs: BufSeg[]) : int =
                    if q < 0 || q >= qCap || qSizes.[q] <= 0 || segs.Length <= 0 then -1
                    else
                        let mutable valid = true
                        for i = 0 to segs.Length - 1 do
                            if not (segValid segs.[i]) then valid <- false
                        if not valid then -1
                        else
                            let slot = vqSlotOf q
                            let descs = Array.zeroCreate<int> segs.Length
                            let mutable allocated = 0
                            let mutable ok = true
                            while allocated < segs.Length && ok do
                                let d = vqAllocDescQ slot
                                if d < 0 then ok <- false
                                else
                                    descs.[allocated] <- d
                                    allocated <- allocated + 1
                            if not ok then
                                for i = 0 to allocated - 1 do
                                    vqFreeDescQ slot descs.[i]
                                -1
                            else
                                for i = 0 to segs.Length - 1 do
                                    let isLast = i = segs.Length - 1
                                    let struct (b, off, len, flags) =
                                        match segs.[i] with
                                        | ReadSeg (buf, o, l) -> struct (buf, o, l, 0)
                                        | WriteSeg (buf, o, l) -> struct (buf, o, l, 2)
                                    let dma = dmaOfKva (kAdd (ownedBufK b) (off * 1<bytes>))
                                    if isLast then
                                        vqSetDescD slot descs.[i] dma (len * 1<bytes>) flags
                                    else
                                        vqSetDescChainD slot descs.[i] dma (len * 1<bytes>) flags descs.[i + 1]
                                let head = descs.[0]
                                qInFlight.[q].[head] <- Some segs
                                vqPushAvail slot head
                                head

                let kick (q: int) : unit =
                    if q >= 0 && q < qCap && qSizes.[q] > 0 then
                        dmaWmb ()
                        regWr16 qNotifies.[q] 0<regoff> q

                let pollUsed (q: int) : (int * int) option =
                    if q < 0 || q >= qCap || qSizes.[q] <= 0 then None
                    else
                        let slot = vqSlotOf q
                        let head = vqPollUsed slot
                        if head < 0 then None
                        else
                            let usedLen = vqUsedLenQ slot
                            vqFreeChainQ slot head
                            if head < qInFlight.[q].Length then
                                qInFlight.[q].[head] <- None
                            Some (head, usedLen)

                let transact (q: int) (segs: BufSeg[]) (timeoutUs: int) : (int * int) option =
                    let head = submit q segs
                    if head < 0 then None
                    else
                        kick q
                        let dl = deadlineInUs (int64 (max 1000 timeoutUs) * 1L<us>)
                        let mutable result = None
                        let mutable doneWait = false
                        while not doneWait do
                            match pollUsed q with
                            | Some (h, len) when h = head ->
                                result <- Some (h, len)
                                doneWait <- true
                            | Some _ -> ()
                            | None ->
                                if deadlinePassed dl then doneWait <- true
                                else ArchHw.cpuPause ()
                        result

                let submitPfnReport (q: int) (pfns: (uint32 * int)[]) : bool =
                    if q < 0 || q >= qCap || qSizes.[q] <= 0 || pfns.Length <= 0 then false
                    else
                        let slot = vqSlotOf q
                        let descs = Array.zeroCreate<int> pfns.Length
                        let mutable allocated = 0
                        let mutable ok = true
                        while allocated < pfns.Length && ok do
                            let d = vqAllocDescQ slot
                            if d < 0 then ok <- false
                            else
                                descs.[allocated] <- d
                                allocated <- allocated + 1
                        if not ok then
                            for i = 0 to allocated - 1 do vqFreeDescQ slot descs.[i]
                            false
                        else
                            for i = 0 to pfns.Length - 1 do
                                let pfn, byteLen = pfns.[i]
                                let pa = paddrOf (int64 (uint64 pfn) <<< 12)
                                let dma = dmaOfPaddr pa
                                if i = pfns.Length - 1 then
                                    vqSetDescD slot descs.[i] dma (byteLen * 1<bytes>) 2
                                else
                                    vqSetDescChainD slot descs.[i] dma (byteLen * 1<bytes>) 2 descs.[i + 1]
                            let head = descs.[0]
                            vqPushAvail slot head
                            kick q
                            let dl = deadlineInUs 500000L<us>
                            let mutable completed = false
                            let mutable timedOut = false
                            while not completed && not timedOut do
                                let h = vqPollUsed slot
                                if h >= 0 then
                                    vqFreeChainQ slot h
                                    if h = head then completed <- true
                                elif deadlinePassed dl then timedOut <- true
                                else ArchHw.cpuPause ()
                            completed

                let readCfg8 (off: int) : byte =
                    if devCfg <> mmioOf 0L && off >= 0 && off < devCfgLen then
                        byte (regRd8 devCfg (off * 1<regoff>) &&& 0xFF)
                    else 0uy

                let readCfg16 (off: int) : uint16 =
                    if devCfg <> mmioOf 0L && off >= 0 && off + 2 <= devCfgLen then
                        uint16 (regRd16 devCfg (off * 1<regoff>) &&& 0xFFFF)
                    else 0us

                let readCfg32 (off: int) : uint32 =
                    if devCfg <> mmioOf 0L && off >= 0 && off + 4 <= devCfgLen then
                        uint32 (regRd32 devCfg (off * 1<regoff>))
                    else 0u

                let readCfg64 (off: int) : uint64 =
                    uint64 (readCfg32 off) ||| (uint64 (readCfg32 (off + 4)) <<< 32)

                let writeCfg32 (off: int) (v: uint32) : unit =
                    if devCfg <> mmioOf 0L && off >= 0 && off + 4 <= devCfgLen then
                        regWr32 devCfg (off * 1<regoff>) (int v)

                let readShm (shmOff: int64) (dst: byte[]) (dstOff: int) (len: int) : bool =
                    if shmBase = mmioOf 0L || shmOff < 0L || len < 0 || dstOff < 0 ||
                       dstOff > dst.Length || len > dst.Length - dstOff ||
                       shmOff > shmLen || int64 len > shmLen - shmOff then false
                    else
                        let src = kAddL (kptrOf (int64 shmBase)) (shmOff * 1L<bytes>)
                        for i = 0 to len - 1 do
                            dst.[dstOff + i] <- byte (kRd8 src (i * 1<bytes>) &&& 0xFF)
                        true

                Some
                    { DeviceId = virtioId
                      MaxQueues = qCap
                      DeviceCfgLen = devCfgLen
                      ShmLen = shmLen
                      Reset = fun () -> virtioModernResetM common |> ignore
                      NegotiateFeatures = fun want ->
                          let struct (ok, accepted) = virtioModernNegotiate64M common want
                          if ok then Some accepted else None
                      SetupQueue = setupQueue
                      SetDriverOk = fun () -> virtioModernSetDriverOkM common
                      SetFailed = fun () -> virtioModernFailM common
                      ReadConfig8 = readCfg8
                      ReadConfig16 = readCfg16
                      ReadConfig32 = readCfg32
                      ReadConfig64 = readCfg64
                      WriteConfig32 = writeCfg32
                      ReadConfigGen = fun () -> virtioModernConfigGenM common
                      ReadShm = readShm
                      Submit = submit
                      Kick = kick
                      PollUsed = pollUsed
                      Transact = transact
                      SubmitPfnReport = submitPfnReport
                      AllocBuf = allocBuf
                      ImportShared = importShared
                      ExportShared = exportShared }
#endif

// ============================================================================
// Pure-F# CSPRNG Entropy Pool (ChaCha20-ARX sponge with forward-secrecy rekey)
// Zero global state: each pool instance is explicitly wired into consumers.
// ============================================================================

open Transport

[<Literal>]
let VIRTIO_ID_RNG = 4

[<Literal>]
let VIRTIO_PCI_DEVICE_RNG = 0x1044

[<Literal>]
let Q_REQUEST = 0

[<Literal>]
let maxEntropyRequestBytes = 4096

[<NoEquality; NoComparison>]
type CsprngPool =
    { Key: uint32[]            // 8 * uint32 = 256-bit key
      mutable Counter: uint64
      mutable TotalSeedBytes: int64
      mutable ReseedCount: int
      mutable Seeded: bool }

let private rotl32 (v: uint32) (n: int) : uint32 =
    (v <<< n) ||| (v >>> (32 - n))

let private quarterRound (s: uint32[]) (a: int) (b: int) (c: int) (d: int) : unit =
    s.[a] <- s.[a] + s.[b]; s.[d] <- rotl32 (s.[d] ^^^ s.[a]) 16
    s.[c] <- s.[c] + s.[d]; s.[b] <- rotl32 (s.[b] ^^^ s.[c]) 12
    s.[a] <- s.[a] + s.[b]; s.[d] <- rotl32 (s.[d] ^^^ s.[a]) 8
    s.[c] <- s.[c] + s.[d]; s.[b] <- rotl32 (s.[b] ^^^ s.[c]) 7

let private chacha20Block (key: uint32[]) (counter: uint64) (out64: byte[]) : unit =
    let state = Array.zeroCreate<uint32> 16
    // "expand 32-byte k"
    state.[0] <- 0x61707865u
    state.[1] <- 0x3320646Eu
    state.[2] <- 0x79622D32u
    state.[3] <- 0x6B206574u
    for i = 0 to 7 do state.[4 + i] <- key.[i]
    state.[12] <- uint32 (counter &&& 0xFFFFFFFFUL)
    state.[13] <- uint32 (counter >>> 32)
    state.[14] <- 0x5242544Fu // "RBTO"
    state.[15] <- 0x524E4731u // "RNG1"
    let work = Array.zeroCreate<uint32> 16
    for i = 0 to 15 do work.[i] <- state.[i]
    for _ = 1 to 10 do
        quarterRound work 0 4 8 12
        quarterRound work 1 5 9 13
        quarterRound work 2 6 10 14
        quarterRound work 3 7 11 15
        quarterRound work 0 5 10 15
        quarterRound work 1 6 11 12
        quarterRound work 2 7 8 13
        quarterRound work 3 4 9 14
    for i = 0 to 15 do
        let w = work.[i] + state.[i]
        out64.[i * 4] <- byte (w &&& 0xFFu)
        out64.[i * 4 + 1] <- byte ((w >>> 8) &&& 0xFFu)
        out64.[i * 4 + 2] <- byte ((w >>> 16) &&& 0xFFu)
        out64.[i * 4 + 3] <- byte ((w >>> 24) &&& 0xFFu)

let createCsprngPool () : CsprngPool =
    { Key = Array.zeroCreate<uint32> 8
      Counter = 1UL
      TotalSeedBytes = 0L
      ReseedCount = 0
      Seeded = false }

/// Absorb arbitrary hardware entropy bytes into `pool` and ratchet its 256-bit key.
let mixEntropy (pool: CsprngPool) (src: byte[]) (off: int) (len: int) : unit =
    if off >= 0 && len > 0 && off <= src.Length && len <= src.Length - off then
        let block = Array.zeroCreate<byte> 64
        let mutable pos = 0
        while pos < len do
            let chunk = min 32 (len - pos)
            for i = 0 to chunk - 1 do
                let wi = i / 4
                let shift = (i &&& 3) * 8
                pool.Key.[wi] <- pool.Key.[wi] ^^^ (uint32 src.[off + pos + i] <<< shift)
            pool.Counter <- pool.Counter + 1UL
            chacha20Block pool.Key pool.Counter block
            for i = 0 to 7 do
                let w =
                    uint32 block.[i * 4]
                    ||| (uint32 block.[i * 4 + 1] <<< 8)
                    ||| (uint32 block.[i * 4 + 2] <<< 16)
                    ||| (uint32 block.[i * 4 + 3] <<< 24)
                pool.Key.[i] <- w
            pos <- pos + chunk
        for i = 0 to 63 do block.[i] <- 0uy
        pool.TotalSeedBytes <- pool.TotalSeedBytes + int64 len
        pool.ReseedCount <- pool.ReseedCount + 1
        if pool.TotalSeedBytes >= 32L then
            pool.Seeded <- true

/// Generate cryptographically mixed pseudorandom bytes (with forward-secrecy rekey).
/// Fails closed (returns false) until the pool has received at least 32 bytes of entropy.
let fillRandom (pool: CsprngPool) (dst: byte[]) (off: int) (len: int) : bool =
    if not pool.Seeded || off < 0 || len < 0 || off > dst.Length || len > dst.Length - off then false
    else
        let block = Array.zeroCreate<byte> 64
        let mutable pos = 0
        while pos < len do
            pool.Counter <- pool.Counter + 1UL
            chacha20Block pool.Key pool.Counter block
            let take = min 64 (len - pos)
            for i = 0 to take - 1 do
                dst.[off + pos + i] <- block.[i]
            pos <- pos + take
        // Forward-secrecy key ratchet after output generation.
        pool.Counter <- pool.Counter + 1UL
        chacha20Block pool.Key pool.Counter block
        for i = 0 to 7 do
            pool.Key.[i] <-
                uint32 block.[i * 4]
                ||| (uint32 block.[i * 4 + 1] <<< 8)
                ||| (uint32 block.[i * 4 + 2] <<< 16)
                ||| (uint32 block.[i * 4 + 3] <<< 24)
        for i = 0 to 63 do block.[i] <- 0uy
        true

// ============================================================================
// VirtIO-RNG Guest Driver (OASIS VirtIO 1.2 §5.4)
// ============================================================================

[<NoEquality; NoComparison>]
type RngDevice =
    { Transport: VirtioTransport
      Pool: CsprngPool
      QueueSize: int
      mutable RequestsCompleted: int
      mutable BytesReceived: int64 }

/// Request `wantBytes` of host hardware entropy on virtqueue 0 (`requestq`),
/// mix the returned bytes directly into `dev.Pool`, and wipe the scratch OwnedBuf.
let fetchEntropy (dev: RngDevice) (wantBytes: int) : VirtioResult<int> =
    if wantBytes <= 0 || wantBytes > maxEntropyRequestBytes then
        Err "virtio-rng: invalid entropy request size"
    else
        match dev.Transport.AllocBuf wantBytes with
        | None -> Err "virtio-rng: off-heap OwnedBuf allocation failed"
        | Some buf ->
            bufZero buf 0 wantBytes
            match dev.Transport.Transact Q_REQUEST [| WriteSeg (buf, 0, wantBytes) |] 500000 with
            | None -> Err "virtio-rng: requestq timeout"
            | Some (_, usedLen) ->
                let got = min usedLen wantBytes
                if got <= 0 then
                    Err "virtio-rng: device returned 0 entropy bytes"
                else
                    let tmp = Array.zeroCreate<byte> got
                    let copied = bufCopyOut buf 0 tmp 0 got
                    bufZero buf 0 wantBytes
                    if not copied then Err "virtio-rng: failed to copy entropy"
                    else
                        mixEntropy dev.Pool tmp 0 got
                        for i = 0 to got - 1 do tmp.[i] <- 0uy
                        dev.RequestsCompleted <- dev.RequestsCompleted + 1
                        dev.BytesReceived <- dev.BytesReceived + int64 got
                        Ok got

/// Initialize a guest VirtIO 1.2 RNG device over an attenuated transport,
/// and perform an initial 64-byte hardware entropy seed into `pool`.
let init (transport: VirtioTransport) (pool: CsprngPool) : VirtioResult<RngDevice> =
    if transport.DeviceId <> VIRTIO_ID_RNG then
        Err "virtio-rng: unexpected VirtIO device ID"
    else
        match transport.NegotiateFeatures VIRTIO_F_VERSION_1 with
        | None ->
            transport.SetFailed ()
            Err "virtio-rng: VIRTIO_F_VERSION_1 negotiation failed"
        | Some _ ->
            let qSize = transport.SetupQueue Q_REQUEST
            if qSize <= 0 then
                transport.SetFailed ()
                Err "virtio-rng: requestq setup failed"
            else
                transport.SetDriverOk ()
                let dev =
                    { Transport = transport
                      Pool = pool
                      QueueSize = qSize
                      RequestsCompleted = 0
                      BytesReceived = 0L }
                match fetchEntropy dev 64 with
                | Ok _ -> Ok dev
                | Err msg ->
                    transport.SetFailed ()
                    Err msg

/// Speak Rbt.Contracts `Device.Message` for controlled entropy queries & reseed triggers:
///   - `Get 0` -> total hardware entropy bytes received (capped to int32)
///   - `Get 1` -> completed RNG request count
///   - `Get 2` -> 1 if CSPRNG pool is seeded, 0 otherwise
///   - `Transfer (0, n)` -> pull `n` bytes of host entropy into CSPRNG pool
let handleDeviceFrame (dev: RngDevice) (frame: Wire.Frame) : Wire.Frame =
    let reply =
        match Device.MessageCodec.tryDecode frame with
        | Some (Device.Message.Get 0) ->
            let capped = if dev.BytesReceived > 0x7FFFFFFFL then 0x7FFFFFFF else int dev.BytesReceived
            Device.Message.Result (0, capped)
        | Some (Device.Message.Get 1) ->
            Device.Message.Result (0, dev.RequestsCompleted)
        | Some (Device.Message.Get 2) ->
            Device.Message.Result (0, if dev.Pool.Seeded then 1 else 0)
        | Some (Device.Message.Transfer (0, size)) ->
            match fetchEntropy dev size with
            | Ok got -> Device.Message.Result (0, got)
            | Err _ -> Device.Message.Result (-5, 0)
        | Some _ ->
            Device.Message.Result (-38, 0)
        | None ->
            Device.Message.Result (-22, 0)
    Device.MessageCodec.encode reply

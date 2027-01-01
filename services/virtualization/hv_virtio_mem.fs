module HvVirtioMem

// ============================================================================
// Pure-F# OASIS VirtIO 1.2 Memory Device (virtio-mem: Device ID 24, PCI 0x1058).
//
// Second consumer of the EXACT SAME MemBudgetCap + VmSpaceReclaimCap +
// PciSlotCap + MemoryPressure port as virtio-balloon:
//   - OASIS VirtIO 1.2 §5.15 requests:
//       * VIRTIO_MEM_REQ_PLUG (0)
//       * VIRTIO_MEM_REQ_UNPLUG (1)
//       * VIRTIO_MEM_REQ_UNPLUG_ALL (2)
//       * VIRTIO_MEM_REQ_STATE (3)
//   - Strict 2 MiB (`block_size`) alignment and region bounds validation.
//   - Full 56-byte config space (`block_size`, `node_id`, `addr`,
//     `region_size`, `usable_region_size`, `plugged_size`, `requested_size`).
//   - Subscribes to the exact same MemBudgetCap MemoryPressure port, adjusting
//     `requested_size` in exact 2 MiB multiples within [MinBytes, MaxBytes]
//     and signalling config-change IRQs via IrqInjectCap.
//
// Zero global mutable state, zero [<NoAlloc>], zero ambient authority.
// ============================================================================

open MemRegionCap
open HvCaps
open HvVirtioPci

// ============================================================================
// OASIS VirtIO 1.2 §5.15 Constants
// ============================================================================

[<Literal>]
let VIRTIO_ID_MEM = 24

[<Literal>]
let VIRTIO_MEM_PCI_CLASS = 0x00FF00

[<Literal>]
let VIRTIO_MEM_CONFIG_SIZE = 56

[<Literal>]
let VIRTIO_MEM_QUEUE_MAX = 64

[<Literal>]
let VIRTIO_MEM_BLOCK_SIZE = 2097152L // 2 MiB hugepage block alignment

// Feature bits (OASIS VirtIO 1.2 §5.15.3)
let VIRTIO_MEM_F_ACPI_PXM               = 1UL <<< 0
let VIRTIO_MEM_F_UNPLUGGED_INACCESSIBLE = 1UL <<< 1

let VIRTIO_MEM_FEATURES_DEFAULT =
    VIRTIO_MEM_F_UNPLUGGED_INACCESSIBLE ||| VIRTIO_F_VERSION_1

// Wire request types (struct virtio_mem_req, 24 bytes)
[<Literal>]
let VIRTIO_MEM_REQ_PLUG       = 0us

[<Literal>]
let VIRTIO_MEM_REQ_UNPLUG     = 1us

[<Literal>]
let VIRTIO_MEM_REQ_UNPLUG_ALL = 2us

[<Literal>]
let VIRTIO_MEM_REQ_STATE      = 3us

// Wire response types (struct virtio_mem_resp, 16 bytes)
[<Literal>]
let VIRTIO_MEM_RESP_ACK   = 0us

[<Literal>]
let VIRTIO_MEM_RESP_NACK  = 1us

[<Literal>]
let VIRTIO_MEM_RESP_BUSY  = 2us

[<Literal>]
let VIRTIO_MEM_RESP_ERROR = 3us

// Block state values for VIRTIO_MEM_REQ_STATE
[<Literal>]
let VIRTIO_MEM_STATE_PLUGGED   = 0us

[<Literal>]
let VIRTIO_MEM_STATE_UNPLUGGED = 1us

[<Literal>]
let VIRTIO_MEM_STATE_MIXED     = 2us

// ============================================================================
// Idiomatic F# Request / Response DUs & State
// ============================================================================

type VirtioMemReq =
    | Plug of gpa: int64<guestpa> * nbBlocks: uint16
    | Unplug of gpa: int64<guestpa> * nbBlocks: uint16
    | UnplugAll
    | QueryState of gpa: int64<guestpa> * nbBlocks: uint16
    | InvalidReq of uint16

type VirtioMemResp =
    | MemAck of state: uint16
    | MemNack
    | MemBusy
    | MemError

type VirtioMemState = {
    Budget: MemBudgetCap
    Reclaim: VmSpaceReclaimCap
    BlockSize: uint64
    NodeId: uint16
    RegionGpa: int64<guestpa>
    RegionSize: uint64
    UsableRegionSize: uint64
    BaselineRequestedSize: uint64
    BlockPlugged: bool[]
    mutable PluggedSize: uint64
    mutable RequestedSize: uint64
    mutable OobRejected: int
    mutable QuotaRejected: int
    mutable PressureEventsHandled: int
    mutable OnConfigChanged: unit -> unit
    mutable PressureSub: PressureSubscription option
}

let private floor2M (v: int64) : int64 =
    if v <= 0L then 0L else v &&& ~~~(VIRTIO_MEM_BLOCK_SIZE - 1L)

let private ceil2M (v: int64) : int64 =
    if v <= 0L then 0L
    else ((v + VIRTIO_MEM_BLOCK_SIZE - 1L) &&& ~~~(VIRTIO_MEM_BLOCK_SIZE - 1L))

let createVirtioMemState
    (budget: MemBudgetCap)
    (reclaim: VmSpaceReclaimCap)
    (nodeId: uint16)
    (regionAddr: int64<guestpa>)
    (regionSize: int64)
    (usableRegionSize: int64)
    (initialRequestedSize: int64)
    : HvCapResult<VirtioMemState> =
    let addrRaw = int64 regionAddr
    let ramLimit = int64 reclaim.RamBytes
    if not (isBudgetLive budget) || not (reclaimIsLive reclaim) then Err Revoked
    elif addrRaw < 0L || regionSize <= 0L || usableRegionSize < 0L || usableRegionSize > regionSize ||
         (addrRaw &&& (VIRTIO_MEM_BLOCK_SIZE - 1L)) <> 0L ||
         (regionSize &&& (VIRTIO_MEM_BLOCK_SIZE - 1L)) <> 0L ||
         (usableRegionSize &&& (VIRTIO_MEM_BLOCK_SIZE - 1L)) <> 0L ||
         addrRaw > ramLimit || regionSize > ramLimit - addrRaw then
        Err InvalidArg
    else
        let totalBlocks = int (regionSize / VIRTIO_MEM_BLOCK_SIZE)
        let maxAllowed = floor2M (min usableRegionSize budget.MaxBytes)
        let initReq = min (floor2M (max 0L initialRequestedSize)) maxAllowed
        Ok {
            Budget = budget
            Reclaim = reclaim
            BlockSize = uint64 VIRTIO_MEM_BLOCK_SIZE
            NodeId = nodeId
            RegionGpa = regionAddr
            RegionSize = uint64 regionSize
            UsableRegionSize = uint64 usableRegionSize
            BaselineRequestedSize = uint64 initReq
            BlockPlugged = Array.zeroCreate<bool> totalBlocks
            PluggedSize = 0UL
            RequestedSize = uint64 initReq
            OobRejected = 0
            QuotaRejected = 0
            PressureEventsHandled = 0
            OnConfigChanged = fun () -> ()
            PressureSub = None
        }

// ============================================================================
// 56-Byte Config Space (OASIS VirtIO 1.2 §5.15.4)
//   0x00 u64 block_size | 0x08 u16 node_id | 0x0A u8[6] pad
//   0x10 u64 addr | 0x18 u64 region_size | 0x20 u64 usable_region_size
//   0x28 u64 plugged_size | 0x30 u64 requested_size
// ============================================================================

let private readConfigByte (s: VirtioMemState) (off: int) : byte =
    let u64Byte (v: uint64) (i: int) = byte ((v >>> (i * 8)) &&& 0xFFUL)
    if off >= 0x00 && off < 0x08 then u64Byte s.BlockSize (off - 0x00)
    elif off = 0x08 then byte (s.NodeId &&& 0xFFus)
    elif off = 0x09 then byte ((s.NodeId >>> 8) &&& 0xFFus)
    elif off >= 0x10 && off < 0x18 then u64Byte (uint64 (int64 s.RegionGpa)) (off - 0x10)
    elif off >= 0x18 && off < 0x20 then u64Byte s.RegionSize (off - 0x18)
    elif off >= 0x20 && off < 0x28 then u64Byte s.UsableRegionSize (off - 0x20)
    elif off >= 0x28 && off < 0x30 then u64Byte s.PluggedSize (off - 0x28)
    elif off >= 0x30 && off < 0x38 then u64Byte s.RequestedSize (off - 0x30)
    else 0uy

let readConfig (s: VirtioMemState) (off: int) (size: int) : uint64 =
    let mutable v = 0UL
    let mutable i = 0
    while i < size do
        v <- v ||| (uint64 (readConfigByte s (off + i)) <<< (i * 8))
        i <- i + 1
    v

// ============================================================================
// Wire Codec & Request Execution
// ============================================================================

let private rdU16LE (b: byte[]) (o: int) = uint16 b.[o] ||| (uint16 b.[o + 1] <<< 8)

let private rdU64LE (b: byte[]) (o: int) : uint64 =
    let mutable v = 0UL
    let mutable i = 0
    while i < 8 do
        v <- v ||| (uint64 b.[o + i] <<< (i * 8))
        i <- i + 1
    v

let private decodeReq (buf: byte[]) : VirtioMemReq =
    let ty = rdU16LE buf 0
    let rawGpa = rdU64LE buf 8
    let nb = rdU16LE buf 16
    if rawGpa > 0x7FFFFFFFFFFFFFFFUL then InvalidReq ty
    else
        let gpa = guestPA (int64 rawGpa)
        if ty = VIRTIO_MEM_REQ_PLUG then Plug (gpa, nb)
        elif ty = VIRTIO_MEM_REQ_UNPLUG then Unplug (gpa, nb)
        elif ty = VIRTIO_MEM_REQ_UNPLUG_ALL then UnplugAll
        elif ty = VIRTIO_MEM_REQ_STATE then QueryState (gpa, nb)
        else InvalidReq ty

let private encodeResp (resp: VirtioMemResp) : byte[] =
    let out = Array.zeroCreate<byte> 16
    let ty, st =
        match resp with
        | MemAck s -> VIRTIO_MEM_RESP_ACK, s
        | MemNack -> VIRTIO_MEM_RESP_NACK, 0us
        | MemBusy -> VIRTIO_MEM_RESP_BUSY, 0us
        | MemError -> VIRTIO_MEM_RESP_ERROR, 0us
    out.[0] <- byte (ty &&& 0xFFus)
    out.[1] <- byte ((ty >>> 8) &&& 0xFFus)
    out.[8] <- byte (st &&& 0xFFus)
    out.[9] <- byte ((st >>> 8) &&& 0xFFus)
    out

let private validateRange (s: VirtioMemState) (gpa: int64<guestpa>) (nbBlocks: uint16) (limitSize: uint64) : (int * int) option =
    let raw = int64 gpa
    let baseGpa = int64 s.RegionGpa
    if nbBlocks = 0us || raw < baseGpa || (uint64 raw &&& (s.BlockSize - 1UL)) <> 0UL then None
    else
        let rel = uint64 (raw - baseGpa)
        let len = uint64 nbBlocks * s.BlockSize
        if rel > limitSize || len > limitSize - rel then None
        else Some (int (rel / s.BlockSize), int nbBlocks)

let handleRequest (s: VirtioMemState) (req: VirtioMemReq) : VirtioMemResp =
    if not (reclaimIsLive s.Reclaim) || not (isBudgetLive s.Budget) then MemError
    else
        match req with
        | Plug (gpa, nb) ->
            match validateRange s gpa nb s.UsableRegionSize with
            | None ->
                s.OobRejected <- s.OobRejected + 1
                MemError
            | Some (firstBlk, count) ->
                let reqBytes = uint64 count * s.BlockSize
                let mutable anyPlugged = false
                let mutable i = 0
                while i < count && not anyPlugged do
                    if s.BlockPlugged.[firstBlk + i] then anyPlugged <- true
                    i <- i + 1
                if anyPlugged then MemError
                elif s.PluggedSize + reqBytes > s.RequestedSize then
                    s.QuotaRejected <- s.QuotaRejected + 1
                    MemNack
                elif s.Budget.CurrentBytes + int64 reqBytes > s.Budget.MaxBytes then
                    s.QuotaRejected <- s.QuotaRejected + 1
                    MemNack
                else
                    match restoreGuestRange s.Reclaim gpa (int64 reqBytes) with
                    | Ok _ ->
                        let mutable j = 0
                        while j < count do
                            s.BlockPlugged.[firstBlk + j] <- true
                            j <- j + 1
                        s.PluggedSize <- s.PluggedSize + reqBytes
                        MemAck 0us
                    | Err QuotaExceeded ->
                        s.QuotaRejected <- s.QuotaRejected + 1
                        MemNack
                    | Err OutOfBounds ->
                        s.OobRejected <- s.OobRejected + 1
                        MemError
                    | Err _ -> MemError
        | Unplug (gpa, nb) ->
            match validateRange s gpa nb s.UsableRegionSize with
            | None ->
                s.OobRejected <- s.OobRejected + 1
                MemError
            | Some (firstBlk, count) ->
                let reqBytes = uint64 count * s.BlockSize
                let mutable allPlugged = true
                let mutable i = 0
                while i < count && allPlugged do
                    if not s.BlockPlugged.[firstBlk + i] then allPlugged <- false
                    i <- i + 1
                if not allPlugged then MemError
                else
                    match reclaimGuestRange s.Reclaim gpa (int64 reqBytes) with
                    | Ok _ ->
                        let mutable j = 0
                        while j < count do
                            s.BlockPlugged.[firstBlk + j] <- false
                            j <- j + 1
                        s.PluggedSize <- if s.PluggedSize >= reqBytes then s.PluggedSize - reqBytes else 0UL
                        MemAck 0us
                    | Err OutOfBounds ->
                        s.OobRejected <- s.OobRejected + 1
                        MemError
                    | Err _ -> MemError
        | UnplugAll ->
            let mutable i = 0
            let mutable ok = true
            while i < s.BlockPlugged.Length && ok do
                if s.BlockPlugged.[i] then
                    let blkGpa = int64 s.RegionGpa + int64 i * int64 s.BlockSize
                    match reclaimGuestRange s.Reclaim (guestPA blkGpa) (int64 s.BlockSize) with
                    | Ok _ -> s.BlockPlugged.[i] <- false
                    | Err _ -> ok <- false
                i <- i + 1
            if ok then
                s.PluggedSize <- 0UL
                MemAck 0us
            else MemError
        | QueryState (gpa, nb) ->
            match validateRange s gpa nb s.RegionSize with
            | None ->
                s.OobRejected <- s.OobRejected + 1
                MemError
            | Some (firstBlk, count) ->
                let mutable plugged = 0
                let mutable i = 0
                while i < count do
                    if s.BlockPlugged.[firstBlk + i] then plugged <- plugged + 1
                    i <- i + 1
                let st =
                    if plugged = count then VIRTIO_MEM_STATE_PLUGGED
                    elif plugged = 0 then VIRTIO_MEM_STATE_UNPLUGGED
                    else VIRTIO_MEM_STATE_MIXED
                MemAck st
        | InvalidReq _ -> MemError

let processRequestChain (s: VirtioMemState) (dma: DmaViewCap) (chain: VirtqChain) : VirtioDeviceResponse =
    if not (reclaimIsLive s.Reclaim) || not (dmaIsLive dma) then
        DeviceFailed "virtio-mem capability revoked"
    else
        match chain.Buffers with
        | [ inBuf; outBuf ] when not inBuf.Writable && outBuf.Writable && inBuf.Len >= 24u && outBuf.Len >= 16u ->
            let reqBytes = Array.zeroCreate<byte> 24
            match dmaRead dma inBuf.Gpa reqBytes 0 24 with
            | Err Revoked -> DeviceFailed "virtio-mem dma revoked"
            | Err _ ->
                s.OobRejected <- s.OobRejected + 1
                DeviceFailed "virtio-mem dma read failed"
            | Ok () ->
                let resp = handleRequest s (decodeReq reqBytes)
                let respBytes = encodeResp resp
                match dmaWrite dma outBuf.Gpa respBytes 0 16 with
                | Ok () -> UsedBytes 16u
                | Err Revoked -> DeviceFailed "virtio-mem dma revoked"
                | Err _ -> DeviceFailed "virtio-mem dma write failed"
        | _ -> DeviceFailed "malformed virtio-mem descriptor chain"

// ============================================================================
// Generic MemoryPressure Port Integration (exact 2 MiB block multiples!)
// ============================================================================

/// React to the exact same MemBudgetCap MemoryPressureEvent as virtio-balloon,
/// adjusting `requested_size` in exact 2 MiB multiples strictly clamped within
/// `[Budget.MinBytes, min(UsableRegionSize, Budget.MaxBytes)]` and signalling
/// config-change IRQ via IrqInjectCap.
let applyPressureEvent (s: VirtioMemState) (ev: MemoryPressureEvent) : bool =
    if not (reclaimIsLive s.Reclaim) then false
    else
        let maxAligned = floor2M (min (int64 s.UsableRegionSize) s.Budget.MaxBytes)
        let minAligned = min maxAligned (ceil2M s.Budget.MinBytes)
        let curReq = int64 s.RequestedSize
        let clamp (v: int64) =
            let aligned = floor2M v
            if aligned < minAligned then minAligned
            elif aligned > maxAligned then maxAligned
            else aligned
        let desired =
            match ev.Level with
            | Relieved | Normal ->
                clamp (int64 s.BaselineRequestedSize)
            | SoftShrink | Moderate ->
                let shrink =
                    if ev.RequestedReclaimBytes > 0L then ceil2M ev.RequestedReclaimBytes
                    else
                        let over = curReq - minAligned
                        if over > 0L then ceil2M (over / 2L) else 0L
                clamp (curReq - shrink)
            | UrgentShrink | Critical ->
                minAligned
            | ReclaimTarget req ->
                let shrink = if req > 0L then ceil2M req else 0L
                clamp (curReq - shrink)
        let nextReq = uint64 desired
        s.PressureEventsHandled <- s.PressureEventsHandled + 1
        if nextReq <> s.RequestedSize then
            s.RequestedSize <- nextReq
            s.OnConfigChanged ()
            true
        else false

/// Explicitly set `requested_size` (rounded down to 2 MiB multiple and clamped
/// to `[Budget.MinBytes, min(UsableRegionSize, Budget.MaxBytes)]`).
let setRequestedSize (s: VirtioMemState) (wantBytes: int64) : bool =
    if not (reclaimIsLive s.Reclaim) then false
    else
        let maxAligned = floor2M (min (int64 s.UsableRegionSize) s.Budget.MaxBytes)
        let minAligned = min maxAligned (ceil2M s.Budget.MinBytes)
        let aligned = floor2M wantBytes
        let clamped =
            if aligned < minAligned then minAligned
            elif aligned > maxAligned then maxAligned
            else aligned
        let nextReq = uint64 clamped
        if nextReq <> s.RequestedSize then
            s.RequestedSize <- nextReq
            s.OnConfigChanged ()
            true
        else false

// ============================================================================
// Device Spec, PciSlotCap Attachment & PciDeviceFactory
// ============================================================================

let createDeviceSpec (state: VirtioMemState) : VirtioDeviceSpec = {
    VirtioDeviceId = VIRTIO_ID_MEM
    PciClassCode = VIRTIO_MEM_PCI_CLASS
    DeviceFeatures = VIRTIO_MEM_FEATURES_DEFAULT
    QueueSizes = [| VIRTIO_MEM_QUEUE_MAX |]
    ConfigSpaceSize = VIRTIO_MEM_CONFIG_SIZE
    ShmRegions = [||]
    Handle = fun req ->
        match req with
        | Reset -> Ack
        | FeaturesNegotiated _ -> Ack
        | ConfigRead (off, size) -> ConfigValue (readConfig state off size)
        | ConfigWrite _ -> Ack // virtio-mem config space is read-only to guest
        | QueueNotify (0, chain, dma, _) -> processRequestChain state dma chain
        | QueueNotify _ -> DeviceFailed "invalid virtio-mem queue"
        | ShmMapRequest _ | ShmUnmapRequest _ -> DeviceFailed "virtio-mem has no SHM BAR"
}

/// Bind a virtio-mem device onto PciSlotCap + MemBudgetCap + VmSpaceReclaimCap.
let attachToSlot
    (budget: MemBudgetCap)
    (reclaim: VmSpaceReclaimCap)
    (slotCap: PciSlotCap)
    (vectorIrqs: IrqInjectCap[])
    (bar0Base: int64)
    (nodeId: uint16)
    (regionAddr: int64<guestpa>)
    (regionSize: int64)
    (usableRegionSize: int64)
    (initialRequestedSize: int64)
    : HvCapResult<VirtioPciTransport * VirtioMemState> =
    if not (pciSlotIsLive slotCap) then Err Revoked
    else
        match createVirtioMemState budget reclaim nodeId regionAddr regionSize usableRegionSize initialRequestedSize with
        | Err e -> Err e
        | Ok state ->
            match createTransport (createDeviceSpec state) slotCap vectorIrqs bar0Base with
            | Err e -> Err e
            | Ok transport ->
                state.OnConfigChanged <- fun () -> signalConfigChange transport
                match subscribePressure budget (fun ev ->
                    if pciSlotIsLive slotCap then applyPressureEvent state ev |> ignore) with
                | MemResult.Err e -> Err (mapMemError e)
                | MemResult.Ok sub ->
                    state.PressureSub <- Some sub
                    match registerRevocationHook slotCap.RevNode (fun () ->
                        unsubscribePressure sub
                        reclaimRevoke reclaim) with
                    | MemResult.Err e ->
                        unsubscribePressure sub
                        Err (mapMemError e)
                    | MemResult.Ok () ->
                        Ok (transport, state)

/// Non-special PciDeviceFactory for VmSpec composition.
let makeFactory
    (budget: MemBudgetCap)
    (reclaim: VmSpaceReclaimCap)
    (nodeId: uint16)
    (regionAddr: int64<guestpa>)
    (regionSize: int64)
    (usableRegionSize: int64)
    (initialRequestedSize: int64)
    (onAttached: VirtioPciTransport -> VirtioMemState -> unit)
    : PciDeviceFactory = {
    Name = "virtio-mem"
    Kind = VirtioMem
    NeedsShmBar = false
    ShmBarBytes = 0L<bytes>
    Instantiate = fun slotCap ->
        match attachToSlot budget reclaim slotCap [| slotCap.Irq |] 0xD0040000L nodeId regionAddr regionSize usableRegionSize initialRequestedSize with
        | Err e -> Err e
        | Ok (transport, state) ->
            onAttached transport state
            Ok ()
}

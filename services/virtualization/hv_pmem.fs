module HvPmem

// ============================================================================
// Pure-F# OASIS VirtIO 1.2 Persistent Memory Device (virtio-pmem: Device ID 27,
// PCI 0x105B) over PciSlotCap (with ShmWindowCap) + ReadOnly/RW MemRegionCap.
//
// Features:
//   - OASIS VirtIO 1.2 §5.13 config space: start (u64 GPA) + size (u64 length)
//   - VIRTIO_PMEM_F_SHMEM_REGION (bit 0) advertising SHARED_MEMORY_CFG (shmid=0)
//     64-bit prefetchable BAR4/BAR5 via HvVirtioPci
//   - Flush virtqueue (q0): handles VIRTIO_PMEM_REQ_TYPE_FLUSH (type = 0):
//       * ReadOnly MemRegionCap -> clean no-op returning 0 (success)
//       * Writable MemRegionCap -> delegates to explicit PmemBackingFlush hook
//   - Multi-VM physical sharing: multiple VMs attach independent derived
//     ReadOnly | MapGuest MemRegionCap views of the exact same physical
//     FrozenBuf/MemRegionCap pages with zero duplication; revoking VM A's view
//     unmaps ONLY VM A's EPT/SHM window without disturbing VM B.
//
// Zero ambient authority, zero global mutable state, zero [<NoAlloc>].
// Executes identically inside Ring-0 VMM and out-of-VMM on mock PciSlotCap.
// ============================================================================

open MemRegionCap
open HvCaps
open HvVirtioPci

#if !HOST_TEST
open Units
open Addr
open Page
open HvVirtio
#endif

[<Literal>]
let VIRTIO_ID_PMEM = 27

[<Literal>]
let VIRTIO_PMEM_PCI_CLASS = 0x058000

[<Literal>]
let VIRTIO_PMEM_QUEUE_MAX = 64

[<Literal>]
let VIRTIO_PMEM_CONFIG_SIZE = 16

[<Literal>]
let VIRTIO_PMEM_SHMEM_REGION_ID = 0uy

[<Literal>]
let VIRTIO_PMEM_REQ_TYPE_FLUSH = 0u

[<Literal>]
let VIRTIO_PMEM_RESP_OK = 0u

[<Literal>]
let VIRTIO_PMEM_RESP_ERR = 1u

let VIRTIO_PMEM_F_SHMEM_REGION = 1UL <<< 0

/// Explicit flush backing delegate for writable persistent regions.
/// For ReadOnly MemRegionCap regions, flush is a clean no-op returning 0.
type PmemBackingFlush = MemRegionCap -> bool

type PmemDevice = {
    Region: MemRegionCap
    Window: ShmWindowCap
    MappedGpa: int64<guestpa>
    LengthBytes: int64
    ReadOnly: bool
    FlushBacking: PmemBackingFlush option
    mutable FlushCount: int64
    mutable RejectedFlushCount: int64
    mutable Detached: bool
}

/// Derive an independent, revocable ReadOnly | MapGuest view of a physical
/// MemRegionCap (e.g., shared FrozenBuf rootfs / Nix store / system.img).
/// Two VMs calling this receive distinct generations and revocation nodes
/// backed by the exact same physical pages with zero duplication.
let createSharedReadOnlyView (source: MemRegionCap) : MemResult<MemRegionCap> =
    MemRegionCap.attenuateRights source rightsGuestMapRo

let private readConfigWord (dev: PmemDevice) (offset: int) (size: int) : uint64 =
    if offset < 0 || size <= 0 || offset + size > VIRTIO_PMEM_CONFIG_SIZE then 0UL
    else
        let startVal = uint64 (int64 dev.MappedGpa)
        let sizeVal = uint64 dev.LengthBytes
        let mutable out = 0UL
        let mutable i = 0
        while i < size do
            let pos = offset + i
            let b =
                if pos < 8 then (startVal >>> (pos * 8)) &&& 0xFFUL
                else (sizeVal >>> ((pos - 8) * 8)) &&& 0xFFUL
            out <- out ||| (b <<< (i * 8))
            i <- i + 1
        out

/// Read up to 4 bytes of device-readable request payload across descriptor chain.
let private readReqU32 (dma: DmaViewCap) (chain: VirtqChain) : HvCapResult<uint32> =
    let reqBytes = Array.zeroCreate<byte> 4
    let mutable got = 0
    let mutable err : HvCapError option = None
    for buf in chain.Buffers do
        if not buf.Writable && got < 4 && err.IsNone then
            let take =
                let rem = 4 - got
                if buf.Len < uint32 rem then int buf.Len else rem
            if take > 0 then
                match dmaRead dma buf.Gpa reqBytes got take with
                | Ok () -> got <- got + take
                | Err e -> err <- Some e
    match err with
    | Some e -> Err e
    | None when got < 4 -> Err InvalidArg
    | None ->
        Ok (uint32 reqBytes.[0]
            ||| (uint32 reqBytes.[1] <<< 8)
            ||| (uint32 reqBytes.[2] <<< 16)
            ||| (uint32 reqBytes.[3] <<< 24))

/// Write 4-byte LE virtio_pmem_resp.ret into device-writable descriptor(s).
let private writeRespU32 (dma: DmaViewCap) (chain: VirtqChain) (status: uint32) : HvCapResult<uint32> =
    let respBytes = [|
        byte (status &&& 0xFFu)
        byte ((status >>> 8) &&& 0xFFu)
        byte ((status >>> 16) &&& 0xFFu)
        byte ((status >>> 24) &&& 0xFFu)
    |]
    let mutable sent = 0
    let mutable err : HvCapError option = None
    for buf in chain.Buffers do
        if buf.Writable && sent < 4 && err.IsNone then
            let take =
                let rem = 4 - sent
                if buf.Len < uint32 rem then int buf.Len else rem
            if take > 0 then
                match dmaWrite dma buf.Gpa respBytes sent take with
                | Ok () -> sent <- sent + take
                | Err e -> err <- Some e
    match err with
    | Some e -> Err e
    | None when sent < 4 -> Err InvalidArg
    | None -> Ok 4u

/// Handle one virtio-pmem requestq (q0) descriptor chain.
/// Fails closed if the backing MemRegionCap, ShmWindowCap, or DmaViewCap is revoked.
let handleFlushChain (dev: PmemDevice) (dma: DmaViewCap) (chain: VirtqChain) : VirtioDeviceResponse =
    if dev.Detached || not (MemRegionCap.isLive dev.Region) || not (shmWindowIsLive dev.Window) || not (dmaIsLive dma) then
        DeviceFailed "virtio-pmem capability revoked"
    else
        match readReqU32 dma chain with
        | Err Revoked -> DeviceFailed "dma view revoked"
        | Err _ ->
            dev.RejectedFlushCount <- dev.RejectedFlushCount + 1L
            match writeRespU32 dma chain VIRTIO_PMEM_RESP_ERR with
            | Ok n -> UsedBytes n
            | Err _ -> DeviceFailed "virtio-pmem response write failed"
        | Ok reqType ->
            let respCode =
                if reqType <> VIRTIO_PMEM_REQ_TYPE_FLUSH then
                    dev.RejectedFlushCount <- dev.RejectedFlushCount + 1L
                    VIRTIO_PMEM_RESP_ERR
                elif dev.ReadOnly then
                    // ReadOnly MemRegionCap backing: flush is a clean no-op (ret = 0).
                    dev.FlushCount <- dev.FlushCount + 1L
                    VIRTIO_PMEM_RESP_OK
                else
                    match dev.FlushBacking with
                    | None ->
                        dev.FlushCount <- dev.FlushCount + 1L
                        VIRTIO_PMEM_RESP_OK
                    | Some flushFn ->
                        if flushFn dev.Region then
                            dev.FlushCount <- dev.FlushCount + 1L
                            VIRTIO_PMEM_RESP_OK
                        else
                            dev.RejectedFlushCount <- dev.RejectedFlushCount + 1L
                            VIRTIO_PMEM_RESP_ERR
            match writeRespU32 dma chain respCode with
            | Ok n -> UsedBytes n
            | Err Revoked -> DeviceFailed "dma view revoked during response"
            | Err _ -> DeviceFailed "virtio-pmem response write failed"

/// Construct the OASIS VirtIO 1.2 device specification for virtio-pmem.
let createDeviceSpec (dev: PmemDevice) : VirtioDeviceSpec = {
    VirtioDeviceId = VIRTIO_ID_PMEM
    PciClassCode = VIRTIO_PMEM_PCI_CLASS
    DeviceFeatures = VIRTIO_F_VERSION_1 ||| VIRTIO_PMEM_F_SHMEM_REGION
    QueueSizes = [| VIRTIO_PMEM_QUEUE_MAX |]
    ConfigSpaceSize = VIRTIO_PMEM_CONFIG_SIZE
    ShmRegions = [|
        { ShmId = VIRTIO_PMEM_SHMEM_REGION_ID
          Offset = 0L
          Length = dev.LengthBytes }
    |]
    Handle = fun req ->
        match req with
        | Reset -> Ack
        | FeaturesNegotiated _ -> Ack
        | ConfigRead (off, size) -> ConfigValue (readConfigWord dev off size)
        | ConfigWrite _ -> Ack
        | QueueNotify (0, chain, dma, _) -> handleFlushChain dev dma chain
        | QueueNotify _ -> DeviceFailed "invalid virtio-pmem queue"
        | ShmMapRequest _ | ShmUnmapRequest _ -> DeviceFailed "virtio-pmem SHM window is fixed"
}

/// Bind a virtio-pmem device onto a PciSlotCap with an attached ShmWindowCap.
/// Maps `region` directly into `slotCap.ShmWindow` at window offset 0 (read-only
/// in EPT/NPT when `not region.Rights.Write`) and exposes both config space
/// (`start`, `size`) and `SHARED_MEMORY_CFG` (`shmid=0`) BAR4/BAR5.
let attachToSlot
    (region: MemRegionCap)
    (flushBacking: PmemBackingFlush option)
    (slotCap: PciSlotCap)
    (vectorIrqs: IrqInjectCap[])
    (bar0Base: int64)
    : HvCapResult<PmemDevice * VirtioPciTransport> =
    if not (pciSlotIsLive slotCap) then Err Revoked
    elif not (MemRegionCap.isLive region) then Err Revoked
    elif not region.Rights.Read || not region.Rights.MapGuest then Err MissingRight
    else
        match slotCap.ShmWindow with
        | None -> Err MissingRight
        | Some shmWin ->
            if not (shmWindowIsLive shmWin) then Err Revoked
            else
                match MemRegionCap.deriveRevocable region with
                | MemResult.Err e -> Err (mapMemError e)
                | MemResult.Ok heldView ->
                    match shmMap shmWin 0L heldView with
                    | Err e ->
                        MemRegionCap.release heldView
                        Err e
                    | Ok mappedGpa ->
                        let dev : PmemDevice = {
                            Region = heldView
                            Window = shmWin
                            MappedGpa = mappedGpa
                            LengthBytes = heldView.Length
                            ReadOnly = not heldView.Rights.Write
                            FlushBacking = flushBacking
                            FlushCount = 0L
                            RejectedFlushCount = 0L
                            Detached = false
                        }
                        match createTransport (createDeviceSpec dev) slotCap vectorIrqs bar0Base with
                        | Err e ->
                            shmUnmap shmWin 0L |> ignore
                            MemRegionCap.release heldView
                            Err e
                        | Ok transport ->
                            Ok (dev, transport)

/// Detach a virtio-pmem device, unmapping its DAX SHM window and releasing its
/// derived MemRegionCap reference idempotently.
let detach (dev: PmemDevice) : unit =
    if not dev.Detached then
        dev.Detached <- true
        shmUnmap dev.Window 0L |> ignore
        MemRegionCap.release dev.Region

/// Non-special PciDeviceFactory for VmSpec composition.
let makeFactory
    (region: MemRegionCap)
    (flushBacking: PmemBackingFlush option)
    (onAttached: PmemDevice * VirtioPciTransport -> unit)
    : PciDeviceFactory = {
    Name = "virtio-pmem"
    Kind = VirtioPmem region
    NeedsShmBar = true
    ShmBarBytes = region.Length * 1L<bytes>
    Instantiate = fun slotCap ->
        match attachToSlot region flushBacking slotCap [| slotCap.Irq |] 0xD0000000L with
        | Err e -> Err e
        | Ok pair ->
            onAttached pair
            Ok ()
}

#if !HOST_TEST
// Ring-0 VMM defaults for PCI slot 5 (0000:00:06.0, dev 0x105B) in headless PCI profile.
// 0xD8000000 is 128 MiB-aligned inside PCI0 _CRS [0xD0000000..0xE0000000);
// 2 MiB satisfies x86-64 Linux SUBSECTION_SIZE for devm_memremap_pages (/dev/pmem0).
let hvPmemSlot = 4
let hvPmemIrq = 11
let HV_PMEM_GPA = 0xD8000000L
let HV_PMEM_BYTES = 0x200000L

/// Ring-0 virtio-pmem flush worker proc serving requestq (q0) for a ReadOnly
/// MemRegionCap DAX region over GuestDmaView (DmaViewCap).
let hvPmemProc (ring: int) (up: int) (slot: int) (maxRamBytes: int64) =
    let page = pageAllocK ()
    if kIsNull page then vioBackendSend up slot VIO_CODE_FAILED
    else
        kZero page pageBytes
        let dma = ofKernelBqDma page (maxRamBytes * 1L<bytes>) dmaReadWrite
        let control = Recv ring
        vioBackendSend up slot VIO_CODE_READY
        let mutable running = true
        let mutable paused = 0
        while running do
            let x = syncUntil control deadlineNever
            let msg = hvRingUnpack x
            if msg <> 0 then
                if msgSize msg = VIO_SETUP_SIZE && msgReadI64 msg 0 = 0 then
                    bqSetup page msg
                msgRelease msg
            elif vioIsPauseControl x then
                paused <- vioBackendPause up slot paused x
            elif x &&& 0xF000 = VIO_CODE_RESET then
                kZero page (BQ_SIZE * 1<bytes>)
                paused <- paused &&& ~~~VIO_PAUSE_VM
                vioBackendSend up slot VIO_CODE_RESET_DONE
            elif x &&& 0xF000 = VIO_CODE_DISABLE then
                let q = x &&& 0xFF
                if q = 0 then kZero page (BQ_SIZE * 1<bytes>)
                vioBackendSend up slot (VIO_CODE_DISABLED ||| (q <<< 4))
            elif x = RING_CLOSED || x &&& 0xF000 = VIO_CODE_EXIT then
                running <- false
            if running && paused = 0 && bqReady page = 1 then
                let mutable usedAny = false
                let mutable head = bqPop page
                while head >= 0 do
                    let bufs = ResizeArray<VirtqBuffer>()
                    let mutable cur = head
                    let mutable steps = 0
                    let mutable more = true
                    let mutable valid = true
                    let qNum = bqNum page
                    while more && valid && steps < qNum do
                        let struct (ok, bufIova, len, flags, next) = bqDesc page cur
                        if not ok then valid <- false
                        else
                            bufs.Add {
                                Gpa = guestPA (int64 bufIova)
                                Len = uint32 (int len)
                                Writable = (flags &&& int VRING_DESC_F_WRITE) <> 0
                            }
                            steps <- steps + 1
                            if (flags &&& int VRING_DESC_F_NEXT) <> 0 then cur <- next
                            else more <- false
                    let mutable listBufs = []
                    let mutable i = bufs.Count - 1
                    while i >= 0 do
                        listBufs <- bufs.[i] :: listBufs
                        i <- i - 1
                    let written =
                        if not valid then 0
                        else
                            let chain = { HeadIndex = uint16 head; Buffers = listBufs }
                            let respCode =
                                match readReqU32 dma chain with
                                | Ok t when t = VIRTIO_PMEM_REQ_TYPE_FLUSH -> VIRTIO_PMEM_RESP_OK
                                | _ -> VIRTIO_PMEM_RESP_ERR
                            match writeRespU32 dma chain respCode with
                            | Ok n -> int n
                            | Err _ -> 0
                    if bqPush page head written then usedAny <- true
                    head <- bqPop page
                if usedAny then vioBackendQueuesUsed up slot 1
        dmaRevoke dma
        pageFreeK page
        vioBackendSend up slot VIO_CODE_GONE
#endif

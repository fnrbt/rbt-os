module HvRng

// ============================================================================
// Pure-F# VirtIO 1.2 Entropy Device (virtio-rng: Device ID 4, PCI 0x1044).
//
// Runs strictly on PciSlotCap + EntropyCap — ZERO ambient RNG authority,
// ZERO global mutable state, ZERO [<NoAlloc>], ZERO manual free/bail paths.
//
// Executes identically:
//   - Inside a Ring-0 VMM over VirtIO 1.2 PCI + MSI-X (hvRngProc)
//   - Out-of-VMM over HvVirtioPci + in-memory mock PciSlotCap (no VMX/SVM)
// ============================================================================

open HvCaps
open HvVirtioPci

#if !HOST_TEST
open Units
open Addr
open Page
open HvVirtio
#endif

[<Literal>]
let VIRTIO_ID_RNG = 4

[<Literal>]
let VIRTIO_RNG_PCI_CLASS = 0x00FF00

[<Literal>]
let VIRTIO_RNG_QUEUE_MAX = 64

[<Literal>]
let private stagingChunkBytes = 256

/// Fill all writable buffers in a virtio-rng requestq descriptor chain strictly
/// from `entropy` into `dma`. Uses a tiny 256-byte staging buffer per chunk.
/// Per OASIS VirtIO 1.2 §5.4.6, partial fills on rate limit are valid; live
/// revocation of EntropyCap or DmaViewCap fails closed immediately.
let fillChainFromEntropy (entropy: EntropyCap) (dma: DmaViewCap) (chain: VirtqChain) : VirtioDeviceResponse =
    if not (entropyIsLive entropy) then DeviceFailed "entropy capability revoked"
    elif not (dmaIsLive dma) then DeviceFailed "dma view revoked"
    else
        let chunk = Array.zeroCreate<byte> stagingChunkBytes
        let mutable totalWritten = 0u
        let mutable revoked = false
        let mutable stopped = false
        for buf in chain.Buffers do
            if buf.Writable && not revoked && not stopped then
                let mutable done_ = 0u
                while done_ < buf.Len && not revoked && not stopped do
                    let rem = buf.Len - done_
                    let want = if rem < uint32 stagingChunkBytes then int rem else stagingChunkBytes
                    match fillEntropy entropy chunk 0 want with
                    | Err Revoked -> revoked <- true
                    | Err RateLimited -> stopped <- true
                    | Err _ -> stopped <- true
                    | Ok got when got <= 0 -> stopped <- true
                    | Ok got ->
                        let targetGpa = guestPA (int64 buf.Gpa + int64 done_)
                        match dmaWrite dma targetGpa chunk 0 got with
                        | Ok () ->
                            done_ <- done_ + uint32 got
                            totalWritten <- totalWritten + uint32 got
                        | Err Revoked -> revoked <- true
                        | Err _ -> stopped <- true
        if revoked then DeviceFailed "capability revoked mid-stream"
        else UsedBytes totalWritten

/// Construct the device-agnostic VirtIO 1.2 spec for virtio-rng driven purely
/// by `entropy` (no ambient host lookups).
let createDeviceSpec (entropy: EntropyCap) : VirtioDeviceSpec = {
    VirtioDeviceId = VIRTIO_ID_RNG
    PciClassCode = VIRTIO_RNG_PCI_CLASS
    DeviceFeatures = VIRTIO_F_VERSION_1
    QueueSizes = [| VIRTIO_RNG_QUEUE_MAX |]
    ConfigSpaceSize = 0
    ShmRegions = [||]
    Handle = fun req ->
        match req with
        | Reset -> Ack
        | FeaturesNegotiated _ -> Ack
        | ConfigRead _ -> ConfigValue 0UL
        | ConfigWrite _ -> Ack
        | QueueNotify (0, chain, dma, _) -> fillChainFromEntropy entropy dma chain
        | QueueNotify _ -> DeviceFailed "invalid virtio-rng queue"
        | ShmMapRequest _ | ShmUnmapRequest _ -> DeviceFailed "virtio-rng has no SHM BAR"
}

/// Bind a virtio-rng device directly onto a PciSlotCap + optional MSI-X vector IRQs.
let attachToSlot
    (entropy: EntropyCap)
    (slotCap: PciSlotCap)
    (vectorIrqs: IrqInjectCap[])
    (bar0Base: int64)
    : HvCapResult<VirtioPciTransport> =
    if not (entropyIsLive entropy) then Err Revoked
    else createTransport (createDeviceSpec entropy) slotCap vectorIrqs bar0Base

/// Non-special PciDeviceFactory for VmSpec composition.
let makeFactory (entropy: EntropyCap) (onAttached: VirtioPciTransport -> unit) : PciDeviceFactory = {
    Name = "virtio-rng"
    Kind = VirtioRng entropy
    NeedsShmBar = false
    ShmBarBytes = 0L<bytes>
    Instantiate = fun slotCap ->
        match attachToSlot entropy slotCap [| slotCap.Irq |] 0xD0000000L with
        | Err e -> Err e
        | Ok transport ->
            onAttached transport
            Ok ()
}

#if !HOST_TEST
let hvRngSlot = 7
let hvRngIrq = 13

/// Ring-0 virtio-rng backend worker proc using the exact same capability core
/// (EntropyCap + DmaViewCap + fillChainFromEntropy) as out-of-VMM tests.
let hvRngProc (ring: int) (up: int) (slot: int) (maxRamBytes: int64) =
    let page = pageAllocK ()
    if kIsNull page then vioBackendSend up slot VIO_CODE_FAILED
    else
        kZero page pageBytes
        // Rate-limited kernel entropy capability (4 KiB per fill, 64 MiB burst bucket).
        match createKernelEntropyCap 4096 (64L * 1024L * 1024L) with
        | Err _ ->
            pageFreeK page
            vioBackendSend up slot VIO_CODE_FAILED
        | Ok entropy ->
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
                    // Replenish token bucket per service batch to prevent starvation
                    // while keeping strict per-fill rate bounds.
                    refillEntropyQuota entropy 65536L |> ignore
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
                            let struct (ok, iova, len, flags, next) = bqDesc page cur
                            if not ok then valid <- false
                            else
                                bufs.Add {
                                    Gpa = guestPA (int64 iova)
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
                                match fillChainFromEntropy entropy dma { HeadIndex = uint16 head; Buffers = listBufs } with
                                | UsedBytes n -> int n
                                | _ -> 0
                        if bqPush page head written then usedAny <- true
                        head <- bqPop page
                    if usedAny then vioBackendQueuesUsed up slot 1
            revokeEntropy entropy
            dmaRevoke dma
            pageFreeK page
            vioBackendSend up slot VIO_CODE_GONE
#endif

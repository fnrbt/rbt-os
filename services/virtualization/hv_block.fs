[<AutoOpen>]
module HvBlock

// Dedicated 512-byte block connection. The composer owns revocation and
// provider lifetime. The client can only send I/O and receive its own status;
// it cannot open another volume or nominate a reply endpoint.
type HvDiskPort = private {
    Request: SendEndpoint
    Reply: RecvEndpoint
    Capacity: int64
    // The provider spawned for a direct grant, zero for any other port. It is
    // only compared with, and never leaves this private record.
    WindowProvider: ProcIdentity
}

// Provider is zero for a prebound port, whose service this lease does not own.
type HvDiskLease = private {
    Port: HvDiskPort
    RequestCtl: EndpointCtl
    ReplyCtl: EndpointCtl
    Provider: ProcIdentity
}

// Only boot composition can mint these. The shared base is an attenuated
// read-only slice; each overlay is writable and disjoint from both peers.
// A prebound port is already served by a worker its issuer controls.
type HvDiskGrant =
    private
    | Direct of BdevPartition
    | CowView of baseView: BdevPartition * overlay: BdevPartition
    | Prebound of HvDiskPort

type HvBootDisks = {
    First: HvDiskGrant option
    Second: HvDiskGrant option
}

let HV_DISK_SECTOR = Cow.Sector
let HV_DISK_STAGE = 131072<bytes>
let HV_DISK_READ = 1
let HV_DISK_WRITE = 2
let HV_DISK_FLUSH = 3

let hvDiskCapacity (port: HvDiskPort) = port.Capacity
let hvDiskForChild (lease: HvDiskLease) = lease.Port

/// Whether a direct grant is still served by the provider it was opened with,
/// so data already read from it may still be handed out. Both endpoint lookups
/// fail once the port is revoked, moved on or reused. Always false for a COW
/// or prebound port. This only observes the port; it permits no I/O.
/// It runs for every page handed out, so it checks the provider's own process
/// slot for the same generation instead of searching the process table.
let hvDiskWindowLive (port: HvDiskPort) : bool =
    let serial = int (int64 port.WindowProvider >>> 32)
    serial > 0 &&
    endpointReceiverForSend port.Request = serial &&
    endpointSenderForRecv port.Reply = serial &&
    ipcSerialOfPid (int (procIdentityPid port.WindowProvider)) = serial

let hvDiskMove (port: HvDiskPort) identity keepTransfer =
    let tx = endpointMoveSend port.Request identity keepTransfer
    let rx = endpointMoveRecv port.Reply identity keepTransfer
    if tx = 0L<sendendpoint> || rx = 0L<recvendpoint> then None
    else Some { port with Request = tx; Reply = rx }

/// Move a prebound client port to the process that will open the grant, which
/// may move the port on to a VMM. Other grants hold no endpoints. After a
/// failed move the issuer must detach, since half the port may have moved.
let hvDiskGrantMove (grant: HvDiskGrant) (child: ProcIdentity) : HvDiskGrant option =
    match grant with
    | Prebound port ->
        match hvDiskMove port child true with
        | Some moved -> Some (Prebound moved)
        | None -> None
    | Direct _ | CowView _ -> Some grant

// One atomic request frame: [op | sector count << 8, LBA lo, LBA hi, buf].
// Exactly one request is outstanding. A grant retains the staging buffer
// until provider and driver finish even if the caller dies. No guest mapping
// or caller-supplied buffer address crosses either endpoint.
let hvDiskIo (port: HvDiskPort) op (sector: int64) count stage =
    let receiver = endpointReceiverForSend port.Request
    let buf = if op = HV_DISK_FLUSH then 0 else stage
    if receiver <= 0 || (buf <> 0 && bufShareTo buf receiver <> 1) then false
    elif endpointTrySend4To port.Request receiver (op ||| (count <<< 8)) (int sector) (int (sector >>> 32)) buf <> 1 then
        if buf <> 0 then bufCancelGrant buf receiver
        false
    else
        let ok = syncUntil (endpointRecvEvent port.Reply) deadlineNever = 0
        // Revocation can discard a queued request before its server takes the
        // grant, which would then stay pending while that server lives. The
        // cancel is atomic with bufTakeFrom and only undoes a grant still
        // pending, so a server that already took the buffer keeps it. The
        // stage must have no other grant in flight to the same receiver.
        if not ok && buf <> 0 then bufCancelGrant buf receiver
        ok

let private hvDiskServeIo transfer cap sender header low high buf =
    let op = header &&& 255
    let count = header >>> 8
    let sector = (int64 high <<< 32) ||| (int64 low &&& 0xFFFFFFFFL)
    // A protected sender can only supply staging buffers it has explicitly
    // granted to this receiver. Consume even on bounds or operation denial.
    let granted = buf <> 0 && bufTakeFrom buf sender = 1
    let ok =
        procSerialAlive sender = 1 &&
        ((op = HV_DISK_FLUSH && sector = 0L && count = 0 && buf = 0) ||
         ((op = HV_DISK_READ || op = HV_DISK_WRITE) && granted &&
          count > 0 && count <= HV_DISK_STAGE / HV_DISK_SECTOR &&
          sector >= 0L && sector <= cap && int64 count <= cap - sector &&
          count * HV_DISK_SECTOR <= bufLen buf * 1<bytes> && bufIsContig buf = 1)) &&
        transfer op sector count buf
    if granted then bufRelease buf
    if ok then 0 else 1

let private hvDiskServe request response cap transfer =
    let recv = endpointRecvEvent request
    let mutable running = endpointTrySend response 0 = 1
    while running do
        let header = syncUntil recv deadlineNever
        if header = ENDPOINT_CLOSED then running <- false
        else
            let sender = endpointSenderForRecv request
            let struct (received, low, high, buf) = endpointTryRead3 request
            if received <> 1 || sender <= 0 then running <- false
            else
                let result = hvDiskServeIo transfer cap sender header low high buf
                if endpointTrySendTo response sender result <> 1 then running <- false

let private hvDiskCowIo baseView overlay reply : Cow.Io =
    { ReadBase = fun lba n buf off -> bdevPartitionIo baseView reply BDEV_READ lba n buf off = 0
      ReadOverlay = fun lba n buf off -> bdevPartitionIo overlay reply BDEV_READ lba n buf off = 0
      WriteOverlay = fun lba n buf off -> bdevPartitionIo overlay reply BDEV_WRITE lba n buf off = 0
      FlushOverlay = fun () -> bdevPartitionIo overlay reply BDEV_FLUSH 0L 0 0 0<bytes> = 0
      GetWord = fun buf off -> bufRd32 buf (int off)
      PutWord = fun buf off value -> bufWr32 buf (int off) value
      Copy = fun dst doff src soff n -> bufCopy dst (int doff) src (int soff) (int n) = int n }

let private hvDiskWithCow baseView overlay reply action =
    let scratch = bufAllocTry (int Cow.ScratchBytes)
    if scratch = 0 then false
    else
        let ok =
            bufIsContig scratch = 1 &&
            action (hvDiskCowIo baseView overlay reply)
                (bdevPartitionBlocks baseView) (bdevPartitionBlocks overlay) scratch
        bufRelease scratch
        ok

let private hvDiskProvider (grant, request: RecvEndpoint, response: SendEndpoint) =
    bufCapStrict ()
    let reply = ringCreate 16
    if reply <> 0 then
        match grant with
        | Direct backing ->
            let transfer op sector count buf =
                let kind = if op = HV_DISK_READ then BDEV_READ elif op = HV_DISK_WRITE then BDEV_WRITE else BDEV_FLUSH
                bdevPartitionIo backing reply kind sector count buf 0<bytes> = 0
            hvDiskServe request response (bdevPartitionBlocks backing) transfer
        | CowView (baseView, overlay) ->
            let serve io baseBlocks overlayBlocks scratch =
                match Cow.openView io baseBlocks overlayBlocks scratch with
                | None -> false
                | Some view ->
                    let transfer op sector count buf =
                        if op = HV_DISK_READ then Cow.read view sector count buf
                        elif op = HV_DISK_WRITE then Cow.write view sector count buf
                        else Cow.flush view
                    hvDiskServe request response (Cow.capacity view) transfer
                    true
            if not (hvDiskWithCow baseView overlay reply serve) then
                putS "[HV] invalid or unavailable COW disk backing\n"
                endpointTrySend response 1 |> ignore
        | Prebound _ -> endpointTrySend response 1 |> ignore // already served elsewhere
        ringFree reply

let private hvDiskRetire reqCtl respCtl provider =
    endpointRevoke reqCtl |> ignore
    endpointRevoke respCtl |> ignore
    Proc.waitRetired provider (deadlineInMs 5000L<ms>)

let private hvDiskSpawn (grant: HvDiskGrant) =
    let struct (reqCtl, reqTx, reqRx) = endpointCreate 8
    let struct (respCtl, respTx, respRx) = endpointCreate 2
    let provider =
        if reqCtl = 0L<endpointctl> || respCtl = 0L<endpointctl> then 0L<procidentity>
        else
            let heap = match grant with CowView _ -> 1048576L<bytes> | Direct _ | Prebound _ -> 262144L<bytes>
            spawnWithEndpointWiring "hv-disk" 0 (heapSize heap) 0L<bytes>
                (fun identity ->
                    let request = endpointMoveRecv reqRx identity false
                    let response = endpointMoveSend respTx identity false
                    if request = 0L<recvendpoint> || response = 0L<sendendpoint> then None
                    else Some (grant, request, response)) hvDiskProvider
    if provider = 0L<procidentity> then
        if reqCtl <> 0L<endpointctl> then endpointRevoke reqCtl |> ignore
        if respCtl <> 0L<endpointctl> then endpointRevoke respCtl |> ignore
        putS "[HV] scoped disk provider could not be spawned\n"
        None
    else
        let ready = syncUntil (endpointRecvEvent respRx) (deadlineInMs 5000L<ms>)
        if ready <> 0 then
            putS "[HV] scoped disk provider readiness status="; putd ready; nl ()
            hvDiskRetire reqCtl respCtl provider |> ignore
            None
        else
            let capacity =
                match grant with
                | Direct backing -> bdevPartitionBlocks backing
                | CowView (baseView, _) -> bdevPartitionBlocks baseView - 1L
                | Prebound bound -> bound.Capacity
            let windowProvider =
                match grant with
                | Direct _ -> provider
                | CowView _ | Prebound _ -> 0L<procidentity>
            let port = { Request = reqTx; Reply = respRx; Capacity = capacity; WindowProvider = windowProvider }
            Some { Port = port; RequestCtl = reqCtl; ReplyCtl = respCtl; Provider = provider }

let hvDiskOpen (grant: HvDiskGrant) =
    match grant with
    | Prebound port ->
        // Only the process holding both client ends can open them.
        if endpointReceiverForSend port.Request <= 0 || endpointSenderForRecv port.Reply <= 0 then None
        else
            Some { Port = port; RequestCtl = 0L<endpointctl>; ReplyCtl = 0L<endpointctl>
                   Provider = 0L<procidentity> }
    | Direct _ | CowView _ -> hvDiskSpawn grant

/// For a prebound port, close only the client ends still held here. Its issuer
/// must detach to know that the worker has finished with the lease.
let hvDiskClose (lease: HvDiskLease) =
    if lease.Provider = 0L<procidentity> then
        endpointCloseSend lease.Port.Request |> ignore
        endpointCloseRecv lease.Port.Reply |> ignore
        true
    else hvDiskRetire lease.RequestCtl lease.ReplyCtl lease.Provider

// Only boot composition has a grant, never a disk client. Call this before
// opening a view or after hvDiskClose has confirmed provider retirement.
let hvDiskRollback (grant: HvDiskGrant) =
    match grant with
    | Direct _ | Prebound _ -> false
    | CowView (baseView, overlay) ->
        let reply = ringCreate 16
        if reply = 0 then false
        else
            let ok = hvDiskWithCow baseView overlay reply Cow.rollback
            ringFree reply
            ok

// Run one validated request against a 512-byte device, a sector at a time
// through a private block. The caller has already checked the range and holds
// the contiguous staging buffer. Stop as soon as the lease is no longer live.
let private hvDiskDeviceTransfer (device: BlockClient.Device) (live: unit -> bool) (block: byte[]) op (sector: int64) count buf : bool =
    if not (live ()) then false
    elif op = HV_DISK_FLUSH then
        match device.Flush () with
        | Ok _ -> true
        | Error _ -> false
    else
        let stage = bufAddrPtr buf
        let mutable ok = not (kIsNull stage)
        let mutable i = 0
        while ok && i < count do
            let at = kAdd stage (i * HV_DISK_SECTOR)
            let lba = sector + int64 i
            if not (live ()) then ok <- false
            elif op = HV_DISK_READ then
                match device.Read lba block with
                | Ok _ -> kCopyArrayBytes at block 0 block.Length
                | Error _ -> ok <- false
            else
                for j = 0 to block.Length - 1 do
                    block.[j] <- byte (kRd8 at (j * 1<bytes>))
                match device.Write lba block with
                | Ok _ -> ()
                | Error _ -> ok <- false
            i <- i + 1
        ok

// ---- volatile disks ---------------------------------------------------------
// One worker owns the sectors for the life of the store. Each attachment gets
// fresh endpoints, so revoking one leaves a former client nothing to use. Only
// the creating process holds the controls and can use the store.
let private hvRamIdle = 0
let private hvRamLeased = 1
let private hvRamDead = 2 // the worker is gone, but the store is not yet closed
let private hvRamClosed = 3

type HvRamStore = private {
    RamAttach: SendEndpoint
    RamAttachCtl: EndpointCtl
    RamStatus: RecvEndpoint
    RamStatusCtl: EndpointCtl
    RamWorker: ProcIdentity
    RamSectors: int64
    mutable RamRequestCtl: EndpointCtl
    mutable RamReplyCtl: EndpointCtl
    mutable RamPhase: int
}

// Two semispaces, each able to hold every page with its header and index
// entries, plus room to allocate between collections.
let private hvRamHeapBytes (budgetPages: int) : int64 =
    let live = int64 budgetPages * 4224L + 65536L
    2L * (live + live / 4L + 524288L)

let private hvRamHigh (token: int64) : int = int (token >>> 32)
let private hvRamToken (high: int) (low: int) : int64 =
    (int64 high <<< 32) ||| (int64 low &&& 0xFFFFFFFFL)

// Status words: 0 when ready, then one 0 as each lease ends.
let private hvRamWorker (sectors: int64, budgetPages: int, attach: RecvEndpoint, status: SendEndpoint) =
    bufCapStrict ()
    match SparseRam.create sectors budgetPages with
    | None -> endpointTrySend status 1 |> ignore
    | Some (device, wipe) ->
        let block = Array.zeroCreate<byte> SparseRam.SectorBytes
        let transfer op (sector: int64) count buf =
            hvDiskDeviceTransfer device device.IsLive block op sector count buf
        let next = endpointRecvEvent attach
        let mutable running = endpointTrySend status 0 = 1
        while running do
            let requestHigh = syncUntil next deadlineNever
            if requestHigh = ENDPOINT_CLOSED then running <- false
            else
                let struct (received, requestLow, replyHigh, replyLow) = endpointTryRead3 attach
                if received <> 1 then running <- false
                else
                    let request = hvRamToken requestHigh requestLow * 1L<recvendpoint>
                    let response = hvRamToken replyHigh replyLow * 1L<sendendpoint>
                    hvDiskServe request response device.Capacity transfer
                    // If serving ended before a detach, the client must see EOF.
                    endpointCloseRecv request |> ignore
                    endpointCloseSend response |> ignore
                    if endpointTrySend status 0 <> 1 then running <- false
        wipe ()
        for j = 0 to block.Length - 1 do block.[j] <- 0uy

let private hvRamRevoke (first: EndpointCtl) (second: EndpointCtl) =
    if first <> 0L<endpointctl> then endpointRevoke first |> ignore
    if second <> 0L<endpointctl> then endpointRevoke second |> ignore

/// A zero-filled volatile disk. budgetPages bounds the 4 KiB pages it can hold;
/// a write beyond that fails. None for invalid sizes or insufficient memory.
let hvRamCreate (sectors: int64) (budgetPages: int) : HvRamStore option =
    if sectors <= 0L || budgetPages <= 0 || budgetPages > SparseRam.MaxBudgetPages then None
    // Heap growth has no recoverable failure. Do not start what cannot fit now.
    elif int64 (pageFreeCount ()) * 4096L < hvRamHeapBytes budgetPages then
        putS "[HV] insufficient memory for volatile disk\n"
        None
    else
        let struct (attachCtl, attachTx, attachRx) = endpointCreate 8
        let struct (statusCtl, statusTx, statusRx) = endpointCreate 2
        let worker =
            if attachCtl = 0L<endpointctl> || statusCtl = 0L<endpointctl> then 0L<procidentity>
            else
                spawnWithEndpointWiring "hv-ram-disk" 0 (heapSize (hvRamHeapBytes budgetPages * 1L<bytes>)) 0L<bytes>
                    (fun identity ->
                        let attach = endpointMoveRecv attachRx identity false
                        let status = endpointMoveSend statusTx identity false
                        if attach = 0L<recvendpoint> || status = 0L<sendendpoint> then None
                        else Some (sectors, budgetPages, attach, status)) hvRamWorker
        if worker = 0L<procidentity> then
            hvRamRevoke attachCtl statusCtl
            putS "[HV] volatile disk worker could not be spawned\n"
            None
        elif syncUntil (endpointRecvEvent statusRx) (deadlineInMs 5000L<ms>) <> 0 then
            hvRamRevoke attachCtl statusCtl
            Proc.waitRetired worker deadlineNever |> ignore
            putS "[HV] volatile disk worker was not ready\n"
            None
        else
            Some { RamAttach = attachTx; RamAttachCtl = attachCtl
                   RamStatus = statusRx; RamStatusCtl = statusCtl
                   RamWorker = worker; RamSectors = sectors
                   RamRequestCtl = 0L<endpointctl>; RamReplyCtl = 0L<endpointctl>
                   RamPhase = hvRamIdle }

let private hvRamRevokeLease (store: HvRamStore) =
    hvRamRevoke store.RamRequestCtl store.RamReplyCtl
    store.RamRequestCtl <- 0L<endpointctl>
    store.RamReplyCtl <- 0L<endpointctl>

/// Revoke the current attachment and wait until the worker has finished with
/// it. The contents survive. Harmless when nothing is attached.
let hvRamDetach (store: HvRamStore) : unit =
    if store.RamPhase = hvRamLeased then
        hvRamRevokeLease store
        // With both endpoints gone the worker can only finish or exit, and either
        // ends this wait. A timeout could let two leases overlap.
        let ended = syncUntil (endpointRecvEvent store.RamStatus) deadlineNever
        store.RamPhase <- if ended = 0 then hvRamIdle else hvRamDead

/// Attach one client. None until any earlier attachment has been detached.
let hvRamAttach (store: HvRamStore) : HvDiskGrant option =
    if store.RamPhase <> hvRamIdle then None
    else
        let struct (requestCtl, requestTx, requestRx) = endpointCreate 8
        let struct (replyCtl, replyTx, replyRx) = endpointCreate 2
        let sent =
            if requestCtl = 0L<endpointctl> || replyCtl = 0L<endpointctl> then false
            else
                let request = int64 (endpointMoveRecv requestRx store.RamWorker false)
                let reply = int64 (endpointMoveSend replyTx store.RamWorker false)
                let receiver = endpointReceiverForSend store.RamAttach
                // The high half is a positive ticket. It goes first because a
                // receive event reserves negative words for its own status.
                request <> 0L && reply <> 0L && receiver > 0 && hvRamHigh request > 0 &&
                endpointTrySend4To store.RamAttach receiver
                    (hvRamHigh request) (int request) (hvRamHigh reply) (int reply) = 1
        if not sent then
            // The worker never learned of this pair, so it owes no status word.
            hvRamRevoke requestCtl replyCtl
            None
        else
            store.RamRequestCtl <- requestCtl
            store.RamReplyCtl <- replyCtl
            store.RamPhase <- hvRamLeased
            if syncUntil (endpointRecvEvent replyRx) (deadlineInMs 5000L<ms>) = 0 then
                Some (Prebound { Request = requestTx; Reply = replyRx; Capacity = store.RamSectors; WindowProvider = 0L<procidentity> })
            else
                putS "[HV] volatile disk attachment was not ready\n"
                hvRamDetach store
                None

/// Revoke everything, then wait for the worker to wipe its pages and retire.
let hvRamClose (store: HvRamStore) : unit =
    if store.RamPhase <> hvRamClosed then
        store.RamPhase <- hvRamClosed
        hvRamRevokeLease store
        hvRamRevoke store.RamAttachCtl store.RamStatusCtl
        Proc.waitRetired store.RamWorker deadlineNever |> ignore

// ---- delegated disks --------------------------------------------------------
// A device served by its owner's event loop. The device closures never leave
// the binding process; the client receives only a prebound port. Do not use
// the port in the serving process, which would wait for its own reply.
type HvDiskService = private {
    SvcDevice: BlockClient.Device
    SvcRequests: RecvEndpoint
    SvcReplies: SendEndpoint
    SvcRequestCtl: EndpointCtl
    SvcReplyCtl: EndpointCtl
    SvcBlock: byte[]
    mutable SvcLive: bool
    mutable SvcBusy: bool // the device is running, perhaps in a nested event loop
    mutable SvcOmitted: bool // a wait was built without the event while busy
}

/// Lease a live, writable device with 512-byte blocks to one client. Each bind
/// has fresh endpoints. Nothing is queued on them, so the grant can be moved.
let hvDiskBind (device: BlockClient.Device) : (HvDiskService * HvDiskGrant) option =
    if device.BlockSize <> int HV_DISK_SECTOR || device.Capacity <= 0L ||
       not device.Writable || not (device.IsLive ()) then None
    else
        // One request frame and one reply word fit at a time.
        let struct (requestCtl, requestTx, requestRx) = endpointCreate 8
        let struct (replyCtl, replyTx, replyRx) = endpointCreate 2
        if requestCtl = 0L<endpointctl> || replyCtl = 0L<endpointctl> then
            hvRamRevoke requestCtl replyCtl
            None
        else
            let service =
                { SvcDevice = device; SvcRequests = requestRx; SvcReplies = replyTx
                  SvcRequestCtl = requestCtl; SvcReplyCtl = replyCtl
                  SvcBlock = Array.zeroCreate<byte> (int HV_DISK_SECTOR)
                  SvcLive = true; SvcBusy = false; SvcOmitted = false }
            Some (service, Prebound { Request = requestTx; Reply = replyRx; Capacity = device.Capacity; WindowProvider = 0L<procidentity> })

/// Revoke both endpoints. A waiting client sees EOF. Harmless when repeated,
/// and safe from inside a device callback.
let hvDiskUnbind (service: HvDiskService) : unit =
    if service.SvcLive then
        service.SvcLive <- false
        // This process outlives the lease, so a queued request must not leave
        // its staging grant pending here. The ring holds at most one frame.
        let sender = endpointSenderForRecv service.SvcRequests
        let struct (header, _, _, buf) = endpointTryRecv4 service.SvcRequests
        if header >= 0 && buf <> 0 && bufTakeFrom buf sender = 1 then bufRelease buf
        hvRamRevoke service.SvcRequestCtl service.SvcReplyCtl
        for j = 0 to service.SvcBlock.Length - 1 do service.SvcBlock.[j] <- 0uy

let private hvDiskServicePump (service: HvDiskService) : unit =
    // An event kept from before an unbind can still fire. It has nothing to do.
    if service.SvcLive && not service.SvcBusy then
        service.SvcBusy <- true
        // Queued words prevent a move, so this is the author of the frame.
        let sender = endpointSenderForRecv service.SvcRequests
        let struct (header, low, high, buf) = endpointTryRecv4 service.SvcRequests
        let served =
            // Negative is EOF, revocation or a torn frame, never an operation.
            if header < 0 || sender <= 0 then false
            else
                let live () = service.SvcLive && service.SvcDevice.IsLive ()
                // One process must hold both client ends before any I/O runs.
                let transfer op (sector: int64) count stage =
                    endpointReceiverForSend service.SvcReplies = sender &&
                    hvDiskDeviceTransfer service.SvcDevice live service.SvcBlock op sector count stage
                let result = hvDiskServeIo transfer service.SvcDevice.Capacity sender header low high buf
                live () && endpointTrySendTo service.SvcReplies sender result = 1
        service.SvcBusy <- false
        if not served then hvDiskUnbind service

/// Keep this in the owner's wait. Each firing serves at most one request and
/// yields 0 while the event stays valid. It yields 1 once the lease has ended,
/// or if a nested wait fires it mid-request: ask again, and get Never.
let hvDiskServiceEvent (service: HvDiskService) : Event =
    if not service.SvcLive then Never
    elif service.SvcBusy then
        // Left out of this wait, so the request in progress must report it.
        service.SvcOmitted <- true
        Never
    else
        Wrap(EndpointReadable service.SvcRequests, fun _ ->
            let stale = not service.SvcLive || service.SvcBusy
            hvDiskServicePump service
            if stale || not service.SvcLive then 1
            elif service.SvcOmitted then
                service.SvcOmitted <- false
                1
            else 0)

// Boot composition only. The one-shot scan port establishes publication of
// the boot storage catalog. Never transfer either the catalog or a partition
// descriptor to a VMM. -1 is no setting, -2 is an invalid setting.
let hvDiskNeedsScan (first, second, cowBase) = first > 0 || second > 0 || cowBase > 0

let private hvDiskFind label =
    let p = msgPayloadK label
    let len = kRd8 p 0<bytes>
    let mutable found = -1
    let mutable pi = 0
    while pi < partCount && found <> -2 && not (kIsNull partNames) do
        let name = kAdd partNames (pi * 64<bytes>)
        let mutable same = kRd8 name (len * 1<bytes>) = 0
        let mutable j = 0
        while j < len && same do
            same <- kRd8 name (j * 1<bytes>) = kRd8 p ((1 + j) * 1<bytes>)
            j <- j + 1
        if same then found <- if found < 0 then pi else -2
        pi <- pi + 1
    found

let private hvDiskBacking pi writable =
    if pi = -1 then Some None
    elif partKind pi <> PART_VM then None
    else
        match bdevPartition pi with
        | Some backing when bdevPartitionBlockBytes backing = HV_DISK_SECTOR ->
            match bdevPartitionSlice backing 0L (bdevPartitionBlocks backing) writable with
            | Some view -> Some (Some view)
            | None -> None
        | _ -> None

let private hvDiskOverlap a b =
    a >= 0 && b >= 0 && partDev a = partDev b &&
    partStart64 a < partStart64 b + partLen64 b && partStart64 b < partStart64 a + partLen64 a

let hvDiskReleaseLabels (first, second, cowBase) =
    if first > 0 then msgRelease first
    if second > 0 then msgRelease second
    if cowBase > 0 then msgRelease cowBase

let hvDiskResolveBoot ((first, second, cowBase) as labels) (scan: RecvEndpoint) =
    let result =
        if first = -2 || second = -2 || cowBase = -2 then None
        elif cowBase > 0 && (first < 0 || second < 0) then
            putS "[HV] COW requires a shared base and two explicit overlays\n"
            None
        elif first = -1 && second = -1 then Some { First = None; Second = None }
        elif scan = 0L<recvendpoint> || syncUntil (endpointRecvEvent scan) (deadlineInMs 10000L<ms>) <> 1 then
            putS "[HV] requested guest disk not found\n"
            None
        else
            let a = if first > 0 then hvDiskFind first else -1
            let b = if second > 0 then hvDiskFind second else -1
            let c = if cowBase > 0 then hvDiskFind cowBase else -1
            if a = -2 || b = -2 || c = -2 then
                putS "[HV] ambiguous guest disk label\n"
                None
            elif (first > 0 && a < 0) || (second > 0 && b < 0) || (cowBase > 0 && c < 0) then
                putS "[HV] requested guest disk not found\n"
                None
            elif hvDiskOverlap a b || hvDiskOverlap a c || hvDiskOverlap b c then
                putS "[HV] guest disk partitions overlap\n"
                None
            else
                match hvDiskBacking a true, hvDiskBacking b true, hvDiskBacking c false with
                | Some one, Some two, Some None ->
                    Some { First = Option.map Direct one; Second = Option.map Direct two }
                | Some (Some one), Some (Some two), Some (Some baseView) ->
                    Some { First = Some (CowView (baseView, one)); Second = Some (CowView (baseView, two)) }
                | _ ->
                    putS "[HV] guest disk requires 512-byte FSCVM partitions and writable guest backing\n"
                    None
    if scan <> 0L<recvendpoint> then endpointCloseRecv scan |> ignore
    hvDiskReleaseLabels labels
    result

let private hvConsoleLabelValid label =
    if label <= 0 then false
    else
        let p = msgPayloadK label
        if kIsNull p then false
        else
            let len = kRd8 p 0<bytes>
            len > 0 && len <= 36

// An absent exclusion grants nothing. One that is invalid or ambiguous could
// name any partition, so it refuses the console disk rather than being skipped.
let private hvConsoleExcluded label pi =
    if label = -1 then false
    elif not (hvConsoleLabelValid label) then true
    else
        let other = hvDiskFind label
        other = -2 || other = pi

// The table names every partition, not just guest disks. An entry whose extent
// is not valid on the same device cannot be shown to be disjoint.
let private hvConsoleOverlaps pi =
    let mutable overlaps = false
    let mutable i = 0
    while i < partCount && not overlaps do
        if i <> pi && partDev i = partDev pi then
            overlaps <- Option.isNone (bdevPartition i) || hvDiskOverlap pi i
        i <- i + 1
    overlaps

/// Resolve the console guest's own disk: one writable 512-byte FSCVM partition
/// that no exclusion label selects. Waits up to 10 s for the storage scan, so
/// call it from a process. The caller owns every label, and all of them must
/// stay allocated during the call; hvDiskResolveBoot releases those it is given.
/// The grant goes to hvDiskOpen only, so a VMM never receives a partition.
let hvConsoleDisk (label: int) ((first, second, cowBase): int * int * int) : HvDiskGrant option =
    if not (hvConsoleLabelValid label) then
        putS "[VM] invalid disk label\n"
        None
    elif not (partWaitScan (deadlineInMs 10000L<ms>)) then
        putS "[VM] storage scan did not finish\n"
        None
    else
        cpuMfence ()
        let pi = hvDiskFind label
        if pi = -2 then
            putS "[VM] ambiguous disk label\n"
            None
        elif pi < 0 then
            putS "[VM] requested disk not found\n"
            None
        elif hvConsoleExcluded first pi || hvConsoleExcluded second pi || hvConsoleExcluded cowBase pi then
            putS "[VM] disk conflicts with another guest grant\n"
            None
        // A full table may have dropped a partition that overlaps this one.
        elif partCount >= partMax || hvConsoleOverlaps pi then
            putS "[VM] disk overlaps another partition\n"
            None
        else
            match hvDiskBacking pi true with
            | Some (Some view) -> Some (Direct view)
            | _ ->
                putS "[VM] disk requires a writable 512-byte FSCVM partition\n"
                None

/// Exact capacity in 512-byte sectors of a direct grant, 0 for any other kind.
let hvConsoleSectors (grant: HvDiskGrant) : int64 =
    match grant with
    | Direct backing -> bdevPartitionBlocks backing
    | CowView _ | Prebound _ -> 0L

/// Resolve one FSCVM partition of a read-only device, by its exact label, as a read-only
/// view. Refused if any exclusion names it, or cannot be told apart. Waits up to 10 s for
/// the storage scan, so call it from a process. The view is for that process alone: a
/// guest or worker must only ever get I/O which that process serves.
let hvReadOnlyPartition (label: string) (exclusions: string[]) : BdevPartition option =
    let find (text: string) =
        let mutable found = -1
        // An unnamed partition has an empty name, which must not match.
        if text.Length < 1 || text.Length > 36 then found <- -2
        elif not (kIsNull partNames) then
            for i = 0 to partCount - 1 do
                let name = kAdd partNames (i * 64<bytes>)
                let mutable same = kRd8 name (text.Length * 1<bytes>) = 0
                let mutable j = 0
                while same && j < text.Length do
                    same <- kRd8 name (j * 1<bytes>) = int text.[j]
                    j <- j + 1
                if same then found <- if found = -1 then i else -2
        found
    let refuse (reason: string) : BdevPartition option =
        putS "[HV] read-only partition refused: "; putS reason; nl ()
        None
    if not (label.StartsWith("FSCVM-")) || label.Length = 6 then refuse "invalid label"
    elif not (partWaitScan (deadlineInMs 10000L<ms>)) then refuse "storage scan did not finish"
    else
        cpuMfence ()
        let pi = find label
        let mutable excluded = false
        for i = 0 to exclusions.Length - 1 do
            let other = find exclusions.[i]
            if other = -2 || other = pi then excluded <- true
        if pi = -2 then refuse "ambiguous label"
        elif pi < 0 then refuse "not found"
        elif excluded then refuse "conflicts with another grant"
        // A full table may have dropped a partition that overlaps this one.
        elif partCount >= partMax || hvConsoleOverlaps pi then refuse "overlaps another partition"
        // partAdd turns a PART_VM on a read-only device into PART_OTHER.
        elif (bdevFlags (partDev pi) &&& BDEV_READ_ONLY) = 0 || partWritable pi <> 0 || partKind pi <> PART_OTHER then
            refuse "the device is not read-only"
        else
            match bdevPartition pi with
            | Some backing when bdevPartitionBlockBytes backing = HV_DISK_SECTOR ->
                bdevPartitionSlice backing 0L (bdevPartitionBlocks backing) false
            | _ -> refuse "not 512-byte sectors"

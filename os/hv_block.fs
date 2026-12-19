[<AutoOpen>]
module HvBlock

// Dedicated 512-byte block connection. The composer owns revocation and
// provider lifetime. The client can only send I/O and receive its own status;
// it cannot open another volume or nominate a reply endpoint.
type HvDiskPort = private {
    Request: SendEndpoint
    Reply: RecvEndpoint
    Capacity: int64
}

type HvDiskLease = private {
    Port: HvDiskPort
    RequestCtl: EndpointCtl
    ReplyCtl: EndpointCtl
    Provider: ProcIdentity
}

// Only boot composition can mint these. The shared base is an attenuated
// read-only slice; each overlay is writable and disjoint from both peers.
type HvDiskGrant =
    private
    | Direct of BdevPartition
    | CowView of baseView: BdevPartition * overlay: BdevPartition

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

let hvDiskMove (port: HvDiskPort) identity keepTransfer =
    let tx = endpointMoveSend port.Request identity keepTransfer
    let rx = endpointMoveRecv port.Reply identity keepTransfer
    if tx = 0L<sendendpoint> || rx = 0L<recvendpoint> then None
    else Some { port with Request = tx; Reply = rx }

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
    else syncUntil (endpointRecvEvent port.Reply) deadlineNever = 0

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
        ringFree reply

let private hvDiskRetire reqCtl respCtl provider =
    endpointRevoke reqCtl |> ignore
    endpointRevoke respCtl |> ignore
    let deadline = deadlineInMs 5000L<ms>
    while not (rtProcRetired provider) && not (deadlinePassed deadline) do
        syncUntil Never (deadlineEarliest deadline (deadlineInMs 1L<ms>)) |> ignore
    rtProcRetired provider

let hvDiskOpen (grant: HvDiskGrant) =
    let struct (reqCtl, reqTx, reqRx) = endpointCreate 8
    let struct (respCtl, respTx, respRx) = endpointCreate 2
    let provider =
        if reqCtl = 0L<endpointctl> || respCtl = 0L<endpointctl> then 0L<procidentity>
        else
            let heap = match grant with Direct _ -> 262144L<bytes> | CowView _ -> 1048576L<bytes>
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
            let port = { Request = reqTx; Reply = respRx; Capacity = capacity }
            Some { Port = port; RequestCtl = reqCtl; ReplyCtl = respCtl; Provider = provider }

let hvDiskClose (lease: HvDiskLease) =
    hvDiskRetire lease.RequestCtl lease.ReplyCtl lease.Provider

// Only boot composition has a grant, never a disk client. Call this before
// opening a view or after hvDiskClose has confirmed provider retirement.
let hvDiskRollback (grant: HvDiskGrant) =
    match grant with
    | Direct _ -> false
    | CowView (baseView, overlay) ->
        let reply = ringCreate 16
        if reply = 0 then false
        else
            let ok = hvDiskWithCow baseView overlay reply Cow.rollback
            ringFree reply
            ok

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

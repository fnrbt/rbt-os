module DirectVirgl

open System
open System.Collections.Generic
open Rbt.Stdlib
open Rbt.Gpu.DirectContext
open Rbt.Gpu.Render
open Rbt.Gpu.Frontends

// Direct in-process Hypervisor VirGL execution over shared-.text `Rbt.Gpu`.
//
// Eliminates BOTH obsolete ring-3 VirGL and GPU proxy worker ELFs + brokers.
// Runs `Rbt.Gpu.Frontends.VirglWorker.Worker` -> `Rbt.Gpu.Render.Service.Session`
// -> `VirglDevice` -> `VirtioHost` directly inside the `hv-gpu` process's isolated
// heap, with zero IPC serialization hops and zero worker processes.
//
// Preserves:
//   - strict kernel/endpoint capability revocation across process boundaries
//   - full `HvGpuVirgl` command validation & monotonic `r.RenderSeq` swapchain ordering
//   - zero-copy host image leases (`vgpuTakeImage` + `vgpuImageFits`) for Wayland export

let private maxLeases = 128
let private startupLimit = 5000L<ms>
let private ringWords = 4
let private maxLiveBytes = 1073741824UL

module private DirectVirglProf =
    let mutable exchUs = 0L
    let mutable pushUs = 0L
    let mutable pushN = 0
    let mutable exchN = 0
    let mutable subN = 0
    let mutable wrN = 0
    let mutable presN = 0
    let addPush (dt: int64) =
        pushUs <- pushUs + dt
        pushN <- pushN + 1
    let recordExchange (op: int) (dt: int64) =
        exchUs <- exchUs + dt
        exchN <- exchN + 1
        if op = 4 then subN <- subN + 1
        elif op = 3 || op = 12 then wrN <- wrN + 1
        elif op = 8 then presN <- presN + 1
        if presN >= 120 then
            let feUs = exchUs - pushUs
            putS "[PROF-DVIRGL] pres="; putd presN
            putS " exchN="; putd exchN
            putS " sub="; putd subN
            putS " wr="; putd wrN
            putS " pushN="; putd pushN
            putS " exch_ms="; putd (int (exchUs / 1000L))
            putS " fe_ms="; putd (int (feUs / 1000L))
            putS " push_ms="; putd (int (pushUs / 1000L))
            nl ()
            exchUs <- 0L; pushUs <- 0L; pushN <- 0; exchN <- 0; subN <- 0; wrN <- 0; presN <- 0

/// Cross-process capability port granting direct in-process VirGL execution.
/// Holds only revocation endpoints and verified profile bits (no closures).
type Port = private {
    RevokeRx: RecvEndpoint
    RevokeTx: SendEndpoint
    RevokeCtl: EndpointCtl
    mutable Profile: int
    mutable Closed: bool
}

/// Active direct in-process VirGL execution session owned strictly by `hv-gpu`.
type Session = private {
    Ctrl: GpuDriverControl
    Cap: GpuContextCap
    Profile: int
    Worker: VirglWorker.Worker
    Leases: int[]
    LeaseIds: uint32[]
    mutable Retired: bool
}

let private isRevoked (port: Port) : bool =
    if port.Closed then true
    else evtReady (EndpointReadable port.RevokeRx)

let private disconnect (port: Port) : unit =
    if not port.Closed then
        port.Closed <- true
        endpointCloseRecv port.RevokeRx |> ignore

/// Create a direct VirGL capability port for an opted-in VM appliance.
/// Requires no worker ELF and spawns zero extra processes.
let create () : Port option =
    let struct (ctl, tx, rx) = endpointCreate ringWords
    if int64 ctl = 0L then None
    else
        // Profile bits: 1 = stencil, 2 = 24 descriptors, 4 = paired scoped shader translator.
        Some { RevokeRx = rx; RevokeTx = tx; RevokeCtl = ctl; Profile = 7; Closed = false }

let close (port: Port) : unit = disconnect port

let revoke (port: Port) : unit =
    disconnect port
    if int64 port.RevokeTx <> 0L then endpointCloseSend port.RevokeTx |> ignore
    endpointRevoke port.RevokeCtl |> ignore

let ready (port: Port) : bool =
    if isRevoked port then
        disconnect port
        false
    else vgpuIsVirglReady ()

let acceleratedProfile (port: Port) : int =
    if ready port then port.Profile else -1

let awaitServingOrCancel (port: Port) (cancel: RecvEndpoint) : bool =
    let cancelled () = evtReady (EndpointReadable cancel)
    let deadline = deadlineInMs startupLimit
    while not (cancelled ()) && not (isRevoked port) && not (vgpuIsVirglReady ()) && not (deadlinePassed deadline) do
        let ev = Choose (EndpointReadable cancel, EndpointReadable port.RevokeRx)
        syncUntil ev (deadlineInMs 20L<ms>) |> ignore
    if not (cancelled ()) && ready port then true
    else
        disconnect port
        false

let move (child: ProcIdentity) (onward: bool) (port: Port) : Port option =
    if isRevoked port then None
    else
        let rx = endpointMoveRecv port.RevokeRx child onward
        if int64 rx <> 0L then
            let moved =
                { RevokeRx = rx
                  RevokeTx = 0L<sendendpoint>
                  RevokeCtl = port.RevokeCtl
                  Profile = port.Profile
                  Closed = false }
            port.Closed <- true
            Some moved
        else None

// ---- Direct in-process session inside `hv-gpu` ------------------------------

let private clearLeases (leases: int[]) : unit =
    for i = 0 to leases.Length - 1 do
        if leases.[i] > 0 then
            bufRelease leases.[i]
            leases.[i] <- 0
    vgpuReapImages ()

/// Open a direct in-process VirGL session inside `hv-gpu`'s own isolated heap.
/// Verifies hardware stencil support directly on the lane's `VirglDevice`.
let openSession (port: Port) : Session option =
    if not (ready port) then None
    else
        let ctrl = GpuDriverControl()
        let cap = ctrl.AllocContext("hv-virgl-direct", 8192)
        let leases = Array.zeroCreate<int> maxLeases
        let leaseIds = Array.zeroCreate<uint32> maxLeases
        let nextLeaseRef = [| 1u |]
        let profileRef = [| 6 |] // bit 1 (24 descs) + bit 2 (scoped shaders); bit 0 added if stencil passes

        // Probe stencil once on a fresh VirglDevice to establish the verified profile.
        let probed =
            match DirectGpuHost.createDirectVirglDevice () with
            | None -> false
            | Some vh ->
                try
                    let stencil = Rbt.Gpu.Virgl.StencilProbe.verify (vh.Device :> Rbt.Gpu.Device.IGpuDevice)
                    if stencil then profileRef.[0] <- 7
                    true
                with _ -> false
                |> fun ok ->
                    DirectGpuHost.closeDirectVirglDevice vh
                    ok

        if not probed then
            ctrl.RevokeContext cap
            None
        else
            let verifiedProfile = profileRef.[0]
            port.Profile <- verifiedProfile

            let openLane (_epoch: uint32) (_ctx: uint32) : Result<VirglWorker.Lane, string> =
                match DirectGpuHost.createDirectVirglDevice () with
                | None -> Error "direct VirGL device unavailable"
                | Some vh ->
                    try
                        let exportImage (texture: Rbt.Gpu.Device.GpuTexture) (_: Rbt.Gpu.Device.TextureDescriptor) (_: uint64) : Result<uint64, string> =
                            try Ok (uint64 (vh.Device.ExportImage texture))
                            with ex -> Error ex.Message
                        let svc =
                            new Service.Session(
                                vh.Device,
                                Some exportImage,
                                decodeDxbc = DirectDxbc.decode,
                                decodeSpirV = DirectSpirV.decode,
                                maxLiveBytes = maxLiveBytes)
                        let compCap = 256
                        let compSerials = Array.zeroCreate<uint64> compCap
                        let compOutputs = Array.create compCap Service.Output.Done
                        let compState = [| 0; 0 |] // [0] = head, [1] = count
                        let enqueueComp (ser: uint64) (out: Service.Output) : bool =
                            if compState.[1] >= compCap then false
                            else
                                let idx = (compState.[0] + compState.[1]) % compCap
                                compSerials.[idx] <- ser
                                compOutputs.[idx] <- out
                                compState.[1] <- compState.[1] + 1
                                true
                        let closed = [| false |]
                        let virglProfile : Rbt.Gpu.Frontends.Virgl.Profile =
                            { Stencil = (verifiedProfile &&& 1) <> 0
                              ExtendedDescriptors = (verifiedProfile &&& 2) <> 0 }

                        let allocLease (imgBuf: int) : uint32 =
                            let mutable slot = -1
                            let mutable i = 0
                            while i < maxLeases && slot < 0 do
                                if leases.[i] = 0 then slot <- i
                                i <- i + 1
                            if slot < 0 then 0u
                            else
                                let id = nextLeaseRef.[0]
                                nextLeaseRef.[0] <- if id >= 0x7FFFFFFEu then 1u else id + 1u
                                leases.[slot] <- imgBuf
                                leaseIds.[slot] <- id
                                id

                        let releaseLease (id: uint32) : unit =
                            for i = 0 to maxLeases - 1 do
                                if leaseIds.[i] = id && leases.[i] > 0 then
                                    bufRelease leases.[i]
                                    leases.[i] <- 0
                                    leaseIds.[i] <- 0u
                            vgpuReapImages ()

                        let mutable profPushUs = 0L
                        let mutable profPushN = 0
                        let push (serial: uint64) (frame: byte[]) : Result<unit, string> =
                            if closed.[0] then Error "direct VirGL lane is closed"
                            elif not (vgpuIsVirglReady ()) then Error "host VirGL unavailable"
                            elif compState.[1] >= compCap then Error Protocol.QueueFull
                            else
                                let pt0 = nowUs ()
                                let res = svc.SubmitWithExtent(serial, frame, frame.Length)
                                let pdt = int64 (nowUs () - pt0)
                                profPushUs <- profPushUs + pdt
                                profPushN <- profPushN + 1
                                DirectVirglProf.addPush pdt
                                match res with
                                | Error e -> Error e
                                | Ok (struct (Service.Output.Done, _, _)) ->
                                    if enqueueComp serial Service.Output.Done then Ok ()
                                    else Error "direct VirGL completion queue full"
                                | Ok (struct (Service.Output.Bytes data, w, h)) ->
                                    if w <> 0u || h <> 0u then Error "direct VirGL unexpected presented readback"
                                    elif enqueueComp serial (Service.Output.Bytes data) then Ok ()
                                    else Error "direct VirGL completion queue full"
                                | Ok (struct (Service.Output.Image ticket, _, _)) ->
                                    let imgBuf = vgpuTakeImage vh.Seam (int ticket)
                                    if imgBuf <= 0 then Error "direct VirGL image ticket redemption failed"
                                    else
                                        let leaseId = allocLease imgBuf
                                        if leaseId = 0u then
                                            bufRelease imgBuf
                                            Error "direct VirGL lease table full"
                                        elif enqueueComp serial (Service.Output.Image (uint64 leaseId)) then Ok ()
                                        else
                                            releaseLease leaseId
                                            Error "direct VirGL completion queue full"

                        let wait (serial: uint64) (_timeoutNs: uint64) : Result<Service.Output, string> option =
                            if compState.[1] = 0 then Some (Error "no completion pending")
                            else
                                let head = compState.[0]
                                let next = compSerials.[head]
                                let output = compOutputs.[head]
                                if next <> serial then Some (Error "mismatched completion serial")
                                else
                                    compOutputs.[head] <- Service.Output.Done
                                    compState.[0] <- (head + 1) % compCap
                                    compState.[1] <- compState.[1] - 1
                                    Some (Ok output)

                        let close () =
                            if not closed.[0] then
                                closed.[0] <- true
                                compState.[0] <- 0
                                compState.[1] <- 0
                                for i = 0 to maxLeases - 1 do
                                    if leases.[i] > 0 then
                                        bufRelease leases.[i]
                                        leases.[i] <- 0
                                        leaseIds.[i] <- 0u
                                try svc.Close() with _ -> ()
                                DirectGpuHost.closeDirectVirglDevice vh
                                vgpuReapImages ()

                        Ok { Backend = 2u
                             Profile = virglProfile
                             Push = push
                             Wait = wait
                             Release = releaseLease
                             Close = close }
                    with ex ->
                        DirectGpuHost.closeDirectVirglDevice vh
                        Error ex.Message

            let worker = new VirglWorker.Worker(openLane)
            putS "[DIRECT-VIRGL] in-process Rbt.Gpu VirGL session ready profile="; putd verifiedProfile; nl ()
            Some { Ctrl = ctrl
                   Cap = cap
                   Profile = verifiedProfile
                   Worker = worker
                   Leases = leases
                   LeaseIds = leaseIds
                   Retired = false }

let sessionProfile (s: Session) : int = s.Profile

let retireSession (s: Session) : unit =
    if not s.Retired then
        s.Retired <- true
        try s.Worker.Close() with _ -> ()
        clearLeases s.Leases
        s.Ctrl.RevokeContext s.Cap

let mutable private rejectLogCount = 0

/// Execute one VirGL control/submit/present request directly in-process (zero IPC).
let exchange (port: Port) (s: Session) (request: byte[]) : byte[] option =
    if s.Retired || not (ready port) then
        retireSession s
        None
    else
        try
            let t0 = nowUs ()
            let op = if request.Length >= 8 then int request.[4] else -1
            let reply = s.Worker.Handle(request)
            let dt = int64 (nowUs () - t0)
            DirectVirglProf.recordExchange op dt
            let rej = s.Worker.LastReject
            if rej.Length > 0 && rejectLogCount < 24 then
                rejectLogCount <- rejectLogCount + 1
                putS "[DIRECT-VIRGL] reject: "; putS rej; nl ()
            Some reply
        with _ ->
            retireSession s
            None

/// Return a retained reference to a leased zero-copy host image buffer, or 0 if not live.
let image (port: Port) (s: Session) (lease: uint32) : int =
    if lease = 0u || s.Retired || not (ready port) then 0
    else
        let mutable found = 0
        let mutable i = 0
        while i < s.Leases.Length && found = 0 do
            if s.LeaseIds.[i] = lease && s.Leases.[i] > 0 then
                found <- s.Leases.[i]
            i <- i + 1
        if found > 0 then
            bufRetain found
            found
        else 0

// ---- Direct in-process VenusHost (`VIRTIO_GPU_CAPSET_VENUS = 4`) ------------

let private venusBlobOfMemRegion (blobId: uint64) (resId: uint32) (region: MemRegionCap.MemRegionCap) : Rbt.Gpu.Frontends.VenusHost.VenusBlobBacking =
    { BlobId = blobId
      ResourceId = resId
      Size = uint64 region.Length
      Read = fun off dst dstOff len ->
          match MemRegionCap.readBytes region (int64 off) dst dstOff len with
          | MemRegionCap.MemResult.Ok () -> true
          | MemRegionCap.MemResult.Err _ -> false
      Write = fun off src srcOff len ->
          match MemRegionCap.writeBytes region (int64 off) src srcOff len with
          | MemRegionCap.MemResult.Ok () -> true
          | MemRegionCap.MemResult.Err _ -> false }

/// Open a direct in-process `Rbt.Gpu.Frontends.VenusHost.VenusHostContext` running
/// on shared-.text `Rbt.Gpu` inside `hv-gpu`'s private Cheney heap (0 proxy workers,
/// 0 VirGL submissions). Returns `(submitHook, closeFn)` for `HvGpuVenus.createGpuState`.
let createVenusSubmitHook () : (HvGpuVenus.VenusSubmitHook * (unit -> unit)) option =
    match Rbt.Gpu.Software.SoftwareDevice.create () with
    | Error _ -> None
    | Ok swDev ->
        let host = new Rbt.Gpu.Frontends.VenusHost.VenusHostContext(swDev)
        let closed = [| false |]
        let hook : HvGpuVenus.VenusSubmitHook =
            fun _ctxId payload resolveByRes resolveByBlob ->
                if closed.[0] then Result.Error "venus_host_closed"
                else
                    host.SetBlobResolver(Some (fun blobId resId ->
                        let regOpt =
                            if resId <> 0u then resolveByRes resId
                            else None
                        let resolved =
                            match regOpt with
                            | Some r -> Some r
                            | None -> if blobId <> 0UL then resolveByBlob blobId else None
                        match resolved with
                        | Some reg -> Some (venusBlobOfMemRegion blobId resId reg)
                        | None -> None))
                    host.MarkBlobsDirty()
                    match host.ExecuteStream payload with
                    | Ok report ->
                        if report.SubmitsExecuted > 0 then
                            putS "[HV-VENUS] host executed pkts="; putd report.PacketsProcessed
                            putS " submits="; putd report.SubmitsExecuted
                            putS " spirv="; putd host.Stats.SpirVModulesDecoded
                            putS " dispatches="; putd (int host.Stats.DispatchesExecuted)
                            putS " draws="; putd (int host.Stats.DrawsExecuted)
                            putS " blobs="; putd host.Stats.BlobsImported
                            nl ()
                        Result.Ok report.PacketsProcessed
                    | Error msg ->
                        putS "[HV-VENUS] host execute error: "; putS msg; nl ()
                        Result.Error msg
        let closeFn () =
            if not closed.[0] then
                closed.[0] <- true
                host.SetBlobResolver None
                host.Close()
        Some (hook, closeFn)

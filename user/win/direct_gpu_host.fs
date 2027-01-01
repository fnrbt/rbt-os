module DirectGpuHost

open System
open System.Collections.Generic
open Rbt.Stdlib
open Rbt.Gpu.DirectContext
open Rbt.Gpu.Virgl
open Rbt.Gpu.VirglGpu1
open Rbt.Gpu.Render

// Direct shared-.text Rbt.Gpu render host for RBT-OS.
//
// Replaces the obsolete ring-3 NativeAOT GPU proxy ELF completely:
// every Render/1 lane executes directly in-process using the shared immutable `.text`
// of `Rbt.Gpu` (`DirectGpuContext`, `Render.Service.Session`, `VirglDevice` backed
// directly by `VirtioHost`, and `SoftwareDevice`), with per-lane isolated
// `GpuContextCap` and `RenderTable` state.
//
// Authority never comes from code: each lane holds only its own kernel-enforced
// `RenderTable`, `GpuContextCap`, and endpoint pair.

let maxLanes = 8
let private fixedLanes = 2
let private maxLiveBytes = 1073741824UL
let private maxReadback = 64 * 1024 * 1024

// Optional signed pure-code Rbt.Gpu.rbo validation on installed desktop boot.
let private provisionTag = 1
let private provisionRingWords = 8
let private maxRboImage = 64 * 1024 * 1024
let private rboMagic0 = 0x41544252 // "RBTA" (RBTAOTM1)
let private rboMagic1 = 0x314D544F // "OTM1"

// ---- Direct VirtIO-GPU Gpu1Transport (0 PAL syscalls, 0 SHM proxy, 0 ELFs) --

let private unpackDescriptors (descriptors: uint32[]) : RenderUser3dResource[] =
    let count = descriptors.Length / 9
    let out = Array.zeroCreate<RenderUser3dResource> count
    for i = 0 to count - 1 do
        let p = i * 9
        out.[i] <-
            { ClientResId = int descriptors.[p]
              Target = int descriptors.[p + 1]
              Format = int descriptors.[p + 2]
              Bind = int descriptors.[p + 3]
              Width = int descriptors.[p + 4]
              Height = int descriptors.[p + 5]
              ByteSize = int descriptors.[p + 6]
              UploadOffset = int descriptors.[p + 7]
              UploadBytes = int descriptors.[p + 8] }
    out

let private packUploadsSlice (uploads: byte[][]) (uploadOffs: int[]) (uploadLens: int[]) : int =
    let mutable total = 0
    for i = 0 to uploads.Length - 1 do
        total <- total + uploadLens.[i]
    if total = 0 then 0
    else
        let h = bufAllocTry total
        if h <= 0 then -1
        else
            let mutable off = 0
            let mutable ok = true
            for i = 0 to uploads.Length - 1 do
                let u = uploads.[i]
                let uBase = uploadOffs.[i]
                let uLen = uploadLens.[i]
                let mutable copied = 0
                while ok && copied < uLen do
                    let chunk = min (uLen - copied) (bufSpan h (off + copied))
                    let dst = if chunk > 0 then bufAtPtr h (off + copied) chunk else kptrNull
                    if kIsNull dst then ok <- false
                    else
                        kCopyArrayBytes dst u (uBase + copied) chunk
                        copied <- copied + chunk
                off <- off + uLen
            if ok then h
            else
                bufRelease h
                -1

let private copyBufToBytes (h: int) (dst: byte[]) : bool =
    let mutable off = 0
    let mutable ok = true
    while ok && off < dst.Length do
        let chunk = min (dst.Length - off) (bufSpan h off)
        let src = if chunk > 0 then bufAtPtr h off chunk else kptrNull
        if kIsNull src then ok <- false
        else
            let part = Rt.bytesCopyOut src (chunk * 1<bytes>)
            Array.blit part 0 dst off chunk
            off <- off + chunk
    ok

let private copyBytesToBuf (src: byte[]) : int =
    if src.Length <= 0 || src.Length > maxReadback then 0
    else
        let h = bufAllocTry src.Length
        if h <= 0 then 0
        else
            let mutable off = 0
            let mutable ok = true
            while ok && off < src.Length do
                let chunk = min (src.Length - off) (bufSpan h off)
                let dst = if chunk > 0 then bufAtPtr h off chunk else kptrNull
                if kIsNull dst then ok <- false
                else
                    kCopyArrayBytes dst src off chunk
                    off <- off + chunk
            if ok then h
            else
                bufRelease h
                0

let private u32ToI32N (words: uint32[]) (n: int) : int[] =
    let out = Array.zeroCreate<int> n
    for i = 0 to n - 1 do out.[i] <- int words.[i]
    out

/// Direct in-process VirtIO-GPU VirGL device backed straight by `VirtioHost`
/// (`vgpuSubmitImageFor`, `vgpuSubmitUser3dFor`, `vgpuReleaseTexture`, `vgpuTakeImage`).
type DirectVirglHandle =
    { Seam: RenderTable
      Transport: Gpu1Transport
      Device: VirglDevice
      mutable Closed: bool }

let mutable private profEnvCount = 0
let mutable private profEnvUs = 0L
let mutable private profPackUs = 0L
let mutable private profVgpuUs = 0L
let mutable private profSub3dN = 0
let mutable private profGcBase = 0

let createDirectVirglDevice () : DirectVirglHandle option =
    if not (vgpuIsVirglReady ()) then None
    else
        let seam = renderTableCreate 1
        if renderGrantCache seam 0 <> RENDER_OK || renderGrantContext seam 0 <> RENDER_OK then
            None
        else
            let submitSlice (descriptors: uint32[]) (commands: uint32[]) (cmdLen: int) (uploads: byte[][]) (uploadOffs: int[]) (uploadLens: int[]) (index: int) (readback: byte[]) : int =
                let t0 = int64 (nowUs ())
                let res = unpackDescriptors descriptors
                let cmds = u32ToI32N commands cmdLen
                let upBuf = packUploadsSlice uploads uploadOffs uploadLens
                let t1 = int64 (nowUs ())
                profPackUs <- profPackUs + (t1 - t0)
                profSub3dN <- profSub3dN + 1
                if upBuf < 0 then RENDER_ERR_BAD_BOUNDS
                elif readback.Length > 0 then
                    let rbBuf = bufAllocTry readback.Length
                    if rbBuf <= 0 then
                        if upBuf > 0 then bufRelease upBuf
                        RENDER_ERR_BAD_BOUNDS
                    else
                        try
                            let rc = vgpuSubmitUser3dFor seam 0 res cmds upBuf rbBuf index
                            profVgpuUs <- profVgpuUs + (int64 (nowUs ()) - t1)
                            if rc <> RENDER_OK then rc
                            elif not (copyBufToBytes rbBuf readback) then RENDER_ERR_BAD_BOUNDS
                            else RENDER_OK
                        finally
                            if upBuf > 0 then bufRelease upBuf
                            bufRelease rbBuf
                else
                    try
                        let rc =
                            if index >= 0 then vgpuSubmitImageFor seam res cmds upBuf index
                            else vgpuSubmitUser3dFor seam 0 res cmds upBuf 0 -1
                        profVgpuUs <- profVgpuUs + (int64 (nowUs ()) - t1)
                        rc
                    finally
                        if upBuf > 0 then bufRelease upBuf
            let submit (descriptors: uint32[]) (commands: uint32[]) (uploads: byte[][]) (index: int) (readback: byte[]) : int =
                let offs = Array.zeroCreate<int> uploads.Length
                let lens = Array.init uploads.Length (fun i -> uploads.[i].Length)
                submitSlice descriptors commands commands.Length uploads offs lens index readback
            let releaseTex (key: uint32) : int = vgpuReleaseTexture seam (int key)
            let transport = Gpu1Transport.CreateDirect(submit, releaseTex, true)
            transport.SetSliceSubmit(submitSlice)
            let device =
                VirglDevice.CreateDirect(
                    transport,
                    Some (transport :> IVirglImageTransport),
                    Some (transport :> IVirglLayerTransport),
                    Some (transport :> IVirglGeometryTransport))
            device.SetSliceExtension(Some (transport :> IVirglSliceTransport))
            Some { Seam = seam; Transport = transport; Device = device; Closed = false }

let closeDirectVirglDevice (h: DirectVirglHandle) : unit =
    if not h.Closed then
        h.Closed <- true
        try h.Device.Close() with _ -> ()
        vgpuDropImages h.Seam

/// Open a direct in-process `Service.Session` on either VirtIO-GPU VirGL (when ready)
/// or `SoftwareDevice`. Pure F#, zero proxy process, zero ELF.
type DirectRenderSession =
    { Session: Service.Session
      Virgl: DirectVirglHandle option
      Cap: GpuContextCap
      Backend: int // 1 = software, 2 = virgl
      mutable Closed: bool }

let openDirectSession (ctrl: GpuDriverControl) (label: string) (requireVirgl: bool) : DirectRenderSession option =
    let cap = ctrl.AllocContext(label, 4096)
#if ARM64
    let metalOpt = if PvgMetal.isReady () then PvgMetal.createDevice () else None
    match metalOpt with
    | Some pvgDev ->
        try
            let session =
                new Service.Session(
                    pvgDev,
                    Option.None,
                    decodeDxbc = DirectDxbc.decode,
                    decodeSpirV = DirectSpirV.decode,
                    maxLiveBytes = maxLiveBytes)
            Some { Session = session; Virgl = None; Cap = cap; Backend = 3; Closed = false }
        with _ ->
            ctrl.RevokeContext cap
            None
    | None ->
#endif
    let virglOpt = if vgpuIsVirglReady () then createDirectVirglDevice () else None
    match virglOpt with
    | Some vh ->
        try
            let exportImage (texture: Rbt.Gpu.Device.GpuTexture) (_: Rbt.Gpu.Device.TextureDescriptor) (_: uint64) : Result<uint64, string> =
                try Ok (uint64 (vh.Device.ExportImage texture))
                with ex -> Error ex.Message
            let session =
                new Service.Session(
                    vh.Device,
                    Some exportImage,
                    decodeDxbc = DirectDxbc.decode,
                    decodeSpirV = DirectSpirV.decode,
                    maxLiveBytes = maxLiveBytes)
            session.SetSliceTransferRbt(Some (vh.Device :> Rbt.Gpu.Device.ISliceTransferRbt))
            Some { Session = session; Virgl = Some vh; Cap = cap; Backend = 2; Closed = false }
        with _ ->
            closeDirectVirglDevice vh
            ctrl.RevokeContext cap
            None
    | None when requireVirgl ->
        ctrl.RevokeContext cap
        None
    | None ->
        match Rbt.Gpu.Software.SoftwareDevice.create () with
        | Error _ ->
            ctrl.RevokeContext cap
            None
        | Ok swDev ->
            try
                let session =
                    new Service.Session(
                        swDev,
                        Option.None,
                        decodeDxbc = DirectDxbc.decode,
                        decodeSpirV = DirectSpirV.decode,
                        maxLiveBytes = maxLiveBytes)
                Some { Session = session; Virgl = None; Cap = cap; Backend = 1; Closed = false }
            with _ ->
                ctrl.RevokeContext cap
                None

let closeDirectSession (ctrl: GpuDriverControl) (ds: DirectRenderSession) : unit =
    if not ds.Closed then
        ds.Closed <- true
        try ds.Session.Close() with _ -> ()
        match ds.Virgl with
        | Some vh -> closeDirectVirglDevice vh
        | None -> ()
        ctrl.RevokeContext ds.Cap

// ---- Per-lane Render/1 server state -----------------------------------------

type private Lane =
    { Tag: uint32
      Requests: RecvEndpoint
      Replies: SendEndpoint
      ReplyWords: int
      mutable Open: bool
      mutable Spare: bool
      mutable Exported: bool
      mutable Backend: int
      mutable Serial: int
      mutable Owed: bool
      mutable Kind: int
      mutable Handle: int
      mutable Session: DirectRenderSession option }

type private Issuer =
    { Mints: RecvEndpoint
      Announce: SendEndpoint
      mutable Accepting: bool }

let private newLane index requests replies replyWords : Lane =
    { Tag = uint32 (index + 1)
      Requests = requests
      Replies = replies
      ReplyWords = replyWords
      Open = true
      Spare = false
      Exported = false
      Backend = 0
      Serial = 0
      Owed = false
      Kind = Render.failed
      Handle = 0
      Session = None }

let private spareLane index : Lane =
    let lane = newLane index 0L<recvendpoint> 0L<sendendpoint> Render.completionWords
    lane.Open <- false
    lane.Spare <- true
    lane

let private dropResult (lane: Lane) =
    if lane.Handle > 0 then bufRelease lane.Handle
    lane.Handle <- 0
    lane.Owed <- false

let private closeLaneSession (ctrl: GpuDriverControl) (lane: Lane) =
    match lane.Session with
    | Some ds ->
        closeDirectSession ctrl ds
        lane.Session <- None
    | None -> ()

let private disconnect (ctrl: GpuDriverControl) (lane: Lane) =
    closeLaneSession ctrl lane
    if lane.Open then
        lane.Open <- false
        dropResult lane
        endpointCloseSend lane.Replies |> ignore
        endpointCloseRecv lane.Requests |> ignore

let private deliver scratch (lane: Lane) =
    kWr32 scratch 0<bytes> lane.Serial
    kWr32 scratch 4<bytes> lane.Kind
    let room = endpointSendRoom lane.Replies
    let need = if lane.Handle > 0 then lane.ReplyWords else Render.completionWords
    let sent =
        if room >= 0 && room < need then 0
        else
            endpointTrySendRecordBufTo lane.Replies (endpointSenderForRecv lane.Requests)
                scratch Render.completionBytes lane.Handle
    if sent <> 0 then dropResult lane
    sent <> ENDPOINT_CLOSED

let private ensureSession (ctrl: GpuDriverControl) (lane: Lane) : DirectRenderSession option =
    match lane.Session with
    | Some ds when not ds.Closed -> Some ds
    | _ ->
        let opened = openDirectSession ctrl ("direct-render-lane-" + string lane.Tag) false
        lane.Session <- opened
        opened

let private executeEnvelope (ctrl: GpuDriverControl) (lane: Lane) (frame: byte[]) : struct (int * int) =
    match ensureSession ctrl lane with
    | None -> struct (Render.failed, 0)
    | Some ds ->
        let tEnv0 = int64 (nowUs ())
        let res = ds.Session.SubmitWithExtent(uint64 lane.Serial, frame, frame.Length)
        let dtEnv = int64 (nowUs ()) - tEnv0
        profEnvCount <- profEnvCount + 1
        profEnvUs <- profEnvUs + dtEnv
        if profEnvCount % 250 = 0 then
            let totMs = int (profEnvUs / 1000L)
            let packMs = int (profPackUs / 1000L)
            let vgpuMs = int (profVgpuUs / 1000L)
            let gpuCpuMs = totMs - packMs - vgpuMs
            let gcNow = gcCollections ()
            let gcDelta = gcNow - profGcBase
            profGcBase <- gcNow
            let tpm = if lyrTimeTscPerUs > 0L then lyrTimeTscPerUs * 1000L else 3000000L
            let decMs = int (Gpu.RbtCompat.profDecTicks / tpm)
            let planMs = int (Gpu.RbtCompat.profPlanTicks / tpm)
            let execTotMs = int (Gpu.RbtCompat.profExecTicks / tpm)
            let devSubMs = int (Gpu.RbtCompat.profDevSubTicks / tpm)
            let g1CpuMs = int ((Gpu.RbtCompat.profG1Ticks - Gpu.RbtCompat.profG1SubmitTicks) / tpm)
            let execOwnMs = execTotMs - devSubMs - int (Gpu.RbtCompat.profG1Ticks / tpm)
            let bufMs = int (Gpu.RbtCompat.profBufTicks / tpm)
            let bgMs = int (Gpu.RbtCompat.profBgTicks / tpm)
            let liveMb = int (int64 (gcLiveBytes ()) / 1048576L)
            let semiMb = int (int64 (gcSemispaceBytes ()) / 1048576L)
            putS "[DIRECT-GPU-PROF] env="; putd profEnvCount
            putS " sub3d="; putd profSub3dN
            putS " totMs="; putd totMs
            putS " rbtGpuMs="; putd gpuCpuMs
            putS " [dec="; putd decMs
            putS " plan="; putd planMs
            putS " ex="; putd execOwnMs
            putS "(buf="; putd bufMs
            putS ",bg="; putd bgMs
            putS ") dev="; putd devSubMs
            putS " g1="; putd g1CpuMs
            putS "] packMs="; putd packMs
            putS " vgpuMs="; putd vgpuMs
            putS " gc="; putd gcDelta
            putS " live="; putd liveMb
            putS "/"; putd semiMb; putS "MB"; nl ()
            Gpu.RbtCompat.profReset ()
            profEnvUs <- 0L
            profPackUs <- 0L
            profVgpuUs <- 0L
            profSub3dN <- 0
        match res with
        | Error err ->
            putS "[DIRECT-GPU] render failed lane="; putd (int lane.Tag)
            putS " serial="; putd lane.Serial
            putS " err="; putS err; nl ()
            struct (Render.failed, 0)
        | Ok (struct (output, width, height)) ->
            if ds.Backend <> lane.Backend then
                lane.Backend <- ds.Backend
                if ds.Backend = 2 then putS "[DIRECT-GPU] backend=virgl\n"
                else putS "[DIRECT-GPU] backend=software\n"
            match output with
            | Service.Output.Done -> struct (Render.completed, 0)
            | Service.Output.Image ticket ->
                match ds.Virgl with
                | Some vh ->
                    let h = vgpuTakeImage vh.Seam (int ticket)
                    if h > 0 then
                        if not lane.Exported then
                            lane.Exported <- true
                            putS "[DIRECT-GPU] first image lane="; putd (int lane.Tag)
                            putS " serial="; putd lane.Serial
                            putS " ticket="; putd (int ticket); nl ()
                        struct (Render.image, h)
                    else struct (Render.failed, 0)
                | None -> struct (Render.failed, 0)
            | Service.Output.Bytes pixels ->
                let h = copyBytesToBuf pixels
                if h > 0 then
                    if width > 0u && height > 0u then
                        bufMetaSet h 0 (int width)
                        bufMetaSet h 1 (int height)
                    struct (Render.readback, h)
                else struct (Render.failed, 0)

let private serve (ctrl: GpuDriverControl) scratch (lane: Lane) : bool =
    if lane.Owed then deliver scratch lane
    else
        let struct (tag, length, h, serial) = endpointTryRecv4 lane.Requests
        if tag <> Render.requestTag || serial <> lane.Serial + 1 then false
        else
            lane.Serial <- serial
            let grant = bufFrozenReceive lane.Requests h
            let frameOpt =
                if Render.validEnvelopeLength length && bufFrozenLength grant = length then
                    bufFrozenBytes grant length
                else None
            bufFrozenRelease grant
            match frameOpt with
            | None ->
                putS "[DIRECT-GPU] invalid request grant, closing lane="; putd (int lane.Tag)
                putS " serial="; putd serial; nl ()
                false
            | Some frame ->
                let struct (kind, handle) = executeEnvelope ctrl lane frame
                lane.Kind <- kind
                lane.Handle <- handle
                lane.Owed <- true
                deliver scratch lane

let private laneReady (lane: Lane) =
    if not lane.Open then Never
    elif lane.Owed then
        let need = if lane.Handle > 0 then lane.ReplyWords else Render.completionWords
        EndpointWritable (lane.Replies, need)
    else EndpointReadable lane.Requests

// ---- Minted lanes (Render.Factory) ------------------------------------------

let private closeIssuer (issuer: Issuer) =
    if issuer.Accepting then
        issuer.Accepting <- false
        endpointCloseRecv issuer.Mints |> ignore

let private ticketOf (token: int64) = int (token >>> 32)
let private tokenOf ring ticket = (int64 ticket <<< 32) ||| (int64 ring &&& 0xFFFFFFFFL)

let private inUse (issuer: Issuer) (lanes: Lane[]) request reply =
    let same (lane: Lane) =
        lane.Open && (ticketOf (int64 lane.Requests) = ticketOf request ||
                      ticketOf (int64 lane.Replies) = ticketOf reply)
    ticketOf request = ticketOf (int64 issuer.Mints) || Array.exists same lanes

let private admit (issuer: Issuer) (lanes: Lane[]) : bool =
    let struct (ring, ticket, replyRing, replyTicket) = endpointTryRecv4 issuer.Mints
    if ring < 0 then
        closeIssuer issuer
        false
    else
        let request = tokenOf ring ticket
        let reply = tokenOf replyRing replyTicket
        let requests = request * 1L<recvendpoint>
        let replies = reply * 1L<sendendpoint>
        let sender = endpointSenderForRecv issuer.Mints
        let valid =
            sender > 0 && not (inUse issuer lanes request reply) &&
            endpointSenderForRecv requests = sender && endpointReceiverForSend replies = sender &&
            endpointSendRoom replies = Render.completionEmptyWords
        if not valid then false
        else
            let mutable slot = 0
            while slot < lanes.Length && not lanes.[slot].Spare do slot <- slot + 1
            if slot < lanes.Length && endpointTrySend replies Render.mintAccepted = 1 then
                lanes.[slot] <- newLane slot requests replies Render.completionEmptyWords
                true
            else
                endpointCloseSend replies |> ignore
                endpointCloseRecv requests |> ignore
                false

let private nextReady (lanes: Lane[]) (issuer: Issuer) first =
    let count = lanes.Length + 1
    let mutable ready = Never
    for i = count - 1 downto 0 do
        let index = (first + i) % count
        let event =
            if index < lanes.Length then laneReady lanes.[index]
            elif issuer.Accepting then EndpointReadable issuer.Mints
            else Never
        ready <- Choose (Wrap (event, fun _ -> index), ready)
    sync ready 0

let private serveLanes (ctrl: GpuDriverControl) scratch (lanes: Lane[]) (issuer: Issuer) =
    let mutable live = 0
    for lane in lanes do
        if lane.Open then live <- live + 1
    let mutable first = 0
    while live > 0 || issuer.Accepting do
        let index = nextReady lanes issuer first
        first <- (index + 1) % (lanes.Length + 1)
        if index = lanes.Length then
            if admit issuer lanes then live <- live + 1
        else
            let lane = lanes.[index]
            if not (serve ctrl scratch lane) then
                disconnect ctrl lane
                live <- live - 1
                lane.Spare <- index >= fixedLanes

// ---- Startup & provisioning -------------------------------------------------

type private Source =
    | Direct
    | Installed of RecvEndpoint * Issuer

/// Check optional Pure-PIC `Rbt.Gpu.rbo` pure-code package if supplied by DesktopHome.
/// Pure code carries no authority; if no separate package is sent (channel closed cleanly),
/// the built-in shared-.text `Rbt.Gpu` modules serve directly.
let private awaitInstalledReady (provision: RecvEndpoint) : bool =
    sync (EndpointReadable provision) 0 |> ignore
    let struct (tag, target, h, extra) = endpointTryRecv4 provision
    let ok =
        if tag = ENDPOINT_CLOSED || tag = NOT_READY then
            // Built-in shared-.text Rbt.Gpu direct path active with no external package needed.
            true
        elif tag = provisionTag && target = 0 && h > 0 && extra = 0 then
            let image = bufFrozenReceive provision h
            let size = if image = noFrozenBuf then 0 else bufFrozenLength image
            let valid =
                if size >= 16 && size <= maxRboImage then
                    match bufFrozenBytes image 8 with
                    | Some hdr ->
                        let m0 = BitConverter.ToInt32(hdr, 0)
                        let m1 = BitConverter.ToInt32(hdr, 4)
                        m0 = rboMagic0 && m1 = rboMagic1
                    | None -> false
                else false
            if image <> noFrozenBuf then bufFrozenRelease image
            if not valid then putS "[DIRECT-GPU] invalid Rbt.Gpu.rbo header\n"
            valid
        else
            false
    endpointCloseRecv provision |> ignore
    ok

let private sendReady (lane: Lane) (last: int) : bool =
    endpointTrySend4 lane.Replies Render.readyWord0 Render.readyWord1 Render.readyWord2 last = 1

let private announce (ctrl: GpuDriverControl) (source: Source) (lanes: Lane[]) : unit =
    match source with
    | Installed (_, issuer) ->
        for lane in lanes do
            if not (sendReady lane Render.readyWord3) then disconnect ctrl lane
        if endpointTrySend issuer.Announce Render.factoryServing <> 1 then closeIssuer issuer
        endpointCloseSend issuer.Announce |> ignore
    | Direct -> ()

let private run (source, wired: Lane[]) =
    bufCapStrict ()
    gcDisableIdle ()
    let ctrl = GpuDriverControl()
    let ready =
        match source with
        | Direct -> true
        | Installed (provision, _) -> awaitInstalledReady provision
    if ready then
        let issuer : Issuer =
            match source with
            | Installed (_, issuer) -> issuer
            | Direct -> { Mints = 0L<recvendpoint>; Announce = 0L<sendendpoint>; Accepting = false }
        let lanes =
            if not issuer.Accepting then wired
            else
                let spares = Array.init (maxLanes - wired.Length) (fun i -> spareLane (wired.Length + i))
                Array.append wired spares
        let m = msgAlloc (int Render.completionBytes)
        if m > 0 then
            putS "[DIRECT-GPU] shared-.text Rbt.Gpu ready (0 proxy workers)\n"
            announce ctrl source wired
            serveLanes ctrl (msgPayloadK m) lanes issuer
            msgRelease m
        else
            putS "[DIRECT-GPU] scratch allocation failed\n"
        closeIssuer issuer
        for lane in lanes do disconnect ctrl lane
    else
        match source with
        | Installed (_, issuer) ->
            closeIssuer issuer
            endpointCloseSend issuer.Announce |> ignore
        | Direct -> ()
        for lane in wired do disconnect ctrl lane

let private wireLane announced index =
    let struct (requestCtl, submit, requests) = endpointCreate Render.requestRingWords
    let struct (resultCtl, replies, result) =
        endpointCreate (if announced then Render.installedRingWords else Render.completionRingWords)
    let lane =
        newLane index requests replies (if announced then Render.installedReplyWords else Render.completionEmptyWords)
    let port =
        if announced then Render.createInstalled submit result
        else Render.create submit result
    struct (port, lane, requestCtl, resultCtl)

let private launch (wired: struct (Render.Port * Lane * EndpointCtl * EndpointCtl)[])
                   (bind: ProcIdentity -> Source option) : bool =
    let wire child =
        let move (lane: Lane) : Lane =
            { lane with
                Requests = endpointMoveRecv lane.Requests child false
                Replies = endpointMoveSend lane.Replies child false }
        let bound : Lane[] = Array.map (fun struct (_, lane, _, _) -> move lane) wired
        let missing (lane: Lane) = int64 lane.Requests = 0L || int64 lane.Replies = 0L
        if Array.exists missing bound then None
        else
            match bind child with
            | None -> None
            | Some source -> Some (source, bound)
    // Isolated 512 MiB moving-GC heap (256 MiB semispace, voluntary idle GC disabled
    // in run() so direct-gpu never thrashes Cheney GC + rtGcTrim per envelope).
    // Pin to an AP CPU when SMP is available so direct-gpu runs in parallel with the guest!
    let targetCpu = if rtOnlineCpus > 1 then 1 else 0
    let owner = spawnWithEndpointWiring "direct-gpu" targetCpu (heapSize 536870912L<bytes>) 524288L<bytes> wire run
    if int64 owner <> 0L then true
    else
        for i = 0 to wired.Length - 1 do
            let struct (_, _, requestCtl, resultCtl) = wired.[i]
            endpointRevoke requestCtl |> ignore
            endpointRevoke resultCtl |> ignore
        putS "[DIRECT-GPU] host process unavailable\n"
        false

/// Start the direct shared-.text `Rbt.Gpu` render host with 1..maxLanes lanes.
let startLanes (count: int) : Render.Port[] =
    if count < 1 || count > maxLanes then [||]
    else
        let wired = Array.init count (fun index -> wireLane false index)
        if launch wired (fun _ -> Some Direct) then
            Array.map (fun struct (port, _, _, _) -> port) wired
        else [||]

/// Start the direct shared-.text `Rbt.Gpu` render host for an installed desktop
/// with 2 fixed lanes plus a `Render.Factory` for up to 6 more lanes.
let startInstalled ()
    : struct (SendEndpoint * Render.Port option * Render.Port option * Render.Factory option) =
    let struct (provisionCtl, provider, provision) = endpointCreate provisionRingWords
    let struct (mintCtl, mintRequests, mints) = endpointCreate Render.factoryRingWords
    let struct (announceCtl, announcer, announced) = endpointCreate Render.factoryRingWords
    let wired = Array.init fixedLanes (fun index -> wireLane true index)
    let bind child =
        let moved = endpointMoveRecv provision child false
        let issuer : Issuer =
            { Mints = endpointMoveRecv mints child false
              Announce = endpointMoveSend announcer child false
              Accepting = true }
        if int64 moved = 0L || int64 issuer.Mints = 0L || int64 issuer.Announce = 0L then None
        else Some (Installed (moved, issuer))
    if launch wired bind then
        let struct (first, _, _, _) = wired.[0]
        let struct (second, _, _, _) = wired.[1]
        struct (provider, Some first, Some second, Some (Render.createFactory mintRequests announced))
    else
        endpointRevoke provisionCtl |> ignore
        endpointRevoke mintCtl |> ignore
        endpointRevoke announceCtl |> ignore
        struct (0L<sendendpoint>, None, None, None)

/// Start 2 direct render lanes for Win32 desktop clients.
let start () : struct (Render.Port option * Render.Port option) =
    let ports = startLanes 2
    if ports.Length = 2 then struct (Some ports.[0], Some ports.[1]) else struct (None, None)

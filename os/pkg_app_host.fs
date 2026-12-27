module PkgAppHost

// ============================================================================
// Generic RBP1 dynamic .rbo graphical app host.
//
// Zero app-specific knowledge: loads any TrustedManagedRbo RBP1 bundle
// resolved from Packages/1, creates an isolated moving GC heap, maps its
// handed-in GpuPort window (RawSurface) and virtualized ProfileStore/1
// capability, and drives the guest's Init / Paint / Click ABI.
// ============================================================================

open Units
open Base
open Page
open Ipc
open Proc

let private pack (op: int) (payload: int64) = (int64 op <<< 56) ||| (payload &&& 0x00FFFFFFFFFFFFFFL)

[<Literal>]
let entryName = "__managed_v1_app_pkg_1"
[<Literal>]
let magic = 0x31504252 // "RBP1"
let maxBytes = ManagedLink.singleBytes
[<Literal>]
let semispace = 8 * 1024 * 1024

[<Literal>]
let private opInit = 1
[<Literal>]
let private opPaint = 2
[<Literal>]
let private opClick = 3
[<Literal>]
let private BtnLeftDown = 0x03010110

type Image =
    private
        { Grant: FrozenBuf
          Base: int64
          Entry: int
          Literals: int
          LiteralSize: int
          Initializers: int[] }

let release (img: Image) =
    if img.Grant <> noFrozenBuf then bufFrozenRelease img.Grant

let plan (bytes: byte[]) =
    let length = bytes.Length
    let word = Rbo.wordAt bytes
    if length < 16 || length > maxBytes || word 0 <> magic then None
    else
        let guest = word 4
        let stubs = word 8
        let runtime = word 12
        if guest <= 0 || stubs <= 0 || runtime <= 0 ||
           int64 guest + int64 stubs + int64 runtime <> int64 length - 16L then None
        else
            ManagedLink.prepareSingle entryName bytes 16 [| guest; stubs; runtime |]

let private loadBytes (bytes: byte[]) : Image option =
    match plan bytes with
    | None -> None
    | Some p ->
        let layout = p.Layout
        let h = bufAllocPrivate (layout.Size * 1<bytes>)
        if h = 0 then None
        else
            let code = if bufIsContig h = 1 then int64 (bufAddrPtr h) else 0L
            let grant = if code <> 0L && ManagedLink.link p code code then bufFreeze h else noFrozenBuf
            if grant = noFrozenBuf then
                bufRelease h
                None
            else
                Some { Grant = grant
                       Base = code
                       Entry = layout.Entry
                       Literals = layout.Literals
                       LiteralSize = layout.LiteralSize
                       Initializers = layout.Initializers }

let loadTrusted (rbo: TrustedRbo) : Image option =
    match rboReadBytes rbo with
    | None -> None
    | Some bytes -> loadBytes bytes

let private callGuest (img: Image) (heap: ManagedWindow) (word: int64) : int64 =
    match rtManagedCall heap (img.Base + int64 img.Entry) word with
    | Some res -> res
    | None -> failwith "pkg-app guest exception"

let private paintFrame (img: Image) (heap: ManagedWindow) (ctrl: KPtr) (surface: RawSurface.Client) (w: int) (h: int) : bool =
    RawSurface.presentWith surface (fun handle len ->
        let fb = bufAddrPtr handle
        if kIsNull fb || len < w * h * 4 then false
        else
            kWr64 ctrl 0<bytes> (int64 fb)
            kWr32 ctrl 8<bytes> (w * 4)
            kWr32 ctrl 12<bytes> w
            kWr32 ctrl 16<bytes> h
            callGuest img heap (pack opPaint (int64 ctrl)) = 1L)

let private run (gpuPort: GpuPort, winW: int, winH: int, img: Image, digestPrefix: string, store: ProfileServices.Client) =
    bufCapStrict ()
    let safeW = max 240 winW
    let safeH = max 180 winH
    let hasGrant = bufFrozenTake img.Grant
    let ctrl = pageAllocK ()
    if not hasGrant || kIsNull ctrl then
        if hasGrant then bufFrozenRelease img.Grant
        if not (kIsNull ctrl) then pageFreeK ctrl
        gpuClosePort gpuPort
        ProfileServices.closeClient store
        putS "[PKG-APP] FAIL grant/ctrl\n"
    else
        match rtManagedOpenSized semispace img.Base img.Literals img.LiteralSize img.Initializers with
        | None ->
            pageFreeK ctrl
            bufFrozenRelease img.Grant
            gpuClosePort gpuPort
            ProfileServices.closeClient store
            putS "[PKG-APP] FAIL managed heap\n"
        | Some heap ->
            if rtManagedRoot heap 0 = 0L then
                rtManagedClose heap
                pageFreeK ctrl
                bufFrozenRelease img.Grant
                gpuClosePort gpuPort
                ProfileServices.closeClient store
                putS "[PKG-APP] FAIL missing entry root\n"
            else
                match RawSurface.openClient gpuPort safeW safeH with
                | None ->
                    rtManagedClose heap
                    pageFreeK ctrl
                    bufFrozenRelease img.Grant
                    ProfileServices.closeClient store
                    putS "[PKG-APP] FAIL window open\n"
                | Some surface ->
                    let struct (gen, blocks) = ProfileServices.getInfo store
                    let counter = ProfileServices.getCounter store
                    let dLen = min 64 digestPrefix.Length
                    kWr32 ctrl 0<bytes> safeW
                    kWr32 ctrl 4<bytes> safeH
                    kWr32 ctrl 8<bytes> gen
                    kWr32 ctrl 12<bytes> blocks
                    kWr32 ctrl 16<bytes> counter
                    kWr32 ctrl 20<bytes> dLen
                    for i = 0 to dLen - 1 do
                        kWr8 ctrl ((24 + i) * 1<bytes>) (int digestPrefix.[i])
                    let initOk = callGuest img heap (pack opInit (int64 ctrl)) = 1L
                    if not initOk then
                        putS "[PKG-APP] FAIL guest init\n"
                    else
                        paintFrame img heap ctrl surface safeW safeH |> ignore
                        putS "[PKG-APP] dynamic .rbo ready sha256="
                        putS digestPrefix
                        putS " gen="
                        putd gen
                        putS " blocks="
                        putd blocks
                        putS " counter="
                        putd counter
                        putS "\n"
                        let mutable px = 0
                        let mutable py = 0
                        let mutable running = true
                        while running do
                            let ev = RawSurface.pollUntil surface deadlineNever
                            match ev.Scalar with
                            | -1 | 0x06000000 -> running <- false
                            | s when (s >>> 24) = 0x02 ->
                                px <- s &&& 0xFFF
                                py <- (s >>> 12) &&& 0xFFF
                            | BtnLeftDown ->
                                let payload = (int64 (px &&& 0xFFFF)) ||| (int64 (py &&& 0xFFFF) <<< 16)
                                let res = callGuest img heap (pack opClick payload)
                                if (res >>> 32) = 1L then
                                    let newVal = int (res &&& 0xFFFFFFFFL)
                                    ProfileServices.setCounter store newVal |> ignore
                                    paintFrame img heap ctrl surface safeW safeH |> ignore
                            | _ -> ()
                    RawSurface.retire surface
                    ProfileServices.closeClient store
                    rtManagedClose heap
                    pageFreeK ctrl
                    bufFrozenRelease img.Grant

let start (gpuPort: GpuPort) (w: int) (h: int) (img: Image) (digestPrefix: string) (store: ProfileServices.Client) : ProcIdentity =
    let abort child =
        endpointAbort child
        if img.Grant <> noFrozenBuf then bufFrozenReclaim img.Grant child
    let id =
        spawnWithWiring "pkg-app" 0 (heapSize 16777216L<bytes>) 262144L<bytes>
            (fun child ->
                let boundGpu = gpuBindPort gpuPort child
                let movedStore =
                    if ProfileServices.clientAvailable store then ProfileServices.moveClient store child
                    else ProfileServices.emptyClient
                if not (gpuPortAvailable boundGpu && bufFrozenShare img.Grant child) then None
                else
                    Some (boundGpu, w, h, img, digestPrefix, movedStore))
            run abort
    if int64 id = 0L then
        gpuClosePort gpuPort
        ProfileServices.closeClient store
        release img
        putS "[PKG-APP] FAIL spawn\n"
    id

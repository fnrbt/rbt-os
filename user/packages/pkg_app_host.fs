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
let private opStoreResult = 4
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

// Init and Click may yield one block request at a time: high word 2=read,
// 3=write or 4=flush, low word logical block (zero for flush). The only
// transfer address is the host's page, published at Init +88. Resume with
// StoreResult(1|0); a final 1 means initialized or repaint, 0 means neither.
let private dispatch img heap store blocks page word =
    let mutable result = callGuest img heap word
    if result = 0L || result = 1L then result
    elif not (ProfileServices.beginBlocks store) then
        callGuest img heap (pack opStoreResult 0L) |> ignore
        -1L
    else
        let mutable remaining = 4096
        while remaining > 0 && result <> 0L && result <> 1L do
            let op = result >>> 32
            let index = int (result &&& 0xFFFFFFFFL)
            let valid = index >= 0 && index < blocks
            let ok =
                if op = 2L && valid then ProfileServices.readBlock store index page
                elif op = 3L && valid then ProfileServices.writeBlock store index page
                elif op = 4L && index = 0 then ProfileServices.flush store
                else false
            result <- callGuest img heap (pack opStoreResult (if ok then 1L else 0L))
            remaining <- remaining - 1
        if ProfileServices.endBlocks store && (result = 0L || result = 1L) then result
        else -1L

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

// Init control page: +0 width, +4 height, +8 generation, +12 blocks,
// +16 version length (ASCII, 1..32; hosts without a version write 0),
// +20 digest length, +24 digest text, +88 scratch pointer, +96 version text.
// Older guests ignore the version fields. Paint reuses +0..+19.
let private run (gpuPort: GpuPort, winW: int, winH: int, img: Image, digestPrefix: string, version: string, store: ProfileServices.Client) =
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
                    let page = pageAllocK ()
                    if not (kIsNull page) then kZero page (BlockLease.BlockSize * 1<bytes>)
                    let dLen = min 64 digestPrefix.Length
                    kWr32 ctrl 0<bytes> safeW
                    kWr32 ctrl 4<bytes> safeH
                    kWr32 ctrl 8<bytes> gen
                    kWr32 ctrl 12<bytes> blocks
                    kWr32 ctrl 16<bytes> version.Length
                    kWr32 ctrl 20<bytes> dLen
                    for i = 0 to dLen - 1 do
                        kWr8 ctrl ((24 + i) * 1<bytes>) (int digestPrefix.[i])
                    kWr64 ctrl 88<bytes> (int64 page)
                    for i = 0 to version.Length - 1 do
                        kWr8 ctrl ((96 + i) * 1<bytes>) (int version.[i])
                    let initOk =
                        blocks > 0 && not (kIsNull page) &&
                        dispatch img heap store blocks page (pack opInit (int64 ctrl)) = 1L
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
                        putS "\n"
                        putS "[PKG-VERSION] started version="
                        putS version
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
                                let res = dispatch img heap store blocks page (pack opClick payload)
                                if res = 1L then paintFrame img heap ctrl surface safeW safeH |> ignore
                                elif res <> 0L then running <- false
                            | _ -> ()
                    if not (kIsNull page) then pageFreeK page
                    RawSurface.retire surface
                    ProfileServices.closeClient store
                    rtManagedClose heap
                    pageFreeK ctrl
                    bufFrozenRelease img.Grant

let start (gpuPort: GpuPort) (w: int) (h: int) (img: Image) (pkgRef: Packages.PackageRef) (store: ProfileServices.Client) : ProcIdentity =
    let digest = pkgRef.DigestHex
    let digestPrefix = if digest.Length > 12 then digest.Substring(0, 12) else digest
    let version = pkgRef.Version // Packages/1 admits only 1..32 printable ASCII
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
                if not (gpuPortAvailable boundGpu && ProfileServices.clientAvailable movedStore && bufFrozenShare img.Grant child) then None
                else
                    Some (boundGpu, w, h, img, digestPrefix, version, movedStore))
            run abort
    if int64 id = 0L then
        gpuClosePort gpuPort
        ProfileServices.closeClient store
        release img
        putS "[PKG-APP] FAIL spawn\n"
    id

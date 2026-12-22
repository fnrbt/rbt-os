module BrowserRjsHost

// ============================================================================
// Browser-side host glue for the persistent ring-3 Js.CompilerWorker (RJS1).
//
// Keeps all JavaScript ABI codec, VM table patching (FuncTable, FuncTableMeta,
// IC slots, NameTable/NameMap, ShapeTable), and worker VFS channel paths
// strictly in user/browser/ — os/ only provides generic UmSandbox, VfsScope
// worker execution, and RvmSession dispatch hooks.
// ============================================================================

#if !HOST_TEST
open Units
open Addr
open Base
open Page
open Ipc
open HvBoot
open UmSandbox
open PalProbe
open RjsAbi

[<Literal>]
let private pageSize = 4096

[<Literal>]
let private rjsRoDataBaseVa = 0x5600D0000000L

[<Literal>]
let private rjsRoDataPages = 256 // 1 MiB RW JIT RoData

[<Literal>]
let private rjsGlobalsBaseVa = 0x5600E0000000L

[<Literal>]
let private rjsGlobalsPages = 16 // 64 KiB RW JIT globals (GlobalLexicalEpoch = 1L at +0)

[<Literal>]
let private rjsExtraPages = 2048 // 8 MiB headroom: JIT RoData/globals + DualCodeWx slabs

[<Literal>]
let private rjsWorkerMaxPages = 4096 // 16 MiB boot object cap

[<Literal>]
let private rjsSeedMaxPages = 1024 // 4 MiB boot object cap

[<Literal>]
let private rjsReqPath = "tmp/rjs.req"

[<Literal>]
let private rjsRespPath = "tmp/rjs.resp"

let private hexDigit (n: int) : char =
    if n < 10 then char (48 + n) else char (87 + n)

let private u64ToHex (v: int64) : string =
    let u = uint64 v
    let buf = Array.zeroCreate<char> 16
    let mutable started = false
    let mutable len = 0
    for shift = 60 downto 0 do
        if shift % 4 = 0 then
            let d = int ((u >>> shift) &&& 0xFUL)
            if d <> 0 || started || shift = 0 then
                started <- true
                buf.[len] <- hexDigit d
                len <- len + 1
    let mutable out = ""
    for i = 0 to len - 1 do
        out <- out + string buf.[i]
    out

let private int64ToDec (v: int64) : string =
    if v = 0L then "0"
    else
        let neg = v < 0L
        let mutable u = if neg then 0UL - uint64 v else uint64 v
        let digits = Array.zeroCreate<char> 20
        let mutable n = 0
        while u > 0UL do
            digits.[n] <- char (48 + int (u % 10UL))
            u <- u / 10UL
            n <- n + 1
        let mutable out = if neg then "-" else ""
        for i = n - 1 downto 0 do
            out <- out + string digits.[i]
        out

let private intToDec (v: int) : string = int64ToDec (int64 v)

let private readU32Le (readU8: int -> int) (off: int) : uint32 =
    let b0 = uint32 (readU8 off &&& 0xFF)
    let b1 = uint32 (readU8 (off + 1) &&& 0xFF)
    let b2 = uint32 (readU8 (off + 2) &&& 0xFF)
    let b3 = uint32 (readU8 (off + 3) &&& 0xFF)
    b0 ||| (b1 <<< 8) ||| (b2 <<< 16) ||| (b3 <<< 24)

let private readI64Le (readU8: int -> int) (off: int) : int64 =
    let lo = uint64 (readU32Le readU8 off)
    let hi = uint64 (readU32Le readU8 (off + 4))
    int64 (lo ||| (hi <<< 32))

let private writeI32Le (dst: byte[]) (off: int) (v: int) : unit =
    dst.[off] <- byte (v &&& 0xFF)
    dst.[off + 1] <- byte ((v >>> 8) &&& 0xFF)
    dst.[off + 2] <- byte ((v >>> 16) &&& 0xFF)
    dst.[off + 3] <- byte ((v >>> 24) &&& 0xFF)

let private writeI64Le (buf: byte[]) (off: int) (v: int64) : unit =
    writeI32Le buf off (int (v &&& 0xFFFFFFFFL))
    writeI32Le buf (off + 4) (int ((v >>> 32) &&& 0xFFFFFFFFL))

/// Read an optional firmware boot object into a byte array (returns None if absent).
let private tryReadFwBytes (fwName: string) (maxPages: int) : byte[] option =
    let struct (pgMedia, pgSize) = fwBootPages fwName (maxPages * 1<pages>)
    let media =
        if pgMedia <> noFrozenBuf then pgMedia
        elif pgSize = -1<bytes> then fwBootObject fwName (maxPages * pageSize)
        else noFrozenBuf
    if media = noFrozenBuf then None
    else
        let totalLen = bufFrozenLength media
        let out =
            if totalLen <= 0 then None
            else
                let scratch = pageAllocK ()
                if kIsNull scratch then None
                else
                    let buf = Array.zeroCreate<byte> totalLen
                    let mutable copied = 0
                    let mutable ok = true
                    while ok && copied < totalLen do
                        let remain = totalLen - copied
                        let chunk = if remain < pageSize then remain else pageSize
                        if not (bufFrozenCopyOut media (copied * 1<bytes>) scratch (chunk * 1<bytes>)) then
                            ok <- false
                        else
                            for k = 0 to chunk - 1 do
                                buf.[copied + k] <- byte (kRd8 scratch (k * 1<bytes>))
                        copied <- copied + chunk
                    pageFreeK scratch
                    if ok then Some buf else None
        bufFrozenRelease media
        out

/// Live mutable state for the optional persistent RJS1 compiler worker.
type private RjsHostState = {
    Seed: RjsCompileRequest
    WorkerElf: byte[]
    mutable Worker: VfsWorkerSession option
    mutable FirstCompile: bool
    mutable CodeVaCursor: int64
    mutable DataVaCursor: int64
    mutable PermFreeCursor: int
    mutable NextFuncIdx: int
    mutable NextSourceId: int
    mutable NextIcSlotIndex: int
    mutable NextSymbolId: int
    mutable NextShapeCounter: int64
}

let private writeGuestI32 (sb: Sandbox) (va: int64) (v: int) : bool =
    let b = Array.zeroCreate<byte> 4
    writeI32Le b 0 v
    match writeGuest sb va b 0 4 with
    | Ok () -> true
    | Error _ -> false

let private writeGuestI64 (sb: Sandbox) (va: int64) (v: int64) : bool =
    let b = Array.zeroCreate<byte> 8
    writeI64Le b 0 v
    match writeGuest sb va b 0 8 with
    | Ok () -> true
    | Error _ -> false

let private readGuestI64Sb (sb: Sandbox) (va: int64) : int64 =
    let b = Array.zeroCreate<byte> 8
    match readGuest sb va b 0 8 with
    | Ok () -> readI64Le (fun i -> int b.[i]) 0
    | Error _ -> 0L

let private readGuestI32Sb (sb: Sandbox) (va: int64) : int =
    let b = Array.zeroCreate<byte> 4
    match readGuest sb va b 0 4 with
    | Ok () ->
        (int b.[0] &&& 0xFF)
        ||| ((int b.[1] &&& 0xFF) <<< 8)
        ||| ((int b.[2] &&& 0xFF) <<< 16)
        ||| ((int b.[3] &&& 0xFF) <<< 24)
    | Error _ -> 0

let private writeGuestBytesChecked (sb: Sandbox) (va: int64) (src: byte[]) : bool =
    if src.Length = 0 then true
    else
        match writeGuest sb va src 0 src.Length with
        | Ok () -> true
        | Error _ -> false

let private installRjsResponse (sb: Sandbox) (rjs: RjsHostState) (resp: RjsCompileResponse) (logFn: string -> unit) : Result<int64, string> =
    if resp.Status <> StatusOk then
        Error ("status=" + intToDec resp.Status + " msg=" + resp.ErrorMessage)
    else
        let codeVa = rjs.CodeVaCursor
        let mutable ok = true
        let mutable errMsg = ""
        // 1. Install emitted machine code via DualCodeWx -> writeDualCode -> sealRegionRx (strict W^X).
        if resp.CodeBytes.Length > 0 then
            let codePages = (resp.CodeBytes.Length + pageSize - 1) / pageSize
            match allocDualRegion sb codeVa codePages with
            | Error _ ->
                ok <- false
                errMsg <- "allocDualRegion failed at 0x" + u64ToHex codeVa
            | Ok regId ->
                match writeDualCode sb regId 0 resp.CodeBytes with
                | Error _ ->
                    ok <- false
                    errMsg <- "writeDualCode failed"
                | Ok () ->
                    match sealRegionRx sb regId with
                    | Error _ ->
                        ok <- false
                        errMsg <- "sealRegionRx failed"
                    | Ok () ->
                        let cnt = readGuestI64Sb sb 0x530000000000L
                        if cnt >= 0L && cnt < 65536L then
                            let slotVa = 0x530000100000L + cnt * 16L
                            writeGuestI64 sb slotVa codeVa |> ignore
                            writeGuestI64 sb (slotVa + 8L) (codeVa + int64 resp.CodeBytes.Length) |> ignore
                            writeGuestI64 sb 0x530000000000L (cnt + 1L) |> ignore
        // 2. Write RoData and PermBytes.
        if ok && resp.RoDataBytes.Length > 0 then
            if not (writeGuestBytesChecked sb rjs.DataVaCursor resp.RoDataBytes) then
                ok <- false
                errMsg <- "RoData writeGuest failed at 0x" + u64ToHex rjs.DataVaCursor
        if ok && resp.PermBytes.Length > 0 then
            let permVa = rjs.Seed.PermBaseVa + int64 rjs.PermFreeCursor
            if not (writeGuestBytesChecked sb permVa resp.PermBytes) then
                ok <- false
                errMsg <- "PermBytes writeGuest failed at 0x" + u64ToHex permVa
        // 3. Patch FuncTable and FuncTableMeta (16B: i32 formal, i32 srcLen, i64 srcVa).
        if ok then
            let mutable i = 0
            while ok && i < resp.FuncSlots.Length do
                let f = resp.FuncSlots.[i]
                let ftVa = rjs.Seed.FuncTableBaseVa + int64 f.FtIdx * 8L
                let metaVa = rjs.Seed.FuncMetaBaseVa + int64 f.FtIdx * 16L
                let metaBuf = Array.zeroCreate<byte> 16
                writeI32Le metaBuf 0 f.FormalLenFlags
                writeI32Le metaBuf 4 f.SourceLenUnits
                writeI64Le metaBuf 8 f.SourceVa
                if not (writeGuestI64 sb ftVa f.CodeVa) || not (writeGuestBytesChecked sb metaVa metaBuf) then
                    ok <- false
                    errMsg <- "FuncTable patch failed ftIdx=" + intToDec f.FtIdx
                i <- i + 1
        // 4. Patch IC slots (88 bytes each: clear [0..7], +72 NameStrBits, +76 NameMagic, +80 PropHash).
        if ok then
            let mutable i = 0
            while ok && i < resp.IcSlots.Length do
                let ic = resp.IcSlots.[i]
                let slotVa = rjs.Seed.IcDataBaseVa + int64 ic.SlotIndex * 88L
                writeGuestI64 sb slotVa 0L |> ignore
                writeGuestI32 sb (slotVa + 72L) ic.NameStrBits |> ignore
                writeGuestI32 sb (slotVa + 76L) ic.NameMagic |> ignore
                writeGuestI64 sb (slotVa + 80L) ic.PropHash |> ignore
                i <- i + 1
            let curIc = readGuestI64Sb sb (0x500000000000L + 56L)
            if int64 resp.NewNextIcSlotIndex > curIc then
                writeGuestI64 sb (0x500000000000L + 56L) (int64 resp.NewNextIcSlotIndex) |> ignore
        // 5. Install NameSymbols into NameTable (0x560090000000L) and NameMap (0x5600A0000000L).
        if ok && resp.NameSymbols.Length > 0 then
            let nameTblBase = readGuestI64Sb sb (0x500000000000L + 512L)
            let nameMapBase = readGuestI64Sb sb (0x500000000000L + 536L)
            let nameMapCap = readGuestI64Sb sb (0x500000000000L + 544L)
            let mask = if nameMapCap > 0L then nameMapCap - 1L else 0L
            let mutable maxSym = readGuestI64Sb sb (0x500000000000L + 520L)
            let mutable i = 0
            while ok && i < resp.NameSymbols.Length do
                let sym = resp.NameSymbols.[i]
                if nameTblBase <> 0L then
                    let entVa = nameTblBase + int64 sym.SymbolId * 16L
                    let ent = Array.zeroCreate<byte> 16
                    writeI32Le ent 0 sym.StringBits
                    writeI32Le ent 4 sym.Flags
                    writeI64Le ent 8 sym.Hash
                    writeGuestBytesChecked sb entVa ent |> ignore
                if nameMapBase <> 0L && nameMapCap > 0L then
                    let mutable slot = (sym.Hash &&& 0x7FFFFFFFFFFFFFFFL) &&& mask
                    let mutable probes = 0L
                    let mutable placed = false
                    while not placed && probes < nameMapCap do
                        let mVa = nameMapBase + slot * 16L
                        let existingSym = readGuestI32Sb sb (mVa + 8L)
                        if existingSym = 0 || existingSym = sym.SymbolId then
                            writeGuestI64 sb mVa sym.Hash |> ignore
                            writeGuestI32 sb (mVa + 8L) sym.SymbolId |> ignore
                            placed <- true
                        else
                            slot <- (slot + 1L) &&& mask
                            probes <- probes + 1L
                if int64 (sym.SymbolId + 1) > maxSym then
                    maxSym <- int64 (sym.SymbolId + 1)
                i <- i + 1
            writeGuestI64 sb (0x500000000000L + 520L) maxSym |> ignore
        // 6. Install Shapes + ShapeProps into ShapeTable (1024-byte blocks: 16B header + 24B descriptors).
        if ok && resp.Shapes.Length > 0 then
            let shapeBase = rjs.Seed.ShapeTableBaseVa
            let mutable maxShape = readGuestI64Sb sb (0x500000000000L + 24L)
            let mutable i = 0
            while ok && i < resp.Shapes.Length do
                let sh = resp.Shapes.[i]
                let blkVa = shapeBase + int64 sh.TableIndex * 1024L
                let hdr = Array.zeroCreate<byte> 16
                writeI32Le hdr 0 sh.PropCount
                writeI32Le hdr 4 24
                writeI32Le hdr 8 sh.Flags
                writeI32Le hdr 12 0
                writeGuestBytesChecked sb blkVa hdr |> ignore
                let inlineCount = if sh.PropCount < 41 then sh.PropCount else 41
                let mutable pi = 0
                while pi < inlineCount && (sh.FirstPropIdx + pi) < resp.ShapeProps.Length do
                    let p = resp.ShapeProps.[sh.FirstPropIdx + pi]
                    let d = Array.zeroCreate<byte> 24
                    writeI64Le d 0 p.NameHash
                    writeI32Le d 8 p.SlotIndex
                    writeI32Le d 12 p.NameStrBits
                    writeI32Le d 16 p.NameSymbol
                    writeI32Le d 20 0
                    writeGuestBytesChecked sb (blkVa + 16L + int64 pi * 24L) d |> ignore
                    pi <- pi + 1
                if int64 (sh.TableIndex + 1) > maxShape then
                    maxShape <- int64 (sh.TableIndex + 1)
                i <- i + 1
            writeGuestI64 sb (0x500000000000L + 24L) maxShape |> ignore
        if not ok then
            Error errMsg
        else
            rjs.CodeVaCursor <- (codeVa + int64 resp.CodeBytes.Length + 4095L) &&& (~~~4095L)
            rjs.DataVaCursor <- (rjs.DataVaCursor + int64 resp.RoDataBytes.Length + 7L) &&& (~~~7L)
            rjs.PermFreeCursor <- resp.NewPermFreeCursor
            rjs.NextFuncIdx <- resp.NewNextFuncIdx
            rjs.NextSourceId <- resp.NewNextSourceId
            rjs.NextIcSlotIndex <- resp.NewNextIcSlotIndex
            rjs.NextSymbolId <- resp.NewNextSymbolId
            rjs.NextShapeCounter <- resp.NewNextShapeCounter
            logFn (
                "[RJS1] compiled code=" + intToDec resp.CodeBytes.Length +
                "B rodata=" + intToDec resp.RoDataBytes.Length +
                "B perm=" + intToDec resp.PermBytes.Length +
                "B funcs=" + intToDec resp.FuncSlots.Length +
                " shapes=" + intToDec resp.Shapes.Length +
                " syms=" + intToDec resp.NameSymbols.Length +
                " entry=0x" + u64ToHex resp.EntryVa)
            Ok resp.EntryVa

/// Open a browser RVM1 session and attach the optional persistent RJS1 compiler
/// worker (opt/fsc/rjs-worker + opt/fsc/rjs-seed) via generic VmProbe hooks.
let openSession
    (gate: Ring3Gate)
    (media: FrozenBuf)
    (engineQuery: (byte[] -> (byte[] * byte[] option) option) option)
    (logFn: string -> unit)
    : Result<VmProbe.RvmSession, string> =
    let rjsWorkerOpt = tryReadFwBytes "opt/fsc/rjs-worker" rjsWorkerMaxPages
    let rjsSeedOpt =
        match rjsWorkerOpt, tryReadFwBytes "opt/fsc/rjs-seed" rjsSeedMaxPages with
        | Some workerElf, Some seedBytes ->
            match decodeRequest seedBytes with
            | Ok seedReq -> Some (workerElf, seedReq)
            | Error e ->
                logFn ("[RJS1] seed decode error: " + e)
                None
        | _ -> None
    let extraSegs =
        match rjsSeedOpt with
        | Some _ ->
            [| { UserVa = rjsRoDataBaseVa; Pages = rjsRoDataPages; Kind = PrivateRwNx; InitialBytes = None }
               { UserVa = rjsGlobalsBaseVa; Pages = rjsGlobalsPages; Kind = PrivateRwNx; InitialBytes = None } |]
        | None -> [||]
    let extraPages = if rjsSeedOpt.IsSome then rjsExtraPages else 0
    match VmProbe.openSessionWithSegments gate media extraSegs extraPages logFn with
    | Error e -> Error e
    | Ok sess ->
        match rjsSeedOpt with
        | None ->
            BrowserVmSlots.attach sess.State None engineQuery None
            Ok sess
        | Some (workerElf, seedReq) ->
            // Initialize GlobalLexicalEpoch = 1L at rjsGlobalsBaseVa.
            writeGuestI64 sess.Sandbox rjsGlobalsBaseVa 1L |> ignore
            logFn ("[RJS1] enabled (builtins=" + intToDec seedReq.Builtins.Length + " syms=" + intToDec seedReq.NameSymbols.Length + " worker=" + intToDec workerElf.Length + "B)")
            let rjs : RjsHostState = {
                Seed = seedReq
                WorkerElf = workerElf
                Worker = None
                FirstCompile = true
                CodeVaCursor = seedReq.CodeVaCursor
                DataVaCursor = seedReq.DataVaCursor
                PermFreeCursor = seedReq.PermFreeCursor
                NextFuncIdx = seedReq.NextFuncIdx
                NextSourceId = seedReq.NextSourceId
                NextIcSlotIndex = seedReq.NextIcSlotIndex
                NextSymbolId = seedReq.NextSymbolId
                NextShapeCounter = seedReq.NextShapeCounter
            }
            let compileScript (kind: int) (srcBytes: byte[]) : Result<int64, string> =
                let workerRes =
                    match rjs.Worker with
                    | Some w -> Ok w
                    | None ->
                        logFn "[RJS1] lazy-starting rbt-js-compiler.elf..."
                        match openVfsWorker gate rjs.WorkerElf rjsReqPath rjsRespPath with
                        | Ok w ->
                            rjs.Worker <- Some w
                            Ok w
                        | Error e -> Error e
                match workerRes with
                | Error e -> Error e
                | Ok w ->
                    let reqFlags = if rjs.FirstCompile then ReqFlagResetCaches else 0
                    let req : RjsCompileRequest = {
                        rjs.Seed with
                            Kind = kind
                            Flags = reqFlags
                            CodeVaCursor = rjs.CodeVaCursor
                            DataVaCursor = rjs.DataVaCursor
                            PermFreeCursor = rjs.PermFreeCursor
                            NextFuncIdx = rjs.NextFuncIdx
                            NextSourceId = rjs.NextSourceId
                            NextIcSlotIndex = rjs.NextIcSlotIndex
                            NextSymbolId = rjs.NextSymbolId
                            NextShapeCounter = rjs.NextShapeCounter
                            Modules = [| { Url = "inline:page.js"; BaseUrl = "inline:"; SourceUtf8 = srcBytes; SourceId = rjs.NextSourceId } |]
                            Edges = [||]
                            EntryModuleIndex = 0
                    }
                    let reqBytes = encodeRequest req
                    match w.Call reqBytes with
                    | Error e -> Error e
                    | Ok respBytes ->
                        match decodeResponse respBytes with
                        | Error e -> Error e
                        | Ok resp ->
                            rjs.FirstCompile <- false
                            installRjsResponse sess.Sandbox rjs resp logFn
            BrowserVmSlots.attach sess.State None engineQuery (Some compileScript)
            sess.OnClose <-
                Some (fun () ->
                    match rjs.Worker with
                    | Some w ->
                        rjs.Worker <- None
                        w.Close ()
                    | None -> ())
            Ok sess
#endif

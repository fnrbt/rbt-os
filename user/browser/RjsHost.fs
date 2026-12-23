module BrowserRjsHost

// ============================================================================
// Thin rbt-os browser host adapter over the shared Platform.RjsAbi,
// Platform.RjsInstaller, and zero-copy RMP1 MemPipe worker (PalProbe).
//
// Zero duplicate RJS1 codec or VM table installer code — linux `browser` and
// `rbt-os` share the exact same Platform.RjsAbi / Platform.RjsInstaller logic.
// ============================================================================

#if !HOST_TEST
open Units
open Addr
open Base
open Page
open Ipc
open HvBoot
open UserProcess
open PalProbe
open Platform.RjsAbi
open Platform.RjsInstaller

[<Literal>]
let private pageSize = 4096

[<Literal>]
let private rjsRoDataBaseVa = 0x5600D0000000L

[<Literal>]
let private rjsRoDataPages = 65536 // 256 MiB LazyRwNx JIT RoData (0 eager RAM)

[<Literal>]
let private rjsGlobalsBaseVa = 0x5600E0000000L

[<Literal>]
let private rjsGlobalsPages = 16 // 64 KiB RW JIT globals (GlobalLexicalEpoch = 1L at +0)

[<Literal>]
let private rjsLargeStackBaseVa = 0x560100000000L // PML4[172], vacant

[<Literal>]
let private rjsLargeStackPages = 32768 // 128 MiB LazyRwNx (0 eager RAM)

[<Literal>]
let private rjsLargeStackTop16 = 0x560107FFFFF0L // 16-byte aligned top

[<Literal>]
let private rjsLargeStackLimit = 0x560100400000L // 4 MiB bottom guard -> 124 MiB JS budget

[<Literal>]
let private rjsExtraPages = 131072 // 512 MiB physical cap for lazy VM tables/RoData + DualCodeWx slabs (0 eager RAM)

[<Literal>]
let private rjsWorkerMaxPages = 4096 // 16 MiB boot object cap

[<Literal>]
let private rjsSeedMaxPages = 1024 // 4 MiB boot object cap

[<Literal>]
let private rjsPipeChunkSize = 65536 // 64 KiB chunks

[<Literal>]
let private rjsPipeChunkCount = 128 // 8 MiB total shared pool (4 MiB per peer + FlagMore streaming)

let private writeI32Le (dst: byte[]) (off: int) (v: int) : unit =
    dst.[off] <- byte (v &&& 0xFF)
    dst.[off + 1] <- byte ((v >>> 8) &&& 0xFF)
    dst.[off + 2] <- byte ((v >>> 16) &&& 0xFF)
    dst.[off + 3] <- byte ((v >>> 24) &&& 0xFF)

let private writeI64Le (buf: byte[]) (off: int) (v: int64) : unit =
    writeI32Le buf off (int (v &&& 0xFFFFFFFFL))
    writeI32Le buf (off + 4) (int ((v >>> 32) &&& 0xFFFFFFFFL))

let private readI32Le (buf: byte[]) (off: int) : int =
    (int buf.[off] &&& 0xFF)
    ||| ((int buf.[off + 1] &&& 0xFF) <<< 8)
    ||| ((int buf.[off + 2] &&& 0xFF) <<< 16)
    ||| ((int buf.[off + 3] &&& 0xFF) <<< 24)

let private readI64Le (buf: byte[]) (off: int) : int64 =
    let lo = uint64 (uint32 (readI32Le buf off))
    let hi = uint64 (uint32 (readI32Le buf (off + 4)))
    int64 (lo ||| (hi <<< 32))

let private readGuestI64 (sb: UserProc) (va: int64) : int64 =
    let b = Array.zeroCreate<byte> 8
    match readGuest sb va b 0 8 with
    | Ok () -> readI64Le b 0
    | Error _ -> 0L

let private writeGuestI64 (sb: UserProc) (va: int64) (v: int64) : bool =
    let b = Array.zeroCreate<byte> 8
    writeI64Le b 0 v
    match writeGuest sb va b 0 8 with
    | Ok () -> true
    | Error _ -> false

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

/// Open a browser RVM1 session backed by the shared RjsInstaller and a lazily
/// spawned ring-3 Js.CompilerWorker connected over a zero-copy RMP1 MemPipe.
let openSession
    (gate: Ring3Gate)
    (media: FrozenBuf)
    (engineQuery: (byte[] -> (byte[] * byte[] option) option) option)
    (moduleFetch: (string -> Result<string, string>) option)
    (timerHints: BrowserVmSlots.TimerHintState)
    (fetchAsync: (string -> string -> Result<int * string * byte[], string>) option)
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
            [| { UserVa = rjsRoDataBaseVa; Pages = rjsRoDataPages; Kind = LazyRwNx; InitialBytes = None }       // 256 MiB RoData
               { UserVa = rjsGlobalsBaseVa; Pages = rjsGlobalsPages; Kind = PrivateRwNx; InitialBytes = None }  // 64 KiB Globals
               { UserVa = 0x560070400000L; Pages = 64512; Kind = LazyRwNx; InitialBytes = None }                // +252 MiB -> 256 MiB ICData
               { UserVa = 0x560090020000L; Pages = 65504; Kind = LazyRwNx; InitialBytes = None }                // +255.875 MiB -> 256 MiB NameTable
               { UserVa = 0x500009000000L; Pages = 61440; Kind = LazyRwNx; InitialBytes = None }                // +240 MiB -> 256 MiB OldGen
               { UserVa = 0x540000800000L; Pages = 63488; Kind = LazyRwNx; InitialBytes = None }                // +248 MiB -> 256 MiB ShapeTable
               { UserVa = 0x520000100000L; Pages = 16128; Kind = LazyRwNx; InitialBytes = None }                // +63 MiB -> 64 MiB FuncTable
               { UserVa = 0x528000200000L; Pages = 32256; Kind = LazyRwNx; InitialBytes = None }                // +126 MiB -> 128 MiB FuncTableMeta
               { UserVa = rjsLargeStackBaseVa; Pages = rjsLargeStackPages; Kind = LazyRwNx; InitialBytes = None } // 128 MiB JS stack
               { UserVa = 0x5600C0100000L; Pages = 3840; Kind = LazyRwNx; InitialBytes = None } // +15 MiB -> 16 MiB GcObjectBits
               { UserVa = 0x5600C1100000L; Pages = 3840; Kind = LazyRwNx; InitialBytes = None } |] // +15 MiB -> 16 MiB GcObjectCover
        | None -> [||]
    let extraPages = if rjsSeedOpt.IsSome then rjsExtraPages else 0
    let stackOverride =
        if rjsSeedOpt.IsSome then Some (rjsLargeStackTop16, rjsLargeStackLimit)
        else None
    match VmProbe.openSessionWithSegmentsAndStack gate media extraSegs extraPages stackOverride logFn with
    | Error e -> Error e
    | Ok sess ->
        match rjsSeedOpt with
        | None ->
            BrowserVmSlots.attachFull sess.State None engineQuery None None timerHints fetchAsync
            Ok sess
        | Some (workerElf, seedReq) ->
            // Initialize GlobalLexicalEpoch = 1L at rjsGlobalsBaseVa.
            writeGuestI64 sess.UserProc rjsGlobalsBaseVa 1L |> ignore
            // Ensure NativeRootTableBase (ctx+360) and RegexScratchBase (ctx+408) are valid RW guest buffers
            // (used by timer/callback root allocation and regexp execution).
            if readGuestI64 sess.UserProc (0x500000000000L + 360L) = 0L then
                writeGuestI64 sess.UserProc (0x500000000000L + 360L) (rjsGlobalsBaseVa + 4096L) |> ignore
                writeGuestI64 sess.UserProc (0x500000000000L + 368L) 256L |> ignore
            if readGuestI64 sess.UserProc (0x500000000000L + 408L) = 0L then
                writeGuestI64 sess.UserProc (0x500000000000L + 408L) (rjsGlobalsBaseVa + 36864L) |> ignore
                writeGuestI64 sess.UserProc (0x500000000000L + 416L) 24576L |> ignore
            // Match extended lazy OldGen (256 MiB) and NameTable (256 MiB / 16 B = 16,777,216 entries) segments above.
            if readGuestI64 sess.UserProc (0x500000000000L + 104L) = 0x500009000000L then
                writeGuestI64 sess.UserProc (0x500000000000L + 104L) 0x500018000000L |> ignore
            if readGuestI64 sess.UserProc (0x500000000000L + 528L) < 16777216L then
                writeGuestI64 sess.UserProc (0x500000000000L + 528L) 16777216L |> ignore
            logFn ("[RJS1] enabled via MemPipe (builtins=" + string seedReq.Builtins.Length + " syms=" + string seedReq.NameSymbols.Length + " worker=" + string workerElf.Length + "B)")
            let mutable workerOpt : MemPipeWorkerSession option = None
            let mutable workerElfRef : byte[] option = Some workerElf
            let ensureWorker () =
                match workerOpt with
                | Some w -> Ok w
                | None ->
                    match workerElfRef with
                    | None -> Error "rjs worker ELF already released"
                    | Some elfBytes ->
                        logFn "[RJS1] lazy-starting rbt-js-compiler.elf over RMP1 MemPipe..."
                        match openMemPipeWorker gate elfBytes rjsPipeChunkSize rjsPipeChunkCount with
                        | Ok w ->
                            workerElfRef <- None
                            workerOpt <- Some w
                            Ok w
                        | Error e -> Error e
            let ops : RjsHostOps = {
                ReadGuest = fun va dst dstOff len ->
                    match readGuest sess.UserProc va dst dstOff len with
                    | Ok () -> true
                    | Error _ -> false
                WriteGuest = fun va src srcOff len ->
                    match writeGuest sess.UserProc va src srcOff len with
                    | Ok () -> true
                    | Error _ -> false
                InstallCodeRx = fun codeVa codeBytes ->
                    let codePages = (codeBytes.Length + pageSize - 1) / pageSize
                    match allocDualRegion sess.UserProc codeVa codePages with
                    | Error _ -> Error ("allocDualRegion failed at 0x" + string codeVa)
                    | Ok regId ->
                        match writeDualCode sess.UserProc regId 0 codeBytes with
                        | Error _ -> Error "writeDualCode failed"
                        | Ok () ->
                            match sealRegionRx sess.UserProc regId with
                            | Error _ -> Error "sealRegionRx failed"
                            | Ok () -> Ok codeVa
                ExchangeRequest = fun req ->
                    match ensureWorker () with
                    | Error e -> Error e
                    | Ok w ->
                        let reqBytes = encodeRequest req
                        match Rbt.Ipc.MemPipe.writeMessageBytes w.Endpoint 1u reqBytes with
                        | Error e -> Error ("mempipe write: " + e)
                        | Ok _ ->
                            match w.PumpUntilPending 16000000 with
                            | Error e -> Error ("mempipe pump: " + e)
                            | Ok () ->
                                match Rbt.Ipc.MemPipe.readMessageBytes w.Endpoint 0 with
                                | Error e -> Error ("mempipe read: " + e)
                                | Ok None -> Error "mempipe closed before reply"
                                | Ok (Some (_k, respBytes)) -> decodeResponse respBytes
                Log = logFn
            }
            let rjsSess = createSession seedReq ops
            let compileScript (kind: int) (srcBytes: byte[]) : Result<int64, string> =
                if kind = KindPageScript then
                    compilePageScript rjsSess "inline:page.js" srcBytes
                else
                    compileClassicScript rjsSess "inline:script.js" srcBytes
            let resolverOpt =
                let fetcher =
                    match moduleFetch with
                    | Some f -> f
                    | None -> fun _ -> Error "module fetch unavailable"
                Some (Platform.VmDocumentSession.createModuleResolverWithSourceBase
                    fetcher
                    (fun cacheEntry mods edges entryIdx -> compileModuleGraph rjsSess cacheEntry mods edges entryIdx)
                    (Platform.RjsInstaller.lookupSourceBase rjsSess)
                    logFn)
            BrowserVmSlots.attachFull sess.State None engineQuery (Some compileScript) resolverOpt timerHints fetchAsync
            sess.OnClose <-
                Some (fun () ->
                    match workerOpt with
                    | Some w ->
                        workerOpt <- None
                        w.Close ()
                    | None -> ())
            Ok sess

let private hexDigit (n: int) : char =
    if n < 10 then char (48 + n) else char (87 + n)

let private i64ToHex (v: int64) : string =
    let u = uint64 v
    let mutable started = false
    let mutable s = ""
    for shift = 60 downto 0 do
        if shift % 4 = 0 then
            let d = int ((u >>> shift) &&& 0xFUL)
            if d <> 0 || started || shift = 0 then
                started <- true
                s <- s + string (hexDigit d)
    s

/// Dump new guest console output from `ConsoleOutputBase` (ctx+176 / ctx+184) and any
/// latched `ExceptionValue` (ctx+192). Returns the updated console cursor position.
let dumpVmConsole (sess: VmProbe.RvmSession) (label: string) (lastPos: int64) (logFn: string -> unit) : int64 =
    let ctxBase = 0x500000000000L
    let consoleBase = readGuestI64 sess.UserProc (ctxBase + 176L)
    let consolePos = readGuestI64 sess.UserProc (ctxBase + 184L)
    let excVal = readGuestI64 sess.UserProc (ctxBase + 192L)
    if excVal <> 0L then
        logFn ("[VM-EXC] " + label + " val=0x" + i64ToHex excVal)
    if consoleBase <> 0L && consolePos > lastPos then
        let total = consolePos - lastPos
        let take = if total > 2048L then 2048 else int total
        let buf = Array.zeroCreate<byte> take
        match readGuest sess.UserProc (consoleBase + lastPos) buf 0 take with
        | Ok () ->
            let mutable out = ""
            for i = 0 to take - 1 do
                let b = int buf.[i]
                if b = 10 || b = 13 then
                    out <- out + " | "
                elif b = 9 || (b >= 32 && b < 127) then
                    out <- out + string (char b)
            if out.Length > 0 then
                logFn ("[VM-CONSOLE] " + label + " bytes=" + string consolePos + ": " + out)
            else
                logFn ("[VM-CONSOLE] " + label + " bytes=" + string consolePos + " (non-ascii)")
        | Error _ ->
            logFn ("[VM-CONSOLE] " + label + " read failed pos=" + string consolePos)
        consolePos
    else
        lastPos
#endif

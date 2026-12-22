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
open UmSandbox
open PalProbe
open Platform.RjsAbi
open Platform.RjsInstaller

[<Literal>]
let private pageSize = 4096

[<Literal>]
let private rjsRoDataBaseVa = 0x5600D0000000L

[<Literal>]
let private rjsRoDataPages = 4096 // 16 MiB RW JIT RoData

[<Literal>]
let private rjsGlobalsBaseVa = 0x5600E0000000L

[<Literal>]
let private rjsGlobalsPages = 16 // 64 KiB RW JIT globals (GlobalLexicalEpoch = 1L at +0)

[<Literal>]
let private rjsExtraPages = 24576 // 96 MiB headroom: JIT RoData/globals + DualCodeWx slabs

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

let private readGuestI64 (sb: Sandbox) (va: int64) : int64 =
    let b = Array.zeroCreate<byte> 8
    match readGuest sb va b 0 8 with
    | Ok () -> readI64Le b 0
    | Error _ -> 0L

let private writeGuestI64 (sb: Sandbox) (va: int64) (v: int64) : bool =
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
            BrowserVmSlots.attach sess.State None engineQuery None None
            Ok sess
        | Some (workerElf, seedReq) ->
            // Initialize GlobalLexicalEpoch = 1L at rjsGlobalsBaseVa.
            writeGuestI64 sess.Sandbox rjsGlobalsBaseVa 1L |> ignore
            // Ensure NativeRootTableBase (ctx+360) and RegexScratchBase (ctx+408) are valid RW guest buffers
            // (used by timer/callback root allocation and regexp execution).
            if readGuestI64 sess.Sandbox (0x500000000000L + 360L) = 0L then
                writeGuestI64 sess.Sandbox (0x500000000000L + 360L) (rjsGlobalsBaseVa + 4096L) |> ignore
                writeGuestI64 sess.Sandbox (0x500000000000L + 368L) 256L |> ignore
            if readGuestI64 sess.Sandbox (0x500000000000L + 408L) = 0L then
                writeGuestI64 sess.Sandbox (0x500000000000L + 408L) (rjsGlobalsBaseVa + 36864L) |> ignore
                writeGuestI64 sess.Sandbox (0x500000000000L + 416L) 24576L |> ignore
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
                    match readGuest sess.Sandbox va dst dstOff len with
                    | Ok () -> true
                    | Error _ -> false
                WriteGuest = fun va src srcOff len ->
                    match writeGuest sess.Sandbox va src srcOff len with
                    | Ok () -> true
                    | Error _ -> false
                InstallCodeRx = fun codeVa codeBytes ->
                    let codePages = (codeBytes.Length + pageSize - 1) / pageSize
                    match allocDualRegion sess.Sandbox codeVa codePages with
                    | Error _ -> Error ("allocDualRegion failed at 0x" + string codeVa)
                    | Ok regId ->
                        match writeDualCode sess.Sandbox regId 0 codeBytes with
                        | Error _ -> Error "writeDualCode failed"
                        | Ok () ->
                            match sealRegionRx sess.Sandbox regId with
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
                Some (Platform.VmDocumentSession.createModuleResolver
                    fetcher
                    (fun cacheEntry mods edges entryIdx -> compileModuleGraph rjsSess cacheEntry mods edges entryIdx)
                    logFn)
            BrowserVmSlots.attach sess.State None engineQuery (Some compileScript) resolverOpt
            sess.OnClose <-
                Some (fun () ->
                    match workerOpt with
                    | Some w ->
                        workerOpt <- None
                        w.Close ()
                    | None -> ())
            Ok sess
#endif

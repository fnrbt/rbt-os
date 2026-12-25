#load "../os/cap_rpc.fs"
#load "../os/user_process.fs"
#load "../os/shm.fs"
#load "../os/chan.fs"
#load "../../browser/platform/src/RjsAbi.fs"
#load "../../browser/platform/src/RjsInstaller.fs"

open System
open Platform.RjsAbi
open Platform.RjsInstaller

let mutable passed = 0
let mutable failed = 0

let check (name: string) (cond: bool) =
    if cond then
        passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s" name

let expectShmOk name = function
    | Shm.Ok v -> passed <- passed + 1; v
    | Shm.Err e -> failed <- failed + 1; failwithf "FAIL: %s got Err %A" name e

let expectShmErr name want = function
    | Shm.Err e when e = want -> passed <- passed + 1
    | other -> failed <- failed + 1; printfn "FAIL: %s expected Err %A, got %A" name want other

let makeProc (d: UserProcess.Domain) =
    let codeVa = UserProcess.userWindowBase + 0x10000L
    let segs : UserProcess.SegmentSpec[] = [|
        { UserVa = codeVa; Pages = 1; Kind = UserProcess.CodeRx; InitialBytes = None }
    |]
    match UserProcess.spawn d segs codeVa UserProcess.defaultStackVa with
    | Ok p -> p
    | Error e -> failwithf "spawn failed: %A" e

// ============================================================================
// 1. Strict cross-process W^X enforcement via RwMapCount
// ============================================================================
printfn "--- 1. Cross-process W^X (RwMapCount) ---"
let root = UserProcess.createRoot 128 8
let workerProc = makeProc root
let vmProc = makeProc root

let wxShm = expectShmOk "wx create" (Shm.create root 2 Shm.fullRights)
let workerRwVa = UserProcess.userWindowBase + 0x30000000L
let vmRxVa = UserProcess.userWindowBase + 0x31000000L

// Cannot map ExecRead before sealing.
expectShmErr "wx RX rejected unsealed" Shm.Denied (Shm.mapInto wxShm vmProc vmRxVa 0 2 UserProcess.ExecRead)
ignore (expectShmOk "wx worker maps RW" (Shm.mapInto wxShm workerProc workerRwVa 0 2 UserProcess.ReadWrite))
check "wx RwMapCount = 1" (Shm.activeRwMapCount wxShm = 1)
// Cannot seal or map RX while worker still holds RW mapping.
expectShmErr "wx seal rejected while RW active" Shm.Denied (Shm.seal wxShm)
expectShmErr "wx RX rejected while RW active" Shm.Denied (Shm.mapInto wxShm vmProc vmRxVa 0 2 UserProcess.ExecRead)

// Worker unmaps RW -> seal succeeds -> RX succeeds -> subsequent RW / writeBytes rejected.
check "wx worker unmaps RW" (UserProcess.unmapSharedRegion workerProc workerRwVa = Ok ())
check "wx RwMapCount = 0 after unmap" (Shm.activeRwMapCount wxShm = 0)
expectShmOk "wx seal succeeds after unmap" (Shm.seal wxShm)
expectShmOk "wx seal idempotent" (Shm.seal wxShm)
expectShmErr "wx writeBytes rejected after seal" Shm.Sealed (Shm.writeBytes wxShm 0L [| 1uy |] 0 1)
expectShmErr "wx RW map rejected after seal" Shm.Sealed (Shm.mapInto wxShm workerProc workerRwVa 0 1 UserProcess.ReadWrite)
ignore (expectShmOk "wx RX map succeeds after seal" (Shm.mapInto wxShm vmProc vmRxVa 0 2 UserProcess.ExecRead))
check "wx unmap vm RX" (UserProcess.unmapSharedRegion vmProc vmRxVa = Ok ())
Shm.release wxShm
check "wx refCount = 0" (Shm.refCount wxShm = 0)

// Reaping a process holding an RW mapping decrements RwMapCount so seal works afterwards.
let reapProc = makeProc root
let reapShm = expectShmOk "reap create" (Shm.create root 1 Shm.fullRights)
ignore (expectShmOk "reap map RW" (Shm.mapInto reapShm reapProc workerRwVa 0 1 UserProcess.ReadWrite))
check "reap RwMapCount = 1" (Shm.activeRwMapCount reapShm = 1)
expectShmErr "reap seal blocked" Shm.Denied (Shm.seal reapShm)
UserProcess.kill reapProc
check "reap RwMapCount = 0 after kill" (Shm.activeRwMapCount reapShm = 0)
expectShmOk "reap seal allowed after kill" (Shm.seal reapShm)
Shm.release reapShm

// ============================================================================
// 2. RjsAbi SHM request/response round-trip & bounds validation
// ============================================================================
printfn "--- 2. RjsAbi SHM round-trip ---"
let baseReq : RjsCompileRequest = {
    Kind = KindClassicScript
    Flags = 0
    TargetArch = ArchX86_64
    CodeVaCursor = 0x460004000000L
    DataVaCursor = 0x560008000000L
    HeapBaseVa = 0x500000000620L
    PermBaseVa = 0x500040000000L
    PermFreeCursor = 0
    NextFuncIdx = 16
    NextSourceId = 1
    NextIcSlotIndex = 0
    NextShapeCounter = 1L
    FuncTableBaseVa = 0x520000000000L
    FuncMetaBaseVa = 0x528000000000L
    ActivationCountVa = 0x500100014000L
    IcDataBaseVa = 0x560070000000L
    ShapeTableBaseVa = 0x560080000000L
    ImportTableBaseVa = 0x530000400000L
    GlobalLexicalEpochVa = 0x560090000000L
    IcSlowGetVa = 0x460001001000L
    TypeErrorThrowVa = 0x460001002000L
    GcTrampolineVa = 0x460001003000L
    TypeErrorDiagBaseVa = 0x500100000000L
    ComputedKeyWriteFlagVa = 0x500100800130L
    TypedArrayFastCacheVa = 0x500122000000L
    NextSymbolId = 1
    EntryModuleIndex = 0
    SourceShmBytes = 0
    Modules = [||]
    Edges = [||]
    Builtins = [||]
    ImportSlots = [||]
    NameSymbols = [||]
    WordCache = [||]
    GlobalIcs = [||]
}

// Inline request round-trip (backwards compatible)
let inlineSrc = utf8Encode "export const x = 1;"
let inlineReq = { baseReq with Modules = [| { Url = "a.js"; BaseUrl = "a.js"; SourceUtf8 = inlineSrc; SourceId = 1; ShmSourceOffset = 0; ShmSourceLength = 0 } |] }
match decodeRequest (encodeRequest inlineReq) with
| Error e -> check ("inline decode: " + e) false
| Ok d ->
    check "inline req preserved" (d.SourceShmBytes = 0 && d.Modules.Length = 1 && d.Modules.[0].SourceUtf8 = inlineSrc && d.Modules.[0].ShmSourceLength = 0)

// SHM request omits source bytes from wire payload
let bigLen = 8192
let shmReq = {
    baseReq with
        Flags = ReqFlagSourceInShm
        SourceShmBytes = bigLen
        Modules = [|
            { Url = "a.js"; BaseUrl = "a.js"; SourceUtf8 = [||]; SourceId = 1; ShmSourceOffset = 0; ShmSourceLength = 4000 }
            { Url = "b.js"; BaseUrl = "b.js"; SourceUtf8 = [||]; SourceId = 2; ShmSourceOffset = 4000; ShmSourceLength = 4192 }
        |]
}
let shmWire = encodeRequest shmReq
check "shm wire omits source bytes" (shmWire.Length < 1024)
match decodeRequest shmWire with
| Error e -> check ("shm req decode: " + e) false
| Ok d ->
    check "shm req fields" (
        (d.Flags &&& ReqFlagSourceInShm) <> 0 &&
        d.SourceShmBytes = bigLen &&
        d.Modules.Length = 2 &&
        d.Modules.[0].SourceUtf8.Length = 0 &&
        d.Modules.[0].ShmSourceOffset = 0 &&
        d.Modules.[0].ShmSourceLength = 4000 &&
        d.Modules.[1].ShmSourceOffset = 4000 &&
        d.Modules.[1].ShmSourceLength = 4192)

// Reject out-of-bounds SHM slice
let badShmWire = Array.copy shmWire
// Shrink SourceShmBytes at 0x100 to 100 bytes
badShmWire.[0x100] <- 100uy
badShmWire.[0x101] <- 0uy
badShmWire.[0x102] <- 0uy
badShmWire.[0x103] <- 0uy
check "reject OOB SHM module slice" (match decodeRequest badShmWire with Error _ -> true | Ok _ -> false)

// Helper to craft minimal RJSP wire buffer with optional RespFlagCodeInShm
let makeRjsp (status: int) (codeInShm: bool) (codeOff: int) (codeLen: int) (entryVa: int64) : byte[] =
    let b = Array.zeroCreate<byte> ResponseHeaderSize
    let wr32 off v =
        b.[off] <- byte (v &&& 0xFF)
        b.[off + 1] <- byte ((v >>> 8) &&& 0xFF)
        b.[off + 2] <- byte ((v >>> 16) &&& 0xFF)
        b.[off + 3] <- byte ((v >>> 24) &&& 0xFF)
    let wr64 off (v: int64) =
        wr32 off (int (v &&& 0xFFFFFFFFL))
        wr32 (off + 4) (int ((v >>> 32) &&& 0xFFFFFFFFL))
    wr32 0x00 ResponseMagic
    wr32 0x04 AbiVersion
    wr32 0x08 ResponseHeaderSize
    wr32 0x0C ((status &&& 0xFFFF) ||| (if codeInShm then RespFlagCodeInShm <<< 16 else 0))
    wr64 0x20 entryVa
    wr32 0x48 codeOff
    wr32 0x4C codeLen
    b

match decodeResponse (makeRjsp StatusOk true 0 6000 0x460004000000L) with
| Error e -> check ("rjsp shm decode: " + e) false
| Ok r ->
    check "rjsp shm fields" (r.Status = StatusOk && r.CodeInShm && r.CodeByteLength = 6000 && r.CodeBytes.Length = 0)
check "rjsp shm rejects nonzero codeOff"
    (match decodeResponse (makeRjsp StatusOk true 208 6000 0L) with Error _ -> true | Ok _ -> false)

// ============================================================================
// 3. Full zero-copy pipeline: HTTP -> ShmCap RO -> OsChan -> Worker -> RW ShmCap
//    -> unmap RW -> OsChan -> ring-0 Shm.seal -> RX map into Document VM
// ============================================================================
printfn "--- 3. End-to-end zero-copy pipeline ---"
let usedBefore = root.UsedPages
let (hostCh, workerCh) = OsChan.createPair OsChan.EndRing0 OsChan.EndRing3 OsChan.DefaultRingBytes OsChan.DefaultCapQueueSlots

// 3a. HTTP fills ShmCap with 6 KiB JS source, seals RO, attenuates RO.
let jsSource = Array.init 6000 (fun i -> byte (97 + (i % 26)))
let httpShm = expectShmOk "http shm create" (Shm.create root 2 Shm.fullRights)
expectShmOk "http shm write" (Shm.writeBytes httpShm 0L jsSource 0 jsSource.Length)
expectShmOk "http shm seal" (Shm.seal httpShm)
let httpRo = expectShmOk "http shm attenuate RO" (Shm.attenuateReadOnly httpShm)
Shm.release httpShm

// 3b. Host clones RO handle and sends over OsChan with RJSR metadata only.
let txCap = expectShmOk "host clone ro for tx" (Shm.clone httpRo)
let txReq = {
    baseReq with
        Flags = ReqFlagSourceInShm
        SourceShmBytes = jsSource.Length
        Modules = [| { Url = "https://example.test/big.js"; BaseUrl = "https://example.test/big.js"; SourceUtf8 = [||]; SourceId = 1; ShmSourceOffset = 0; ShmSourceLength = jsSource.Length } |]
}
let txBytes = encodeRequest txReq
check "host sendFramedWithCap"
    (match OsChan.sendFramedWithCap hostCh 1u txBytes (OsChan.ShmCap txCap) with Ok _ -> true | Error _ -> false)

// 3c. Worker receives RO ShmCap, verifies exact JS bytes, cannot write.
let fakeCode = Array.init 5000 (fun i -> byte ((0x90 + i * 7) &&& 0xFF))
match OsChan.tryRecvFramedWithCap workerCh with
| Ok (Some (1u, reqWire, OsChan.ShmCap inCap)) ->
    passed <- passed + 1
    match decodeRequest reqWire with
    | Error e -> check ("worker decode req: " + e) false
    | Ok wReq ->
        let readBack = Array.zeroCreate<byte> wReq.SourceShmBytes
        expectShmOk "worker reads RO source" (Shm.readBytes inCap 0L readBack 0 readBack.Length)
        check "worker source matches HTTP bytes" (readBack = jsSource)
        check "worker source cap is attenuated RO" (not inCap.Rights.CanWrite && not inCap.Rights.CanSeal && Shm.isSealed inCap)
        expectShmErr "worker cannot write sealed RO source" Shm.Sealed (Shm.writeBytes inCap 0L [| 0uy |] 0 1)
        Shm.release inCap
        // 3d. Worker allocates RW ShmCap, maps RW, writes emitted machine code, unmaps RW, moves back.
        let codeShm = expectShmOk "worker create code shm" (Shm.create root 2 Shm.fullRights)
        let wMapVa = UserProcess.userWindowBase + 0x32000000L
        ignore (expectShmOk "worker map code RW" (Shm.mapInto codeShm workerProc wMapVa 0 2 UserProcess.ReadWrite))
        expectShmOk "worker write machine code" (Shm.writeBytes codeShm 0L fakeCode 0 fakeCode.Length)
        check "worker unmap code RW before send" (UserProcess.unmapSharedRegion workerProc wMapVa = Ok ())
        let respWire = makeRjsp StatusOk true 0 fakeCode.Length 0x460004000000L
        check "worker sendFramedWithCap code"
            (match OsChan.sendFramedWithCap workerCh 1u respWire (OsChan.ShmCap codeShm) with Ok _ -> true | Error _ -> false)
| other ->
    failed <- failed + 1
    printfn "FAIL: worker recv got %A" other

// 3e. Host receives RJSP + codeShm, seals it, maps RX directly into vmProc via RjsInstaller!
let mutable installedCode = [||]
let vmCodeVa = UserProcess.userWindowBase + 0x33000000L
let mutable pendingCode : (Shm.ShmCap * int) option = None
let codeReg = Array.zeroCreate<byte> 24 // cnt + slot0(start,end)
let fakeOps : RjsHostOps = {
    ReadGuest = fun _va _dst _off _len -> true
    WriteGuest = fun _va _src _off _len -> true
    InstallCodeRx = fun va _bytes ->
        match pendingCode with
        | None -> Error "missing pending code shm"
        | Some (cap, len) ->
            pendingCode <- None
            match Shm.seal cap with
            | Shm.Err e -> Shm.release cap; Error (sprintf "seal failed: %A" e)
            | Shm.Ok () ->
                let pages = (len + 4095) / 4096
                match Shm.mapInto cap vmProc va 0 pages UserProcess.ExecRead with
                | Shm.Err e -> Shm.release cap; Error (sprintf "mapInto RX failed: %A" e)
                | Shm.Ok _ ->
                    // Verify exact bytes mapped into vmProc!
                    let verify = Array.zeroCreate<byte> len
                    match UserProcess.readGuest vmProc va verify 0 len with
                    | Ok () -> installedCode <- verify
                    | Error _ -> ()
                    Shm.release cap
                    Ok va
    ExchangeRequest = fun _ ->
        match OsChan.tryRecvFramedWithCap hostCh with
        | Ok (Some (1u, respWire, OsChan.ShmCap codeCap)) ->
            match decodeResponse respWire with
            | Ok r when r.CodeInShm ->
                pendingCode <- Some (codeCap, r.CodeByteLength)
                Ok r
            | Ok r -> Shm.release codeCap; Ok r
            | Error e -> Shm.release codeCap; Error e
        | other -> Error (sprintf "unexpected recv: %A" other)
    Log = fun _ -> ()
}
let sess = createSession { baseReq with CodeVaCursor = vmCodeVa } fakeOps
ignore codeReg
match sess.Ops.ExchangeRequest txReq with
| Error e -> check ("host exchange: " + e) false
| Ok resp ->
    match installResponse sess resp with
    | Error e -> check ("installResponse: " + e) false
    | Ok entryVa ->
        check "installResponse returned entryVa" (entryVa = 0x460004000000L)
        check "vm mapped exact machine code bytes" (installedCode = fakeCode)
        check "CodeVaCursor advanced past 5000B -> +8192B" (sess.CodeVaCursor = vmCodeVa + 8192L)

// Cleanup and verify ZERO leaked Shm pages.
Shm.release httpRo
OsChan.closeEnd hostCh
OsChan.closeEnd workerCh
check "vm RX unmap" (UserProcess.unmapSharedRegion vmProc vmCodeVa = Ok ())

// ============================================================================
// 4. RJSZ packed [codePages | metaPages] envelope -> seal -> read meta ->
//    map strictly [0, codePages) ExecRead (metadata pages NOT mapped in VM)
// ============================================================================
printfn "--- 4. RJSZ packed [codePages | metaPages] ---"
let rjszCode = Array.init 5000 (fun i -> byte ((0xC3 + i * 3) &&& 0xFF))
let rjszMeta = makeRjsp StatusOk true 0 rjszCode.Length 0x460004000000L
let rjszCodePages = (rjszCode.Length + 4095) / 4096
let rjszMetaOff = rjszCodePages * 4096
let rjszMetaPages = (rjszMeta.Length + 4095) / 4096
let rjszTotalPages = rjszCodePages + rjszMetaPages
let rjszShm = expectShmOk "rjsz create" (Shm.create root rjszTotalPages Shm.fullRights)
let rjszRwVa = UserProcess.userWindowBase + 0x34000000L
ignore (expectShmOk "rjsz worker map RW" (Shm.mapInto rjszShm workerProc rjszRwVa 0 rjszTotalPages UserProcess.ReadWrite))
expectShmOk "rjsz write code" (Shm.writeBytes rjszShm 0L rjszCode 0 rjszCode.Length)
expectShmOk "rjsz write meta" (Shm.writeBytes rjszShm (int64 rjszMetaOff) rjszMeta 0 rjszMeta.Length)
check "rjsz worker unmap RW" (UserProcess.unmapSharedRegion workerProc rjszRwVa = Ok ())
expectShmOk "rjsz ring-0 seal" (Shm.seal rjszShm)
let rjszReadMeta = Array.zeroCreate<byte> rjszMeta.Length
expectShmOk "rjsz ring-0 read meta" (Shm.readBytes rjszShm (int64 rjszMetaOff) rjszReadMeta 0 rjszMeta.Length)
match decodeResponse rjszReadMeta with
| Error e -> check ("rjsz decode meta: " + e) false
| Ok r ->
    check "rjsz decoded meta matches" (r.Status = StatusOk && r.CodeInShm && r.CodeByteLength = rjszCode.Length)
let rjszRxVa = UserProcess.userWindowBase + 0x35000000L
ignore (expectShmOk "rjsz map strictly codePages RX" (Shm.mapInto rjszShm vmProc rjszRxVa 0 rjszCodePages UserProcess.ExecRead))
let rjszVerifyCode = Array.zeroCreate<byte> rjszCode.Length
check "rjsz vm reads exact code bytes" (UserProcess.readGuest vmProc rjszRxVa rjszVerifyCode 0 rjszCode.Length = Ok () && rjszVerifyCode = rjszCode)
let rjszProbeMeta = Array.zeroCreate<byte> 16
check "rjsz meta page NOT mapped in vmProc"
    (match UserProcess.readGuest vmProc (rjszRxVa + int64 rjszMetaOff) rjszProbeMeta 0 16 with Error _ -> true | Ok () -> false)
check "rjsz vm RX unmap" (UserProcess.unmapSharedRegion vmProc rjszRxVa = Ok ())
Shm.release rjszShm

check "zero leaked shm pages" (root.UsedPages = usedBefore)

printfn "RESULT: %d passed, %d failed" passed failed
if failed > 0 then exit 1

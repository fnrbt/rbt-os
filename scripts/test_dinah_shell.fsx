#load "../user/dinah/DinahShell.fs"

open System
open System.IO
open System.Text
open System.Text.RegularExpressions
open DinahShell

let mutable passed = 0
let mutable failed = 0

let check (name: string) (cond: bool) =
    if cond then
        passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s" name

let checkEq<'T when 'T : equality> (name: string) (actual: 'T) (expected: 'T) =
    if actual = expected then
        passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s (expected=%A, actual=%A)" name expected actual

// Helper simulating Dinah's machine(...) + scratch[0..64] host surface.
let newHarness () =
    let buf, scratch = createArrayScratch ()
    let session = createSession scratch (buildDemoEnvironment ())
    let status () = int64 buf.[scratchBytes]
    let inlineText (s: string) =
        let raw = Encoding.UTF8.GetBytes s
        for i = 0 to raw.Length - 1 do buf.[i] <- raw.[i]
        int64 raw.Length
    let spelling () =
        let mutable n = 0
        while n < scratchBytes && buf.[n] <> 0uy do n <- n + 1
        Encoding.UTF8.GetString(buf, 0, n)
    let stage (raw: byte[]) =
        let struct (_, r0) = session.Call 0L opStageReset 0L
        checkEq "stage reset rc" r0 errOk
        let mutable off = 0
        while off < raw.Length do
            let n = min scratchBytes (raw.Length - off)
            for i = 0 to n - 1 do buf.[i] <- raw.[off + i]
            let struct (stored, rc) = session.Call 0L opStageAppend (int64 n)
            checkEq "stage append rc" rc errOk
            checkEq "stage append len" stored (int64 (off + n))
            off <- off + n
    let readAll (total: int64) : byte[] =
        let n = int total
        let out = Array.zeroCreate<byte> n
        let mutable off = 0
        while off < n do
            let struct (got, rc) = session.Call 0L opReadResult (int64 off)
            checkEq "readResult rc" rc errOk
            check "readResult chunk bounded" (got > 0L && got <= int64 scratchBytes)
            for i = 0 to int got - 1 do out.[off + i] <- buf.[i]
            off <- off + int got
        out
    buf, session, status, inlineText, spelling, stage, readAll

// 1. Built-in kernel bootProbe()
check "DinahShell.bootProbe passes" (DinahShell.bootProbe ())

// 2. Wire constant parity against user/dinah/cap_shell.dinah
let capShellPath = Path.Combine(__SOURCE_DIRECTORY__, "..", "user", "dinah", "cap_shell.dinah")
let capShellSrc = File.ReadAllText capShellPath
let expectDinahConst (dinahName: string) (fsVal: int64) =
    let m = Regex.Match(capShellSrc, sprintf @"^var\s+%s\s*=\s*(\d+)" dinahName, RegexOptions.Multiline)
    check (sprintf "cap_shell.dinah defines %s" dinahName) m.Success
    if m.Success then
        checkEq (sprintf "parity %s" dinahName) (int64 m.Groups.[1].Value) fsVal

expectDinahConst "FLAG_TEXT"         flagText
expectDinahConst "FLAG_QUEUED"       flagQueued
expectDinahConst "OP_FINISH"         opFinish
expectDinahConst "OP_CANCEL"         opCancel
expectDinahConst "FLAG_CAP_ARG"      flagCapArg
expectDinahConst "OP_STAGE_RESET"    opStageReset
expectDinahConst "OP_STAGE_APPEND"   opStageAppend
expectDinahConst "FLAG_STAGED_TEXT"  flagStagedText
expectDinahConst "FLAG_STAGED_BYTES" flagStagedBytes
expectDinahConst "OP_READ_RESULT"    opReadResult
expectDinahConst "SCRATCH_BYTES"     (int64 scratchBytes)
expectDinahConst "MAX_TEXT_BYTES"    (int64 maxTextBytes)
expectDinahConst "MAX_BLOB_BYTES"    (int64 maxBlobBytes)
expectDinahConst "ERR_CLOSED"        errClosed
expectDinahConst "ERR_UNKNOWN"       errUnknown
expectDinahConst "ERR_BAD_TYPE"      errBadType
expectDinahConst "ERR_EXHAUSTED"     errExhausted
expectDinahConst "ERR_DENIED"        errDenied

// 3. Discovery & signature packing
do
    let _, session, status, inlineText, spelling, _, _ = newHarness ()
    let struct (_, rc) = session.Call 0L 0L -1L
    checkEq "env describe rc" rc errOk
    checkEq "env status byte" (status ()) errOk
    checkEq "env spelling" (spelling ()) "Environment/1"

    let struct (e0, rc0) = session.Call 0L 0L 0L
    checkEq "env ordinal 0 rc" rc0 errOk
    checkEq "env ordinal 0 name" (spelling ()) "service"
    checkEq "env ordinal 0 sig" e0 (2L ||| (int64 wordKind <<< 16) ||| (int64 textKind <<< 24))

    let struct (e1, rc1) = session.Call 0L 0L 1L
    checkEq "env ordinal 1 rc" rc1 errOk
    checkEq "env ordinal 1 name" (spelling ()) "resolve"
    checkEq "env ordinal 1 sig" e1 (3L ||| (int64 textKind <<< 16) ||| (int64 objectKind <<< 24))

    let struct (_, rc2) = session.Call 0L 0L 2L
    checkEq "env ordinal 2 end" rc2 errUnknown
    checkEq "env status byte on unknown" (status ()) errUnknown

    // Discover Task/1 cap-arg signature (input == objectKind)
    let struct (taskH, tRc) = session.Call 0L (3L ||| flagText) (inlineText "task")
    checkEq "resolve task" tRc errOk
    let struct (inspectSig, isRc) = session.Call taskH 0L 0L
    checkEq "task ordinal 0 rc" isRc errOk
    checkEq "task ordinal 0 name" (spelling ()) "inspect"
    checkEq "task inspect input kind" ((inspectSig >>> 16) &&& 255L) (int64 objectKind)
    checkEq "task inspect output kind" ((inspectSig >>> 24) &&& 255L) (int64 wordKind)
    session.Call taskH 1L 0L |> ignore
    checkEq "discovery liveCount" (session.LiveCount ()) 0

// 4. Lexical ticket reuse over 100 iterations without ticket recycling
do
    let _, session, _, inlineText, _, _, _ = newHarness ()
    let mutable prevHandle = -1L
    for _ = 1 to 100 do
        let struct (h, rc) = session.Call 0L (3L ||| flagText) (inlineText "fonts")
        checkEq "loop resolve fonts" rc errOk
        if prevHandle > 0L then
            let struct (_, staleRc) = session.Call prevHandle 2L 0L
            checkEq "previous ticket stays stale" staleRc errClosed
        let struct (defFont, dfRc) = session.Call h 2L 0L
        checkEq "default font rc" dfRc errOk
        checkEq "default font id" defFont 1L
        let struct (_, relRc) = session.Call h 1L 0L
        checkEq "release fonts" relRc errOk
        prevHandle <- h
    checkEq "zero leaked tickets after 100 iterations" (session.LiveCount ()) 0
    let struct (_, rootRelRc) = session.Call 0L 1L 0L
    checkEq "cannot release root" rootRelRc errDenied

// 5. Extended Text boundary checks (0B, 64B, 65B, 257B, 4096B, 4097B rejected)
do
    let _, session, _, inlineText, _, stage, readAll = newHarness ()
    let struct (fsH, _) = session.Call 0L (3L ||| flagText) (inlineText "fs")
    let struct (noteH, _) = session.Call fsH (2L ||| flagText) (inlineText "notes/boundary.txt")
    for len in [ 0; 1; 64; 65; 128; 257; 4096 ] do
        let text = String('A', len)
        let raw = Encoding.UTF8.GetBytes text
        stage raw
        let struct (w, wRc) = session.Call noteH (3L ||| flagStagedText) (int64 raw.Length)
        checkEq (sprintf "staged text write len=%d rc" len) wRc errOk
        checkEq (sprintf "staged text write len=%d count" len) w (int64 raw.Length)
        let struct (rLen, rRc) = session.Call noteH 2L 0L
        checkEq (sprintf "text read len=%d rc" len) rRc errOk
        checkEq (sprintf "text read len=%d count" len) rLen (int64 raw.Length)
        let got = Encoding.UTF8.GetString(readAll rLen)
        checkEq (sprintf "text read len=%d content" len) got text

    // Oversized text (4097B) must be rejected cleanly and clear staging
    let tooBig = Encoding.UTF8.GetBytes(String('Z', maxTextBytes + 1))
    stage tooBig
    let struct (_, bigRc) = session.Call noteH (3L ||| flagStagedText) (int64 tooBig.Length)
    checkEq "4097B staged text rejected" bigRc errBadType
    checkEq "staging cleared after rejected text" (session.StagedLength ()) 0

    // Staging length mismatch rejected and cleared
    let sample = Encoding.UTF8.GetBytes "hello"
    stage sample
    let struct (_, mismatchRc) = session.Call noteH (3L ||| flagStagedText) 99L
    checkEq "staged length mismatch rejected" mismatchRc errBadType
    checkEq "staging cleared after mismatch" (session.StagedLength ()) 0

    // UTF-8 multi-byte text (>64B in bytes) round-trips faithfully
    let utf8Str = String.replicate 20 "rbt-λ-"
    let utf8Raw = Encoding.UTF8.GetBytes utf8Str
    check "utf8 sample > 64 bytes" (utf8Raw.Length > 64)
    stage utf8Raw
    let struct (uw, uwRc) = session.Call noteH (3L ||| flagStagedText) (int64 utf8Raw.Length)
    checkEq "utf8 write rc" uwRc errOk
    checkEq "utf8 write bytes" uw (int64 utf8Raw.Length)
    let struct (ur, urRc) = session.Call noteH 2L 0L
    checkEq "utf8 read rc" urRc errOk
    checkEq "utf8 read content" (Encoding.UTF8.GetString(readAll ur)) utf8Str

    session.Call noteH 1L 0L |> ignore
    session.Call fsH 1L 0L |> ignore
    checkEq "text test liveCount" (session.LiveCount ()) 0

// 6. Extended Bytes boundaries (0B, 64B, 65B, 192B, 65536B, 65537B rejected)
do
    let buf, session, _, inlineText, _, stage, readAll = newHarness ()
    let struct (echoH, _) = session.Call 0L (3L ||| flagText) (inlineText "echo")
    for len in [ 0; 64; 65; 192; 4096; maxBlobBytes ] do
        let payload = Array.init len (fun i -> byte ((i * 53 + 7) &&& 255))
        stage payload
        let struct (rLen, rRc) = session.Call echoH (2L ||| flagStagedBytes) (int64 len)
        checkEq (sprintf "echo bytes len=%d rc" len) rRc errOk
        checkEq (sprintf "echo bytes len=%d count" len) rLen (int64 len)
        let got = readAll rLen
        checkEq (sprintf "echo bytes len=%d content" len) got payload

    // Out-of-bounds opReadResult offset rejected
    let struct (_, oobRc) = session.Call 0L opReadResult (int64 maxBlobBytes + 1L)
    checkEq "opReadResult oob rejected" oobRc errBadType

    // Appending past maxBlobBytes returns errExhausted
    let struct (_, _) = session.Call 0L opStageReset 0L
    let full = Array.zeroCreate<byte> maxBlobBytes
    stage full
    buf.[0] <- 0x42uy
    let struct (_, exRc) = session.Call 0L opStageAppend 1L
    checkEq "stage append past 64KiB exhausted" exRc errExhausted

    // Bad chunk sizes (0, 65) rejected
    let struct (_, zRc) = session.Call 0L opStageAppend 0L
    let struct (_, b65Rc) = session.Call 0L opStageAppend 65L
    checkEq "stage append 0 rejected" zRc errBadType
    checkEq "stage append 65 rejected" b65Rc errBadType

    session.DropAll ()
    checkEq "bytes DropAll liveCount" (session.LiveCount ()) 0
    checkEq "bytes DropAll stagedLen" (session.StagedLength ()) 0

// 7. Capability argument passing (input == 4) & attenuation enforcement
do
    let _, session, _, inlineText, _, stage, _ = newHarness ()
    let struct (fsH, _) = session.Call 0L (3L ||| flagText) (inlineText "fs")
    let struct (noteH, _) = session.Call fsH (2L ||| flagText) (inlineText "notes/welcome.txt")
    let content = Encoding.UTF8.GetBytes (String('X', 120))
    stage content
    let struct (_, wRc) = session.Call noteH (3L ||| flagStagedText) (int64 content.Length)
    checkEq "seed welcome note" wRc errOk
    let struct (roFsH, roRc) = session.Call fsH (3L ||| flagText) (inlineText "ro")
    checkEq "attenuate ro rc" roRc errOk
    let struct (_, mkRc) = session.Call roFsH (4L ||| flagText) (inlineText "notes/evil")
    checkEq "roFs denies mkdir" mkRc errDenied
    let struct (roNoteH, rnRc) = session.Call roFsH (2L ||| flagText) (inlineText "notes/welcome.txt")
    checkEq "roFs can open file" rnRc errOk
    let struct (_, rwRc) = session.Call roNoteH (3L ||| flagText) (inlineText "hacked")
    checkEq "roNote denies write" rwRc errDenied
    let struct (taskH, _) = session.Call 0L (3L ||| flagText) (inlineText "task")
    let struct (inspected, iRc) = session.Call taskH (2L ||| flagCapArg) roFsH
    checkEq "task.inspect(roFs) rc" iRc errOk
    checkEq "task.inspect(roFs) length" inspected 120L

    // Cannot pass root ticket 0 as capability arg
    let struct (_, rootArgRc) = session.Call taskH (2L ||| flagCapArg) 0L
    checkEq "flagCapArg root rejected" rootArgRc errDenied

    // Cannot pass stale ticket as capability arg
    session.Call roNoteH 1L 0L |> ignore
    let struct (_, staleArgRc) = session.Call taskH (2L ||| flagCapArg) roNoteH
    checkEq "flagCapArg stale rejected" staleArgRc errClosed

    // Cannot pass Word or Text where Cap is expected
    let struct (_, wordArgRc) = session.Call taskH 2L 42L
    let struct (_, textArgRc) = session.Call taskH (2L ||| flagText) (inlineText "nope")
    checkEq "word for cap arg rejected" wordArgRc errBadType
    checkEq "text for cap arg rejected" textArgRc errBadType

    // Conflicting flags / unknown high flag bits rejected
    let struct (_, conflictRc) = session.Call taskH (2L ||| flagText ||| flagCapArg) roFsH
    let struct (_, unknownFlagRc) = session.Call taskH (2L ||| (1L <<< 30)) 0L
    checkEq "conflicting flags rejected" conflictRc errBadType
    checkEq "unknown flag bit rejected" unknownFlagRc errBadType

    // Re-attenuating roFs to rw must fail with denied
    let struct (_, escalateRc) = session.Call roFsH (3L ||| flagText) (inlineText "rw")
    checkEq "roFs cannot re-escalate to rw" escalateRc errDenied

    session.DropAll ()
    checkEq "capArg DropAll liveCount" (session.LiveCount ()) 0

// 8. Promise pipelining: batch, cancel, denial propagation, stale ticket, maxPending
do
    let _, session, _, inlineText, _, _, _ = newHarness ()

    // Happy path: env.resolve("packages").count()
    let struct (p1, r1) = session.Call 0L (3L ||| flagQueued ||| flagText) (inlineText "packages")
    let struct (p2, r2) = session.Call p1 (2L ||| flagQueued) 0L
    checkEq "pipeline enqueue 1" r1 errOk
    checkEq "pipeline enqueue 2" r2 errOk
    check "pipeline tickets negative" (p1 < 0L && p2 < 0L && p2 < p1)
    checkEq "pipeline pending count" (session.PendingCount ()) 2

    // Non-pipeline call while pending is denied
    let struct (_, blockedRc) = session.Call 0L (3L ||| flagText) (inlineText "fonts")
    checkEq "non-pipeline call denied while pending" blockedRc errDenied

    let struct (count, finRc) = session.Call p2 opFinish 0L
    checkEq "pipeline finish rc" finRc errOk
    checkEq "pipeline packages count" count 3L
    checkEq "pipeline cleared after finish" (session.PendingCount ()) 0

    // Stale ticket cannot disturb a new batch
    let struct (q1, q1Rc) = session.Call 0L (3L ||| flagQueued ||| flagText) (inlineText "packages")
    checkEq "new batch q1" q1Rc errOk
    let struct (_, staleFinRc) = session.Call p2 opFinish 0L
    checkEq "stale ticket finish rejected" staleFinRc errClosed
    let struct (_, staleChainRc) = session.Call p1 (2L ||| flagQueued) 0L
    checkEq "stale ticket enqueue rejected" staleChainRc errClosed
    let struct (_, cancelRc) = session.Call q1 opCancel 0L
    checkEq "cancel live batch" cancelRc errOk
    checkEq "pending count after cancel" (session.PendingCount ()) 0

    // Denial propagation: env.resolve("no-such").count()
    let struct (d1, dr1) = session.Call 0L (3L ||| flagQueued ||| flagText) (inlineText "no-such")
    let struct (d2, dr2) = session.Call d1 (2L ||| flagQueued) 0L
    checkEq "denied chain enqueue 1" dr1 errOk
    checkEq "denied chain enqueue 2" dr2 errOk
    let struct (dVal, dFinRc) = session.Call d2 opFinish 0L
    checkEq "denied chain finish payload zero" dVal 0L
    checkEq "denied chain finish rc" dFinRc errDenied
    checkEq "pending count after denied chain" (session.PendingCount ()) 0

    // Bound enforcement: maxPending = 7
    let struct (rootP, _) = session.Call 0L (3L ||| flagQueued ||| flagText) (inlineText "packages")
    for _ = 2 to maxPending do
        let struct (_, rc) = session.Call rootP (2L ||| flagQueued) 0L
        checkEq "pipeline fill within bound" rc errOk
    let struct (_, overflowRc) = session.Call rootP (2L ||| flagQueued) 0L
    checkEq "pipeline overflow exhausted" overflowRc errExhausted
    let struct (_, _) = session.Call rootP opCancel 0L
    checkEq "pipeline cleared after overflow cancel" (session.PendingCount ()) 0

// 9. Slot table exhaustion & clean recovery after release
do
    let _, session, _, inlineText, _, _, _ = newHarness ()
    let handles = Array.zeroCreate<int64> (maxSlots - 1)
    for i = 0 to maxSlots - 2 do
        let struct (h, rc) = session.Call 0L (3L ||| flagText) (inlineText "fonts")
        checkEq (sprintf "fill slot %d" i) rc errOk
        handles.[i] <- h
    let struct (_, fullRc) = session.Call 0L (3L ||| flagText) (inlineText "fonts")
    checkEq "64th child exhausted" fullRc errExhausted
    let struct (_, relRc) = session.Call handles.[0] 1L 0L
    checkEq "release slot 0" relRc errOk
    let struct (freshH, freshRc) = session.Call 0L (3L ||| flagText) (inlineText "fonts")
    checkEq "slot recovered after release" freshRc errOk
    check "fresh ticket differs from released ticket" (freshH <> handles.[0])
    session.DropAll ()
    checkEq "final LiveCount zero" (session.LiveCount ()) 0

printfn "test_dinah_shell: %d passed, %d failed" passed failed
if failed > 0 then exit 1

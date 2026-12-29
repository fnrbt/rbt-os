module DinahShell

// ============================================================================
// Dinah Shape Capability Shell — Widened CapRpc Marshalling Adapter
//
// Matches user/dinah/cap_shell.dinah bit-for-bit over the existing rbt-os
// Dinah machine ABI (native/rbt-os.dinah):
//   machine(handle, methodId, arg)  -> syscall 0xd0 (RDI, RSI, RDX, R10=scratch)
//   scratch[0..63]                  -> 64-byte inline text / chunked transfer
//   scratch[64]                     -> read-only status byte returned in RDX
//
// Extensions over user/components/foreign_app.fs's minimal bridge:
//   1. Capability argument passing (input == 4, flagCapArg): resolves a
//      caller-local ticket into the referenced capability (root ticket 0 is
//      explicitly denied so a shell command never leaks ambient authority).
//   2. Extended Text (input == 2, >64B up to 4096B) and Bytes (input == 3,
//      >64B up to 65536B) via chunked staging over scratch[0..63]. In kernel
//      mode, staged Bytes freeze into immutable FrozenBuf grants so zero
//      pointers ever cross between the Dinah heap and the F# GC heap.
//   3. Extended Text/Bytes results pulled in <=64B slices via opReadResult.
//   4. Bounded promise pipelining (maxPending = 7) supporting Empty/Word/Text
//      and capability-arg sends with monotonic negative answer tickets.
//   5. Lexical hygiene observability via Session.LiveCount() and non-reused
//      monotonic ticket IDs so stale handles always fail with errClosed.
//
// Zero ambient authority, zero mutable module-level globals.
// ============================================================================

let emptyKind       = 0
let wordKind        = 1
let textKind        = 2
let bytesKind       = 3
let objectKind      = 4
let descriptionKind = 5
let errorKind       = 6
let moduleKind      = 8

let errOk        = 0L
let errClosed    = 1L
let errUnknown   = 2L
let errBadType   = 3L
let errExhausted = 4L
let errDenied    = 5L

// Method flags — bit-for-bit identical to user/dinah/cap_shell.dinah.
let flagText        = 65536L       // 1 << 16: inline 1..64B Text in scratch[0..63]
let flagQueued      = 131072L      // 1 << 17: enqueue pipelined send
let opFinish        = 262144L      // 1 << 18: await pipelined word/error answer
let opCancel        = 524288L      // 1 << 19: discard active pipeline batch
let flagCapArg      = 1048576L     // 1 << 20: arg is a client capability ticket
let opStageReset    = 2097152L     // 1 << 21: clear host staging buffer
let opStageAppend   = 4194304L     // 1 << 22: append 1..64B scratch chunk to staging
let flagStagedText  = 8388608L     // 1 << 23: invoke with staged Text payload
let flagStagedBytes = 16777216L    // 1 << 24: invoke with staged Bytes payload
let opReadResult    = 33554432L    // 1 << 25: read <=64B slice of staged response

let scratchBytes = 64
let maxTextBytes = 4096
let maxBlobBytes = 65536
let maxSlots     = 64
let maxPending   = 7

// Tagged small-integer bounds matching native/rbt-os.dinah (63-bit signed).
let private minTagged = -0x4000000000000000L
let private maxTagged = 0x4000000000000000L

// ============================================================================
// Portable UTF-8 / logging helpers (HOST_TEST uses BCL; kernel uses rbt-os)
// ============================================================================

#if HOST_TEST
let private utf8ByteLen (s: string) = System.Text.Encoding.UTF8.GetByteCount s
let private utf8ToBytes (s: string) = System.Text.Encoding.UTF8.GetBytes s
let private utf8FromBytes (data: byte[]) (len: int) =
    if len <= 0 then ""
    else System.Text.Encoding.UTF8.GetString(data, 0, len)
let private logLine (s: string) = printfn "%s" s
#else
let private utf8ByteLen (s: string) = int (strByteLen s)
let private utf8ToBytes (s: string) =
    let n = int (strByteLen s)
    let out = Array.zeroCreate<byte> n
    for i = 0 to n - 1 do out.[i] <- byte (strByteAt s i)
    out
let private utf8FromBytes (data: byte[]) (len: int) =
    if len <= 0 then ""
    else
        let h = bufAllocPrivate (len * 1<bytes>)
        if h = 0 then ""
        else
            let p = bufAtPtr h 0 len
            for i = 0 to len - 1 do kWr8 p (i * 1<bytes>) (int data.[i])
            let s = strFromBytes p (len * 1<bytes>)
            bufRelease h
            s
let private logLine (s: string) =
    putS s
    nl ()
#endif

let private copyBytes (dst: byte[]) (dstOff: int) (src: byte[]) (srcOff: int) (count: int) =
    for i = 0 to count - 1 do
        dst.[dstOff + i] <- src.[srcOff + i]

let private sliceBytes (src: byte[]) (len: int) =
    let out = Array.zeroCreate<byte> len
    copyBytes out 0 src 0 len
    out

// ============================================================================
// Scratch window abstraction (no untyped addresses; page-checked on ring-0)
// ============================================================================

type ScratchOps = {
    ReadSlice: int -> byte[] -> int -> int -> bool
    WriteSlice: int -> byte[] -> int -> int -> bool
    WriteStatus: byte -> unit
}

let createArrayScratch () =
    let buf = Array.zeroCreate<byte> (scratchBytes + 1)
    let ops : ScratchOps =
        { ReadSlice = fun off dst dstOff len ->
            if off < 0 || len < 0 || off + len > scratchBytes || dstOff < 0 || dstOff + len > dst.Length then false
            else
                copyBytes dst dstOff buf off len
                true
          WriteSlice = fun off src srcOff len ->
            if off < 0 || len < 0 || off + len > scratchBytes || srcOff < 0 || srcOff + len > src.Length then false
            else
                for i = 0 to len - 1 do buf.[off + i] <- src.[srcOff + i]
                true
          WriteStatus = fun code -> buf.[scratchBytes] <- code }
    buf, ops

// ============================================================================
// Capability value & service model (zero two-heap GC coupling)
// ============================================================================

type Sig = { Name: string; Id: int; Input: int; Output: int }

type Value =
    | Empty
    | Word of int64
    | Text of string
    | Bytes of byte[]
    | Cap of (int -> Value -> Value)
    | Desc of Sig
    | Err of int64

type Method = { Sig: Sig; Run: Value -> Value }

let kindOf value =
    match value with
    | Empty -> emptyKind
    | Word _ -> wordKind
    | Text _ -> textKind
    | Bytes _ -> bytesKind
    | Cap _ -> objectKind
    | Desc _ -> descriptionKind
    | Err _ -> errorKind

let methodOf id name input output run =
    { Sig = { Name = name; Id = id; Input = input; Output = output }; Run = run }

let service (name: string) (methods: Method[]) : Value =
    Cap (fun id arg ->
        if id = 0 then
            match arg with
            | Word -1L -> Text name
            | Word n when n >= 0L && n < int64 methods.Length -> Desc methods.[int n].Sig
            | _ -> Err errUnknown
        elif id = 1 then Empty
        else
            let mutable i = 0
            while i < methods.Length && methods.[i].Sig.Id <> id do i <- i + 1
            if i = methods.Length then Err errUnknown
            else
                let m = methods.[i]
                if kindOf arg <> m.Sig.Input then Err errBadType
                else
                    let result = m.Run arg
                    if kindOf result = errorKind || kindOf result = m.Sig.Output then result
                    else Err errBadType)

let environment (names: string[]) (resolve: string -> Value) : Value =
    service "Environment/1" [|
        methodOf 2 "service" wordKind textKind (fun arg ->
            match arg with
            | Word n when n >= 0L && n < int64 names.Length -> Text names.[int n]
            | _ -> Err errUnknown)
        methodOf 3 "resolve" textKind objectKind (fun arg ->
            match arg with
            | Text name -> resolve name
            | _ -> Err errBadType)
    |]

let private invoke target id arg =
    match target with
    | Cap fn -> fn id arg
    | _ -> Err errBadType

// ============================================================================
// Kernel FrozenBuf staging & CapRpc adapter (#if !HOST_TEST)
// ============================================================================

#if !HOST_TEST
let freezeBytes (data: byte[]) : FrozenBuf =
    let len = data.Length
    let h = bufAllocPrivate (len * 1<bytes>)
    if h = 0 then noFrozenBuf
    else
        let mutable off = 0
        while off < len do
            let n = min (len - off) (bufSpan h off)
            let p = bufAtPtr h off n
            for i = 0 to n - 1 do kWr8 p (i * 1<bytes>) (int data.[off + i])
            off <- off + n
        bufSetLen h len
        bufFreeze h

let unfreezeBytes (frozen: FrozenBuf) : byte[] option =
    let len = bufFrozenLength frozen
    if len < 0 || len > maxBlobBytes then None
    elif len = 0 then Some (Array.zeroCreate<byte> 0)
    else bufFrozenBytes frozen len

// Adapt an existing CapRpc.Value capability into DinahShell.Value without
// coupling either GC heap to the other: Text/Bytes cross via FrozenBuf copies.
let rec fromCapRpc (cap: CapRpc.Value) : Value =
    match cap with
    | CapRpc.Empty -> Empty
    | CapRpc.Word n -> Word n
    | CapRpc.Text s -> Text s
    | CapRpc.Bytes frozen ->
        match unfreezeBytes frozen with
        | Some raw -> Bytes raw
        | None -> Err errBadType
    | CapRpc.Description s ->
        Desc { Name = s.Name; Id = s.Id; Input = s.Input; Output = s.Output }
    | CapRpc.Error code -> Err (int64 code)
    | CapRpc.Capability _ | CapRpc.Remote _ ->
        Cap (fun id arg ->
            match toCapRpc arg with
            | CapRpc.Error code -> Err (int64 code)
            | wireArg ->
                let result = CapRpc.invoke cap id wireArg
                match wireArg with
                | CapRpc.Bytes b -> bufFrozenRelease b
                | _ -> ()
                let adapted = fromCapRpc result
                match result with
                | CapRpc.Bytes b -> bufFrozenRelease b
                | _ -> ()
                adapted)
    | _ -> Err errBadType

and toCapRpc (value: Value) : CapRpc.Value =
    match value with
    | Empty -> CapRpc.Empty
    | Word n -> CapRpc.Word n
    | Text s -> CapRpc.Text s
    | Bytes raw ->
        let frozen = freezeBytes raw
        if frozen = noFrozenBuf then CapRpc.Error CapRpc.exhausted
        else CapRpc.Bytes frozen
    | Desc s ->
        CapRpc.Description { Name = s.Name; Id = s.Id; Input = s.Input; Output = s.Output }
    | Err code -> CapRpc.Error (int code)
    | Cap _ -> CapRpc.Error CapRpc.badType
#endif

// ============================================================================
// Bridge session: ticket table, staging buffer, result buffer, pipeline queue
// ============================================================================

type Session = {
    Call: int64 -> int64 -> int64 -> struct (int64 * int64)
    LiveCount: unit -> int
    StagedLength: unit -> int
    PendingCount: unit -> int
    DropAll: unit -> unit
}

let createSession (scratch: ScratchOps) (rootCap: Value) : Session =
    let imports = Array.create maxSlots Empty
    let tickets = Array.create maxSlots -1L
    imports.[0] <- rootCap
    tickets.[0] <- 0L
    let mutable nextTicket = 1L

    // Host-side staging & result buffers (zero pointers exposed to Dinah).
    let stageBuf = Array.zeroCreate<byte> maxBlobBytes
    let mutable stageLen = 0
    let mutable resultBuf : byte[] = Array.zeroCreate<byte> 0
    let mutable resultLen = 0

    // Bounded promise pipeline state (mirrors CapRpc.serve / ForeignApp.bridge).
    let answers = Array.create maxPending Empty
    let mutable pipeCount = 0
    let mutable pipeNext = -1L

    let ok payload =
        scratch.WriteStatus 0uy
        struct (payload, errOk)

    let fail code =
        scratch.WriteStatus (byte code)
        struct (0L, code)

    let findSlot handle =
        if handle < 0L then -1
        else
            let mutable i = 0
            while i < maxSlots && tickets.[i] <> handle do i <- i + 1
            if i = maxSlots then -1 else i

    let insert cap =
        let mutable free = 1
        while free < maxSlots && tickets.[free] >= 0L do free <- free + 1
        if free = maxSlots || nextTicket = maxTagged then
            invoke cap 1 Empty |> ignore
            fail errExhausted
        else
            imports.[free] <- cap
            tickets.[free] <- nextTicket
            nextTicket <- nextTicket + 1L
            ok tickets.[free]

    let dropSlot slot =
        let target = imports.[slot]
        imports.[slot] <- Empty
        tickets.[slot] <- -1L
        invoke target 1 Empty |> ignore

    let clearPipeline () =
        for i = 0 to maxPending - 1 do answers.[i] <- Empty
        pipeCount <- 0

    let answerIndex ticket =
        if ticket <= pipeNext || ticket > pipeNext + int64 pipeCount then -1
        else pipeCount - 1 - int (ticket - pipeNext - 1L)

    let writeNameOut (text: string) (bits: int64) =
        let raw = utf8ToBytes text
        if raw.Length >= scratchBytes then fail errBadType
        else
            let terminated = Array.zeroCreate<byte> (raw.Length + 1)
            copyBytes terminated 0 raw 0 raw.Length
            if scratch.WriteSlice 0 terminated 0 terminated.Length then ok bits
            else fail errBadType

    let readInlineText len =
        if len <= 0L || len > int64 scratchBytes then Err errBadType
        else
            let n = int len
            let tmp = Array.zeroCreate<byte> n
            if not (scratch.ReadSlice 0 tmp 0 n) then Err errBadType
            else Text (utf8FromBytes tmp n)

    let consumeStagedText expected =
        let len = stageLen
        stageLen <- 0
        if expected < 0L || expected > int64 maxTextBytes || int64 len <> expected then Err errBadType
        else Text (utf8FromBytes stageBuf len)

    let consumeStagedBytes expected =
        let len = stageLen
        stageLen <- 0
        if expected < 0L || expected > int64 maxBlobBytes || int64 len <> expected then Err errBadType
        else Bytes (sliceBytes stageBuf len)

    let resolveCapArg argTicket =
        let slot = findSlot argTicket
        if slot < 0 then Err errClosed
        elif slot = 0 then Err errDenied
        else imports.[slot]

    let storeResultBytes (raw: byte[]) =
        if raw.Length > maxBlobBytes then fail errExhausted
        else
            resultBuf <- sliceBytes raw raw.Length
            resultLen <- raw.Length
            ok (int64 resultLen)

    let formatOutput id result =
        match result with
        | Empty -> ok 0L
        | Word n when n >= minTagged && n < maxTagged -> ok n
        | Word _ -> fail errBadType
        | Text name when id = 0 -> writeNameOut name 0L
        | Text s -> storeResultBytes (utf8ToBytes s)
        | Bytes raw -> storeResultBytes raw
        | Desc s ->
            let packed = int64 s.Id ||| (int64 s.Input <<< 16) ||| (int64 s.Output <<< 24)
            writeNameOut s.Name packed
        | Cap _ -> insert result
        | Err code -> fail code

    let call handle methodId arg =
        if methodId = opStageReset then
            stageLen <- 0
            ok 0L
        elif methodId = opStageAppend then
            if arg <= 0L || arg > int64 scratchBytes then fail errBadType
            elif stageLen + int arg > maxBlobBytes then fail errExhausted
            elif not (scratch.ReadSlice 0 stageBuf stageLen (int arg)) then fail errBadType
            else
                stageLen <- stageLen + int arg
                ok (int64 stageLen)
        elif methodId = opReadResult then
            if arg < 0L || arg > int64 resultLen then fail errBadType
            else
                let off = int arg
                let chunk = min scratchBytes (resultLen - off)
                if chunk = 0 then ok 0L
                elif scratch.WriteSlice 0 resultBuf off chunk then ok (int64 chunk)
                else fail errBadType
        else
            let queued      = methodId &&& flagQueued <> 0L
            let finish      = methodId = opFinish
            let cancel      = methodId = opCancel
            let capArg      = methodId &&& flagCapArg <> 0L
            let inlineText  = methodId &&& flagText <> 0L
            let stagedText  = methodId &&& flagStagedText <> 0L
            let stagedBytes = methodId &&& flagStagedBytes <> 0L
            let knownMask =
                65535L ||| flagText ||| flagQueued ||| opFinish ||| opCancel |||
                flagCapArg ||| flagStagedText ||| flagStagedBytes
            let argModeCount =
                (if inlineText then 1 else 0) +
                (if stagedText then 1 else 0) +
                (if stagedBytes then 1 else 0) +
                (if capArg then 1 else 0)
            if methodId < 0L || (methodId &&& ~~~knownMask) <> 0L || argModeCount > 1 then
                stageLen <- 0
                fail errBadType
            elif finish || cancel then
                let idx = answerIndex handle
                if idx < 0 then fail errClosed
                else
                    let chosen = if cancel then Empty else answers.[idx]
                    clearPipeline ()
                    if cancel then ok 0L
                    else
                        match chosen with
                        | Word n when n >= minTagged && n < maxTagged -> ok n
                        | Err code -> fail code
                        | _ -> fail errBadType
            elif pipeCount > 0 && not queued then
                stageLen <- 0
                fail errDenied
            else
                let id = int (methodId &&& 65535L)
                if methodId = 1L then
                    let slot = findSlot handle
                    if slot < 0 then fail errClosed
                    elif slot = 0 then fail errDenied
                    else
                        dropSlot slot
                        ok 0L
                elif queued then
                    if id < 2 || pipeCount >= maxPending then
                        stageLen <- 0
                        fail (if id < 2 then errBadType else errExhausted)
                    else
                        let wireArg =
                            if inlineText then readInlineText arg
                            elif stagedText then consumeStagedText arg
                            elif stagedBytes then consumeStagedBytes arg
                            elif capArg then resolveCapArg arg
                            elif arg = 0L then Word 0L
                            else Word arg
                        let receiver, staleHandle =
                            if pipeCount = 0 then
                                let slot = findSlot handle
                                if slot < 0 then Err errClosed, true else imports.[slot], false
                            else
                                let idx = answerIndex handle
                                if idx < 0 then Err errClosed, true else answers.[idx], false
                        if staleHandle then fail errClosed
                        else
                            match receiver, wireArg with
                            | _, Err code ->
                                if pipeCount = 0 then fail code
                                else
                                    answers.[pipeCount] <- Err code
                                    pipeCount <- pipeCount + 1
                                    let key = pipeNext
                                    pipeNext <- pipeNext - 1L
                                    ok key
                            | Err code, _ ->
                                answers.[pipeCount] <- Err code
                                pipeCount <- pipeCount + 1
                                let key = pipeNext
                                pipeNext <- pipeNext - 1L
                                ok key
                            | Cap _, _ ->
                                let direct = invoke receiver id wireArg
                                let rawRes =
                                    match direct, wireArg with
                                    | Err code, Word 0L when code = errBadType ->
                                        match invoke receiver id Empty with
                                        | Err _ -> direct
                                        | okEmpty -> okEmpty
                                    | _ -> direct
                                let stored =
                                    match rawRes with
                                    | Cap _ | Word _ | Err _ -> rawRes
                                    | _ -> Err errBadType
                                answers.[pipeCount] <- stored
                                pipeCount <- pipeCount + 1
                                let key = pipeNext
                                pipeNext <- pipeNext - 1L
                                ok key
                            | _ -> fail errBadType
                else
                    let slot = findSlot handle
                    if slot < 0 then
                        stageLen <- 0
                        fail errClosed
                    elif id = 1 then
                        stageLen <- 0
                        fail errBadType
                    else
                        let wireArg =
                            if inlineText then readInlineText arg
                            elif stagedText then consumeStagedText arg
                            elif stagedBytes then consumeStagedBytes arg
                            elif capArg then resolveCapArg arg
                            else Word arg
                        let result =
                            match wireArg with
                            | Err code -> Err code
                            | _ ->
                                // If a method expects emptyKind and client passed Word 0L,
                                // map cleanly to Empty so shape proxies work transparently.
                                let target = imports.[slot]
                                let direct = invoke target id wireArg
                                match direct, wireArg with
                                | Err code, Word 0L when code = errBadType ->
                                    match invoke target id Empty with
                                    | Err _ -> direct
                                    | okEmpty -> okEmpty
                                | _ -> direct
                        formatOutput id result

    let liveCount () =
        let mutable n = 0
        for i = 1 to maxSlots - 1 do
            if tickets.[i] >= 0L then n <- n + 1
        n

    let dropAll () =
        clearPipeline ()
        for i = 1 to maxSlots - 1 do
            if tickets.[i] >= 0L then dropSlot i
        stageLen <- 0
        resultLen <- 0
        resultBuf <- Array.zeroCreate<byte> 0

    { Call = call
      LiveCount = liveCount
      StagedLength = fun () -> stageLen
      PendingCount = fun () -> pipeCount
      DropAll = dropAll }

// ============================================================================
// Demo capability world & bootProbe()
// ============================================================================

let buildDemoEnvironment () : Value =
    let fonts =
        service "Fonts/1" [|
            methodOf 2 "default" emptyKind wordKind (fun _ -> Word 1L)
            methodOf 3 "list" emptyKind textKind (fun _ -> Text "rbt-sans:12,rbt-mono:10,rbt-ui:14")
        |]
    let packages =
        service "Packages/1" [|
            methodOf 2 "count" emptyKind wordKind (fun _ -> Word 3L)
            methodOf 3 "list" emptyKind textKind (fun _ -> Text "rbt.renderer,rbt.fonts,rbt.shell")
        |]
    let files = Array.create 8 ("", "")
    let mutable fileCount = 0
    let findFile path =
        let mutable i = 0
        while i < fileCount && fst files.[i] <> path do i <- i + 1
        if i = fileCount then -1 else i
    let rec makeFs readOnly =
        let openFile path =
            service "File/1" [|
                methodOf 2 "read" emptyKind textKind (fun _ ->
                    let idx = findFile path
                    if idx < 0 then Err errUnknown else Text (snd files.[idx]))
                methodOf 3 "write" textKind wordKind (fun arg ->
                    if readOnly then Err errDenied
                    else
                        match arg with
                        | Text content ->
                            let idx = findFile path
                            if idx >= 0 then files.[idx] <- (path, content)
                            elif fileCount < files.Length then
                                files.[fileCount] <- (path, content)
                                fileCount <- fileCount + 1
                            else ()
                            Word (int64 (utf8ByteLen content))
                        | _ -> Err errBadType)
            |]
        service "Fs/1" [|
            methodOf 2 "open" textKind objectKind (fun arg ->
                match arg with Text path -> openFile path | _ -> Err errBadType)
            methodOf 3 "attenuate" textKind objectKind (fun arg ->
                match arg with
                | Text "ro" -> makeFs true
                | Text "rw" when not readOnly -> makeFs false
                | Text _ -> Err errDenied
                | _ -> Err errBadType)
            methodOf 4 "mkdir" textKind wordKind (fun _ ->
                if readOnly then Err errDenied else Word 1L)
        |]
    let fs = makeFs false
    let task =
        service "Task/1" [|
            methodOf 2 "inspect" objectKind wordKind (fun arg ->
                match arg with
                | Cap _ ->
                    match invoke arg 2 (Text "notes/welcome.txt") with
                    | Cap _ as note ->
                        match invoke note 2 Empty with
                        | Text content -> Word (int64 (utf8ByteLen content))
                        | Err code -> Err code
                        | _ -> Err errBadType
                    | Err code -> Err code
                    | _ -> Err errBadType
                | _ -> Err errBadType)
        |]
    let echo =
        service "Echo/1" [|
            methodOf 2 "bytes" bytesKind bytesKind (fun arg ->
                match arg with
                | Bytes raw -> Bytes (sliceBytes raw raw.Length)
                | _ -> Err errBadType)
        |]
    environment [| "fonts"; "packages"; "fs"; "task"; "echo" |] (fun name ->
        if name = "fonts" then fonts
        elif name = "packages" then packages
        elif name = "fs" then fs
        elif name = "task" then task
        elif name = "echo" then echo
        else Err errDenied)

let bootProbe () : bool =
    let buf, scratch = createArrayScratch ()
    let session = createSession scratch (buildDemoEnvironment ())
    let inlineText (s: string) =
        let raw = utf8ToBytes s
        scratch.WriteSlice 0 raw 0 raw.Length |> ignore
        int64 raw.Length
    let stage (raw: byte[]) =
        let struct (_, r0) = session.Call 0L opStageReset 0L
        let mutable ok = r0 = errOk
        let mutable off = 0
        while ok && off < raw.Length do
            let n = min scratchBytes (raw.Length - off)
            ok <- scratch.WriteSlice 0 raw off n
            if ok then
                let struct (stored, rc) = session.Call 0L opStageAppend (int64 n)
                ok <- rc = errOk && stored = int64 (off + n)
            off <- off + n
        ok
    let readResult (total: int64) : byte[] option =
        let n = int total
        let out = Array.zeroCreate<byte> n
        let mutable off = 0
        let mutable ok = true
        while ok && off < n do
            let struct (got, rc) = session.Call 0L opReadResult (int64 off)
            if rc <> errOk || got <= 0L || got > int64 scratchBytes then ok <- false
            else
                ok <- scratch.ReadSlice 0 out off (int got)
                off <- off + int got
        if ok then Some out else None
    let readSpelling () =
        let mutable len = 0
        while len < scratchBytes && buf.[len] <> 0uy do len <- len + 1
        utf8FromBytes buf len

    // 1. Discover Environment/1.
    let struct (_, dRc) = session.Call 0L 0L -1L
    let envOk = dRc = errOk && readSpelling () = "Environment/1"

    // 2. Resolve fonts & packages, verify zero leaks.
    let struct (fontsH, fRc) = session.Call 0L (3L ||| flagText) (inlineText "fonts")
    let struct (fontLen, flRc) = session.Call fontsH 3L 0L
    let fontsOk = fRc = errOk && flRc = errOk && fontLen > 0L && (match readResult fontLen with Some _ -> true | None -> false)
    let struct (_, frRc) = session.Call fontsH 1L 0L
    let staleFontsOk =
        let struct (_, rc) = session.Call fontsH 2L 0L
        rc = errClosed

    // 3. Extended Text (>64B) write/read + read-only attenuation + cap-arg passing.
    let longNote =
        "rbt-os capability shell extended text payload: " +
        "this note deliberately exceeds the 64-byte inline scratch window " +
        "so it exercises chunked staging into host FrozenBuf without any two-heap GC coupling."
    let noteBytes = utf8ToBytes longNote
    let struct (fsH, fsRc) = session.Call 0L (3L ||| flagText) (inlineText "fs")
    let struct (noteH, nRc) = session.Call fsH (2L ||| flagText) (inlineText "notes/welcome.txt")
    let writeOk = stage noteBytes && (let struct (w, rc) = session.Call noteH (3L ||| flagStagedText) (int64 noteBytes.Length) in rc = errOk && w = int64 noteBytes.Length)
    let readOk =
        let struct (rLen, rc) = session.Call noteH 2L 0L
        rc = errOk && rLen = int64 noteBytes.Length &&
        (match readResult rLen with Some got -> utf8FromBytes got got.Length = longNote | None -> false)
    let struct (roFsH, roRc) = session.Call fsH (3L ||| flagText) (inlineText "ro")
    let roDeniedOk =
        let struct (_, rc) = session.Call roFsH (4L ||| flagText) (inlineText "notes/evil")
        rc = errDenied
    let struct (taskH, tRc) = session.Call 0L (3L ||| flagText) (inlineText "task")
    let struct (inspected, iRc) = session.Call taskH (2L ||| flagCapArg) roFsH
    let capArgOk = tRc = errOk && roRc = errOk && iRc = errOk && inspected = int64 noteBytes.Length
    let rootCapDenied =
        let struct (_, rc) = session.Call taskH (2L ||| flagCapArg) 0L
        rc = errDenied
    session.Call taskH 1L 0L |> ignore
    session.Call roFsH 1L 0L |> ignore
    session.Call noteH 1L 0L |> ignore
    session.Call fsH 1L 0L |> ignore

    // 4. Extended Bytes (192B) round-trip.
    let blob = Array.init 192 (fun i -> byte ((i * 37 + 11) &&& 255))
    let struct (echoH, eRc) = session.Call 0L (3L ||| flagText) (inlineText "echo")
    let blobOk =
        eRc = errOk && stage blob &&
        (let struct (bLen, rc) = session.Call echoH (2L ||| flagStagedBytes) (int64 blob.Length)
         rc = errOk && bLen = int64 blob.Length &&
         (match readResult bLen with
          | Some got ->
              let mutable same = got.Length = blob.Length
              for i = 0 to blob.Length - 1 do
                  if got.[i] <> blob.[i] then same <- false
              same
          | None -> false))
    session.Call echoH 1L 0L |> ignore

    // 5. Promise-pipelined resolve("packages").count().
    let struct (p1, p1Rc) = session.Call 0L (3L ||| flagQueued ||| flagText) (inlineText "packages")
    let struct (p2, p2Rc) = session.Call p1 (2L ||| flagQueued) 0L
    let struct (pVal, pRc) = session.Call p2 opFinish 0L
    let pipeOk = p1Rc = errOk && p2Rc = errOk && pRc = errOk && pVal = 3L

    // 6. Zero leaked tickets & root release denied.
    let rootReleaseDenied =
        let struct (_, rc) = session.Call 0L 1L 0L
        rc = errDenied
    let passed =
        envOk && fontsOk && frRc = errOk && staleFontsOk && fsRc = errOk && nRc = errOk &&
        writeOk && readOk && roDeniedOk && capArgOk && rootCapDenied &&
        blobOk && pipeOk && rootReleaseDenied && session.LiveCount () = 0
    if passed then logLine "[DINAH-SHELL] probe PASS"
    else logLine "[DINAH-SHELL] probe FAIL"
    passed

module BrowserVmSlots

// ============================================================================
// Browser Document VM host slot implementation (BLV4SNAP protocol).
//
// Keeps all browser-specific import slots (`browser_engine_query`,
// `browser_buffer_*`, `browser_host_*`, `browser_vm_*`, `browser_compile_*`,
// `error:engine_type_error`, `libm:*`) and JS-VM heap header/VA constants
// strictly inside user/browser/.
// ============================================================================

open VmProbe

[<Literal>]
let private maxInputLen = 64 * 1024 * 1024

[<Literal>]
let private maxBuilderBytes = 16 * 1024 * 1024

[<Literal>]
let private heapTagString = 1

[<Literal>]
let private heapTagBytesBlock = 13

[<Literal>]
let private bytesBlockWidthByte = 1

[<Literal>]
let private bytesBlockHeaderSize = 8

[<Literal>]
let private stringHeaderSize = 4

// ---- Small pure-F# formatting & LE helpers ---------------------------------

let private strStartsWith (s: string) (prefix: string) : bool =
    if s.Length < prefix.Length then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < prefix.Length do
            if s.[i] <> prefix.[i] then ok <- false
            i <- i + 1
        ok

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

let private readU32Le (buf: byte[]) (off: int) : uint32 =
    let b0 = uint32 (int buf.[off] &&& 0xFF)
    let b1 = uint32 (int buf.[off + 1] &&& 0xFF)
    let b2 = uint32 (int buf.[off + 2] &&& 0xFF)
    let b3 = uint32 (int buf.[off + 3] &&& 0xFF)
    b0 ||| (b1 <<< 8) ||| (b2 <<< 16) ||| (b3 <<< 24)

let private readI32Le (buf: byte[]) (off: int) : int =
    int (readU32Le buf off)

let private readI64Le (buf: byte[]) (off: int) : int64 =
    let lo = uint64 (readU32Le buf off)
    let hi = uint64 (readU32Le buf (off + 4))
    int64 (lo ||| (hi <<< 32))

let private writeI32Le (dst: byte[]) (off: int) (v: int) : unit =
    dst.[off] <- byte (v &&& 0xFF)
    dst.[off + 1] <- byte ((v >>> 8) &&& 0xFF)
    dst.[off + 2] <- byte ((v >>> 16) &&& 0xFF)
    dst.[off + 3] <- byte ((v >>> 24) &&& 0xFF)

// ---- UTF-8 encoder helpers for guest UTF-16LE strings ----------------------

let private appendUtf8Scalar (out: ResizeArray<byte>) (scalar: int) : bool =
    if scalar <= 0x7F then
        if out.Count + 1 > maxBuilderBytes then false
        else
            out.Add(byte scalar)
            true
    elif scalar <= 0x7FF then
        if out.Count + 2 > maxBuilderBytes then false
        else
            out.Add(byte (0xC0 ||| (scalar >>> 6)))
            out.Add(byte (0x80 ||| (scalar &&& 0x3F)))
            true
    elif scalar <= 0xFFFF then
        if out.Count + 3 > maxBuilderBytes then false
        else
            out.Add(byte (0xE0 ||| (scalar >>> 12)))
            out.Add(byte (0x80 ||| ((scalar >>> 6) &&& 0x3F)))
            out.Add(byte (0x80 ||| (scalar &&& 0x3F)))
            true
    else
        if out.Count + 4 > maxBuilderBytes then false
        else
            out.Add(byte (0xF0 ||| (scalar >>> 18)))
            out.Add(byte (0x80 ||| ((scalar >>> 12) &&& 0x3F)))
            out.Add(byte (0x80 ||| ((scalar >>> 6) &&& 0x3F)))
            out.Add(byte (0x80 ||| (scalar &&& 0x3F)))
            true

let private appendUtf8Replacement (out: ResizeArray<byte>) : bool =
    appendUtf8Scalar out 0xFFFD

// ---- Pure-F# libm helpers (built on Rbt.Stdlib.Trig) -----------------------

let private mathLn2 = 0.69314718055994530942
let private mathLn10 = 2.30258509299404568402
let private mathEulerE = 2.71828182845904523536

let private mathLn (x: float) : float =
    if System.Double.IsNaN x || x < 0.0 then System.Double.NaN
    elif x = 0.0 then System.Double.NegativeInfinity
    elif System.Double.IsInfinity x then x
    else
        let mutable m = x
        let mutable e = 0
        while m < 0.5 do
            m <- m * 2.0
            e <- e - 1
        while m >= 1.5 do
            m <- m * 0.5
            e <- e + 1
        let t = (m - 1.0) / (m + 1.0)
        let z = t * t
        let mutable p = 1.0 / 21.0
        for i = 9 downto 0 do
            p <- 1.0 / float (2 * i + 1) + z * p
        float e * mathLn2 + 2.0 * t * p

let private mathExp (x: float) : float =
    Rbt.Stdlib.Trig.pow mathEulerE x

let private mathExpm1 (x: float) : float =
    if abs x < 1e-4 then
        let x2 = x * x
        x + x2 * (0.5 + x * (1.0 / 6.0 + x * (1.0 / 24.0)))
    else
        mathExp x - 1.0

let private mathLog1p (x: float) : float =
    if x < -1.0 then System.Double.NaN
    elif x = -1.0 then System.Double.NegativeInfinity
    elif abs x < 1e-4 then
        let x2 = x * x
        x - x2 * (0.5 - x * (1.0 / 3.0 - x * 0.25))
    else
        mathLn (1.0 + x)

let private mathSinh (x: float) : float =
    if abs x < 1e-4 then x + x * x * x / 6.0
    else 0.5 * (mathExp x - mathExp (-x))

let private mathCosh (x: float) : float =
    0.5 * (mathExp x + mathExp (-x))

let private mathTanh (x: float) : float =
    if x > 20.0 then 1.0
    elif x < -20.0 then -1.0
    else mathSinh x / mathCosh x

let private mathHypot (x: float) (y: float) : float =
    let ax = abs x
    let ay = abs y
    if System.Double.IsInfinity ax || System.Double.IsInfinity ay then System.Double.PositiveInfinity
    elif System.Double.IsNaN ax || System.Double.IsNaN ay then System.Double.NaN
    else
        let hi = if ax >= ay then ax else ay
        let lo = if ax >= ay then ay else ax
        if hi = 0.0 then 0.0
        else
            let r = lo / hi
            hi * sqrt (1.0 + r * r)

let private mathCbrt (x: float) : float =
    if System.Double.IsNaN x || System.Double.IsInfinity x || x = 0.0 then x
    else
        let neg = x < 0.0
        let a = if neg then -x else x
        let mutable g = mathExp (mathLn a / 3.0)
        for _ = 1 to 3 do
            g <- (2.0 * g + a / (g * g)) / 3.0
        if neg then -g else g

let private dispatchLibm (name: string) (rdi: int64) (rsi: int64) : int64 option =
    let x = System.BitConverter.Int64BitsToDouble rdi
    let y = System.BitConverter.Int64BitsToDouble rsi
    let boxF (v: float) = Some (System.BitConverter.DoubleToInt64Bits v)
    match name with
    | "sin" -> boxF (Rbt.Stdlib.Trig.sin x)
    | "cos" -> boxF (Rbt.Stdlib.Trig.cos x)
    | "tan" -> boxF (Rbt.Stdlib.Trig.sin x / Rbt.Stdlib.Trig.cos x)
    | "asin" -> boxF (Rbt.Stdlib.Trig.atan2 x (sqrt ((1.0 - x) * (1.0 + x))))
    | "acos" -> boxF (Rbt.Stdlib.Trig.acos x)
    | "atan" -> boxF (Rbt.Stdlib.Trig.atan2 x 1.0)
    | "atan2" -> boxF (Rbt.Stdlib.Trig.atan2 x y)
    | "pow" -> boxF (Rbt.Stdlib.Trig.pow x y)
    | "exp" -> boxF (mathExp x)
    | "expm1" -> boxF (mathExpm1 x)
    | "log" -> boxF (mathLn x)
    | "log2" -> boxF (mathLn x / mathLn2)
    | "log10" -> boxF (mathLn x / mathLn10)
    | "log1p" -> boxF (mathLog1p x)
    | "sinh" -> boxF (mathSinh x)
    | "cosh" -> boxF (mathCosh x)
    | "tanh" -> boxF (mathTanh x)
    | "asinh" ->
        if x >= 0.0 then boxF (mathLn (x + sqrt (x * x + 1.0)))
        else boxF (-mathLn (-x + sqrt (x * x + 1.0)))
    | "acosh" -> boxF (mathLn (x + sqrt (x * x - 1.0)))
    | "atanh" -> boxF (0.5 * mathLn ((1.0 + x) / (1.0 - x)))
    | "hypot" -> boxF (mathHypot x y)
    | "cbrt" -> boxF (mathCbrt x)
    | _ -> None

// ---- Browser VM heap helpers -----------------------------------------------

let private tryReadBytesBlockLength (state: RunState) (blockVa: int64) (maxLen: int) : int option =
    if blockVa = 0L then None
    else
        let hdr = Array.zeroCreate<byte> bytesBlockHeaderSize
        if not (state.ReadGuest blockVa hdr 0 bytesBlockHeaderSize) then None
        elif int hdr.[0] <> heapTagBytesBlock || int hdr.[1] <> bytesBlockWidthByte then None
        else
            let len = readI32Le hdr 4
            if len < 0 || len > maxLen then None
            else Some len

let private bufferFromGuestString (state: RunState) (blockVa: int64) : int64 =
    if blockVa = 0L then -1L
    else
        let hdr = Array.zeroCreate<byte> stringHeaderSize
        if not (state.ReadGuest blockVa hdr 0 stringHeaderSize) then -1L
        elif int hdr.[0] <> heapTagString then -1L
        else
            let rawHdr = readU32Le hdr 0
            let units = int (rawHdr >>> 8)
            if units = 0 then 0L
            elif units < 0 || units > maxBuilderBytes / 2 then -1L
            else
                let rawBytes = Array.zeroCreate<byte> (units * 2)
                if not (state.ReadGuest (blockVa + int64 stringHeaderSize) rawBytes 0 (units * 2)) then -1L
                else
                    let tmp = ResizeArray<byte>()
                    let mutable overflowed = false
                    let mutable pendingHigh = 0
                    let mutable i = 0
                    while i < units && not overflowed do
                        let cu = int rawBytes.[i * 2] ||| (int rawBytes.[i * 2 + 1] <<< 8)
                        if pendingHigh <> 0 then
                            let high = pendingHigh
                            pendingHigh <- 0
                            if cu >= 0xDC00 && cu <= 0xDFFF then
                                let scalar = 0x10000 + ((high - 0xD800) <<< 10) + (cu - 0xDC00)
                                if not (appendUtf8Scalar tmp scalar) then overflowed <- true
                            else
                                if not (appendUtf8Replacement tmp) then overflowed <- true
                                elif cu >= 0xD800 && cu <= 0xDBFF then
                                    pendingHigh <- cu
                                elif cu >= 0xDC00 && cu <= 0xDFFF then
                                    if not (appendUtf8Replacement tmp) then overflowed <- true
                                else
                                    if not (appendUtf8Scalar tmp cu) then overflowed <- true
                        elif cu >= 0xD800 && cu <= 0xDBFF then
                            pendingHigh <- cu
                        elif cu >= 0xDC00 && cu <= 0xDFFF then
                            if not (appendUtf8Replacement tmp) then overflowed <- true
                        else
                            if not (appendUtf8Scalar tmp cu) then overflowed <- true
                        i <- i + 1
                    if not overflowed && pendingHigh <> 0 then
                        if not (appendUtf8Replacement tmp) then overflowed <- true
                    if overflowed then -1L
                    else int64 (bufferAlloc state.Buffers (tmp.ToArray()))

let private makeErrorQueryReply (msg: string) : byte[] =
    let n = msg.Length
    let out = Array.zeroCreate<byte> (5 + n * 2)
    out.[0] <- 2uy
    writeI32Le out 1 n
    for i = 0 to n - 1 do
        let cu = int msg.[i]
        out.[5 + i * 2] <- byte (cu &&& 0xFF)
        out.[6 + i * 2] <- byte ((cu >>> 8) &&& 0xFF)
    out

let private readGuestU64 (state: RunState) (va: int64) : int64 =
    let buf = Array.zeroCreate<byte> 8
    if state.ReadGuest va buf 0 8 then
        readI64Le buf 0
    else 0L

/// Attach all browser Document VM import slots (`browser_*`, `runtime_host_*`,
/// `error:engine_type_error`, `libm:*`, and optional script compiler callback)
/// to a generic `VmProbe.RunState`.
let attach
    (state: RunState)
    (fontQuery: (byte[] -> (byte[] * byte[] option)) option)
    (engineQuery: (byte[] -> (byte[] * byte[] option) option) option)
    (compileScript: (int -> byte[] -> Result<int64, string>) option)
    (moduleResolver: Platform.VmDocumentSession.ModuleResolverState option)
    : unit =
    let mutable pausedMs = 0L
    let mutable typeErrorCount = 0

    let handleEngineQuery (reqHandle: int) : int64 =
        match bufferTryGetBytes state.Buffers reqHandle with
        | None ->
            state.Log ("[VM-PROBE] browser_engine_query missing handle=" + intToDec reqHandle)
            int64 (bufferAlloc state.Buffers (makeErrorQueryReply "missing request"))
        | Some payload ->
            if payload.Length = 0 then
                int64 (bufferAlloc state.Buffers (makeErrorQueryReply "empty request"))
            else
                let tag = int payload.[0]
                let hostHandled =
                    match engineQuery with
                    | Some fn ->
                        let t0 = state.NowMs ()
                        let res = fn payload
                        let dt = state.NowMs () - t0
                        if dt > 0L then pausedMs <- pausedMs + dt
                        res
                    | None -> None
                let reply =
                    match hostHandled with
                    | Some (replyBytes, extraChunk) ->
                        match extraChunk with
                        | Some chunk when replyBytes.Length >= 5 ->
                            let ch = bufferAlloc state.Buffers chunk
                            writeI32Le replyBytes 1 ch
                        | _ -> ()
                        replyBytes
                    | None ->
                        match tag with
                        | 200 | 201 | 202 | 203 -> [| 0uy |] // mark, diagnostics, traceLayout, captureScrollbar
                        | 21 | 19 | 20 when fontQuery.IsSome ->
                            let (replyBytes, extraChunk) = fontQuery.Value payload
                            match extraChunk with
                            | Some chunk when replyBytes.Length >= 5 ->
                                let ch = bufferAlloc state.Buffers chunk
                                writeI32Le replyBytes 1 ch
                            | _ -> ()
                            replyBytes
                        | 21 -> [| 21uy; 0uy; 0uy; 0uy; 0uy |] // fontCatalog: none
                        | 19 -> // fontMatch: count entries, each (handle=0, families=0)
                            let count =
                                if payload.Length >= 5 then
                                    let c = readI32Le payload 1
                                    if c < 0 then 0 elif c > 64 then 64 else c
                                else 0
                            let out = Array.zeroCreate<byte> (5 + count * 8)
                            out.[0] <- 19uy
                            writeI32Le out 1 count
                            out
                        | 20 -> // fontFaceBytes: unavailable (chain=0, total=-1)
                            [| 10uy; 0uy; 0uy; 0uy; 0uy; 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy |]
                        | 22 | 23 -> [| 9uy |] // prefetchSheets, submitForm ack
                        | 7 | 9 | 15 -> [| 12uy |] // pollImage, fontFace, fetchScript: pending/absent
                        | 10 -> [| 11uy; 1uy; 0uy; 0uy; 0uy |] // mediaResource id=1
                        | 205 -> // CookieQuery: read=empty string (tag 1 + len 0), write=ack (tag 9)
                            if payload.Length >= 2 && payload.[1] = 0uy then
                                [| 1uy; 0uy; 0uy; 0uy; 0uy |]
                            else
                                [| 9uy |]
                        | 204 -> // RandomBytesQuery
                            let count =
                                if payload.Length >= 5 then
                                    let c = readI32Le payload 1
                                    if c < 0 then 0 elif c > 65536 then 65536 else c
                                else 0
                            let rnd = Array.zeroCreate<byte> count
                            if count = 0 || state.FillRandom rnd count then
                                let ch = bufferAlloc state.Buffers rnd
                                let out = Array.zeroCreate<byte> 5
                                out.[0] <- 10uy
                                writeI32Le out 1 ch
                                out
                            else
                                makeErrorQueryReply "rng unavailable"
                        | 2 -> // fetch subresource (not serviced inline)
                            makeErrorQueryReply "offline"
                        | 42 -> // DedicatedWorkerQuery (not supported yet)
                            makeErrorQueryReply "no worker"
                        | _ ->
                            state.Log ("[VM-PROBE] UNIMPL QUERY tag=" + intToDec tag + " len=" + intToDec payload.Length)
                            [| 0uy |]
                // Release request chain now that it has been consumed.
                bufferRelease state.Buffers reqHandle |> ignore
                int64 (bufferAlloc state.Buffers reply)

    let handleEngineTypeError (stackPtr: int64) (isNullVal: int64) : int64 =
        typeErrorCount <- typeErrorCount + 1
        if typeErrorCount <= 8 then
            let retAddr = readGuestU64 state 0x500100000000L
            let ftIdx = readGuestU64 state 0x500100000008L
            let stkCaller = readGuestU64 state (stackPtr + 24L)
            state.Log (
                "[VM-PROBE] TYPE_ERROR #" + intToDec typeErrorCount +
                " ret=0x" + u64ToHex retAddr +
                " stk=0x" + u64ToHex stkCaller +
                " ft=" + int64ToDec ftIdx +
                " isNull=" + (if isNullVal <> 0L then "1" else "0"))
        let slotOff = if isNullVal <> 0L then 232L else 240L
        readGuestU64 state (0x500000000000L + slotOff)

    state.CustomSlot <-
        Some (fun norm rdi rsi rdx ->
            if strStartsWith norm "libm:" then
                let fnName = norm.Substring(5)
                dispatchLibm fnName rdi rsi
            else
                match norm with
                | "browser_engine_query" -> Some (handleEngineQuery (int rdi))
                | "browser_buffer_from_string" -> Some (bufferFromGuestString state rdi)
                | "browser_buffer_length" -> Some (int64 (bufferLength state.Buffers (int rdi)))
                | "browser_buffer_u8" -> Some (int64 (bufferU8 state.Buffers (int rdi) (int rsi)))
                | "browser_buffer_copy_bytes" ->
                    let chain = int rdi
                    let blockVa = rsi
                    let offset = int rdx
                    match bufferTryGetBytes state.Buffers chain, tryReadBytesBlockLength state blockVa maxInputLen with
                    | Some bytes, Some blockLen when offset >= 0 && blockLen > 0 && offset < bytes.Length ->
                        let avail = bytes.Length - offset
                        let n = if blockLen < avail then blockLen else avail
                        if state.WriteGuest (blockVa + int64 bytesBlockHeaderSize) bytes offset n then
                            Some (int64 n)
                        else
                            state.Log ("[VM-PROBE] browser_buffer_copy_bytes writeGuest failed va=0x" + u64ToHex blockVa + " n=" + intToDec n)
                            Some 0L
                    | _ -> Some 0L
                | "browser_buffer_retain" -> Some (int64 (bufferRetain state.Buffers (int rdi)))
                | "browser_buffer_slice" -> Some (int64 (bufferSlice state.Buffers (int rdi) (int rsi) (int rdx)))
                | "browser_buffer_append" -> Some (int64 (bufferAppend state.Buffers (int rdi) (int rsi)))
                | "browser_buffer_release" -> Some (int64 (bufferRelease state.Buffers (int rdi)))
                | "browser_buffer_builder_begin" -> Some (int64 (builderBegin state.Builders))
                | "browser_buffer_builder_code_unit" -> Some (int64 (builderCodeUnit state.Builders (int rdi) (int rsi)))
                | "browser_buffer_builder_byte" -> Some (int64 (builderByte state.Builders (int rdi) (int rsi)))
                | "browser_buffer_builder_bytes" ->
                    let builderId = int rdi
                    let blockVa = rsi
                    let count = int rdx
                    match tryReadBytesBlockLength state blockVa maxBuilderBytes with
                    | Some blockLen ->
                        if count < 0 || count > blockLen then
                            Some (int64 (builderAppendRawBytes state.Builders builderId [||] (maxBuilderBytes + 1)))
                        elif count = 0 then
                            Some (int64 (builderAppendRawBytes state.Builders builderId [||] 0))
                        else
                            let tmp = Array.zeroCreate<byte> count
                            if not (state.ReadGuest (blockVa + int64 bytesBlockHeaderSize) tmp 0 count) then
                                state.Log ("[VM-PROBE] browser_buffer_builder_bytes readGuest failed va=0x" + u64ToHex blockVa + " count=" + intToDec count)
                                Some 0L
                            else
                                Some (int64 (builderAppendRawBytes state.Builders builderId tmp count))
                    | None -> Some 0L
                | "browser_buffer_builder_commit" -> Some (int64 (builderCommit state.Builders state.Buffers (int rdi)))
                | "browser_buffer_builder_abort" -> Some (int64 (builderAbort state.Builders (int rdi)))
                | "browser_host_now_ms"
                | "runtime_host_now_ms"
                | "runtime_host_date_now_ms" -> Some (state.NowMs () - pausedMs)
                | "error:engine_type_error" -> Some (handleEngineTypeError rdi rsi)
                | "browser_compile_page_script"
                | "browser_compile_classic_script" ->
                    let handle = int rdi
                    let srcOpt = if handle > 0 then bufferTryGetBytes state.Buffers handle else None
                    if handle > 0 then bufferRelease state.Buffers handle |> ignore
                    match compileScript, srcOpt with
                    | Some compileFn, Some srcBytes when srcBytes.Length > 0 ->
                        let kind = if norm = "browser_compile_page_script" then 1 else 0
                        match compileFn kind srcBytes with
                        | Ok entryVa -> Some entryVa
                        | Error msg ->
                            state.Log ("[RJS1] compile error: " + msg)
                            Some 0L
                    | _ -> Some 0L
                | "browser_execute_module_script_resolve"
                | "browser_execute_dynamic_module_script_resolve" ->
                    let handle = int rdi
                    let srcOpt = if handle > 0 then bufferTryGetBytes state.Buffers handle else None
                    if handle > 0 then bufferRelease state.Buffers handle |> ignore
                    match moduleResolver, srcOpt with
                    | Some resolver, Some bytes when bytes.Length > 0 ->
                        let text = Platform.RjsAbi.utf8Decode bytes 0 bytes.Length
                        let tokOpt =
                            if norm = "browser_execute_module_script_resolve" then
                                Platform.VmDocumentSession.resolveStaticModule resolver text
                            else
                                Platform.VmDocumentSession.resolveDynamicModule resolver text
                        match tokOpt with
                        | Some tok -> Some (int64 (tok + 1))
                        | None -> Some 0L
                    | _ -> Some 0L
                | "browser_execute_module_script_compile"
                | "browser_execute_dynamic_module_script_compile" ->
                    match moduleResolver with
                    | Some resolver -> Some (Platform.VmDocumentSession.compilePreparedModule resolver (int rdi))
                    | None -> Some 0L
                | "browser_take_resolved_modules" ->
                    match moduleResolver with
                    | Some resolver ->
                        let bytes = Platform.VmDocumentSession.takeResolvedModulesBytes resolver
                        if bytes.Length > 0 then Some (int64 (bufferAlloc state.Buffers bytes))
                        else Some 0L
                    | None -> Some 0L
                | "browser_begin_page_script_execution"
                | "browser_end_page_script_execution"
                | "browser_begin_classic_script_execution"
                | "browser_end_classic_script_execution"
                | "browser_execute_module_script_begin"
                | "browser_execute_module_script_end"
                | "browser_execute_dynamic_module_script_begin"
                | "browser_execute_dynamic_module_script_end"
                | "browser_host_timer_publish_hints"
                | "browser_host_async_ready"
                | "browser_host_timer_callback_debug_enabled"
                | "browser_host_wait_ms"
                | "browser_vm_sweep_async"
                | "browser_vm_next_event"
                | "browser_vm_finish_event"
                | "browser_vm_yield_active"
                | "browser_vm_has_navigation"
                | "script_source_url"
                | "error_capture_stack"
                | "engine_error_frames"
                | "error:engine_error_frames" -> Some 0L
                | _ -> None)

#if !HOST_TEST
let runProbe (gate: Ring3Gate) : unit =
    VmProbe.runWithSetup gate (fun sess -> attach sess.State None None None None)
#endif

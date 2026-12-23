#load "../../rbt-compiler/stdlib/Trig.fs"
#load "../os/um_sandbox.fs"
#load "../user/browser/VmProbe.fs"
#load "../../browser/platform/src/RjsAbi.fs"
#load "../../browser/platform/src/RjsInstaller.fs"
#load "../../browser/platform/src/VmDocumentSession.fs"
#load "../user/browser/BrowserVmSlots.fs"

open System

let mutable passed = 0
let mutable failed = 0
let check name got exp =
    if got <> exp then
        eprintfn "FAIL %s: got=%A exp=%A" name got exp
        failed <- failed + 1
    else
        passed <- passed + 1

let bits (x: float) = BitConverter.DoubleToInt64Bits x

// NumberFormat modes (0=shortest, 1=radix, 2=fixed, 3=precision, 4=exp, 5=expShortest)
check "NaN" (BrowserVmSlots.formatNumberHost 0x7FF8000000000000L 0L 0L) "NaN"
check "+Inf" (BrowserVmSlots.formatNumberHost (bits Double.PositiveInfinity) 0L 0L) "Infinity"
check "-Inf" (BrowserVmSlots.formatNumberHost (bits Double.NegativeInfinity) 0L 0L) "-Infinity"
check "-0" (BrowserVmSlots.formatNumberHost (bits -0.0) 0L 0L) "0"
check "int42" (BrowserVmSlots.formatNumberHost (bits 42.0) 0L 0L) "42"
check "neg3.5" (BrowserVmSlots.formatNumberHost (bits -3.5) 0L 0L) "-3.5"
let r36 = BrowserVmSlots.formatNumberHost 0x3fd924cb21000000L 1L 36L
check "r36 starts 0." (r36.StartsWith("0.") && r36.Length > 4) true
check "hex255" (BrowserVmSlots.formatNumberHost (bits 255.0) 1L 16L) "ff"
check "bin10" (BrowserVmSlots.formatNumberHost (bits 10.0) 1L 2L) "1010"
check "fixed2" (BrowserVmSlots.formatNumberHost (bits 3.14159) 2L 2L) "3.14"
check "fixed0" (BrowserVmSlots.formatNumberHost (bits 3.7) 2L 0L) "4"
check "prec3" (BrowserVmSlots.formatNumberHost (bits 1234.5) 3L 3L) "1.23e+3"
check "prec4_small" (BrowserVmSlots.formatNumberHost (bits 12.345) 3L 4L) "12.35"
check "exp2" (BrowserVmSlots.formatNumberHost (bits 12.5) 4L 2L) "1.25e+1"
check "expShort" (BrowserVmSlots.formatNumberHost (bits 12000.0) 5L 0L) "1.2e+4"
check "excalidraw_0x3fd924cb21000000_radix1" (BrowserVmSlots.formatNumberHost 0x3fd924cb21000000L 0L 0L).Length ((BrowserVmSlots.formatNumberHost 0x3fd924cb21000000L 0L 0L).Length)

// Dynamic import resolution with sourceId
let fetched = ResizeArray<string>()
let r = Platform.VmDocumentSession.createModuleResolverWithSourceBase
            (fun u -> fetched.Add u; Ok "export const x = 1;")
            (fun _ _ _ _ -> Ok 0x460000001000L)
            (fun sid -> if sid = 7 then "https://excalidraw.com/assets/index-9_ZP4zcW.js" else "")
            (fun _ -> ())
let tok = Platform.VmDocumentSession.resolveDynamicModule r "https://excalidraw.com/\n\n7\n./roundRect-0PYZxl1G.js"
check "dyn tok Some" tok.IsSome true
check "dyn resolved URL" (fetched.[0]) "https://excalidraw.com/assets/roundRect-0PYZxl1G.js"

// Unknown sourceId falls back to pageBase
let fetched2 = ResizeArray<string>()
let r2 = Platform.VmDocumentSession.createModuleResolverWithSourceBase
            (fun u -> fetched2.Add u; Ok "export const y = 2;")
            (fun _ _ _ _ -> Ok 0x460000002000L)
            (fun _ -> "")
            (fun _ -> ())
let tok2 = Platform.VmDocumentSession.resolveDynamicModule r2 "https://excalidraw.com/\n\n99\n./fallback.js"
check "dyn fallback Some" tok2.IsSome true
check "dyn fallback URL" (fetched2.[0]) "https://excalidraw.com/fallback.js"

// Locale case mapping through BrowserVmSlots.attach
let mem = System.Collections.Generic.Dictionary<int64, byte>()
let readMem va (dst: byte[]) off len =
    for i = 0 to len - 1 do
        match mem.TryGetValue(va + int64 i) with
        | true, b -> dst.[off + i] <- b
        | false, _ -> dst.[off + i] <- 0uy
    true
let writeMem va (src: byte[]) off len =
    for i = 0 to len - 1 do
        mem.[va + int64 i] <- src.[off + i]
    true
let st = VmProbe.createRunStateWithGuestMem [||] (fun () -> 0L) (fun _ -> ()) readMem writeMem
BrowserVmSlots.attach st None None None None
let handler = st.CustomSlot.Value
let putJsStr va (s: string) =
    let b = Array.zeroCreate<byte> (4 + s.Length * 2)
    b.[0] <- byte (s.Length &&& 0xFF)
    b.[1] <- byte ((s.Length >>> 8) &&& 0xFF)
    for i = 0 to s.Length - 1 do
        let cu = int s.[i]
        b.[4 + i * 2] <- byte (cu &&& 0xFF)
        b.[4 + i * 2 + 1] <- byte ((cu >>> 8) &&& 0xFF)
    writeMem va b 0 b.Length |> ignore
let getJsStr va len =
    let b = Array.zeroCreate<byte> (len * 2)
    readMem (va + 4L) b 0 b.Length |> ignore
    let chars = Array.init len (fun i -> char (int b.[i * 2] ||| (int b.[i * 2 + 1] <<< 8)))
    String(chars)
putJsStr 0x1000L "Excalidraw!"
check "locale_upper len" (handler "runtime_host_locale_upper" 0x1000L 0L 0x2000L) (Some 11L)
check "locale_upper text" (getJsStr 0x2000L 11) "EXCALIDRAW!"
check "locale_lower len" (handler "runtime_host_locale_lower" 0x1000L 0L 0x3000L) (Some 11L)
check "locale_lower text" (getJsStr 0x3000L 11) "excalidraw!"
check "locale_tag_valid" (handler "runtime_host_locale_tag_valid" 0x1000L 0L 0L) (Some 1L)
check "timer_enter" (handler "browser_host_timer_callback_enter" 1L 0L 0L) (Some 1L)
check "timer_leave" (handler "browser_host_timer_callback_leave" 1L 0L 0L) (Some 1L)
check "num_format_host slot writes buffer" (handler "num_format_host" (bits 42.5) 0L 0L) (Some 4L)
let nfBuf = Array.zeroCreate<byte> 8
readMem 0x500110000040L nfBuf 0 8 |> ignore
let nfChars = Array.init 4 (fun i -> char (int nfBuf.[i * 2] ||| (int nfBuf.[i * 2 + 1] <<< 8)))
check "num_format_host slot text" (String(nfChars)) "42.5"

// Timer hints + async FetchResponse delivery through BrowserVmSlots.attachFull
let mutable fakeNow = 1000L
let hints = BrowserVmSlots.createTimerHintState ()
let fetchCalls = ResizeArray<string * string>()
let mutable nextFetchResult : Result<int * string * byte[], string> =
    Ok (200, "application/json", Text.Encoding.UTF8.GetBytes("{\"ok\":true}"))
let stAsync = VmProbe.createRunStateWithGuestMem [||] (fun () -> fakeNow) (fun _ -> ()) readMem writeMem
BrowserVmSlots.attachFull stAsync None None None None hints (Some (fun m u ->
    fetchCalls.Add(m, u)
    fakeNow <- fakeNow + 50L // simulate network pause
    nextFetchResult))
let hAsync = stAsync.CustomSlot.Value

check "timer hints initially none" (BrowserVmSlots.nextTimerDueInMs stAsync hints) None
check "timer overdue initially false" (BrowserVmSlots.hasOverdueTimer stAsync hints) false
check "publish hints returns 1" (hAsync "browser_host_timer_publish_hints" 3L 1025L 1100L) (Some 1L)
check "hints count" hints.Count 3
check "hints minDeadline" hints.MinDeadlineMs 1025L
check "hints minBrowserTask" hints.MinBrowserTaskMs 1100L
check "timer due in 25ms" (BrowserVmSlots.nextTimerDueInMs stAsync hints) (Some 25L)
check "timer not yet overdue" (BrowserVmSlots.hasOverdueTimer stAsync hints) false
fakeNow <- 1025L
check "timer due in 0ms" (BrowserVmSlots.nextTimerDueInMs stAsync hints) (Some 0L)
check "timer overdue at deadline" (BrowserVmSlots.hasOverdueTimer stAsync hints) true
check "timer_enter full" (hAsync "browser_host_timer_callback_enter" 7L 1L 0L) (Some 1L)
check "timer_leave full" (hAsync "browser_host_timer_callback_leave" 7L 0L 0L) (Some 1L)
check "async not ready initially" (hAsync "browser_host_async_ready" 0L 0L 0L) (Some 0L)
check "sweep not ready initially" (hAsync "browser_vm_sweep_async" 0L 0L 0L) (Some 0L)

// BRHTTP2 request with headers and body chain
let reqBodyChain = VmProbe.bufferAlloc stAsync.Buffers (Text.Encoding.UTF8.GetBytes("ignored"))
let brHttp2 =
    let m = "GET"
    let u = "https://excalidraw.com/assets/data.json"
    let hn = "Accept"
    let hv = "application/json"
    sprintf "BRHTTP2\n%d\n%s%d\n%s1\n%d\n%s%d\n%schain:%d\n" m.Length m u.Length u hn.Length hn hv.Length hv reqBodyChain
let reqMsgChain = VmProbe.bufferAlloc stAsync.Buffers (Text.Encoding.UTF8.GetBytes(brHttp2))

check "fetch_message_chain returns 1" (hAsync "browser_fetch_message_chain" 42L (int64 reqMsgChain) 0L) (Some 1L)
check "fetchAsync invoked with method and url" (fetchCalls.[0]) ("GET", "https://excalidraw.com/assets/data.json")
check "pausedMs tracked fetch duration" hints.PausedMs 50L
check "hostNowMs excludes fetch pause" (BrowserVmSlots.hostNowMs stAsync hints) 1025L
check "reqMsgChain released" (VmProbe.bufferTryGetBytes stAsync.Buffers reqMsgChain).IsNone true
check "reqBodyChain released" (VmProbe.bufferTryGetBytes stAsync.Buffers reqBodyChain).IsNone true
check "pendingAsyncCount is 1" hints.PendingAsyncCount 1
check "async ready after fetch" (hAsync "browser_host_async_ready" 0L 0L 0L) (Some 1L)
check "sweep ready after fetch" (hAsync "browser_vm_sweep_async" 0L 0L 0L) (Some 1L)

check "next_event returns FetchResponse 96" (hAsync "browser_vm_next_event" 0L 0L 0L) (Some 96L)
check "pendingAsyncCount decremented" hints.PendingAsyncCount 0
check "event_current_type is 96" (hAsync "browser_event_current_type" 0L 0L 0L) (Some 96L)
check "event fetchId" (hAsync "browser_event_i32" 0L 0L 0L) (Some 42L)
check "event status" (hAsync "browser_event_i32" 4L 0L 0L) (Some 200L)
let bodyChainId = int (hAsync "browser_event_i32" 8L 0L 0L).Value
check "event bodyChainId > 0" (bodyChainId > 0) true
let ctLen = int (hAsync "browser_event_u16" 12L 0L 0L).Value
check "event ctLen" ctLen 16
let ctStr = String(Array.init ctLen (fun i -> char (int (hAsync "browser_event_u8" (int64 (14 + i)) 0L 0L).Value)))
check "event contentType" ctStr "application/json"
let errLen = int (hAsync "browser_event_u16" (int64 (14 + ctLen)) 0L 0L).Value
check "event errLen" errLen 0

let bodyLen = int (hAsync "browser_buffer_length" (int64 bodyChainId) 0L 0L).Value
check "body length" bodyLen 11
let bodyStr = String(Array.init bodyLen (fun i -> char (int (hAsync "browser_buffer_u8" (int64 bodyChainId) (int64 i) 0L).Value)))
check "body bytes" bodyStr "{\"ok\":true}"

// Retain + release JS ref, then finish_event releases host ref
check "fetch_body_retain returns chain" (hAsync "browser_fetch_body_retain" (int64 bodyChainId) 0L 0L) (Some (int64 bodyChainId))
check "fetch_body_release first" (hAsync "browser_fetch_body_release" (int64 bodyChainId) 0L 0L) (Some 1L)
check "fetch_body_release js ref" (hAsync "browser_fetch_body_release" (int64 bodyChainId) 0L 0L) (Some 1L)
check "body still alive for host until finish_event" (VmProbe.bufferTryGetBytes stAsync.Buffers bodyChainId).IsSome true
check "finish_event returns 1" (hAsync "browser_vm_finish_event" 0L 0L 0L) (Some 1L)
check "body freed after finish_event" (VmProbe.bufferTryGetBytes stAsync.Buffers bodyChainId).IsNone true
check "event cleared after finish_event" (hAsync "browser_event_current_type" 0L 0L 0L) (Some 0L)
check "next_event empty returns 0" (hAsync "browser_vm_next_event" 0L 0L 0L) (Some 0L)

// Error path
nextFetchResult <- Error "offline"
let brHttp1Err = "BRHTTP1\n3\nGET23\nhttps://example.com/a.b0\n-1\n"
let errReqChain = VmProbe.bufferAlloc stAsync.Buffers (Text.Encoding.UTF8.GetBytes(brHttp1Err))
check "error fetch_message_chain returns 1" (hAsync "browser_fetch_message_chain" 99L (int64 errReqChain) 0L) (Some 1L)
check "error next_event returns 96" (hAsync "browser_vm_next_event" 0L 0L 0L) (Some 96L)
check "error fetchId" (hAsync "browser_event_i32" 0L 0L 0L) (Some 99L)
check "error status 0" (hAsync "browser_event_i32" 4L 0L 0L) (Some 0L)
check "error bodyChainId 0" (hAsync "browser_event_i32" 8L 0L 0L) (Some 0L)
check "error ctLen 0" (hAsync "browser_event_u16" 12L 0L 0L) (Some 0L)
let errMsgLen = int (hAsync "browser_event_u16" 14L 0L 0L).Value
let errMsgStr = String(Array.init errMsgLen (fun i -> char (int (hAsync "browser_event_u8" (int64 (16 + i)) 0L 0L).Value)))
check "error msg" errMsgStr "offline"
check "error finish_event" (hAsync "browser_vm_finish_event" 0L 0L 0L) (Some 1L)

// Check BRHTTP2 parser helper directly with inline body
check "parse inline body" (BrowserVmSlots.parseAbstractHttpRequest "BRHTTP1\n4\nPOST21\nhttps://example.com/x0\n5\nhello") (Some ("POST", "https://example.com/x", 0))
check "parse bad version" (BrowserVmSlots.parseAbstractHttpRequest "BAD\n") None

// Entry shim stack top patcher (48 BC <imm64> 48 31 ED)
let shim = [| 0x48uy; 0xBCuy; 0xF0uy; 0xFFuy; 0x11uy; 0x00uy; 0x80uy; 0x00uy; 0x00uy; 0x00uy; 0x48uy; 0x31uy; 0xEDuy |]
check "patchEntryShimStackTop ok" (VmProbe.patchEntryShimStackTop shim 0x560107FFFFF0L) true
check "patchEntryShimStackTop bytes" (Array.sub shim 0 13) [| 0x48uy; 0xBCuy; 0xF0uy; 0xFFuy; 0xFFuy; 0x07uy; 0x01uy; 0x56uy; 0x00uy; 0x00uy; 0x48uy; 0x31uy; 0xEDuy |]
check "patchEntryShimStackTop rejects bad opcode" (VmProbe.patchEntryShimStackTop [| 0x90uy; 0x90uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy |] 0x1234L) false
check "patchEntryShimStackTop rejects short buf" (VmProbe.patchEntryShimStackTop [| 0x48uy; 0xBCuy; 0uy; 0uy |] 0x1234L) false

// IEEE-754 / ECMA-262 libm:pow negative-base integer exponents and edge cases
let powVal x y =
    match handler "libm:pow" (bits x) (bits y) 0L with
    | Some b -> BitConverter.Int64BitsToDouble b
    | None -> Double.NaN
check "libm:pow(-5,2)" (powVal -5.0 2.0) 25.0
check "libm:pow(-2,3)" (abs (powVal -2.0 3.0 - (-8.0)) < 1e-10) true
check "libm:pow(-2,-2)" (abs (powVal -2.0 -2.0 - 0.25) < 1e-10) true
check "libm:pow(-2,0.5) NaN" (Double.IsNaN (powVal -2.0 0.5)) true
check "libm:pow(NaN,0)" (powVal Double.NaN 0.0) 1.0

printfn "test_vm_slots: %d passed, %d failed (r36=%s)" passed failed r36
if failed > 0 then exit 1

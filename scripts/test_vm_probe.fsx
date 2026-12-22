#load "../../rbt-compiler/stdlib/Trig.fs"
#load "../os/um_sandbox.fs"
#load "../user/browser/VmProbe.fs"
#load "../../browser/platform/src/RjsAbi.fs"
#load "../../browser/platform/src/VmDocumentSession.fs"
#load "../user/browser/BrowserVmSlots.fs"

open System
open System.IO
open System.Text
open VmProbe

let mutable passed = 0
let mutable failed = 0

let check name cond =
    if cond then
        passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s" name

let checkNear name expected actual eps =
    if abs (expected - actual) <= eps then
        passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s (expected %.12g, got %.12g)" name expected actual

let writeU32 (bw: BinaryWriter) (v: uint32) = bw.Write(v)
let writeI32 (bw: BinaryWriter) (v: int) = bw.Write(v)
let writeI64 (bw: BinaryWriter) (v: int64) = bw.Write(v)

let buildRvm1
    (magic: byte[])
    (version: uint32)
    (entryVa: int64)
    (stackVa: int64)
    (regions: (int64 * int * int * byte[]) list)
    (slots: (int * string) list)
    (input: byte[])
    (trailingPad: int)
    : byte[] =
    use ms = new MemoryStream()
    use bw = new BinaryWriter(ms)
    bw.Write(magic)
    writeU32 bw version
    writeI64 bw entryVa
    writeI64 bw stackVa
    writeU32 bw (uint32 regions.Length)
    for (va, pages, flags, data) in regions do
        writeI64 bw va
        writeI32 bw pages
        writeI32 bw flags
        writeI32 bw data.Length
        bw.Write(data)
    writeU32 bw (uint32 slots.Length)
    for (slotId, key) in slots do
        let kb = Encoding.UTF8.GetBytes(key)
        writeI32 bw slotId
        writeI32 bw kb.Length
        bw.Write(kb)
    writeI32 bw input.Length
    bw.Write(input)
    if trailingPad > 0 then
        bw.Write(Array.zeroCreate<byte> trailingPad)
    ms.ToArray()

let magicOk = [| 0x52uy; 0x56uy; 0x4Duy; 0x31uy |]
let codeVa = UmSandbox.userWindowBase + 0x10000L
let dataVa = UmSandbox.userWindowBase + 0x20000L
let stackVa = UmSandbox.userWindowBase + 0x30000L

// ---- 1. parseRvm1 tests ----------------------------------------------------

let validInput = Encoding.UTF8.GetBytes("hello-rvm1")
let validImgBytes =
    buildRvm1
        magicOk 1u codeVa stackVa
        [ (codeVa, 2, 0, [| 0x90uy; 0xC3uy |])
          (stackVa, 1, 1, [| 1uy; 2uy; 3uy; 4uy |]) ]
        [ (1, "managed:browser_engine_query")
          (2, "browser_buffer_length") ]
        validInput
        0

match parseRvm1 validImgBytes with
| RvmOk img ->
    check "valid entryVa" (img.EntryVa = codeVa)
    check "valid stackVa" (img.StackVa = stackVa)
    check "valid region count" (img.Regions.Length = 2)
    check "valid region 0 pages/flags/len" (img.Regions.[0].Pages = 2 && img.Regions.[0].Flags = 0 && img.Regions.[0].DataLen = 2)
    check "valid region 1 pages/flags/len" (img.Regions.[1].Pages = 1 && img.Regions.[1].Flags = 1 && img.Regions.[1].DataLen = 4)
    check "valid stackCovered" img.StackCovered
    check "valid totalPages" (img.TotalPages = 3)
    check "valid slot count" (img.Slots.Length = 2)
    check "valid slot 0 key" (img.Slots.[0].SlotId = 1 && img.Slots.[0].Key = "managed:browser_engine_query")
    check "valid slot 1 key" (img.Slots.[1].SlotId = 2 && img.Slots.[1].Key = "browser_buffer_length")
    check "valid input bytes" (img.InputBytes = validInput && img.InputLen = validInput.Length)
| RvmErr e ->
    check (sprintf "valid parse failed: %A" e) false

// High-VA BLV4SNAP-shaped layout with implicit stack and trailing page padding.
let hiCode = 0x460000000000L
let hiTramp = 0x5300003FF000L
let hiSlots = 0x530000400000L
let hiImgBytes =
    buildRvm1
        magicOk 1u (hiCode + 0x10L) UmSandbox.defaultStackVa
        [ (hiCode, 4, 0, [| 0xC3uy |])
          (hiTramp, 1, 0, [| 0xB8uy; 1uy; 0uy; 0uy; 0uy; 0x0Fuy; 0x05uy; 0xC3uy |])
          (hiSlots, 1, 1, Array.zeroCreate<byte> 16) ]
        [ (1, "browser_engine_query") ]
        [||]
        123

match parseRvm1 hiImgBytes with
| RvmOk img ->
    check "high-va entryVa" (img.EntryVa = hiCode + 0x10L)
    check "high-va implicit stack" (not img.StackCovered && img.TotalPages = 7)
    check "high-va empty input" (img.InputLen = 0 && img.InputBytes.Length = 0)
| RvmErr e ->
    check (sprintf "high-va parse failed: %A" e) false

// Bad magic
let badMagic = buildRvm1 [| 0x42uy; 0x4Cuy; 0x56uy; 0x34uy |] 1u codeVa stackVa [ (codeVa, 1, 0, [||]) ] [] [||] 0
check "bad magic rejected" (match parseRvm1 badMagic with RvmErr BadMagic -> true | _ -> false)

// Bad version
let badVer = buildRvm1 magicOk 2u codeVa stackVa [ (codeVa, 1, 0, [||]) ] [] [||] 0
check "bad version rejected" (match parseRvm1 badVer with RvmErr (BadVersion 2u) -> true | _ -> false)

// Truncated inputs
check "truncated empty" (match parseRvm1 [||] with RvmErr Truncated -> true | _ -> false)
check "truncated header" (match parseRvm1 (Array.sub validImgBytes 0 27) with RvmErr Truncated -> true | _ -> false)
check "truncated region/slot/input" (match parseRvm1 (Array.sub validImgBytes 0 (validImgBytes.Length - 1)) with RvmErr Truncated -> true | _ -> false)

// Unaligned userVa
let unalignedRegion = buildRvm1 magicOk 1u (codeVa + 1L) stackVa [ (codeVa + 1L, 1, 0, [||]) ] [] [||] 0
check "unaligned region rejected" (match parseRvm1 unalignedRegion with RvmErr (InvalidRegion _) -> true | _ -> false)

// Unaligned stackVa
let unalignedStack = buildRvm1 magicOk 1u codeVa (stackVa + 8L) [ (codeVa, 1, 0, [||]) ] [] [||] 0
check "unaligned stackVa rejected" (match parseRvm1 unalignedStack with RvmErr (InvalidHeader _) -> true | _ -> false)

// Zero pages
let zeroPages = buildRvm1 magicOk 1u codeVa stackVa [ (codeVa, 0, 0, [||]) ] [] [||] 0
check "zero pages rejected" (match parseRvm1 zeroPages with RvmErr (InvalidRegion _) -> true | _ -> false)

// Invalid flags
let badFlags = buildRvm1 magicOk 1u codeVa stackVa [ (codeVa, 1, 2, [||]) ] [] [||] 0
check "bad flags rejected" (match parseRvm1 badFlags with RvmErr (InvalidRegion _) -> true | _ -> false)

// dataLen > pages * 4096
let oversizedData = buildRvm1 magicOk 1u codeVa stackVa [ (codeVa, 1, 0, Array.zeroCreate<byte> 4097) ] [] [||] 0
check "oversized dataLen rejected" (match parseRvm1 oversizedData with RvmErr (InvalidRegion _) -> true | _ -> false)

// Overlapping regions
let overlapImg =
    buildRvm1
        magicOk 1u codeVa stackVa
        [ (codeVa, 2, 0, [||])
          (codeVa + 4096L, 1, 1, [||]) ]
        [] [||] 0
check "overlapping regions rejected" (match parseRvm1 overlapImg with RvmErr (InvalidRegion _) -> true | _ -> false)

// stackVa overlapping CodeRx
let stackInRx = buildRvm1 magicOk 1u codeVa codeVa [ (codeVa, 1, 0, [||]) ] [] [||] 0
check "stackVa in CodeRx rejected" (match parseRvm1 stackInRx with RvmErr (InvalidRegion _) -> true | _ -> false)

// entryVa in PrivateRwNx
let entryInRw = buildRvm1 magicOk 1u dataVa stackVa [ (dataVa, 1, 1, [||]) ] [] [||] 0
check "entryVa in RW rejected" (match parseRvm1 entryInRw with RvmErr (InvalidRegion _) -> true | _ -> false)

// Kernel-half VA rejected
let kernelVa = 0xFFFF800000000000L
let kernelImg = buildRvm1 magicOk 1u kernelVa stackVa [ (kernelVa, 1, 0, [||]) ] [] [||] 0
check "kernel VA rejected" (match parseRvm1 kernelImg with RvmErr (InvalidHeader _) -> true | _ -> false)

// ---- 2. BufferTable & BuilderTable tests -----------------------------------

let bt = createBufferTable (Encoding.UTF8.GetBytes("abcdef"))
check "seed handle 1 len" (bufferLength bt 1 = 6)
check "seed handle 1 u8" (bufferU8 bt 1 0 = int 'a' && bufferU8 bt 1 5 = int 'f' && bufferU8 bt 1 6 = 0)
check "seed handle 1 oob u8" (bufferU8 bt 1 -1 = 0 && bufferU8 bt 99 0 = 0)

let sEmpty = bufferSlice bt 1 2 0
check "slice empty returns 0" (sEmpty = 0)
let sFull = bufferSlice bt 1 0 6
check "slice full retains handle 1" (sFull = 1)
let sSub = bufferSlice bt 1 2 3
check "slice sub allocates handle 2" (sSub = 2 && bufferLength bt sSub = 3 && bufferU8 bt sSub 0 = int 'c')
check "slice oob returns 0" (bufferSlice bt 1 4 3 = 0 && bufferSlice bt 1 -1 1 = 0)

let appended = bufferAppend bt sSub 1
check "append creates combined buffer" (
    match bufferTryGetBytes bt appended with
    | Some bytes -> Encoding.UTF8.GetString(bytes) = "cdeabcdef"
    | None -> false)
check "append empty+valid retains valid" (bufferAppend bt 0 sSub = sSub)
check "append invalid+invalid returns 0" (bufferAppend bt 0 99 = 0)

// Refcount lifetime: handle 1 has refcount 2 (seed + sFull)
check "release handle 1 once stays alive" (bufferRelease bt 1 = 1 && bufferLength bt 1 = 6)
check "release handle 1 twice frees" (bufferRelease bt 1 = 1 && bufferLength bt 1 = 0 && bufferTryGetBytes bt 1 = None)
check "release freed handle returns 0" (bufferRelease bt 1 = 0)

// Builder: ASCII + 2-byte (é) + 3-byte (€) + surrogate pair (😀) + lone high surrogate (U+FFFD)
let bld = createBuilderTable ()
let b1 = builderBegin bld
check "builder begin > 0" (b1 = 1)
check "builder ascii A" (builderCodeUnit bld b1 (int 'A') = 1)
check "builder 2-byte U+00E9" (builderCodeUnit bld b1 0x00E9 = 1)
check "builder 3-byte U+20AC" (builderCodeUnit bld b1 0x20AC = 1)
check "builder high surrogate" (builderCodeUnit bld b1 0xD83D = 1)
check "builder low surrogate" (builderCodeUnit bld b1 0xDE00 = 1)
check "builder raw byte 0x21" (builderByte bld b1 0x21 = 1)
check "builder lone high surrogate" (builderCodeUnit bld b1 0xD800 = 1)
let committed = builderCommit bld bt b1
check "builder commit returns handle" (committed > 0)
let expectedUtf8 =
    let prefix = Encoding.UTF8.GetBytes("A\u00E9\u20AC\U0001F600!\uFFFD")
    prefix
check "builder utf8 exact match" (bufferTryGetBytes bt committed = Some expectedUtf8)
check "builder double commit returns 0" (builderCommit bld bt b1 = 0)

let b2 = builderBegin bld
check "builder invalid code unit fails" (builderCodeUnit bld b2 0x10000 = 0)
check "builder overflowed commit returns 0" (builderCommit bld bt b2 = 0)

let b3 = builderBegin bld
check "builder abort succeeds" (builderAbort bld b3 = 1)
check "builder double abort returns 0" (builderAbort bld b3 = 0)
check "builder byte after abort returns 0" (builderByte bld b3 1 = 0)

// ---- 3. dispatchSlot tests -------------------------------------------------

let logs = ResizeArray<string>()
let mutable nowValue = 123456L
let st = createRunState (Encoding.UTF8.GetBytes("input-payload")) (fun () -> nowValue) (fun s -> logs.Add s)
BrowserVmSlots.attach st None None None None

// browser_engine_query: returns a real reply buffer handle
let qZeroH = int (dispatchSlot st "browser_engine_query" 0L 0L 0L 0L 0L 0L)
check "query 0 returns error reply handle" (qZeroH > 0 && bufferU8 st.Buffers qZeroH 0 = 2)
let qManagedZeroH = int (dispatchSlot st "managed:browser_engine_query" 0L 0L 0L 0L 0L 0L)
check "managed query 0 returns error reply handle" (qManagedZeroH > 0 && bufferU8 st.Buffers qManagedZeroH 0 = 2)
let qNonZero = int (dispatchSlot st "browser_engine_query" 99L 0L 0L 0L 0L 0L)
check "query 99 returns error reply handle and logs" (qNonZero > 0 && bufferU8 st.Buffers qNonZero 0 = 2 && logs |> Seq.exists (fun l -> l.Contains("browser_engine_query missing handle=99")))

// Buffer dispatch via both prefixed and unprefixed keys
check "prefixed buffer length" (dispatchSlot st "managed:browser_buffer_length" 1L 0L 0L 0L 0L 0L = 13L)
check "unprefixed buffer u8" (dispatchSlot st "browser_buffer_u8" 1L 0L 0L 0L 0L 0L = int64 'i')
let bd = dispatchSlot st "managed:browser_buffer_builder_begin" 0L 0L 0L 0L 0L 0L
check "prefixed builder byte" (dispatchSlot st "browser_buffer_builder_byte" bd (int64 'Z') 0L 0L 0L 0L = 1L)
let built = dispatchSlot st "managed:browser_buffer_builder_commit" bd 0L 0L 0L 0L 0L
check "built buffer length is 1" (dispatchSlot st "browser_buffer_length" built 0L 0L 0L 0L 0L = 1L)
check "built buffer byte is Z" (dispatchSlot st "managed:browser_buffer_u8" built 0L 0L 0L 0L 0L = int64 'Z')
// Tag 0 request buffer triggers query -> handle 1
let qBuf = dispatchSlot st "browser_buffer_builder_begin" 0L 0L 0L 0L 0L 0L
ignore (dispatchSlot st "browser_buffer_builder_byte" qBuf 0L 0L 0L 0L 0L)
let qHandle = dispatchSlot st "browser_buffer_builder_commit" qBuf 0L 0L 0L 0L 0L
let qTag0Reply = int (dispatchSlot st "browser_engine_query" qHandle 0L 0L 0L 0L 0L)
check "query buffer tag 0 returns reply handle [0uy]" (qTag0Reply > 0 && bufferTryGetBytes st.Buffers qTag0Reply = Some [| 0uy |])

// Input alias handle 0x0FFFFF01 resolves to pre-seeded handle 1 without large allocation
let aliasId = int64 inputAliasHandle
check "alias length equals handle 1" (dispatchSlot st "browser_buffer_length" aliasId 0L 0L 0L 0L 0L = 13L)
check "alias u8[0] equals 'i'" (dispatchSlot st "browser_buffer_u8" aliasId 0L 0L 0L 0L 0L = int64 'i')
check "alias u8[12] equals 'd'" (dispatchSlot st "browser_buffer_u8" aliasId 12L 0L 0L 0L 0L = int64 'd')
let aliasFullSlice = dispatchSlot st "browser_buffer_slice" aliasId 0L 13L 0L 0L 0L
check "alias full slice resolves to handle 1" (aliasFullSlice = 1L)
check "alias release balances slice retain" (dispatchSlot st "browser_buffer_release" aliasId 0L 0L 0L 0L 0L = 1L)
check "alias still alive after balanced release" (dispatchSlot st "browser_buffer_length" aliasId 0L 0L 0L 0L 0L = 13L)
let aliasSub = dispatchSlot st "browser_buffer_slice" aliasId 6L 7L 0L 0L 0L
check "alias sub-slice reads payload" (
    match bufferTryGetBytes st.Buffers (int aliasSub) with
    | Some bytes -> Encoding.UTF8.GetString(bytes) = "payload"
    | None -> false)

// Mock guest memory for browser_buffer_copy_bytes / browser_buffer_builder_bytes / browser_buffer_from_string
let guestBase = 0x500000001000L
let guestMem = Array.zeroCreate<byte> 4096
let mockReadGuest (va: int64) (dst: byte[]) (dstOff: int) (len: int) : bool =
    let off = int (va - guestBase)
    if va < guestBase || len < 0 || off < 0 || off + len > guestMem.Length || dstOff < 0 || dstOff + len > dst.Length then false
    else
        Array.blit guestMem off dst dstOff len
        true
let mockWriteGuest (va: int64) (src: byte[]) (srcOff: int) (len: int) : bool =
    let off = int (va - guestBase)
    if va < guestBase || len < 0 || off < 0 || off + len > guestMem.Length || srcOff < 0 || srcOff + len > src.Length then false
    else
        Array.blit src srcOff guestMem off len
        true
let writeGuestBytesBlock (relOff: int) (tag: byte) (width: byte) (len: int) (payload: byte[]) =
    guestMem.[relOff] <- tag
    guestMem.[relOff + 1] <- width
    guestMem.[relOff + 2] <- 0uy
    guestMem.[relOff + 3] <- 0uy
    let lb = BitConverter.GetBytes len
    Array.blit lb 0 guestMem (relOff + 4) 4
    if payload.Length > 0 then Array.blit payload 0 guestMem (relOff + 8) payload.Length
let writeGuestString (relOff: int) (s: string) =
    let hdr = (uint32 s.Length <<< 8) ||| 1u
    let hb = BitConverter.GetBytes hdr
    Array.blit hb 0 guestMem relOff 4
    let sb = Encoding.Unicode.GetBytes s
    if sb.Length > 0 then Array.blit sb 0 guestMem (relOff + 4) sb.Length

let stMem = createRunStateWithGuestMem (Encoding.UTF8.GetBytes("input-payload")) (fun () -> nowValue) (fun s -> logs.Add s) mockReadGuest mockWriteGuest
BrowserVmSlots.attach stMem None None None None

// browser_buffer_copy_bytes: full/partial/offset/alias/invalid block/null/oob
writeGuestBytesBlock 0x00 13uy 1uy 5 [||]
let copied1 = dispatchSlot stMem "managed:browser_buffer_copy_bytes" aliasId (guestBase + 0x00L) 6L 0L 0L 0L
check "copy_bytes returns 5" (copied1 = 5L)
check "copy_bytes wrote 'paylo'" (Encoding.UTF8.GetString(guestMem, 0x08, 5) = "paylo")

writeGuestBytesBlock 0x20 13uy 1uy 16 [||]
let copiedShort = dispatchSlot stMem "browser_buffer_copy_bytes" 1L (guestBase + 0x20L) 10L 0L 0L 0L
check "copy_bytes clamps to end (3 bytes)" (copiedShort = 3L)
check "copy_bytes short wrote 'oad'" (Encoding.UTF8.GetString(guestMem, 0x28, 3) = "oad")

check "copy_bytes past end returns 0" (dispatchSlot stMem "browser_buffer_copy_bytes" 1L (guestBase + 0x20L) 13L 0L 0L 0L = 0L)
check "copy_bytes neg offset returns 0" (dispatchSlot stMem "browser_buffer_copy_bytes" 1L (guestBase + 0x20L) -1L 0L 0L 0L = 0L)
check "copy_bytes null block returns 0" (dispatchSlot stMem "browser_buffer_copy_bytes" 1L 0L 0L 0L 0L 0L = 0L)
writeGuestBytesBlock 0x40 12uy 1uy 4 [||]
check "copy_bytes wrong tag returns 0" (dispatchSlot stMem "browser_buffer_copy_bytes" 1L (guestBase + 0x40L) 0L 0L 0L 0L = 0L)
writeGuestBytesBlock 0x60 13uy 2uy 4 [||]
check "copy_bytes wrong width returns 0" (dispatchSlot stMem "browser_buffer_copy_bytes" 1L (guestBase + 0x60L) 0L 0L 0L 0L = 0L)

// browser_buffer_builder_bytes: append raw bytes, zero count, count > blockLen, bad tag, bad builder
let bbSrc = Encoding.UTF8.GetBytes("bulk-ok!")
writeGuestBytesBlock 0x80 13uy 1uy bbSrc.Length bbSrc
let bb = dispatchSlot stMem "managed:browser_buffer_builder_begin" 0L 0L 0L 0L 0L 0L
check "builder_bytes returns 1" (dispatchSlot stMem "managed:browser_buffer_builder_bytes" bb (guestBase + 0x80L) 5L 0L 0L 0L = 1L)
check "builder_bytes zero count returns 1" (dispatchSlot stMem "browser_buffer_builder_bytes" bb (guestBase + 0x80L) 0L 0L 0L 0L = 1L)
check "builder_bytes bad tag returns 0" (dispatchSlot stMem "browser_buffer_builder_bytes" bb (guestBase + 0x40L) 1L 0L 0L 0L = 0L)
let bbCommitted = dispatchSlot stMem "browser_buffer_builder_commit" bb 0L 0L 0L 0L 0L
check "builder_bytes committed exact prefix" (
    match bufferTryGetBytes stMem.Buffers (int bbCommitted) with
    | Some bytes -> Encoding.UTF8.GetString(bytes) = "bulk-"
    | None -> false)
let bbOor = dispatchSlot stMem "browser_buffer_builder_begin" 0L 0L 0L 0L 0L 0L
check "builder_bytes count > blockLen returns 0" (dispatchSlot stMem "browser_buffer_builder_bytes" bbOor (guestBase + 0x80L) (int64 (bbSrc.Length + 1)) 0L 0L 0L = 0L)
check "builder_bytes overflowed commit returns 0" (dispatchSlot stMem "browser_buffer_builder_commit" bbOor 0L 0L 0L 0L 0L = 0L)
check "builder_bytes invalid builder returns 0" (dispatchSlot stMem "browser_buffer_builder_bytes" 999L (guestBase + 0x80L) 1L 0L 0L 0L = 0L)

// browser_buffer_from_string: empty -> 0, ASCII + Unicode UTF-16LE -> UTF-8 buffer, null/bad tag -> -1
writeGuestString 0x100 ""
check "from_string empty returns 0" (dispatchSlot stMem "managed:browser_buffer_from_string" (guestBase + 0x100L) 0L 0L 0L 0L 0L = 0L)
writeGuestString 0x120 "hi \u00E9 \U0001F600"
let strHandle = dispatchSlot stMem "browser_buffer_from_string" (guestBase + 0x120L) 0L 0L 0L 0L 0L
check "from_string returns valid handle" (strHandle > 0L)
check "from_string UTF-8 exact match" (
    match bufferTryGetBytes stMem.Buffers (int strHandle) with
    | Some bytes -> bytes = Encoding.UTF8.GetBytes("hi \u00E9 \U0001F600")
    | None -> false)
check "from_string null returns -1" (dispatchSlot stMem "browser_buffer_from_string" 0L 0L 0L 0L 0L 0L = -1L)
check "from_string wrong tag returns -1" (dispatchSlot stMem "browser_buffer_from_string" (guestBase + 0x40L) 0L 0L 0L 0L 0L = -1L)

// Clocks
check "browser_host_now_ms" (dispatchSlot st "browser_host_now_ms" 0L 0L 0L 0L 0L 0L = 123456L)
nowValue <- 999L
check "managed runtime_host_date_now_ms" (dispatchSlot st "managed:runtime_host_date_now_ms" 0L 0L 0L 0L 0L 0L = 999L)
check "runtime_host_now_ms" (dispatchSlot st "runtime_host_now_ms" 0L 0L 0L 0L 0L 0L = 999L)

// libm dispatch
let f2b (x: float) = BitConverter.DoubleToInt64Bits x
let b2f (x: int64) = BitConverter.Int64BitsToDouble x
checkNear "libm:sin(pi/6)" 0.5 (b2f (dispatchSlot st "libm:sin" (f2b (Math.PI / 6.0)) 0L 0L 0L 0L 0L)) 1e-12
checkNear "managed:libm:cos(0)" 1.0 (b2f (dispatchSlot st "managed:libm:cos" (f2b 0.0) 0L 0L 0L 0L 0L)) 1e-12
checkNear "libm:pow(2,10)" 1024.0 (b2f (dispatchSlot st "libm:pow" (f2b 2.0) (f2b 10.0) 0L 0L 0L 0L)) 1e-10
checkNear "libm:hypot(3,4)" 5.0 (b2f (dispatchSlot st "libm:hypot" (f2b 3.0) (f2b 4.0) 0L 0L 0L 0L)) 1e-12
checkNear "libm:cbrt(-27)" -3.0 (b2f (dispatchSlot st "libm:cbrt" (f2b -27.0) 0L 0L 0L 0L 0L)) 1e-12
checkNear "libm:log(e)" 1.0 (b2f (dispatchSlot st "libm:log" (f2b Math.E) 0L 0L 0L 0L 0L)) 1e-12
checkNear "libm:exp(1)" Math.E (b2f (dispatchSlot st "libm:exp" (f2b 1.0) 0L 0L 0L 0L 0L)) 1e-12
checkNear "libm:tanh(0)" 0.0 (b2f (dispatchSlot st "libm:tanh" (f2b 0.0) 0L 0L 0L 0L 0L)) 1e-12

// Unknown slot logging & 24 unique cap + last-10 ring buffer
let logs2 = ResizeArray<string>()
let st2 = createRunState [||] (fun () -> 0L) (fun s -> logs2.Add s)
for i = 1 to 30 do
    let k = sprintf "unknown_slot_%d" i
    let r = dispatchSlot st2 k (int64 i) 0L 0L 0L 0L 0L
    if r <> 0L then
        check (sprintf "unknown slot %s returned %d" k r) false
check "unknown keys recorded once each" (st2.UnknownKeys.Count = 30)
let slotLines = logs2 |> Seq.filter (fun l -> l.StartsWith("[VM-PROBE] SLOT #")) |> Seq.toArray
check "only first 24 unique keys logged as SLOT #" (slotLines.Length = 24)
check "unimpl keys logged" (logs2 |> Seq.exists (fun l -> l.Contains("UNIMPL SLOT: unknown_slot_1 ")))
let last10 = getLastKeys st2
check "lastKeys length is 10" (last10.Length = 10)
check "lastKeys order is 21..30" (last10.[0] = "unknown_slot_21" && last10.[9] = "unknown_slot_30")

// Multi-call bufferSetInput + browser_engine_query reply handles
let stQ = createRunState [| 0xAAuy |] (fun () -> 0L) (fun _ -> ())
BrowserVmSlots.attach stQ None None None None
bufferSetInput stQ.Buffers [| 1uy; 2uy; 3uy; 4uy |]
check "bufferSetInput updates handle 1 length" (bufferLength stQ.Buffers 1 = 4)
check "bufferSetInput updates alias 0x0FFFFF01" (bufferU8 stQ.Buffers inputAliasHandle 2 = 3)
let q200 = int (dispatchSlot stQ "managed:browser_engine_query" (int64 (bufferAlloc stQ.Buffers [| 200uy; 1uy |])) 0L 0L 0L 0L 0L)
check "query 200 returns handle > 0 with [0uy]" (q200 > 0 && bufferTryGetBytes stQ.Buffers q200 = Some [| 0uy |])
let q21 = int (dispatchSlot stQ "managed:browser_engine_query" (int64 (bufferAlloc stQ.Buffers [| 21uy |])) 0L 0L 0L 0L 0L)
check "query 21 returns empty fontCatalog" (q21 > 0 && bufferTryGetBytes stQ.Buffers q21 = Some [| 21uy; 0uy; 0uy; 0uy; 0uy |])
let q19 = int (dispatchSlot stQ "managed:browser_engine_query" (int64 (bufferAlloc stQ.Buffers [| 19uy; 2uy; 0uy; 0uy; 0uy |])) 0L 0L 0L 0L 0L)
check "query 19 returns count=2 zeroed matches" (q19 > 0 && bufferLength stQ.Buffers q19 = 21)
let q20 = int (dispatchSlot stQ "managed:browser_engine_query" (int64 (bufferAlloc stQ.Buffers [| 20uy |])) 0L 0L 0L 0L 0L)
check "query 20 returns chain=0 total=-1" (q20 > 0 && bufferTryGetBytes stQ.Buffers q20 = Some [| 10uy; 0uy; 0uy; 0uy; 0uy; 0xFFuy; 0xFFuy; 0xFFuy; 0xFFuy |])
let qCookieRd = int (dispatchSlot stQ "managed:browser_engine_query" (int64 (bufferAlloc stQ.Buffers [| 205uy; 0uy |])) 0L 0L 0L 0L 0L)
check "query 205 read returns empty string" (qCookieRd > 0 && bufferTryGetBytes stQ.Buffers qCookieRd = Some [| 1uy; 0uy; 0uy; 0uy; 0uy |])
let qCookieWr = int (dispatchSlot stQ "managed:browser_engine_query" (int64 (bufferAlloc stQ.Buffers [| 205uy; 1uy |])) 0L 0L 0L 0L 0L)
check "query 205 write returns ack 9" (qCookieWr > 0 && bufferTryGetBytes stQ.Buffers qCookieWr = Some [| 9uy |])
let qRng = int (dispatchSlot stQ "managed:browser_engine_query" (int64 (bufferAlloc stQ.Buffers [| 204uy; 16uy; 0uy; 0uy; 0uy |])) 0L 0L 0L 0L 0L)
match bufferTryGetBytes stQ.Buffers qRng with
| Some r when r.Length = 5 && r.[0] = 10uy ->
    let ch = int r.[1] ||| (int r.[2] <<< 8) ||| (int r.[3] <<< 16) ||| (int r.[4] <<< 24)
    check "query 204 returns 16-byte rng chain" (ch > 0 && bufferLength stQ.Buffers ch = 16)
| _ -> check "query 204 returns valid reply" false

printfn "vm_probe host tests: %d passed, %d failed" passed failed
if failed > 0 then exit 1

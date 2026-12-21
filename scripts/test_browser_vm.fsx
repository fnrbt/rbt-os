#load "../../rbt-compiler/stdlib/Trig.fs"
#load "../os/browser_vm.fs"

open System
open System.IO
open System.Text
open BrowserVm

let mutable passed = 0
let mutable failed = 0

let check name cond =
    if cond then
        passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s" name

let checkEq name expected actual =
    if expected = actual then
        passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s (expected=%A actual=%A)" name expected actual

let checkNear name (expected: float) (actual: float) (tol: float) =
    if abs (expected - actual) <= tol || (Double.IsNaN expected && Double.IsNaN actual) then
        passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s (expected=%.12g actual=%.12g tol=%.3g)" name expected actual tol

let private writeStr (w: BinaryWriter) (s: string) =
    let b = Encoding.UTF8.GetBytes s
    w.Write(uint32 b.Length)
    w.Write b

let private writeBytes (w: BinaryWriter) (b: byte[]) =
    w.Write(uint32 b.Length)
    if b.Length > 0 then w.Write b

let private buildSyntheticSnap (version: uint32) (withExt: bool) (segBase: uint64) (code: byte[]) : byte[] =
    use ms = new MemoryStream()
    use w = new BinaryWriter(ms)
    w.Write(Encoding.ASCII.GetBytes "BLV4SNAP")
    w.Write version
    w.Write 1797717424L
    w.Write(Array.create 32 0xA5uy)
    // 1 segment
    w.Write 1u
    w.Write segBase
    w.Write(uint64 code.Length)
    w.Flush()
    let aligned = ((ms.Position + 4095L) &&& ~~~4095L)
    if aligned > ms.Position then w.Write(Array.zeroCreate<byte> (int (aligned - ms.Position)))
    w.Write code
    let tail = ((int64 code.Length + 4095L) &&& ~~~4095L) - int64 code.Length
    if tail > 0L then w.Write(Array.create (int tail) 0xCCuy)
    // 1 relocation (Imm64 at offset 0 -> offset 16 in seg 0)
    w.Write 1u
    w.Write 1uy // Kind = recorded site
    w.Write 3uy // SiteKind = Imm64
    w.Write 0u  // SourceSeg
    w.Write 0UL // SourceOff
    w.Write 0   // TargetSeg
    w.Write 16UL // TargetOff
    // 3 import slots
    w.Write 3u
    writeStr w "libm:sin"; w.Write 0u
    writeStr w "managed:browser_engine_query"; w.Write 1u
    writeStr w "managed:browser_host_now_ms"; w.Write 2u
    // 6 compile-time addresses
    for i = 0 to 5 do w.Write(int64 segBase + int64 (i * 8))
    // 1 builtin
    w.Write 1u
    writeStr w "test_builtin"
    w.Write 2u
    w.Write 0uy
    w.Write 1uy
    w.Write 0u
    w.Write 16UL
    if withExt then
        w.Write 1uy
        // funcTable (2 entries = 16 bytes)
        w.Write 2
        writeBytes w (Array.create 16 0x11uy)
        // RuntimeImage
        w.Write 100L; w.Write 200L; w.Write 300L
        // NameSymbols
        w.Write 16; w.Write 4; w.Write 32; w.Write 5
        writeBytes w [| 1uy; 2uy; 3uy |]
        writeBytes w [| 4uy; 5uy |]
        // PropNameStringCache
        w.Write 1u; writeStr w "id"; w.Write 7
        // ContextBytes
        writeBytes w [| 9uy; 8uy; 7uy; 6uy |]
        // HeapBytesOffset + HeapBytes
        w.Write 4096L; writeBytes w [| 0xDEuy; 0xADuy; 0xBEuy; 0xEFuy |]
        // ObjectBits, ObjectCover
        writeBytes w [| 1uy |]; writeBytes w [| 2uy |]
        // OldUsedBytes, PermanentBytesOffset, PermanentBytes, ShapeBytes, ValidityBytes
        w.Write 12L; w.Write 8192L; writeBytes w [| 3uy |]; writeBytes w [| 4uy |]; writeBytes w [| 5uy |]
        // NativeTables (1)
        w.Write 1u
        w.Write 3L
        writeBytes w [| 0xAAuy |]
        w.Write 2u; w.Write 11L; w.Write 22L
        // Thunks (2)
        w.Write 2u
        writeStr w "engine-document-dispatch"; w.Write 0u; w.Write 16UL
        writeStr w "quotelang-timer-install"; w.Write 0u; w.Write 24UL
    else
        w.Write 0uy
    w.Flush()
    ms.ToArray()

// ============================================================================
// 1. Synthetic BLV4SNAP round-trip & negative tests
// ============================================================================
printfn "[test] 1. Synthetic BLV4SNAP parsing & validation..."
let synthCode = Array.zeroCreate<byte> 64
synthCode.[0] <- 0x48uy
synthCode.[1] <- 0xB8uy // movabs rax, imm64
let synthBase = 0x460000000000UL
let valid15 = buildSyntheticSnap 15u true synthBase synthCode
match parseSnapshot valid15 with
| SnapErr e -> check ("valid v15 parsed: " + e) false
| SnapOk img ->
    checkEq "v15 version" 15u img.Header.Version
    checkEq "v15 seg count" 1 img.Header.SegmentCount
    checkEq "v15 seg execBase" synthBase img.Segments.[0].ExecBase
    checkEq "v15 seg code len" 64 img.Segments.[0].Code.Length
    checkEq "v15 reloc count" 1 img.Relocations.Length
    checkEq "v15 import slot count" 3 img.ImportSlots.Length
    checkEq "v15 builtin count" 1 img.Builtins.Length
    checkEq "v15 builtin name" "test_builtin" img.Builtins.[0].Name
    check "v15 has runtime extension" img.RuntimeExtension.IsSome
    match findThunk img engineDispatchLabel with
    | Some t -> checkEq "v15 dispatch thunk VA" (synthBase + 16UL) t.EntryValue
    | None -> check "v15 dispatch thunk found" false
    match findImportSlot img "managed:browser_engine_query" with
    | Some s -> checkEq "v15 engine_query slot" 1 s.Slot
    | None -> check "v15 engine_query slot found" false

let valid14 = buildSyntheticSnap 14u false synthBase synthCode
match parseSnapshot valid14 with
| SnapErr e -> check ("valid v14 parsed: " + e) false
| SnapOk img ->
    checkEq "v14 version" 14u img.Header.Version
    check "v14 no runtime extension" img.RuntimeExtension.IsNone

// Bad magic
let badMagic = Array.copy valid15
badMagic.[0] <- byte 'X'
match parseSnapshot badMagic with
| SnapErr _ -> check "bad magic rejected" true
| SnapOk _ -> check "bad magic rejected" false

// Bad version (16) reports exact version
let badVer16 = buildSyntheticSnap 16u false synthBase synthCode
match parseSnapshot badVer16 with
| SnapErr msg -> check ("bad version 16 reports 16: " + msg) (msg.Contains "16")
| SnapOk _ -> check "bad version 16 rejected" false

// Bad version (13) reports exact version
let badVer13 = buildSyntheticSnap 13u false synthBase synthCode
match parseSnapshot badVer13 with
| SnapErr msg -> check ("bad version 13 reports 13: " + msg) (msg.Contains "13")
| SnapOk _ -> check "bad version 13 rejected" false

// Truncated at various points
for truncLen in [ 0; 7; 12; 55; 100; 4096; valid15.Length - 1 ] do
    let sub = Array.zeroCreate<byte> truncLen
    Buffer.BlockCopy(valid15, 0, sub, 0, truncLen)
    match parseSnapshot sub with
    | SnapErr _ -> check (sprintf "truncated len=%d rejected" truncLen) true
    | SnapOk _ -> check (sprintf "truncated len=%d rejected" truncLen) false

// ============================================================================
// 2. Real snapshot files
// ============================================================================
printfn "[test] 2. Real .snap files..."
let realSnaps = [
    "/home/dave/Dev/browser/app/bin/Debug/net10.0/js-runtime-blv4.fsharp+javascript.snap", true
    "/home/dave/Dev/browser/app/bin/Debug/net10.0/js-runtime-blv4.snap", false
]
for (path, expectDispatch) in realSnaps do
    if File.Exists path then
        let sw = System.Diagnostics.Stopwatch.StartNew()
        let bytes = File.ReadAllBytes path
        match parseSnapshot bytes with
        | SnapErr e ->
            check (sprintf "real snap %s parsed (%s)" (Path.GetFileName path) e) false
        | SnapOk img ->
            sw.Stop()
            let s = summarizeImage img
            printfn "  [snap] %s (%.1f MB) parsed in %dms: %s (funcTable=%d)"
                (Path.GetFileName path) (float bytes.Length / 1048576.0) sw.ElapsedMilliseconds
                (formatSummary s) s.FuncTableCount
            check (Path.GetFileName path + " version 15") (s.Version = 15u)
            check (Path.GetFileName path + " has segments") (s.SegmentCount >= 1)
            check (Path.GetFileName path + " has code bytes") (s.TotalCodeBytes > 0L)
            check (Path.GetFileName path + " has relocs") (s.RelocCount > 0)
            check (Path.GetFileName path + " has import slots") (s.ImportSlotCount > 0)
            check (Path.GetFileName path + " has builtins") (s.BuiltinCount > 0)
            check (Path.GetFileName path + " has runtime ext") s.HasRuntimeExtension
            if expectDispatch then
                match findThunk img engineDispatchLabel with
                | Some t ->
                    printfn "  [snap]   found %s @ 0x%X" t.Label t.EntryValue
                    check "fsharp+javascript has engine-document-dispatch" (t.EntryValue > 0UL)
                | None ->
                    check "fsharp+javascript has engine-document-dispatch" false
                check "fsharp+javascript has browser_engine_query slot"
                    (findImportSlot img "managed:browser_engine_query" |> Option.isSome)
            else
                check "plain snap thunk count > 0" (s.ThunkCount > 0)
    else
        printfn "  [skip] missing %s" path

// ============================================================================
// 3. Relocation patcher
// ============================================================================
printfn "[test] 3. Relocation patcher..."
// ShortBranch: site at 0x1000+1, next instr at 0x1000+2, target at 0x1000+12 -> rel8 = +10
let sbCode = Array.zeroCreate<byte> 16
sbCode.[0] <- 0xEBuy // jmp rel8
let sbReloc = { Kind = relocKindRecordedSite; SiteKind = siteKindShortBranch; SourceSeg = 0u; SourceOff = 1UL; TargetSeg = 0; TargetOff = 12UL }
checkEq "ShortBranch ok" (SnapOk ()) (patchRelocation sbReloc sbCode 0x1000UL [| 0x1000UL |])
checkEq "ShortBranch rel8 byte" 10uy sbCode.[1]

// ShortBranch negative: target at 0x1000, site at 0x1008 -> rel = 0x1000 - 0x1009 = -9
let sbNeg = { sbReloc with SourceOff = 8UL; TargetOff = 0UL }
checkEq "ShortBranch neg ok" (SnapOk ()) (patchRelocation sbNeg sbCode 0x1000UL [| 0x1000UL |])
checkEq "ShortBranch neg rel8" (byte (sbyte -9)) sbCode.[8]

// ShortBranch out of range
let sbOor = { sbReloc with SourceOff = 1UL; TargetOff = 200UL }
match patchRelocation sbOor sbCode 0x1000UL [| 0x1000UL |] with
| SnapErr _ -> check "ShortBranch OOR rejected" true
| SnapOk () -> check "ShortBranch OOR rejected" false

// LongBranch: site at 0x470000000001, target seg1 at 0x470000100020 -> rel32 = 0x100020 - 0x5 = 0x10001B
let lbCode = Array.zeroCreate<byte> 16
lbCode.[0] <- 0xE8uy
let lbReloc = { Kind = relocKindRecordedSite; SiteKind = siteKindLongBranch; SourceSeg = 0u; SourceOff = 1UL; TargetSeg = 1; TargetOff = 0x20UL }
checkEq "LongBranch ok" (SnapOk ()) (patchRelocation lbReloc lbCode 0x470000000000UL [| 0x470000000000UL; 0x470000100000UL |])
checkEq "LongBranch rel32" 0x0010001B (BitConverter.ToInt32(lbCode, 1))

// AddressOf (RIP-relative disp32)
let aoCode = Array.zeroCreate<byte> 16
let aoReloc = { Kind = relocKindRecordedSite; SiteKind = siteKindAddressOf; SourceSeg = 0u; SourceOff = 3UL; TargetSeg = 0; TargetOff = 0x100UL }
checkEq "AddressOf ok" (SnapOk ()) (patchRelocation aoReloc aoCode 0x2000UL [| 0x2000UL |])
checkEq "AddressOf disp32" (0x100 - 7) (BitConverter.ToInt32(aoCode, 3))

// Imm64 (writes at SourceOff + 2)
let immCode = Array.zeroCreate<byte> 16
immCode.[0] <- 0x48uy; immCode.[1] <- 0xB8uy
let immReloc = { Kind = relocKindRecordedSite; SiteKind = siteKindImm64; SourceSeg = 0u; SourceOff = 0UL; TargetSeg = 0; TargetOff = 0x40UL }
checkEq "Imm64 ok" (SnapOk ()) (patchRelocation immReloc immCode 0x480000000000UL [| 0x480000000000UL |])
checkEq "Imm64 value at +2" 0x480000000040UL (BitConverter.ToUInt64(immCode, 2))

// Legacy movabs (writes at SourceOff)
let legCode = Array.zeroCreate<byte> 16
let legReloc = { Kind = relocKindLegacyMovabs; SiteKind = siteKindImm64; SourceSeg = 0u; SourceOff = 2UL; TargetSeg = 0; TargetOff = 0x80UL }
checkEq "Legacy movabs ok" (SnapOk ()) (patchRelocation legReloc legCode 0x490000000000UL [| 0x490000000000UL |])
checkEq "Legacy movabs value at +0" 0x490000000080UL (BitConverter.ToUInt64(legCode, 2))

// Absolute target (TargetSeg = -1)
let absCode = Array.zeroCreate<byte> 16
let absReloc = { Kind = relocKindRecordedSite; SiteKind = siteKindImm64; SourceSeg = 0u; SourceOff = 0UL; TargetSeg = -1; TargetOff = 0x530000400000UL }
checkEq "Absolute Imm64 ok" (SnapOk ()) (patchRelocation absReloc absCode 0x480000000000UL [| 0x480000000000UL |])
checkEq "Absolute Imm64 value" 0x530000400000UL (BitConverter.ToUInt64(absCode, 2))

// ============================================================================
// 4. Syscall trampoline generator
// ============================================================================
printfn "[test] 4. x86-64 syscall trampoline generator..."
let stub0 = emitSyscallTrampoline 0
checkEq "stub len" 8 stub0.Length
checkEq "stub0 bytes" [| 0xB8uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x0Fuy; 0x05uy; 0xC3uy |] stub0

let stub133 = emitSyscallTrampoline 133
checkEq "stub133 bytes" [| 0xB8uy; 0x85uy; 0x00uy; 0x00uy; 0x00uy; 0x0Fuy; 0x05uy; 0xC3uy |] stub133

let stubBig = emitSyscallTrampoline 0x12345678
checkEq "stubBig bytes" [| 0xB8uy; 0x78uy; 0x56uy; 0x34uy; 0x12uy; 0x0Fuy; 0x05uy; 0xC3uy |] stubBig

let testSlots = [|
    { Key = "os:mprotect"; Slot = 0 }
    { Key = "libm:sin"; Slot = 4 }
    { Key = "managed:browser_engine_query"; Slot = 133 }
|]
let trampBase = 0x530000800000L
let page, mappings = buildTrampolinePage testSlots trampBase
checkEq "trampoline page aligned to 4096" 4096 page.Length
checkEq "trampoline mapping count" 3 mappings.Length
checkEq "mapping[0]" (0, trampBase) mappings.[0]
checkEq "mapping[1]" (4, trampBase + 8L) mappings.[1]
checkEq "mapping[2]" (133, trampBase + 16L) mappings.[2]
checkEq "page tail is INT3" 0xCCuy page.[24]
checkEq "page last byte is INT3" 0xCCuy page.[4095]

let emptyPage, emptyMappings = buildTrampolinePage [||] trampBase
checkEq "empty trampoline page 4096" 4096 emptyPage.Length
checkEq "empty trampoline mappings" 0 emptyMappings.Length
checkEq "empty page byte 0 INT3" 0xCCuy emptyPage.[0]

// ============================================================================
// 5. VmDispatcher routing
// ============================================================================
printfn "[test] 5. VmDispatcher routing..."
let mutable querySeen = (0L, 0L, 0L, 0L)
let mutable unimplSeen = []
let hooks = {
    EngineQuery = fun a0 a1 a2 a3 -> querySeen <- (a0, a1, a2, a3); 42L
    NowMs = fun () -> 123456789L
    FetchMessageChain = fun a0 a1 a2 a3 -> a0 + a1 + a2 + a3
    FetchBodyRetain = fun h -> h * 10L
    FetchBodyRelease = fun h -> h + 1L
    ReadGuestString = fun p -> if p = 777L then Some (Encoding.UTF8.GetBytes "hello") else None
    OnUnimplemented = fun sid k -> unimplSeen <- (sid, k) :: unimplSeen
}
let dispSlots = [|
    { Key = "managed:browser_engine_query"; Slot = 0 }
    { Key = "managed:browser_host_now_ms"; Slot = 1 }
    { Key = "managed:browser_buffer_from_string"; Slot = 2 }
    { Key = "managed:browser_buffer_length"; Slot = 3 }
    { Key = "managed:browser_buffer_u8"; Slot = 4 }
    { Key = "managed:browser_buffer_retain"; Slot = 5 }
    { Key = "managed:browser_buffer_slice"; Slot = 6 }
    { Key = "managed:browser_buffer_append"; Slot = 7 }
    { Key = "managed:browser_buffer_release"; Slot = 8 }
    { Key = "managed:browser_buffer_builder_begin"; Slot = 9 }
    { Key = "managed:browser_buffer_builder_code_unit"; Slot = 10 }
    { Key = "managed:browser_buffer_builder_byte"; Slot = 11 }
    { Key = "managed:browser_buffer_builder_commit"; Slot = 12 }
    { Key = "managed:browser_buffer_builder_abort"; Slot = 13 }
    { Key = "managed:browser_fetch_message_chain"; Slot = 14 }
    { Key = "managed:browser_fetch_body_retain"; Slot = 15 }
    { Key = "managed:browser_fetch_body_release"; Slot = 16 }
    { Key = "libm:sin"; Slot = 17 }
    { Key = "libm:cos"; Slot = 18 }
    { Key = "libm:tan"; Slot = 19 }
    { Key = "libm:atan2"; Slot = 20 }
    { Key = "libm:exp"; Slot = 21 }
    { Key = "libm:log"; Slot = 22 }
    { Key = "libm:pow"; Slot = 23 }
    { Key = "libm:sqrt"; Slot = 24 }
    { Key = "libm:floor"; Slot = 25 }
    { Key = "libm:ceil"; Slot = 26 }
    { Key = "libm:round"; Slot = 27 }
    { Key = "libm:fmod"; Slot = 28 }
    { Key = "managed:browser_rtc_create_peer_connection"; Slot = 29 }
|]
let d = createDispatcher hooks dispSlots

// Engine query
checkEq "engine_query ret" 42L (dispatchSyscall d 0 1L 2L 3L 4L)
checkEq "engine_query args" (1L, 2L, 3L, 4L) querySeen

// Clock
checkEq "now_ms" 123456789L (dispatchSyscall d 1 0L 0L 0L 0L)

// Buffer from string, length, u8, retain, slice, append, release
let h1 = dispatchSyscall d 2 777L 0L 0L 0L
check "from_string valid handle" (h1 > 0L)
checkEq "from_string invalid ptr" 0L (dispatchSyscall d 2 999L 0L 0L 0L)
checkEq "buffer_length" 5L (dispatchSyscall d 3 h1 0L 0L 0L)
checkEq "buffer_u8[0]='h'" (int64 'h') (dispatchSyscall d 4 h1 0L 0L 0L)
checkEq "buffer_u8[4]='o'" (int64 'o') (dispatchSyscall d 4 h1 4L 0L 0L)
checkEq "buffer_u8 oob" 0L (dispatchSyscall d 4 h1 99L 0L 0L)
checkEq "buffer_retain" 1L (dispatchSyscall d 5 h1 0L 0L 0L)
checkEq "buffer_release #1" 1L (dispatchSyscall d 8 h1 0L 0L 0L)
checkEq "buffer still alive after 1 release" 5L (dispatchSyscall d 3 h1 0L 0L 0L)

let hSlice = dispatchSyscall d 6 h1 1L 3L 0L // "ell"
checkEq "slice length" 3L (dispatchSyscall d 3 hSlice 0L 0L 0L)
checkEq "slice[0]='e'" (int64 'e') (dispatchSyscall d 4 hSlice 0L 0L 0L)

let hApp = dispatchSyscall d 7 h1 hSlice 0L 0L // "helloell"
checkEq "append length" 8L (dispatchSyscall d 3 hApp 0L 0L 0L)
checkEq "append[5]='e'" (int64 'e') (dispatchSyscall d 4 hApp 5L 0L 0L)

checkEq "buffer_release #2" 1L (dispatchSyscall d 8 h1 0L 0L 0L)
checkEq "buffer dead after 2nd release" 0L (dispatchSyscall d 3 h1 0L 0L 0L)
checkEq "double release returns 0" 0L (dispatchSyscall d 8 h1 0L 0L 0L)

// Buffer builder: ASCII + 2-byte UTF-8 (é = 0xE9) + raw byte + commit
let b1 = dispatchSyscall d 9 0L 0L 0L 0L
checkEq "builder code_unit 'A'" 1L (dispatchSyscall d 10 b1 (int64 'A') 0L 0L)
checkEq "builder code_unit 'é'" 1L (dispatchSyscall d 10 b1 0xE9L 0L 0L)
checkEq "builder byte 0xFF" 1L (dispatchSyscall d 11 b1 0xFFL 0L 0L)
let hBuilt = dispatchSyscall d 12 b1 0L 0L 0L
checkEq "built len (1 + 2 + 1)" 4L (dispatchSyscall d 3 hBuilt 0L 0L 0L)
checkEq "built[0]='A'" 65L (dispatchSyscall d 4 hBuilt 0L 0L 0L)
checkEq "built[1]=0xC3" 0xC3L (dispatchSyscall d 4 hBuilt 1L 0L 0L)
checkEq "built[2]=0xA9" 0xA9L (dispatchSyscall d 4 hBuilt 2L 0L 0L)
checkEq "built[3]=0xFF" 0xFFL (dispatchSyscall d 4 hBuilt 3L 0L 0L)
checkEq "builder double commit returns 0" 0L (dispatchSyscall d 12 b1 0L 0L 0L)

// Builder abort
let b2 = dispatchSyscall d 9 0L 0L 0L 0L
checkEq "builder abort ok" 1L (dispatchSyscall d 13 b2 0L 0L 0L)
checkEq "builder commit after abort = 0" 0L (dispatchSyscall d 12 b2 0L 0L 0L)

// Fetch hooks
checkEq "fetch_message_chain" 10L (dispatchSyscall d 14 1L 2L 3L 4L)
checkEq "fetch_body_retain" 70L (dispatchSyscall d 15 7L 0L 0L 0L)
checkEq "fetch_body_release" 8L (dispatchSyscall d 16 7L 0L 0L 0L)

// libm math
let d2b x = BitConverter.DoubleToInt64Bits x
let b2d b = BitConverter.Int64BitsToDouble b
checkNear "libm:sin(0.5)" (Math.Sin 0.5) (b2d (dispatchSyscall d 17 (d2b 0.5) 0L 0L 0L)) 1e-12
checkNear "libm:cos(0.5)" (Math.Cos 0.5) (b2d (dispatchSyscall d 18 (d2b 0.5) 0L 0L 0L)) 1e-12
checkNear "libm:tan(0.5)" (Math.Tan 0.5) (b2d (dispatchSyscall d 19 (d2b 0.5) 0L 0L 0L)) 1e-12
checkNear "libm:atan2(1,2)" (Math.Atan2(1.0, 2.0)) (b2d (dispatchSyscall d 20 (d2b 1.0) (d2b 2.0) 0L 0L)) 1e-12
checkNear "libm:exp(1.5)" (Math.Exp 1.5) (b2d (dispatchSyscall d 21 (d2b 1.5) 0L 0L 0L)) 1e-10
checkNear "libm:log(2.5)" (Math.Log 2.5) (b2d (dispatchSyscall d 22 (d2b 2.5) 0L 0L 0L)) 1e-10
checkNear "libm:pow(2,3.5)" (Math.Pow(2.0, 3.5)) (b2d (dispatchSyscall d 23 (d2b 2.0) (d2b 3.5) 0L 0L)) 1e-10
checkNear "libm:sqrt(9.0)" (Math.Sqrt 9.0) (b2d (dispatchSyscall d 24 (d2b 9.0) 0L 0L 0L)) 1e-12
checkNear "libm:floor(-2.3)" (Math.Floor -2.3) (b2d (dispatchSyscall d 25 (d2b -2.3) 0L 0L 0L)) 1e-12
checkNear "libm:ceil(2.1)" (Math.Ceiling 2.1) (b2d (dispatchSyscall d 26 (d2b 2.1) 0L 0L 0L)) 1e-12
checkNear "libm:round(2.6)" (Math.Round 2.6) (b2d (dispatchSyscall d 27 (d2b 2.6) 0L 0L 0L)) 1e-12
checkNear "libm:fmod(5.5,2)" (5.5 % 2.0) (b2d (dispatchSyscall d 28 (d2b 5.5) (d2b 2.0) 0L 0L)) 1e-12

// Unimplemented & out-of-range slots fail safely
checkEq "unimpl RTC returns -1" -1L (dispatchSyscall d 29 0L 0L 0L 0L)
checkEq "unimpl count = 1" 1 d.UnimplementedCount
checkEq "oob slot returns -1" -1L (dispatchSyscall d 999 0L 0L 0L 0L)
checkEq "neg slot returns -1" -1L (dispatchSyscall d -1 0L 0L 0L 0L)
checkEq "unimpl count = 3" 3 d.UnimplementedCount
check "unimpl recorded last error" (d.LastError.Length > 0)
checkEq "unimpl callback count" 3 unimplSeen.Length

// ============================================================================
// 6. bootWithOps end-to-end (relocated base)
// ============================================================================
printfn "[test] 6. bootWithOps over mock VmHostOps..."
let mutable mappedRx = []
let mutable installedSlots = []
let mutable writtenBytes = []
let relocatedBase = 0x470000000000UL
let mockOps = {
    MapCodeRx = fun _pref code -> mappedRx <- (relocatedBase, code) :: mappedRx; SnapOk relocatedBase
    MapDataRw = fun pref _data -> SnapOk pref
    AllocTrampolinePage = fun _page -> SnapOk 0x530000900000UL
    InstallImportSlot = fun idx va -> installedSlots <- (idx, va) :: installedSlots; SnapOk ()
    ReadGuestBytes = fun _va _len -> SnapOk [||]
    WriteGuestBytes = fun va data -> writtenBytes <- (va, data) :: writtenBytes; SnapOk ()
    RunEntry = fun _entry a0 _a1 _a2 _a3 -> SnapOk a0
}
match bootWithOps mockOps valid15 0x530000800000L with
| SnapErr e -> check ("bootWithOps ok: " + e) false
| SnapOk booted ->
    checkEq "booted dispatchEntryVa relocated" (relocatedBase + 16UL) booted.DispatchEntryVa
    checkEq "booted trampolinePageVa" 0x530000900000UL booted.TrampolinePageVa
    checkEq "booted installed slots count" 3 installedSlots.Length
    checkEq "booted patched imm64 written" 1 writtenBytes.Length
    let (wva, wdata) = writtenBytes.[0]
    checkEq "patched write VA" relocatedBase wva
    checkEq "patched imm64 target" (relocatedBase + 16UL) (BitConverter.ToUInt64(wdata, 2))
    check "slot 0 installed at 0x530000900000" (List.exists (fun (i, va) -> i = 0 && va = 0x530000900000UL) installedSlots)

printfn "=== test_browser_vm: %d passed, %d failed ===" passed failed
if failed > 0 then exit 1

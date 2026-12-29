#load "../os/rbo.fs"
#load "../os/managed_link.fs"
#load "../user/components/app_caps.fs"

open System
open System.IO
open System.Text
open System.Runtime.InteropServices
open Rbo
open ManagedLink

let mutable passed = 0
let mutable failed = 0

let check name cond =
    if cond then
        passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s" name

let checkEq name actual expected =
    if actual = expected then
        passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s (expected=%A, actual=%A)" name expected actual

// ---- Synthetic RBTAOTM1 v2 builder ----
type SymSpec =
    { Name: string
      Section: string
      Offset: int
      Size: int
      Export: bool
      Align: int }

type TextRelocSpec =
    { Ins: int
      Form: byte
      Pos: int
      Kind: byte
      Symbol: string
      Addend: int64 }

type DataRelocSpec =
    { Off: int
      Symbol: string
      Addend: int64 }

type GcFuncSpec =
    { Pc: int
      Len: int
      Frame: int
      Safepoints: int[]
      Name: string }

let private wrStr (bw: BinaryWriter) (s: string) =
    let bytes = Encoding.UTF8.GetBytes s
    bw.Write(int32 bytes.Length)
    bw.Write(bytes)

let private buildGcTable (funcs: GcFuncSpec[]) =
    if funcs.Length = 0 then [||]
    else
        use ms = new MemoryStream()
        use bw = new BinaryWriter(ms)
        let namesMs = new MemoryStream()
        let keyOffs = Array.zeroCreate<int> funcs.Length
        let keyLens = Array.zeroCreate<int> funcs.Length
        let mutable totalPoints = 0
        for i = 0 to funcs.Length - 1 do
            let nb = Encoding.UTF8.GetBytes funcs.[i].Name
            keyOffs.[i] <- int namesMs.Position
            keyLens.[i] <- nb.Length
            namesMs.Write(nb, 0, nb.Length)
            totalPoints <- totalPoints + funcs.[i].Safepoints.Length
        let namesBytes = namesMs.ToArray()
        bw.Write(0x47544252) // RBTG
        bw.Write(0x31425443) // CTB1
        bw.Write(1)
        bw.Write(funcs.Length)
        bw.Write(totalPoints)
        bw.Write(0) // bitmaps
        bw.Write(namesBytes.Length)
        let mutable nextPt = 0
        for i = 0 to funcs.Length - 1 do
            let f = funcs.[i]
            bw.Write(f.Pc)
            bw.Write(f.Len)
            bw.Write(f.Frame)
            bw.Write(nextPt)
            bw.Write(f.Safepoints.Length)
            bw.Write(keyOffs.[i])
            bw.Write(keyLens.[i])
            nextPt <- nextPt + f.Safepoints.Length
        for f in funcs do
            for sp in f.Safepoints do
                bw.Write(sp)       // ret pc
                bw.Write(f.Frame)  // frame
                bw.Write(0)        // offset 8
                bw.Write(0)        // slots (offset 12)
                bw.Write(0)        // flag 0..1 (offset 16)
                bw.Write(0)        // bitmap (offset 20)
                bw.Write(0)        // words (offset 24)
        bw.Write(namesBytes)
        ms.ToArray()

let private buildRbo
    (text: byte[]) (textAlign: int)
    (rodata: byte[]) (roAlign: int)
    (dataLen: int) (dataAlign: int)
    (syms: SymSpec[])
    (textRelocs: TextRelocSpec[])
    (dataRelocs: DataRelocSpec[])
    (gcFuncs: GcFuncSpec[]) =
    use ms = new MemoryStream()
    use bw = new BinaryWriter(ms)
    bw.Write(0x41544252)
    bw.Write(0x314D544F)
    bw.Write(2)
    bw.Write(0)
    bw.Write(3)
    wrStr bw ".text";   bw.Write(textAlign); bw.Write(text.Length);   bw.Write(text)
    wrStr bw ".rodata"; bw.Write(roAlign);   bw.Write(rodata.Length); bw.Write(rodata)
    wrStr bw ".data";   bw.Write(dataAlign); bw.Write(dataLen);       bw.Write(Array.zeroCreate<byte> dataLen)
    bw.Write(syms.Length)
    for s in syms do
        wrStr bw s.Name
        wrStr bw s.Section
        bw.Write(s.Offset)
        bw.Write(s.Size)
        bw.Write(if s.Export then 1uy else 0uy)
        bw.Write(s.Align)
    bw.Write(textRelocs.Length)
    for r in textRelocs do
        bw.Write(r.Ins)
        bw.Write(r.Form)
        bw.Write(r.Pos)
        bw.Write(r.Kind)
        wrStr bw r.Symbol
        bw.Write(r.Addend)
    bw.Write(dataRelocs.Length)
    for r in dataRelocs do
        wrStr bw ".data"
        bw.Write(r.Off)
        wrStr bw r.Symbol
        bw.Write(r.Addend)
    let gc = buildGcTable gcFuncs
    bw.Write(gc.Length)
    bw.Write(gc)
    ms.ToArray()

let private makeGuest
    (alias: string)
    (textLen: int)
    (litPayloadLen: int)
    (roAlign: int)
    (slots: int)
    (extraSyms: SymSpec[])
    (textRelocs: TextRelocSpec[])
    (safepoints: int[])
    (litFill: byte) =
    let text = Array.init textLen (fun i -> byte ((i * 7 + 3) &&& 0xFF))
    let rodata = Array.zeroCreate<byte> (8 + litPayloadLen)
    // Stamp header word and payload marker bytes to verify zero overlap
    rodata.[0] <- byte (litPayloadLen &&& 0xFF)
    rodata.[1] <- byte ((litPayloadLen >>> 8) &&& 0xFF)
    for i = 0 to litPayloadLen - 1 do rodata.[8 + i] <- byte ((int litFill + i) &&& 0xFF)
    let dataLen = 8 + slots * 8
    let baseSyms =
        [| { Name = "<main>"; Section = ".text"; Offset = 0; Size = min 16 textLen; Export = true; Align = 1 }
           { Name = alias; Section = ".text"; Offset = 0; Size = min 16 textLen; Export = true; Align = 1 }
           { Name = "__rbt_heap_literals"; Section = ".rodata"; Offset = 8; Size = litPayloadLen; Export = false; Align = 1 }
           { Name = "__rbt_functable"; Section = ".data"; Offset = 0; Size = slots * 8; Export = false; Align = 1 } |]
    let fnSyms =
        Array.init slots (fun k ->
            let off = min (textLen - 1) (k * 4)
            { Name = sprintf "fn_%d" k; Section = ".text"; Offset = off; Size = 1; Export = false; Align = 1 })
    let syms = Array.concat [| baseSyms; fnSyms; extraSyms |]
    let dataRelocs =
        Array.init slots (fun k ->
            { Off = k * 8; Symbol = sprintf "fn_%d" k; Addend = 0L })
    let gcFuncs = [| { Pc = 0; Len = textLen; Frame = 16; Safepoints = safepoints; Name = "<main>" } |]
    buildRbo text 16 rodata roAlign dataLen 8 syms textRelocs dataRelocs gcFuncs

let private makeStubs (extraSyms: SymSpec[]) =
    let syms =
        Array.append
            [| { Name = "rt_closure_entry"; Section = ".text"; Offset = 0; Size = 8; Export = true; Align = 1 } |]
            extraSyms
    buildRbo (Array.create 16 0x90uy) 16 [||] 1 0 1 syms [||] [||] [||]

let private makeRuntime (extraSyms: SymSpec[]) =
    let syms =
        Array.append
            [| { Name = "gc_collect"; Section = ".text"; Offset = 0; Size = 8; Export = true; Align = 1 } |]
            extraSyms
    buildRbo (Array.create 16 0xC3uy) 16 [||] 1 0 1 syms [||] [||] [||]

let private withMem (size: int) (fn: nativeint -> unit) =
    let ptr = Marshal.AllocHGlobal(size)
    try
        let zeros = Array.zeroCreate<byte> size
        Marshal.Copy(zeros, 0, ptr, size)
        fn ptr
    finally
        Marshal.FreeHGlobal(ptr)

let private rd64At (ptr: nativeint) off = Marshal.ReadInt64(ptr, off)
let private rd32At (ptr: nativeint) off = Marshal.ReadInt32(ptr, off)
let private rd8At  (ptr: nativeint) off = Marshal.ReadByte(ptr, off)

printfn "=== 1. Legacy prepare / prepareSingle backwards compatibility ==="
let legacyG0 = makeGuest (identity 0) 64 32 8 2 [||] [||] [||] 0xA0uy
let legacyG1 = makeGuest (identity 1) 64 48 8 3 [||] [||] [||] 0xB0uy
let stubsObj = makeStubs [||]
let runtimeObj = makeRuntime [||]

match prepare [| legacyG0; legacyG1; stubsObj; runtimeObj |] with
| None -> check "legacy prepare succeeds" false
| Some plan ->
    let lay = plan.Layout
    checkEq "legacy TableOffsets" lay.TableOffsets [| 0; functions * 8 |]
    checkEq "legacy LiteralOffsets" lay.LiteralOffsets [| 0; literalBytes |]
    checkEq "legacy LiteralSize" lay.LiteralSize (2 * literalBytes)
    checkEq "legacy SlotCounts" lay.SlotCounts [| 2; 3 |]
    checkEq "legacy AllowCrossGuestCalls" plan.AllowCrossGuestCalls false
    let origin = 0x8000400000L
    withMem lay.Size (fun ptr ->
        check "legacy link succeeds" (link plan origin (int64 ptr))
        // Guest 0 slot 0 at layout.Table + 0
        let g0Slot0 = rd64At ptr lay.Table
        checkEq "legacy g0 slot0" g0Slot0 (origin + int64 lay.Ranges.[0].Text)
        // Guest 1 slot 0 at layout.Table + functions * 8
        let g1Slot0 = rd64At ptr (lay.Table + functions * 8)
        checkEq "legacy g1 slot0" g1Slot0 (origin + int64 lay.Ranges.[1].Text)
        // Guest 0/1 literal payloads intact
        checkEq "legacy g0 lit[0]" (rd8At ptr lay.Literals) 0xA0uy
        checkEq "legacy g1 lit[0]" (rd8At ptr (lay.Literals + literalBytes)) 0xB0uy)

// Legacy prepare rejects > 64 KiB object
let tooBigLegacy = makeGuest (identity 0) 70000 16 8 1 [||] [||] [||] 0x11uy
check "legacy prepare rejects >64KiB" (prepare [| tooBigLegacy; stubsObj; runtimeObj |] |> Option.isNone)

// Legacy prepareSingle still works for large single guest
let singleTag = "__managed_v1_composit_desktop_1"
let singleGuest = makeGuest singleTag 80000 8192 16 64 [||] [||] [||] 0x55uy
let singleConcat = Array.concat [| singleGuest; stubsObj; runtimeObj |]
match prepareSingle singleTag singleConcat 0 [| singleGuest.Length; stubsObj.Length; runtimeObj.Length |] with
| None -> check "prepareSingle succeeds" false
| Some plan ->
    let lay = plan.Layout
    checkEq "single TableOffsets" lay.TableOffsets [| 0 |]
    checkEq "single LiteralOffsets" lay.LiteralOffsets [| 0 |]
    checkEq "single LiteralSize" lay.LiteralSize 8192
    checkEq "single SlotCounts" lay.SlotCounts [| 64 |]
    withMem lay.Size (fun ptr ->
        check "single link succeeds" (link plan 0x100000L (int64 ptr)))

printfn "=== 2. prepareBundle exceeding legacy limits + variable slices ==="
// Guest 0: >64 KiB text (80 KiB), >4 KiB literals (8 KiB + 16), 40 slots (>32!), align 8
// Guest 1: 1 KiB text, 64 B literals, 5 slots, align 16
// Guest 2: 2 KiB text, 128 B literals, 12 slots, align 8
let g0TextLen = 80000
let g0LitLen = 8208
let g0Slots = 40
let g0Exports =
    [| { Name = "lib_add"; Section = ".text"; Offset = 32; Size = 8; Export = true; Align = 1 }
       { Name = "lib_const"; Section = ".rodata"; Offset = 8; Size = 8; Export = true; Align = 1 }
       { Name = "lib_priv"; Section = ".text"; Offset = 48; Size = 8; Export = false; Align = 1 } |]
let g0 = makeGuest "core_lib" g0TextLen g0LitLen 8 g0Slots g0Exports [||] [| 60 |] 0x10uy

let g1Relocs =
    [| // rel32 call into guest 0's exported .text symbol lib_add
       { Ins = 10; Form = 1uy; Pos = 11; Kind = 0uy; Symbol = "lib_add"; Addend = 0L }
       // rip-rel32 load from guest 0's exported .rodata symbol lib_const
       { Ins = 20; Form = 2uy; Pos = 22; Kind = 1uy; Symbol = "lib_const"; Addend = 0L }
       // call gc_collect at valid safepoint ret=64
       { Ins = 59; Form = 1uy; Pos = 60; Kind = 0uy; Symbol = "gc_collect"; Addend = 0L } |]
let g1Exports =
    [| { Name = "mid_fn"; Section = ".text"; Offset = 8; Size = 8; Export = true; Align = 1 } |]
let g1 = makeGuest "mid_lib" 1024 64 16 5 g1Exports g1Relocs [| 64 |] 0x30uy

let g2Relocs =
    [| { Ins = 8; Form = 1uy; Pos = 9; Kind = 0uy; Symbol = "mid_fn"; Addend = 0L }
       { Ins = 16; Form = 3uy; Pos = 16; Kind = 2uy; Symbol = "lib_add"; Addend = 0L }
       { Ins = 32; Form = 2uy; Pos = 34; Kind = 1uy; Symbol = "__rbt_functable"; Addend = 0L } |]
let g2 = makeGuest "top_app" 2048 128 8 12 [||] g2Relocs [||] 0x70uy

let bundleAliases = [| "core_lib"; "mid_lib"; "top_app" |]
let bundleInputs = [| g0; g1; g2; stubsObj; runtimeObj |]

match prepareBundle defaultBundleSpec bundleAliases bundleInputs with
| None -> check "prepareBundle succeeds" false
| Some plan ->
    let lay = plan.Layout
    checkEq "bundle AllowCrossGuestCalls" plan.AllowCrossGuestCalls true
    checkEq "bundle SlotCounts" lay.SlotCounts [| 40; 5; 12 |]
    // Exact table slices: 0, 40*8=320, (40+5)*8=360
    checkEq "bundle TableOffsets" lay.TableOffsets [| 0; 320; 360 |]
    // Exact literal slices with alignment:
    // g0: rel=0, len=8+8208=8216 -> cursor=8216
    // g1: align(8216, 16)=8224, len=8+64=72 -> cursor=8296
    // g2: align(8296, 8)=8296, len=8+128=136 -> cursor=8432
    // literalSize = 8432 - 8 = 8424
    checkEq "bundle LiteralOffsets" lay.LiteralOffsets [| 0; 8224; 8296 |]
    checkEq "bundle LiteralSize" lay.LiteralSize 8424
    let origin = 0x40000000L
    withMem lay.Size (fun ptr ->
        check "bundle link succeeds" (link plan origin (int64 ptr))
        // Verify variable functable slot placement (no 32*8 stride!)
        checkEq "g0 slot 39" (rd64At ptr (lay.Table + 39 * 8)) (origin + int64 (lay.Ranges.[0].Text + 39 * 4))
        checkEq "g1 slot 0"  (rd64At ptr (lay.Table + 320))    (origin + int64 lay.Ranges.[1].Text)
        checkEq "g2 slot 11" (rd64At ptr (lay.Table + 360 + 11 * 8)) (origin + int64 (lay.Ranges.[2].Text + 11 * 4))
        // Verify cross-guest rel32 from g1 -> g0.lib_add
        let expectedDispAdd = (lay.Ranges.[0].Text + 32) - (lay.Ranges.[1].Text + 11 + 4)
        checkEq "g1->g0 rel32 lib_add" (rd32At ptr (lay.Ranges.[1].Text + 11)) expectedDispAdd
        // Verify cross-guest rip-rel32 from g1 -> g0.lib_const
        let expectedDispConst = (lay.Ranges.[0].Rodata + 8) - (lay.Ranges.[1].Text + 22 + 4)
        checkEq "g1->g0 rip-rel32 lib_const" (rd32At ptr (lay.Ranges.[1].Text + 22)) expectedDispConst
        // Verify cross-guest abs64 from g2 -> g0.lib_add
        checkEq "g2->g0 abs64 lib_add" (rd64At ptr (lay.Ranges.[2].Text + 16 + 2)) (origin + int64 (lay.Ranges.[0].Text + 32))
        // Verify __rbt_functable resolves to layout.Table base
        let expectedTableDisp = lay.Table - (lay.Ranges.[2].Text + 34 + 4)
        checkEq "g2 __rbt_functable disp" (rd32At ptr (lay.Ranges.[2].Text + 34)) expectedTableDisp
        // Verify NO overwrite across adjacent variable-size .rodata sections
        checkEq "g0 lit first" (rd8At ptr (lay.Ranges.[0].Rodata + 8)) 0x10uy
        checkEq "g0 lit last"  (rd8At ptr (lay.Ranges.[0].Rodata + 8 + g0LitLen - 1)) (byte ((0x10 + g0LitLen - 1) &&& 0xFF))
        checkEq "g1 lit first" (rd8At ptr (lay.Ranges.[1].Rodata + 8)) 0x30uy
        checkEq "g1 lit last"  (rd8At ptr (lay.Ranges.[1].Rodata + 8 + 63)) (byte ((0x30 + 63) &&& 0xFF))
        checkEq "g2 lit first" (rd8At ptr (lay.Ranges.[2].Rodata + 8)) 0x70uy
        checkEq "g2 lit last"  (rd8At ptr (lay.Ranges.[2].Rodata + 8 + 127)) (byte ((0x70 + 127) &&& 0xFF)))

printfn "=== 3. Bundle security / validation rejections ==="
// Duplicate guest aliases rejected
check "reject dup aliases" (prepareBundle defaultBundleSpec [| "dup"; "dup"; "ok" |] bundleInputs |> Option.isNone)
// Wrong alias count rejected
check "reject alias len mismatch" (prepareBundle defaultBundleSpec [| "a"; "b" |] bundleInputs |> Option.isNone)
// Empty alias rejected
check "reject empty alias" (prepareBundle defaultBundleSpec [| ""; "b"; "c" |] bundleInputs |> Option.isNone)
// AllowCrossGuestCalls = false rejects cross-guest call
let noCrossSpec = { defaultBundleSpec with AllowCrossGuestCalls = false }
match prepareBundle noCrossSpec bundleAliases bundleInputs with
| None -> check "noCross prepare succeeds" false
| Some plan ->
    withMem plan.Layout.Size (fun ptr ->
        check "noCross link rejects g1->g0 call" (not (link plan 0x40000000L (int64 ptr))))

// Private (non-exported) symbol cannot be called across guests
let g1PrivReloc = [| { Ins = 10; Form = 1uy; Pos = 11; Kind = 0uy; Symbol = "lib_priv"; Addend = 0L } |]
let g1Priv = makeGuest "mid_lib" 256 16 8 1 [||] g1PrivReloc [||] 0x31uy
match prepareBundle defaultBundleSpec [| "core_lib"; "mid_lib" |] [| g0; g1Priv; stubsObj; runtimeObj |] with
| None -> check "priv prepare succeeds" false
| Some plan ->
    withMem plan.Layout.Size (fun ptr ->
        check "link rejects non-exported cross-guest call" (not (link plan 0x40000000L (int64 ptr))))

// Forward dependency strictly rejected (guest 0 cannot call guest 1)
let g0FwdReloc = [| { Ins = 10; Form = 1uy; Pos = 11; Kind = 0uy; Symbol = "later_fn"; Addend = 0L } |]
let g0Fwd = makeGuest "first" 256 16 8 1 [||] g0FwdReloc [||] 0x20uy
let g1Later = makeGuest "second" 256 16 8 1 [| { Name = "later_fn"; Section = ".text"; Offset = 4; Size = 4; Export = true; Align = 1 } |] [||] [||] 0x21uy
match prepareBundle defaultBundleSpec [| "first"; "second" |] [| g0Fwd; g1Later; stubsObj; runtimeObj |] with
| None -> check "fwd prepare succeeds" false
| Some plan ->
    withMem plan.Layout.Size (fun ptr ->
        check "link rejects forward dependency g0->g1" (not (link plan 0x40000000L (int64 ptr))))

// Duplicate export ambiguity rejected
let dupExpA = makeGuest "dup_a" 256 16 8 1 [| { Name = "shared_fn"; Section = ".text"; Offset = 4; Size = 4; Export = true; Align = 1 } |] [||] [||] 0x41uy
let dupExpB = makeGuest "dup_b" 256 16 8 1 [| { Name = "shared_fn"; Section = ".text"; Offset = 8; Size = 4; Export = true; Align = 1 } |] [||] [||] 0x42uy
let callerDup = makeGuest "caller" 256 16 8 1 [||] [| { Ins = 8; Form = 1uy; Pos = 9; Kind = 0uy; Symbol = "shared_fn"; Addend = 0L } |] [||] 0x43uy
match prepareBundle defaultBundleSpec [| "dup_a"; "dup_b"; "caller" |] [| dupExpA; dupExpB; callerDup; stubsObj; runtimeObj |] with
| None -> check "dup export prepare succeeds" false
| Some plan ->
    withMem plan.Layout.Size (fun ptr ->
        check "link rejects duplicate exported symbol" (not (link plan 0x40000000L (int64 ptr))))

// Missing safepoint on gc_collect rejected
let gBadSp = makeGuest "bad_sp" 256 16 8 1 [||] [| { Ins = 10; Form = 1uy; Pos = 11; Kind = 0uy; Symbol = "gc_collect"; Addend = 0L } |] [| 99 |] 0x44uy
match prepareBundle defaultBundleSpec [| "bad_sp" |] [| gBadSp; stubsObj; runtimeObj |] with
| None -> check "bad safepoint prepare succeeds" false
| Some plan ->
    withMem plan.Layout.Size (fun ptr ->
        check "link rejects gc_collect without safepoint" (not (link plan 0x40000000L (int64 ptr))))

// >32 guests rejected; exactly 32 guests accepted
let gSmall i = makeGuest (sprintf "lib_%d" i) 64 16 8 1 [||] [||] [||] (byte i)
let aliases32 = Array.init 32 (sprintf "lib_%d")
let inputs32 = Array.append (Array.init 32 gSmall) [| stubsObj; runtimeObj |]
check "prepareBundle accepts 32 guests" (prepareBundle defaultBundleSpec aliases32 inputs32 |> Option.isSome)
let aliases33 = Array.init 33 (sprintf "lib_%d")
let inputs33 = Array.append (Array.init 33 gSmall) [| stubsObj; runtimeObj |]
check "prepareBundle rejects 33 guests" (prepareBundle defaultBundleSpec aliases33 inputs33 |> Option.isNone)

// Invalid spec rejected
check "reject ObjectLimit=0" (prepareBundle { defaultBundleSpec with ObjectLimit = 0 } bundleAliases bundleInputs |> Option.isNone)
check "reject SlotLimit=0"   (prepareBundle { defaultBundleSpec with SlotLimit = 0 } bundleAliases bundleInputs |> Option.isNone)
check "reject LiteralLimit=0" (prepareBundle { defaultBundleSpec with LiteralLimit = 0 } bundleAliases bundleInputs |> Option.isNone)

printfn "=== 4. AppCaps handle lifecycle, bounds, generation, retire ==="
let port = AppCaps.createPort 2
let mutable log : string list = []
let echoHandler tag op gen (payload: byte[]) =
    log <- sprintf "%s:op=%d:gen=%d:len=%d" tag op gen payload.Length :: log
    AppCaps.Ok payload

let h1 =
    match AppCaps.registerWithCleanup port AppCaps.Net (echoHandler "net") (Some (fun () -> log <- "cleanup:net" :: log)) with
    | AppCaps.Ok h -> h
    | AppCaps.Err e -> failwithf "register net failed: %A" e
let h2 =
    match AppCaps.registerWithCleanup port (AppCaps.Custom 42) (echoHandler "custom") (Some (fun () -> log <- "cleanup:custom" :: log)) with
    | AppCaps.Ok h -> h
    | AppCaps.Err e -> failwithf "register custom failed: %A" e

// Bounded port rejects 3rd registration
checkEq "port full" (AppCaps.register port AppCaps.Clock (echoHandler "clock")) (AppCaps.Err AppCaps.PortFull)
checkEq "listHandles count" (AppCaps.listHandles port).Length 2

// Invoke succeeds and delivers payload
match AppCaps.invoke port h1 7 [| 1uy; 2uy; 3uy |] with
| AppCaps.Ok res -> checkEq "invoke echo" res [| 1uy; 2uy; 3uy |]
| AppCaps.Err e -> check (sprintf "invoke failed: %A" e) false

// Spoofed kind rejected
checkEq "spoofed kind" (AppCaps.invoke port { h1 with Kind = AppCaps.Gpu } 1 [||]) (AppCaps.Err AppCaps.InvalidHandle)
// Out-of-bounds slot rejected
checkEq "oob slot" (AppCaps.invoke port { h1 with Slot = 9 } 1 [||]) (AppCaps.Err AppCaps.InvalidHandle)

// Revoke h1 -> invokes cleanup once, stale h1 returns Revoked
checkEq "revoke h1" (AppCaps.revokeHandle port h1) (AppCaps.Ok ())
checkEq "revoked h1 invoke" (AppCaps.invoke port h1 1 [||]) (AppCaps.Err AppCaps.Revoked)
checkEq "revoked h1 double-revoke" (AppCaps.revokeHandle port h1) (AppCaps.Err AppCaps.Revoked)
checkEq "listHandles after revoke" (AppCaps.listHandles port).Length 1

// Re-register reuses slot 0 with strictly newer generation -> old h1 is StaleHandle!
let h3 =
    match AppCaps.registerWithCleanup port AppCaps.Fonts (echoHandler "fonts") (Some (fun () -> log <- "cleanup:fonts" :: log)) with
    | AppCaps.Ok h -> h
    | AppCaps.Err e -> failwithf "register fonts failed: %A" e
check "reused slot" (h3.Slot = h1.Slot && h3.Generation > h1.Generation)
checkEq "stale h1 invoke" (AppCaps.invoke port h1 1 [||]) (AppCaps.Err AppCaps.StaleHandle)
checkEq "stale h1 revoke" (AppCaps.revokeHandle port h1) (AppCaps.Err AppCaps.StaleHandle)

// Retire tears down active handles in deterministic ascending slot order (slot 0 fonts, then slot 1 custom)
let preRetireLog = log
AppCaps.retire port
let teardownEvents =
    log |> List.take (log.Length - preRetireLog.Length) |> List.rev
checkEq "retire deterministic order" teardownEvents [ "cleanup:fonts"; "cleanup:custom" ]
checkEq "listHandles after retire" (AppCaps.listHandles port) [||]
checkEq "register after retire" (AppCaps.register port AppCaps.Audio (echoHandler "audio")) (AppCaps.Err AppCaps.Retired)
checkEq "invoke after retire" (AppCaps.invoke port h2 1 [||]) (AppCaps.Err AppCaps.Retired)
checkEq "revoke after retire" (AppCaps.revokeHandle port h3) (AppCaps.Err AppCaps.Retired)
// Retire is idempotent (no duplicate cleanup callbacks)
let logLenAfterRetire = log.Length
AppCaps.retire port
checkEq "retire idempotent" log.Length logLenAfterRetire

printfn "=== 5. AppCaps CapKind.Packages registration, invoke, revoke ==="
let pkgPort = AppCaps.createPort 2
let mutable pkgCleanupCount = 0
let pkgHandler op gen (payload: byte[]) =
    AppCaps.Ok (Array.append [| byte op; byte gen |] payload)
let pkgHandle =
    match AppCaps.registerWithCleanup pkgPort AppCaps.Packages pkgHandler (Some (fun () -> pkgCleanupCount <- pkgCleanupCount + 1)) with
    | AppCaps.Ok h -> h
    | AppCaps.Err e -> failwithf "register packages failed: %A" e
checkEq "packages handle kind" pkgHandle.Kind AppCaps.Packages
checkEq "packages listHandles count" (AppCaps.listHandles pkgPort).Length 1
match AppCaps.invoke pkgPort pkgHandle 2 [| 0x41uy; 0x42uy |] with
| AppCaps.Ok res -> checkEq "packages invoke echo" res [| 2uy; byte pkgHandle.Generation; 0x41uy; 0x42uy |]
| AppCaps.Err e -> check (sprintf "packages invoke failed: %A" e) false
checkEq "packages spoofed kind rejected" (AppCaps.invoke pkgPort { pkgHandle with Kind = AppCaps.VfsScope } 2 [||]) (AppCaps.Err AppCaps.InvalidHandle)
checkEq "packages revoke ok" (AppCaps.revokeHandle pkgPort pkgHandle) (AppCaps.Ok ())
checkEq "packages cleanup ran once" pkgCleanupCount 1
checkEq "packages invoke after revoke" (AppCaps.invoke pkgPort pkgHandle 2 [||]) (AppCaps.Err AppCaps.Revoked)
checkEq "packages double-revoke rejected" (AppCaps.revokeHandle pkgPort pkgHandle) (AppCaps.Err AppCaps.Revoked)
checkEq "packages cleanup still once" pkgCleanupCount 1

// ---- Summary ----
printfn "Results: %d passed, %d failed" passed failed
if failed > 0 then exit 1

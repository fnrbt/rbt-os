#load "../os/rbo.fs"
#load "/home/dave/Dev/browser/platform/src/SnapshotLoader.fs"
#load "/home/dave/Dev/browser/platform/src/RjsAbi.fs"

open System
open System.IO
open Platform.SnapshotLoader
open Platform.RjsAbi

let snapPath = "/home/dave/Dev/browser/app/bin/Debug/net10.0/js-runtime-blv4.fsharp+javascript.snap"
let stdlibRboPath = "/home/dave/Dev/rbt-os/.cache/Rbt.Stdlib.rbo"
let rvm1Out = "/home/dave/Dev/rbt-os/.cache/browser-vm.rvm1"
let seedOut = "/home/dave/Dev/rbt-os/.cache/browser-vm.rjsseed"

let private tryDecodeHeapString (rt: SnapRuntimeImage) (strBits: int) : string option =
    let off = int64 (uint32 strBits)
    let tryReadFrom (baseOff: int64) (buf: byte[]) =
        let rel = off - baseOff
        if rel >= 0L && rel + 4L <= int64 buf.Length then
            let hdr = BitConverter.ToInt32(buf, int rel)
            let tag = hdr &&& 0xFF
            let len = hdr >>> 8
            if tag = 1 && len >= 0 && rel + 4L + int64 (len * 2) <= int64 buf.Length then
                Some (System.Text.Encoding.Unicode.GetString(buf, int rel + 4, len * 2))
            else None
        else None
    match tryReadFrom rt.PermanentBytesOffset rt.PermanentBytes with
    | Some s -> Some s
    | None -> tryReadFrom rt.HeapBytesOffset rt.HeapBytes

let bytes = File.ReadAllBytes snapPath
match parseSnapshot bytes with
| SnapErr e -> failwith ("parseSnapshot failed: " + e)
| SnapOk img ->
    let stdlibBytes = File.ReadAllBytes stdlibRboPath
    let stdlibLinked =
        match Rbo.linkForeign stdlibBytes stdlibCodeBaseVa with
        | Some x -> x
        | None -> failwith ("Rbo.linkForeign failed on " + stdlibRboPath)
    let expMap = stdlibLinked.Exports |> Map.ofArray
    let mutable libmCount = 0
    for s in img.ImportSlots do
        if s.Key.StartsWith "libm:" then
            let bare = s.Key.Substring(5)
            if not (expMap.ContainsKey bare) then
                failwithf "Missing NoAllocSysV export '%s' in %s for import slot %d" bare stdlibRboPath s.Slot
            libmCount <- libmCount + 1
    let libRegions =
        [| yield { UserVa = stdlibLinked.TextVa
                   Pages = stdlibLinked.TextBytes.Length / pageSize
                   Writable = false
                   Bytes = stdlibLinked.TextBytes }
           if stdlibLinked.RodataBytes.Length > 0 then
               yield { UserVa = stdlibLinked.RodataVa
                       Pages = stdlibLinked.RodataBytes.Length / pageSize
                       Writable = false
                       Bytes = stdlibLinked.RodataBytes } |]
    printfn "Linked shared %s at 0x%X: text=%d rodata=%d exports=%d boundLibmSlots=%d"
        stdlibRboPath stdlibLinked.TextVa stdlibLinked.TextBytes.Length stdlibLinked.RodataBytes.Length
        stdlibLinked.Exports.Length libmCount
    let planTrampVa = importSlotsTableBase - int64 pageSize
    match planVmLayoutWithForeignLib img planTrampVa libRegions stdlibLinked.Exports with
    | SnapErr e -> failwith ("planVmLayoutWithForeignLib failed: " + e)
    | SnapOk (regions, entryVa, _) ->
        let expandedRegions =
            regions
            |> Array.map (fun r ->
                let targetBytes =
                    if r.UserVa = 0x50007A800000L then 4 * 1024 * 1024
                    elif r.UserVa = 0x520000000000L then 1024 * 1024
                    elif r.UserVa = 0x528000000000L then 2 * 1024 * 1024
                    else r.Bytes.Length
                if targetBytes > r.Bytes.Length then
                    let buf = Array.zeroCreate<byte> targetBytes
                    Buffer.BlockCopy(r.Bytes, 0, buf, 0, r.Bytes.Length)
                    { r with Pages = targetBytes / pageSize; Bytes = buf }
                else r)
        let pack = exportRvm1Pack expandedRegions entryVa runtimeStackBaseVa img.ImportSlots [||]
        File.WriteAllBytes(rvm1Out, pack)
        printfn "Exported %s: %d bytes (%.2f MB), %d regions, entryVa=0x%X"
            rvm1Out pack.Length (float pack.Length / 1048576.0) regions.Length entryVa

        let ext = img.RuntimeExtension.Value
        let rt = ext.RuntimeImage
        let builtins =
            img.Builtins
            |> Array.map (fun b ->
                let segBase =
                    if int b.SegmentIdx < img.Segments.Length then int64 img.Segments.[int b.SegmentIdx].ExecBase
                    else 0L
                { Name = b.Name
                  Flags = int b.Mode
                  AddressVa = segBase + int64 b.Offset })

        let imports =
            img.ImportSlots
            |> Array.map (fun s -> { Key = s.Key; SlotIndex = s.Slot })

        let symList = ResizeArray<RjsNameSymbolIn>()
        let mutable skipped = 0
        for symId = 1 to rt.NameSymbols.Count - 1 do
            let p = symId * 16
            if p + 16 <= rt.NameSymbols.TableBytes.Length then
                let strBits = BitConverter.ToInt32(rt.NameSymbols.TableBytes, p)
                let hash = BitConverter.ToInt64(rt.NameSymbols.TableBytes, p + 8)
                if strBits <> 0 then
                    match tryDecodeHeapString rt strBits with
                    | Some nm ->
                        symList.Add {
                            SymbolId = symId
                            StringBits = strBits
                            Hash = hash
                            Name = nm
                        }
                    | None ->
                        skipped <- skipped + 1

        let seedReq : RjsCompileRequest = {
            Kind = KindClassicScript
            Flags = 0
            TargetArch = ArchX86_64
            CodeVaCursor = 0x460004000000L
            DataVaCursor = 0x5600D0000000L
            HeapBaseVa = runtimeHeapBaseVa
            PermBaseVa = runtimeHeapBaseVa + rt.PermanentBytesOffset
            PermFreeCursor = uint32 rt.PermanentBytes.Length |> int
            NextFuncIdx = ext.FuncTableCount
            NextSourceId = 1
            NextIcSlotIndex = 0
            NextShapeCounter = rt.ShapeCount
            FuncTableBaseVa = runtimeFuncTableBaseVa
            FuncMetaBaseVa = runtimeFuncTableMetaBaseVa
            ActivationCountVa = 0x500100014000L
            IcDataBaseVa = runtimeICDataBaseVa
            ShapeTableBaseVa = runtimeShapeTableBaseVa
            ImportTableBaseVa = importSlotsTableBase
            GlobalLexicalEpochVa = 0x5600E0000000L
            IcSlowGetVa = img.CompileTimeAddrs.IcSlowGet
            TypeErrorThrowVa = img.CompileTimeAddrs.TypeError
            GcTrampolineVa = img.CompileTimeAddrs.GcTrampoline
            TypeErrorDiagBaseVa = 0x500100000000L
            ComputedKeyWriteFlagVa = 0x500100800130L
            TypedArrayFastCacheVa = 0x500122000000L
            NextSymbolId = rt.NameSymbols.Count
            EntryModuleIndex = 0
            SourceShmBytes = 0
            Modules = [||]
            Edges = [||]
            Builtins = builtins
            ImportSlots = imports
            NameSymbols = symList.ToArray()
            WordCache = [||]
            GlobalIcs = [||]
        }

        let seedBytes = encodeRequest seedReq
        File.WriteAllBytes(seedOut, seedBytes)
        // Verify round-trip via pure rbtc-compatible decodeRequest
        match decodeRequest seedBytes with
        | Error e -> failwith ("seed decodeRequest failed: " + e)
        | Ok rtReq ->
            if rtReq.Builtins.Length <> builtins.Length || rtReq.NameSymbols.Length <> symList.Count then
                failwith "seed round-trip count mismatch"
        printfn "Exported %s: %d bytes (%.1f KB), builtins=%d imports=%d syms=%d (skipped=%d) nextFt=%d nextShape=%d nextSym=%d permFree=%d"
            seedOut seedBytes.Length (float seedBytes.Length / 1024.0)
            builtins.Length imports.Length symList.Count skipped
            ext.FuncTableCount rt.ShapeCount rt.NameSymbols.Count rt.PermanentBytes.Length

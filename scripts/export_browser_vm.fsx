#load "../os/rbo.fs"
#load "../../browser/platform/src/SnapshotLoader.fs"
#load "../../browser/platform/src/RjsAbi.fs"

open System
open System.IO
open Platform.SnapshotLoader
open Platform.RjsAbi

let private repoRoot = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, ".."))
let private browserRoot = Path.GetFullPath(Path.Combine(repoRoot, "..", "browser"))
let private argv = fsi.CommandLineArgs
let private argAt i fallback =
    if argv.Length > i && not (String.IsNullOrWhiteSpace argv.[i]) then argv.[i] else fallback

let snapPath = argAt 1 (Path.Combine(browserRoot, "app", "bin", "Debug", "net10.0", "js-runtime-blv4.fsharp+javascript.snap"))
let stdlibRboPath = argAt 2 (Path.Combine(repoRoot, ".cache", "Rbt.Stdlib.rbo"))
let rvm1Out = argAt 3 (Path.Combine(repoRoot, ".cache", "browser-vm.rvm1"))
let seedOut = argAt 4 (Path.Combine(repoRoot, ".cache", "browser-vm.rjsseed"))

[<Literal>]
let private RuntimeCtxHeapBaseOffset = 48

/// Adapt a BLV4SNAP v16 image (which appends an optional BrowserRuntimeImage right after
/// RuntimeImage) to v15 bytes so Platform.SnapshotLoader.parseSnapshot can parse it cleanly.
let private normalizeSnapshotToV15 (raw: byte[]) : byte[] =
    if raw.Length < 12 then raw
    else
        let ver = BitConverter.ToUInt32(raw, 8)
        if ver <> 16u then raw
        else
            use ms = new MemoryStream(raw)
            use r = new BinaryReader(ms)
            let totalLen = int64 raw.Length
            let ensureAvailable (needed: int64) (ctx: string) =
                if needed < 0L || ms.Position < 0L || needed > totalLen - ms.Position then
                    failwithf "Malformed BLV4SNAP v16 (%s): need %d bytes at pos %d, total %d" ctx needed ms.Position totalLen
            let skip (n: int64) (ctx: string) =
                ensureAvailable n ctx
                ms.Position <- ms.Position + n
            let readU8 (ctx: string) : byte =
                ensureAvailable 1L ctx
                r.ReadByte()
            let readU32 (ctx: string) : uint32 =
                ensureAvailable 4L ctx
                r.ReadUInt32()
            let readI32 (ctx: string) : int =
                ensureAvailable 4L ctx
                r.ReadInt32()
            let readU64 (ctx: string) : uint64 =
                ensureAvailable 8L ctx
                r.ReadUInt64()
            let readCount (minItemBytes: int64) (ctx: string) : int =
                let c = readU32 ctx
                let c64 = int64 c
                let remaining = totalLen - ms.Position
                if c64 > int64 Int32.MaxValue || (minItemBytes > 0L && c64 > remaining / minItemBytes) then
                    failwithf "Malformed BLV4SNAP v16 (%s): count %u exceeds remaining %d bytes" ctx c remaining
                int c
            let skipBlock (ctx: string) =
                let len = readU32 ctx
                skip (int64 len) ctx
            let skipString (ctx: string) = skipBlock ctx
            let skipRuntimeImage (tag: string) =
                skip 24L (tag + ".header") // allocPtrOffset, shapeCount, validityCell
                skip 16L (tag + ".nameSymMeta") // name-symbol capacities and counts
                skipBlock (tag + ".nameSymTable") // name-symbol table
                skipBlock (tag + ".nameSymMap") // name-symbol map
                let pnCount = readCount 8L (tag + ".pnCount")
                for _ = 1 to pnCount do
                    skipString (tag + ".pn.name")
                    skip 4L (tag + ".pn.val")
                let ctxSize = readU32 (tag + ".ctxSize")
                skip (int64 ctxSize) (tag + ".ctxBytes")
                skip 8L (tag + ".heapOff") // heap-byte offset
                skipBlock (tag + ".heapBytes") // heap bytes
                skipBlock (tag + ".objStartBits") // object start bits
                skipBlock (tag + ".objCoverBytes") // object cover bytes
                skip 8L (tag + ".oldSpaceUsed") // old-space used bytes
                skip 8L (tag + ".permOff") // permanent-space offset
                skipBlock (tag + ".permBytes") // permanent bytes
                skipBlock (tag + ".shapes") // shapes
                skipBlock (tag + ".validityCells") // validity cells
                let ntCount = readCount 16L (tag + ".ntCount")
                for _ = 1 to ntCount do
                    skip 8L (tag + ".nt.count") // native table count
                    skipBlock (tag + ".nt.entries") // entries
                    let heads = readCount 8L (tag + ".nt.heads")
                    skip (int64 heads * 8L) (tag + ".nt.headData")

            // Header: magic(8) + ver(4) + created(8) + key(32) = 52 bytes
            skip 52L "header"
            let segCount = readCount 16L "segCount"
            let segSizes = Array.zeroCreate<int64> segCount
            for i = 0 to segCount - 1 do
                let _execBase = readU64 "seg.execBase"
                let szU64 = readU64 "seg.size"
                if szU64 > uint64 totalLen then
                    failwithf "Malformed BLV4SNAP v16 (seg[%d].size): %u exceeds snapshot length %d" i szU64 totalLen
                segSizes.[i] <- int64 szU64
            let align4k (p: int64) (ctx: string) =
                if p < 0L || p > Int64.MaxValue - 4095L then
                    failwithf "Malformed BLV4SNAP v16 (%s): alignment overflow %d" ctx p
                (p + 4095L) &&& (~~~4095L)
            let mutable codeAt = align4k ms.Position "codeStart"
            if codeAt > totalLen then
                failwithf "Malformed BLV4SNAP v16 (codeStart): %d exceeds total %d" codeAt totalLen
            for i = 0 to segCount - 1 do
                let aligned = align4k segSizes.[i] "seg.alignedSize"
                if aligned > totalLen - codeAt then
                    failwithf "Malformed BLV4SNAP v16 (seg[%d].code): end exceeds total %d" i totalLen
                codeAt <- codeAt + aligned
            ms.Position <- codeAt
            // Relocations: u32 count, fixed 26 bytes each
            let relocCount = readCount 26L "relocCount"
            skip (int64 relocCount * 26L) "relocs"
            // ImportSlots: u32 count, each (string key, u32 slot)
            let impCount = readCount 8L "impCount"
            for _ = 1 to impCount do
                skipString "import.key"
                skip 4L "import.slot"
            // CompileTimeAddrs: 6 * i64 = 48 bytes
            skip 48L "compileTimeAddrs"
            // Builtins: u32 count, each (string name, 18 bytes meta)
            let biCount = readCount 22L "biCount"
            for _ = 1 to biCount do
                skipString "builtin.name"
                skip 18L "builtin.meta"
            // RuntimeExtension
            if ms.Position >= totalLen then
                let copy = Array.copy raw
                copy.[8] <- 15uy
                copy
            else
                let extPresent = readU8 "extPresent"
                if extPresent = 0uy then
                    let copy = Array.copy raw
                    copy.[8] <- 15uy
                    copy
                else
                    let _funcCount = readI32 "ext.funcCount"
                    skipBlock "ext.funcTable" // funcTable bytes
                    skipRuntimeImage "primary" // primary RuntimeImage
                    let brStart = int ms.Position
                    let hasBrowserImg = readU8 "ext.hasBrowserImg"
                    if hasBrowserImg <> 0uy then
                        skipRuntimeImage "browser"
                    let brEnd = int ms.Position
                    if brStart < 0 || brEnd < brStart || brEnd > raw.Length then
                        failwithf "Malformed BLV4SNAP v16 (browserImg range): start=%d end=%d total=%d" brStart brEnd raw.Length
                    let out = Array.zeroCreate<byte> (raw.Length - (brEnd - brStart))
                    Buffer.BlockCopy(raw, 0, out, 0, brStart)
                    Buffer.BlockCopy(raw, brEnd, out, brStart, raw.Length - brEnd)
                    out.[8] <- 15uy
                    printfn "Normalized BLV4SNAP v16 -> v15 (stripped %d bytes of BrowserRuntimeImage)" (brEnd - brStart)
                    out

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

let bytes = File.ReadAllBytes snapPath |> normalizeSnapshotToV15
match parseSnapshot bytes with
| SnapErr e -> failwith ("parseSnapshot failed: " + e)
| SnapOk img ->
    let nonLibm =
        img.ImportSlots
        |> Array.filter (fun s -> not (s.Key.StartsWith "libm:"))
        |> Array.map (fun s -> s.Key)
        |> Array.sort
    printfn "Snapshot parsed: segs=%d importSlots=%d (non-libm=%d) builtins=%d"
        img.Segments.Length img.ImportSlots.Length nonLibm.Length img.Builtins.Length
    for k in nonLibm do
        printfn "  slot: %s" k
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
    let ext = img.RuntimeExtension.Value
    let rt = ext.RuntimeImage
    let actualCtxSize = max runtimeContextSize rt.ContextBytes.Length
    let actualHeapBaseVa = runtimeContextBaseVa + int64 actualCtxSize
    let oldHeapVa = runtimeHeapBaseVa + rt.HeapBytesOffset
    let oldPermVa = runtimeHeapBaseVa + rt.PermanentBytesOffset
    let newHeapVa = actualHeapBaseVa + rt.HeapBytesOffset
    let newPermVa = actualHeapBaseVa + rt.PermanentBytesOffset
    let heapRegionVa = newHeapVa &&& (~~~4095L)
    let permRegionVa = newPermVa &&& (~~~4095L)
    printfn "RuntimeContext: len=%d actualHeapBaseVa=0x%X heapOff=0x%X permOff=0x%X (heapReg=0x%X permReg=0x%X)"
        rt.ContextBytes.Length actualHeapBaseVa rt.HeapBytesOffset rt.PermanentBytesOffset heapRegionVa permRegionVa

    let planTrampVa = importSlotsTableBase - int64 pageSize
    match planVmLayoutWithForeignLib img planTrampVa libRegions stdlibLinked.Exports with
    | SnapErr e -> failwith ("planVmLayoutWithForeignLib failed: " + e)
    | SnapOk (regions, entryVa, _) ->
        let mutable patchedCtx = false
        let mutable copiedHeapBytes = 0
        let mutable copiedPermBytes = 0
        let expandedRegions =
            regions
            |> Array.map (fun r ->
                let r =
                    if actualHeapBaseVa <> runtimeHeapBaseVa then
                        if r.UserVa = runtimeContextBaseVa then
                            if r.Bytes.Length < RuntimeCtxHeapBaseOffset + 8 then
                                failwithf "RuntimeContext region too small (%d bytes; need >= %d)"
                                    r.Bytes.Length (RuntimeCtxHeapBaseOffset + 8)
                            let existingHeapBase = BitConverter.ToInt64(r.Bytes, RuntimeCtxHeapBaseOffset)
                            if existingHeapBase <> runtimeHeapBaseVa then
                                failwithf "RuntimeContext layout mismatch at offset %d: expected HeapBase 0x%X, found 0x%X"
                                    RuntimeCtxHeapBaseOffset runtimeHeapBaseVa existingHeapBase
                            let buf = Array.copy r.Bytes
                            let hb = BitConverter.GetBytes(uint64 actualHeapBaseVa)
                            Buffer.BlockCopy(hb, 0, buf, RuntimeCtxHeapBaseOffset, 8)
                            patchedCtx <- true
                            { r with Bytes = buf }
                        else
                            let rEnd = r.UserVa + int64 r.Bytes.Length
                            let coversHeap =
                                rt.HeapBytes.Length > 0
                                && oldHeapVa >= r.UserVa
                                && oldHeapVa + int64 rt.HeapBytes.Length <= rEnd
                            let coversPerm =
                                rt.PermanentBytes.Length > 0
                                && oldPermVa >= r.UserVa
                                && oldPermVa + int64 rt.PermanentBytes.Length <= rEnd
                            if coversHeap || coversPerm then
                                let newUserVa =
                                    if coversHeap && coversPerm then min heapRegionVa permRegionVa
                                    elif coversHeap then heapRegionVa
                                    else permRegionVa
                                let mutable maxEnd = r.Bytes.Length
                                if coversHeap then
                                    let off64 = newHeapVa - newUserVa
                                    if off64 < 0L || off64 + int64 rt.HeapBytes.Length > int64 Int32.MaxValue then
                                        failwithf "Rebased HeapBytes offset out of range: off=%d len=%d" off64 rt.HeapBytes.Length
                                    let req = int (((off64 + int64 rt.HeapBytes.Length + int64 pageSize - 1L) / int64 pageSize) * int64 pageSize)
                                    maxEnd <- max maxEnd req
                                if coversPerm then
                                    let off64 = newPermVa - newUserVa
                                    if off64 < 0L || off64 + int64 rt.PermanentBytes.Length > int64 Int32.MaxValue then
                                        failwithf "Rebased PermanentBytes offset out of range: off=%d len=%d" off64 rt.PermanentBytes.Length
                                    let req = int (((off64 + int64 rt.PermanentBytes.Length + int64 pageSize - 1L) / int64 pageSize) * int64 pageSize)
                                    maxEnd <- max maxEnd req
                                let buf = Array.zeroCreate<byte> maxEnd
                                if coversHeap then
                                    let off = int (newHeapVa - newUserVa)
                                    if off < 0 || off + rt.HeapBytes.Length > maxEnd then
                                        failwithf "HeapBytes copy out of bounds after rebase: off=%d len=%d target=%d" off rt.HeapBytes.Length maxEnd
                                    Buffer.BlockCopy(rt.HeapBytes, 0, buf, off, rt.HeapBytes.Length)
                                    copiedHeapBytes <- copiedHeapBytes + rt.HeapBytes.Length
                                if coversPerm then
                                    let off = int (newPermVa - newUserVa)
                                    if off < 0 || off + rt.PermanentBytes.Length > maxEnd then
                                        failwithf "PermanentBytes copy out of bounds after rebase: off=%d len=%d target=%d" off rt.PermanentBytes.Length maxEnd
                                    Buffer.BlockCopy(rt.PermanentBytes, 0, buf, off, rt.PermanentBytes.Length)
                                    copiedPermBytes <- copiedPermBytes + rt.PermanentBytes.Length
                                { r with UserVa = newUserVa; Pages = maxEnd / pageSize; Bytes = buf }
                            else r
                    else r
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
        if actualHeapBaseVa <> runtimeHeapBaseVa then
            if not patchedCtx then
                failwithf "RuntimeContext region at 0x%X not found for HeapBase rebase" runtimeContextBaseVa
            if rt.HeapBytes.Length > 0 && copiedHeapBytes <> rt.HeapBytes.Length then
                failwithf "HeapBytes rebase copy incomplete: copied %d of %d bytes" copiedHeapBytes rt.HeapBytes.Length
            if rt.PermanentBytes.Length > 0 && copiedPermBytes <> rt.PermanentBytes.Length then
                failwithf "PermanentBytes rebase copy incomplete: copied %d of %d bytes" copiedPermBytes rt.PermanentBytes.Length
            let sorted = expandedRegions |> Array.sortBy (fun x -> x.UserVa)
            for i = 1 to sorted.Length - 1 do
                let prev = sorted.[i - 1]
                let cur = sorted.[i]
                let prevEnd = prev.UserVa + int64 prev.Bytes.Length
                if prevEnd > cur.UserVa then
                    failwithf "Rebased VM regions overlap: [0x%X..0x%X) vs [0x%X..0x%X)"
                        prev.UserVa prevEnd cur.UserVa (cur.UserVa + int64 cur.Bytes.Length)
        let pack = exportRvm1Pack expandedRegions entryVa runtimeStackBaseVa img.ImportSlots [||]
        File.WriteAllBytes(rvm1Out, pack)
        printfn "Exported %s: %d bytes (%.2f MB), %d regions, entryVa=0x%X"
            rvm1Out pack.Length (float pack.Length / 1048576.0) regions.Length entryVa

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
            HeapBaseVa = actualHeapBaseVa
            PermBaseVa = actualHeapBaseVa + rt.PermanentBytesOffset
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

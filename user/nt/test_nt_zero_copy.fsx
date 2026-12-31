// Run: dotnet fsi --define:HOST_TEST --define:VFS_SCOPE_HOST --exec user/nt/test_nt_zero_copy.fsx
//
// Zero-copy verification suite for NT-Z2:
//   1. Bulk NtReadFile / NtWriteFile via NtFileWire.DirectWindow + NtFileService.readZeroCopySlices
//      (proves 0 intermediate Fetch copies, direct CachedPage sharing, coherent invalidation).
//   2. Zero-copy RO / RX / COW NtMapViewOfSection fast-path
//      (proves CopyBytesOnMap = 0, physical page sharing across clients, RO enforcement,
//       lazy per-page COW privatization, pin protection & clean unmap).
//   3. NtVfsBridge bulk 4 KiB direct disk & shared-slice writeAtFrom/readAtInto
//      (proves 0 RMW / 0 staging copies on 4 KiB-aligned extents).
//   4. SystemNtSvc RoHiveView over UserProcess.SharedRegion
//      (proves shared physical pages across 2 NT processes, strict RO enforcement,
//       seqlock generation bump on publish with 0 copies on query).

#load "../../os/user_process.fs"
#load "../../os/cap_rpc.fs"
#load "../../lib/storage/BlockClient.fs" "../../lib/storage/block_tree.fs" "../../lib/storage/VfsScope.fs" "../../lib/storage/CowFs.fs"
#load "../../lib/protocols/Powerbox.fs"
#load "../../services/network/net_cap.fs"
#load "status.fs" "objects.fs" "nt_vfs_bridge.fs" "nt_cap_bridge.fs" "NtRootlessSurface.fs" "SystemNtSvc.fs"
#load "NtFileNames.fs" "NtFileService.fs" "NtFileWire.fs"

open System
open System.Buffers.Binary
open System.Diagnostics
open System.Text

let mutable passed = 0
let mutable failed = 0

let check name cond =
    if cond then passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s" name

let equal name expected actual =
    if expected = actual then passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s (expected %A, got %A)" name expected actual

let wide (s: string) : byte[] = Encoding.Unicode.GetBytes s

let pattern (seed: int) (len: int) : byte[] =
    Array.init len (fun i -> byte (1 + (seed * 37 + i * 13) % 251))

let makeMemDevice (blocks: int) : BlockClient.Device =
    let data = Array.init blocks (fun _ -> Array.zeroCreate<byte> 4096)
    { Capacity = int64 blocks
      BlockSize = 4096
      Writable = true
      IsLive = fun () -> true
      Read = fun idx dst ->
        if idx < 0L || idx >= int64 blocks then Error BlockClient.OutOfBounds
        else Array.blit data.[int idx] 0 dst 0 4096; Ok ()
      Write = fun idx src ->
        if idx < 0L || idx >= int64 blocks then Error BlockClient.OutOfBounds
        else Array.blit src 0 data.[int idx] 0 4096; Ok ()
      Flush = fun () -> Ok () }

let mutable clock = 133000000000000000UL
let nextNow () = clock <- clock + 10000UL; clock

let openFile (c: NtFileService.Client) (name: string) (access: uint32) (disp: uint32) : NtFileService.Reply =
    let r = { NtFileService.request 1 with Name = wide name; Access = access; Share = 7u; Disposition = disp; Options = 0x60u }
    NtFileService.dispatch c r

// ============================================================================
// 1. Bulk NtReadFile / NtWriteFile Zero-Copy Verification & Benchmark
// ============================================================================
let testBulkDirectRingAndZeroCopyRead () =
    printfn "--- Test 1: Bulk NtReadFile / NtWriteFile Zero-Copy DirectWindow & PageCache ---"
    let dev = makeMemDevice 2048
    let cow = match CowFs.format dev with VfsScope.Ok v -> v | VfsScope.Err e -> failwithf "format: %A" e
    let vol = match NtFileService.mount cow nextNow with Ok v -> v | Error s -> failwithf "mount: %08X" s
    let client = match NtFileService.grant vol 1UL 1UL (fun () -> true) [||] 0x001F01FFu with Ok c -> c | Error s -> failwithf "grant: %08X" s

    let f = openFile client "\\bulk.pak" 0x001F01FFu 2u
    equal "open bulk.pak" 0u f.Status

    // Prepare DirectWindow (512 KiB)
    let winMem = Array.zeroCreate<byte> 524288
    let dw = NtFileWire.directWindowOverBytes winMem
    let cursor = NtFileWire.newCursor ()
    let mutable submitted = 0u
    let mutable completed = 0u
    let mutable cookie = 1UL

    let submitDirect (op: uint32) (handle: uint64) (offset: uint64) (length: int) (bulkOff: int) (bulkSize: int) (writePayload: byte[] option) =
        let slot = 4096 + int (submitted &&& 31u) * 128
        Array.Clear(winMem, slot, 128)
        BinaryPrimitives.WriteUInt32LittleEndian(winMem.AsSpan(slot + 0), NtFileWire.Magic)
        BinaryPrimitives.WriteUInt32LittleEndian(winMem.AsSpan(slot + 4), op)
        BinaryPrimitives.WriteUInt64LittleEndian(winMem.AsSpan(slot + 8), handle)
        BinaryPrimitives.WriteUInt32LittleEndian(winMem.AsSpan(slot + 24), 0u)
        let dataBytes =
            match writePayload with
            | Some bytes ->
                Array.blit bytes 0 winMem bulkOff bytes.Length
                uint32 bytes.Length
            | None -> 0u
        BinaryPrimitives.WriteUInt32LittleEndian(winMem.AsSpan(slot + 28), dataBytes)
        BinaryPrimitives.WriteUInt64LittleEndian(winMem.AsSpan(slot + 88), offset)
        BinaryPrimitives.WriteUInt32LittleEndian(winMem.AsSpan(slot + 96), uint32 length)
        BinaryPrimitives.WriteUInt32LittleEndian(winMem.AsSpan(slot + 100), 0u)
        BinaryPrimitives.WriteUInt32LittleEndian(winMem.AsSpan(slot + 104), uint32 bulkOff)
        BinaryPrimitives.WriteUInt32LittleEndian(winMem.AsSpan(slot + 108), uint32 bulkSize)
        let c = cookie
        cookie <- cookie + 1UL
        BinaryPrimitives.WriteUInt64LittleEndian(winMem.AsSpan(slot + 112), c)
        submitted <- submitted + 1u
        BinaryPrimitives.WriteUInt32LittleEndian(winMem.AsSpan(64), submitted)
        c

    let consumeDirect () =
        let slot = 8192 + int (completed &&& 31u) * 128
        let status = BinaryPrimitives.ReadUInt32LittleEndian(ReadOnlySpan<byte>(winMem, slot + 4, 4))
        let info = BinaryPrimitives.ReadUInt32LittleEndian(ReadOnlySpan<byte>(winMem, slot + 8, 4))
        let dataLen = BinaryPrimitives.ReadUInt32LittleEndian(ReadOnlySpan<byte>(winMem, slot + 92, 4))
        completed <- completed + 1u
        BinaryPrimitives.WriteUInt32LittleEndian(winMem.AsSpan(256), completed)
        (status, info, dataLen)

    // Write 2 MiB in 16 x 128 KiB direct bulk writes (0 intermediate Fetch copies!)
    let chunkLen = 131072
    let totalChunks = 16
    let chunkData = Array.init totalChunks (fun i -> pattern (i + 1) chunkLen)
    let swW = Stopwatch.StartNew()
    for i = 0 to totalChunks - 1 do
        submitDirect 4u f.Handle (uint64 (i * chunkLen)) 0 NtFileWire.BulkStart chunkLen (Some chunkData.[i]) |> ignore
        check "serveDirect write" (NtFileWire.serveDirect dw cursor [| client |] (fun () -> true))
        let (st, info, _) = consumeDirect ()
        equal (sprintf "direct write %d status" i) 0u st
        equal (sprintf "direct write %d bytes" i) (uint32 chunkLen) info
    swW.Stop()

    // Read 2 MiB back twice (cold cache populate + hot cache hit) via DirectWindow
    let swR1 = Stopwatch.StartNew()
    for i = 0 to totalChunks - 1 do
        submitDirect 3u f.Handle (uint64 (i * chunkLen)) chunkLen NtFileWire.BulkStart chunkLen None |> ignore
        check "serveDirect read cold" (NtFileWire.serveDirect dw cursor [| client |] (fun () -> true))
        let (st, info, dlen) = consumeDirect ()
        equal (sprintf "direct read cold %d status" i) 0u st
        equal (sprintf "direct read cold %d info" i) (uint32 chunkLen) info
        equal (sprintf "direct read cold %d dlen" i) (uint32 chunkLen) dlen
        check (sprintf "direct read cold %d bytes match" i)
            (MemoryExtensions.SequenceEqual(ReadOnlySpan<byte>(winMem, NtFileWire.BulkStart, chunkLen), ReadOnlySpan<byte>(chunkData.[i])))
    swR1.Stop()

    let swR2 = Stopwatch.StartNew()
    for i = 0 to totalChunks - 1 do
        submitDirect 3u f.Handle (uint64 (i * chunkLen)) chunkLen NtFileWire.BulkStart chunkLen None |> ignore
        check "serveDirect read warm" (NtFileWire.serveDirect dw cursor [| client |] (fun () -> true))
        let (st, info, _) = consumeDirect ()
        equal (sprintf "direct read warm %d status" i) 0u st
        equal (sprintf "direct read warm %d info" i) (uint32 chunkLen) info
    swR2.Stop()

    equal "DirectWindow intermediate Fetch copies = 0" 0L dw.IntermediateFetchCount
    equal "DirectWindow direct bulk ops = 48" 48L dw.DirectBulkOps
    equal "DirectWindow direct bulk bytes = 6 MiB" (int64 (3 * totalChunks * chunkLen)) dw.DirectBulkBytes

    // Verify true zero-copy PageSlice reads (direct CachedPage references, 0 copies)
    let r1 = NtFileService.readZeroCopySlices client f.Handle 0UL 65536 0u 0UL
    let r2 = NtFileService.readZeroCopySlices client f.Handle 0UL 65536 0u 0UL
    equal "readZeroCopySlices status" 0u r1.Status
    equal "readZeroCopySlices bytes" 65536u r1.Information
    equal "readZeroCopySlices 16 pages" 16 r1.Slices.Length
    equal "readZeroCopySlices repeat 16 pages" 16 r2.Slices.Length
    let mutable allSameRef = true
    let mutable allMatchData = true
    for p = 0 to 15 do
        if r1.Slices.[p].PageId <> r2.Slices.[p].PageId ||
           not (obj.ReferenceEquals(r1.Slices.[p].Data, r2.Slices.[p].Data)) then
            allSameRef <- false
        if not (MemoryExtensions.SequenceEqual(
                    ReadOnlySpan<byte>(r1.Slices.[p].Data, r1.Slices.[p].Offset, r1.Slices.[p].Length),
                    ReadOnlySpan<byte>(chunkData.[0], p * 4096, 4096))) then
            allMatchData <- false
    check "readZeroCopySlices returns exact same CachedPage array ref (0 copies)" allSameRef
    check "readZeroCopySlices data integrity" allMatchData

    // Verify cache coherency: overwrite bytes at offset 4096 and verify zero-copy read sees new data!
    let patch = pattern 99 4096
    let wrPatch = NtFileService.dispatchWriteFrom client { NtFileService.request 4 with Handle = f.Handle; Offset = 4096UL } patch 0 patch.Length
    equal "coherent write status" 0u wrPatch.Status
    let rAfter = NtFileService.readZeroCopySlices client f.Handle 4096UL 4096 0u 0UL
    equal "coherent read after write status" 0u rAfter.Status
    equal "coherent read 1 slice" 1 rAfter.Slices.Length
    check "coherent read sees updated page bytes"
        (MemoryExtensions.SequenceEqual(ReadOnlySpan<byte>(rAfter.Slices.[0].Data, 0, 4096), ReadOnlySpan<byte>(patch)))

    let stats = NtFileService.zeroCopyStats vol
    check "zeroCopyStats IntermediateCopiesAvoided > 0" (stats.IntermediateCopiesAvoided >= 48L)
    check "zeroCopyStats CacheHits > 0" (stats.CacheHits >= 16L)
    printfn "  DirectWindow 2 MiB write: %.2f ms (%.1f MiB/s), cold read: %.2f ms (%.1f MiB/s), warm read: %.2f ms (%.1f MiB/s)"
        swW.Elapsed.TotalMilliseconds (2.0 / swW.Elapsed.TotalSeconds)
        swR1.Elapsed.TotalMilliseconds (2.0 / swR1.Elapsed.TotalSeconds)
        swR2.Elapsed.TotalMilliseconds (2.0 / swR2.Elapsed.TotalSeconds)
    printfn "  Stats: ZeroCopyReads=%d ZeroCopyWrites=%d CacheHits=%d CacheMisses=%d IntermediateCopiesAvoided=%d"
        stats.ZeroCopyReads stats.ZeroCopyWrites stats.CacheHits stats.CacheMisses stats.IntermediateCopiesAvoided

    NtFileService.revoke client
    CowFs.close cow

// ============================================================================
// 2. Zero-Copy RO / RX / COW NtMapViewOfSection Fast-Path
// ============================================================================
let testZeroCopySectionFastPath () =
    printfn "--- Test 2: Zero-Copy RO / RX / COW NtMapViewOfSection Fast-Path ---"
    let dev = makeMemDevice 512
    let cow = match CowFs.format dev with VfsScope.Ok v -> v | VfsScope.Err e -> failwithf "format: %A" e
    let vol = match NtFileService.mount cow nextNow with Ok v -> v | Error s -> failwithf "mount: %08X" s
    let clientA = match NtFileService.grant vol 1UL 1UL (fun () -> true) [||] 0x001F01FFu with Ok c -> c | Error s -> failwithf "grantA: %08X" s
    let clientB = match NtFileService.grant vol 2UL 1UL (fun () -> true) [||] 0x001F01FFu with Ok c -> c | Error s -> failwithf "grantB: %08X" s

    // Create a 64 KiB (16-page) file (simulating Crysis .pak / PE DLL / SumatraPDF)
    let fileData = pattern 42 65536
    let hA = openFile clientA "\\crysis_textures.pak" 0x001F01FFu 2u
    equal "create pak" 0u hA.Status
    let wr = NtFileService.dispatchWriteFrom clientA { NtFileService.request 4 with Handle = hA.Handle; Offset = 0UL } fileData 0 fileData.Length
    equal "write pak 64 KiB" 0u wr.Status
    let hB = openFile clientB "\\crysis_textures.pak" 0x001200A9u 1u // Read + Execute
    equal "open pak clientB" 0u hB.Status

    // Map RO view in clientA, RX image view in clientB, and COW view in clientB
    let viewRO =
        match NtFileService.mapViewOfSection clientA hA.Handle 0L 65536L NtFileService.SectionReadOnly with
        | Ok v -> v
        | Error s -> failwithf "map RO failed: %08X" s
    let viewRX =
        match NtFileService.mapViewOfSection clientB hB.Handle 0L 65536L NtFileService.SectionExecuteRead with
        | Ok v -> v
        | Error s -> failwithf "map RX failed: %08X" s
    let viewCOW =
        match NtFileService.mapViewOfSection clientB hB.Handle 0L 65536L NtFileService.SectionCopyOnWrite with
        | Ok v -> v
        | Error s -> failwithf "map COW failed: %08X" s

    equal "viewRO CopyBytesOnMap = 0" 0L viewRO.CopyBytesOnMap
    equal "viewRX CopyBytesOnMap = 0" 0L viewRX.CopyBytesOnMap
    equal "viewCOW CopyBytesOnMap = 0" 0L viewCOW.CopyBytesOnMap
    equal "viewRO 16 pages" 16 viewRO.PageCount

    // Prove ALL THREE views across BOTH clients share the EXACT SAME 16 physical CachedPage instances!
    let mutable allShared = true
    for p = 0 to 15 do
        if viewRO.SharedPages.[p].PageId <> viewRX.SharedPages.[p].PageId ||
           viewRO.SharedPages.[p].PageId <> viewCOW.SharedPages.[p].PageId ||
           not (obj.ReferenceEquals(viewRO.SharedPages.[p].Data, viewRX.SharedPages.[p].Data)) ||
           not (obj.ReferenceEquals(viewRO.SharedPages.[p].Data, viewCOW.SharedPages.[p].Data)) ||
           viewRO.SharedPages.[p].PinCount <> 3 then
            allShared <- false
    check "RO/RX/COW views across 2 clients share exact same 16 physical pages (PinCount=3, 0 copies)" allShared

    // Prove writes to RO and RX views are strictly denied (AccessDenied = 0xC0000022)
    equal "write to RO view denied" (Error 0xC0000022u) (NtFileService.writeSectionView clientA viewRO 0L [| 0xAAuy |])
    equal "write to RX view denied" (Error 0xC0000022u) (NtFileService.writeSectionView clientB viewRX 0L [| 0xBBuy |])

    // While RX image is mapped, truncating or writing the underlying file is denied!
    let truncDenied = NtFileService.dispatch clientA { NtFileService.request 6 with Handle = hA.Handle; Offset = 4096UL }
    equal "truncate while mapped returns UserMappedFile" 0xC0000243u truncDenied.Status

    // Write into page 5 of viewCOW -> triggers EXACTLY 1 lazy COW page fault, leaving pages 0..4 and 6..15 shared!
    let cowPatch = [| 0xDEuy; 0xADuy; 0xBEuy; 0xEFuy |]
    equal "COW write page 5 ok" (Ok 4) (NtFileService.writeSectionView clientB viewCOW (5L * 4096L + 16L) cowPatch)
    equal "COW fault count = 1" 1 viewCOW.CowFaultCount
    check "COW page 5 privatized" viewCOW.PrivatePages.[5].IsSome
    check "COW other 15 pages still shared (None)" (
        [0..15] |> List.filter ((<>) 5) |> List.forall (fun p -> viewCOW.PrivatePages.[p].IsNone))

    // Read page 5 from viewCOW sees patched bytes, while viewRO & viewRX still see original bytes!
    match NtFileService.readSectionView viewCOW (5L * 4096L + 16L) 4,
          NtFileService.readSectionView viewRO (5L * 4096L + 16L) 4 with
    | Ok cSlices, Ok rSlices ->
        check "viewCOW sees private patched bytes"
            (cSlices.Length = 1 &&
             cSlices.[0].Data.[cSlices.[0].Offset] = 0xDEuy &&
             cSlices.[0].Data.[cSlices.[0].Offset + 3] = 0xEFuy)
        check "viewRO untouched by COW write"
            (rSlices.Length = 1 &&
             rSlices.[0].PageId = viewRO.SharedPages.[5].PageId &&
             rSlices.[0].Data.[rSlices.[0].Offset] = fileData.[5 * 4096 + 16])
    | _ -> check "readSectionView succeeded" false

    // Unmap all three views and verify PinCount drops back to 0!
    equal "unmap RO" 0u (NtFileService.unmapViewOfSection clientA viewRO)
    equal "unmap RX" 0u (NtFileService.unmapViewOfSection clientB viewRX)
    equal "unmap COW" 0u (NtFileService.unmapViewOfSection clientB viewCOW)
    check "all 16 cached pages unpinned after unmap (PinCount=0)"
        (viewRO.SharedPages |> Array.forall (fun pg -> pg.PinCount = 0))

    // Truncate now succeeds once all section views are unmapped!
    let truncOk = NtFileService.dispatch clientA { NtFileService.request 6 with Handle = hA.Handle; Offset = 4096UL }
    equal "truncate after unmap succeeds" 0u truncOk.Status

    let stats = NtFileService.zeroCopyStats vol
    equal "SectionMapsFastPath = 3" 3L stats.SectionMapsFastPath
    equal "SectionSharedPagesMapped = 48" 48L stats.SectionSharedPagesMapped
    equal "SectionCowFaults = 1" 1L stats.SectionCowFaults
    printfn "  Section stats: FastPathMaps=%d SharedPagesMapped=%d CowFaults=%d"
        stats.SectionMapsFastPath stats.SectionSharedPagesMapped stats.SectionCowFaults

    NtFileService.revoke clientA
    NtFileService.revoke clientB
    CowFs.close cow

// ============================================================================
// 3. NtVfsBridge Bulk Direct 4 KiB Disk & Shared-Slice Zero-Copy
// ============================================================================
let testVfsBridgeBulkZeroCopy () =
    printfn "--- Test 3: NtVfsBridge Bulk 4 KiB Direct Disk & SharedSlice ---"
    let blocks = Array.init 16 (fun _ -> Array.zeroCreate<byte> 4096)
    let mutable read4kCalls = 0
    let mutable write4kCalls = 0
    let read4k (idx: int64) (dst: byte[]) (off: int) =
        read4kCalls <- read4kCalls + 1
        Array.blit blocks.[int idx] 0 dst off 4096
        true
    let write4k (idx: int64) (src: byte[]) (off: int) =
        write4kCalls <- write4kCalls + 1
        Array.blit src off blocks.[int idx] 0 4096
        true
    let disk = NtVfsBridge.bulkDiskFromBlockOps 16L read4k write4k (fun () -> true)
    let payload = pattern 77 (4 * 4096) // 4 blocks = 32 sectors

    // 4 KiB-aligned write of 32 sectors: MUST do 0 read4k (no RMW!) and exactly 4 write4k!
    check "bulk write 32 aligned sectors" (disk.WriteExtent 8L 32 payload 0)
    equal "aligned bulk write did 0 RMW reads" 0 read4kCalls
    equal "aligned bulk write did 4 direct 4k writes" 4 write4kCalls

    // 4 KiB-aligned read of 32 sectors directly into caller buffer!
    let readBack = Array.zeroCreate<byte> (4 * 4096)
    check "bulk read 32 aligned sectors" (disk.ReadExtent 8L 32 readBack 0)
    equal "aligned bulk read did 4 direct 4k reads" 4 read4kCalls
    check "bulk read bytes match" (readBack = payload)

    // Test NtVfsBridge.writeAtFrom + readAtInto
    let prov = VfsScope.createMemProvider ()
    match VfsScope.issueRootGrant prov 1L "" VfsScope.ReadWrite 65536L 16 with
    | VfsScope.Err e -> failwithf "grant: %A" e
    | VfsScope.Ok g ->
        match NtVfsBridge.createSession g with
        | NtVfsBridge.NtErr e -> failwithf "session: %A" e
        | NtVfsBridge.NtOk sess ->
            match NtVfsBridge.openFile sess "slice.bin" NtVfsBridge.OpenReadWrite with
            | NtVfsBridge.NtErr e -> failwithf "open: %A" e
            | NtVfsBridge.NtOk h ->
                let buf = pattern 19 8192
                equal "writeAtFrom full slice" (NtVfsBridge.NtOk 8192) (NtVfsBridge.writeAtFrom sess h 0L buf 0 8192)
                let dst = Array.zeroCreate<byte> 8192
                equal "readAtInto full slice" (NtVfsBridge.NtOk 8192) (NtVfsBridge.readAtInto sess h 0L dst 0 8192)
                check "writeAtFrom/readAtInto roundtrip" (dst = buf)
                NtVfsBridge.closeSession sess

// ============================================================================
// 4. SystemNtSvc Zero-Copy RO Shared-Memory Hive View across 2 NT Processes
// ============================================================================
let testSystemNtRoHiveView () =
    printfn "--- Test 4: SystemNtSvc RoHiveView over UserProcess.SharedRegion ---"
    let root = UserProcess.createRoot 64 8
    let codeVa = UserProcess.userWindowBase + 0x10000L
    let hiveVa = UserProcess.userWindowBase + 0x40000L
    let codeSeg : UserProcess.SegmentSpec = { UserVa = codeVa; Pages = 1; Kind = UserProcess.CodeRx; InitialBytes = Some [| 0xC3uy |] }
    let procA = match UserProcess.spawn root [| codeSeg |] codeVa UserProcess.defaultStackVa with Ok p -> p | Error e -> failwithf "spawnA: %A" e
    let procB = match UserProcess.spawn root [| codeSeg |] codeVa UserProcess.defaultStackVa with Ok p -> p | Error e -> failwithf "spawnB: %A" e

    // Build a synthetic 8 KiB hive image (HBASE_BLOCK with RootCell=0x20 + HBIN payload)
    let hiveImg1 = Array.zeroCreate<byte> SystemNtSvc.hiveImageBytes
    BinaryPrimitives.WriteUInt32LittleEndian(hiveImg1.AsSpan(36), 0x20u)
    hiveImg1.[4096 + 64] <- 0x42uy
    hiveImg1.[4096 + 65] <- 0x77uy

    let roView =
        match SystemNtSvc.createRoHiveView root hiveImg1 with
        | Ok v -> v
        | Error e -> failwithf "createRoHiveView: %s" e
    equal "initial hive gen = 2" 2u roView.Generation

    let rA = match SystemNtSvc.mapRoHiveView procA roView hiveVa with Ok id -> id | Error e -> failwithf "mapA: %A" e
    let rB = match SystemNtSvc.mapRoHiveView procB roView hiveVa with Ok id -> id | Error e -> failwithf "mapB: %A" e

    // Prove BOTH NT processes map the EXACT SAME 3 physical pages (0 copies!)
    let regA = procA.Regions.[rA]
    let regB = procB.Regions.[rB]
    check "procA and procB share exact same 3 physical hive pages" (
        regA.HostPages.Length = 3 && regB.HostPages.Length = 3 &&
        obj.ReferenceEquals(regA.HostPages.[0], regB.HostPages.[0]) &&
        obj.ReferenceEquals(regA.HostPages.[1], regB.HostPages.[1]) &&
        obj.ReferenceEquals(regA.HostPages.[2], regB.HostPages.[2]))

    // Prove strict RO protection in both Ring-3 NT processes
    equal "procA write to RO hive denied" (Error UserProcess.Denied) (UserProcess.writeGuest procA hiveVa [| 1uy |] 0 1)
    equal "procB write to RO hive denied" (Error UserProcess.Denied) (UserProcess.writeGuest procB (hiveVa + 8192L) [| 1uy |] 0 1)

    // Verify in-place read of header & bin from procA & procB
    let hdrBuf = Array.zeroCreate<byte> 24
    equal "procA read hive header" (Ok ()) (UserProcess.readGuest procA hiveVa hdrBuf 0 24)
    equal "hive magic = HVRO" SystemNtSvc.hiveRoMagic (BinaryPrimitives.ReadUInt32LittleEndian(ReadOnlySpan<byte>(hdrBuf, 0, 4)))
    equal "hive gen = 2" 2u (BinaryPrimitives.ReadUInt32LittleEndian(ReadOnlySpan<byte>(hdrBuf, 8, 4)))
    equal "hive rootCell = 0x20" 0x20u (BinaryPrimitives.ReadUInt32LittleEndian(ReadOnlySpan<byte>(hdrBuf, 16, 4)))

    // Hive service publishes an update -> generation bumps 2 -> 4 and BOTH processes see new bytes immediately!
    let hiveImg2 = Array.copy hiveImg1
    hiveImg2.[4096 + 64] <- 0x99uy
    hiveImg2.[4096 + 65] <- 0xAAuy
    check "publishRoHiveView ok" (SystemNtSvc.publishRoHiveView roView hiveImg2)
    equal "updated hive gen = 4" 4u roView.Generation

    let seenB = Array.zeroCreate<byte> 2
    equal "procB read updated bin" (Ok ()) (UserProcess.readGuest procB (hiveVa + 8192L + 64L) seenB 0 2)
    check "procB immediately sees updated hive bytes with 0 copies" (seenB = [| 0x99uy; 0xAAuy |])
    equal "procB read updated header" (Ok ()) (UserProcess.readGuest procB hiveVa hdrBuf 0 24)
    equal "procB sees gen = 4" 4u (BinaryPrimitives.ReadUInt32LittleEndian(ReadOnlySpan<byte>(hdrBuf, 8, 4)))

    equal "unmap procA" (Ok ()) (SystemNtSvc.unmapRoHiveView procA hiveVa)
    equal "unmap procB" (Ok ()) (SystemNtSvc.unmapRoHiveView procB hiveVa)
    SystemNtSvc.releaseRoHiveView roView
    UserProcess.kill procA
    UserProcess.kill procB
    equal "all pages returned to root domain" 0 root.UsedPages

testBulkDirectRingAndZeroCopyRead ()
testZeroCopySectionFastPath ()
testVfsBridgeBulkZeroCopy ()
testSystemNtRoHiveView ()

printfn "=== test_nt_zero_copy.fsx: PASS=%d FAIL=%d ===" passed failed
if failed > 0 then exit 1

module NtZeroCopyNativeTest

// Freestanding rbtc native verification of zero-copy bulk NtReadFile/NtWriteFile
// and RO/COW NtMapViewOfSection fast-path:
//   RBTC_RUN_HEAP_MB=128 "$RBTC" --run --define HOST_TEST --define RBT --entry main \
//     lib/storage/{BlockClient,VfsScope,block_tree,CowFs}.fs \
//     user/nt/{NtFileNames,NtFileService,NtFileWire,nt_zero_copy_native_test}.fs
// Prints "result 42" on success, or the code of the first failed check.

[<Literal>]
let private Blocks = 512
[<Literal>]
let private BlockBytes = 4096
[<Literal>]
let private AllAccess = 0x001F01FFu
[<Literal>]
let private ReadExecAccess = 0x001200A9u

let private memDevice (blocks: byte[][]) : BlockClient.Device =
    { Capacity = int64 Blocks
      BlockSize = BlockBytes
      Writable = true
      IsLive = fun () -> true
      Read = fun idx dst ->
        if idx < 0L || idx >= int64 Blocks then Error BlockClient.OutOfBounds
        else Array.blit blocks.[int idx] 0 dst 0 BlockBytes; Ok ()
      Write = fun idx src ->
        if idx < 0L || idx >= int64 Blocks then Error BlockClient.OutOfBounds
        else Array.blit src 0 blocks.[int idx] 0 BlockBytes; Ok ()
      Flush = fun () -> Ok () }

let private wide (s: string) : byte[] =
    let out = Array.zeroCreate<byte> (2 * s.Length)
    for i = 0 to s.Length - 1 do
        out.[2 * i] <- byte (int s.[i])
    out

let private put32 (b: byte[]) (at: int) (v: uint32) : unit =
    b.[at]     <- byte (v &&& 0xFFu)
    b.[at + 1] <- byte ((v >>> 8) &&& 0xFFu)
    b.[at + 2] <- byte ((v >>> 16) &&& 0xFFu)
    b.[at + 3] <- byte ((v >>> 24) &&& 0xFFu)

let private put64 (b: byte[]) (at: int) (v: uint64) : unit =
    put32 b at (uint32 (v &&& 0xFFFFFFFFUL))
    put32 b (at + 4) (uint32 (v >>> 32))

let private get32 (b: byte[]) (at: int) : uint32 =
    uint32 b.[at] ||| (uint32 b.[at + 1] <<< 8) ||| (uint32 b.[at + 2] <<< 16) ||| (uint32 b.[at + 3] <<< 24)

let private check (failed: int64[]) (code: int64) (cond: bool) : unit =
    if failed.[0] = 0L && not cond then failed.[0] <- code

let main () : int64 =
    let failed = [| 0L |]
    let blocks = Array.init Blocks (fun _ -> Array.zeroCreate<byte> BlockBytes)
    let clock = [| 0x01DC000000000000UL |]
    let now () =
        clock.[0] <- clock.[0] + 10000UL
        clock.[0]
    match CowFs.format (memDevice blocks) with
    | VfsScope.Err _ -> check failed 1L false
    | VfsScope.Ok cow ->
        match NtFileService.mount cow now with
        | Error _ -> check failed 2L false
        | Ok vol ->
            match NtFileService.grant vol 1UL 1UL (fun () -> true) [||] AllAccess,
                  NtFileService.grant vol 2UL 1UL (fun () -> true) [||] AllAccess with
            | Ok a, Ok b ->
                let openReq : NtFileService.Request =
                    { NtFileService.request 1 with
                        Name = wide "\\game.pak"; Access = AllAccess; Share = 7u
                        Disposition = 2u; Options = 0x60u }
                let fa = NtFileService.dispatch a openReq
                check failed 3L (fa.Status = 0u)

                // DirectWindow bulk write + read (64 KiB, 0 intermediate Fetch copies)
                let win = Array.zeroCreate<byte> 131072
                let dw = NtFileWire.directWindowOverBytes win
                let cursor = NtFileWire.newCursor ()
                let dataLen = 65536
                for i = 0 to dataLen - 1 do
                    win.[NtFileWire.BulkStart + i] <- byte (1 + (i * 17) % 251)

                // Submit OpWrite (4)
                let s0 = 4096
                put32 win (s0 + 0) NtFileWire.Magic
                put32 win (s0 + 4) 4u
                put64 win (s0 + 8) fa.Handle
                put32 win (s0 + 28) (uint32 dataLen)
                put64 win (s0 + 88) 0UL
                put32 win (s0 + 104) (uint32 NtFileWire.BulkStart)
                put32 win (s0 + 108) (uint32 dataLen)
                put64 win (s0 + 112) 101UL
                put32 win 64 1u
                check failed 4L (NtFileWire.serveDirect dw cursor [| a |] (fun () -> true))
                check failed 5L (get32 win (8192 + 4) = 0u && get32 win (8192 + 8) = uint32 dataLen)

                // Clear bulk and submit OpRead (3)
                for i = 0 to dataLen - 1 do win.[NtFileWire.BulkStart + i] <- 0uy
                let s1 = 4096 + 128
                put32 win (s1 + 0) NtFileWire.Magic
                put32 win (s1 + 4) 3u
                put64 win (s1 + 8) fa.Handle
                put64 win (s1 + 88) 0UL
                put32 win (s1 + 96) (uint32 dataLen)
                put32 win (s1 + 104) (uint32 NtFileWire.BulkStart)
                put32 win (s1 + 108) (uint32 dataLen)
                put64 win (s1 + 112) 102UL
                put32 win 64 2u
                check failed 6L (NtFileWire.serveDirect dw cursor [| a |] (fun () -> true))
                check failed 7L (get32 win (8192 + 128 + 4) = 0u && get32 win (8192 + 128 + 92) = uint32 dataLen)
                check failed 8L (dw.IntermediateFetchCount = 0L && dw.DirectBulkOps = 2L)
                let mutable bytesOk = true
                for i = 0 to dataLen - 1 do
                    if win.[NtFileWire.BulkStart + i] <> byte (1 + (i * 17) % 251) then bytesOk <- false
                check failed 9L bytesOk

                // Zero-copy readZeroCopySlices (16 shared pages, same PageIds on repeat)
                let z1 = NtFileService.readZeroCopySlices a fa.Handle 0UL dataLen 0u 0UL
                let z2 = NtFileService.readZeroCopySlices a fa.Handle 0UL dataLen 0u 0UL
                check failed 10L (z1.Status = 0u && z1.Slices.Length = 16 && z2.Slices.Length = 16)
                let mutable sameIds = true
                for p = 0 to 15 do
                    if z1.Slices.[p].PageId <> z2.Slices.[p].PageId then sameIds <- false
                check failed 11L sameIds

                // RO + COW NtMapViewOfSection across two clients
                let openB : NtFileService.Request =
                    { NtFileService.request 1 with
                        Name = wide "\\game.pak"; Access = ReadExecAccess; Share = 7u
                        Disposition = 1u; Options = 0x60u }
                let fb = NtFileService.dispatch b openB
                check failed 12L (fb.Status = 0u)
                match NtFileService.mapViewOfSection a fa.Handle 0L 65536L NtFileService.SectionReadOnly,
                      NtFileService.mapViewOfSection b fb.Handle 0L 65536L NtFileService.SectionCopyOnWrite with
                | Ok vRO, Ok vCOW ->
                    check failed 13L (vRO.CopyBytesOnMap = 0L && vCOW.CopyBytesOnMap = 0L && vRO.PageCount = 16)
                    let mutable sharedPages = true
                    for p = 0 to 15 do
                        if vRO.SharedPages.[p].PageId <> vCOW.SharedPages.[p].PageId || vRO.SharedPages.[p].PinCount <> 2 then
                            sharedPages <- false
                    check failed 14L sharedPages
                    // RO write denied
                    check failed 15L (match NtFileService.writeSectionView a vRO 0L [| 0x55uy |] with Error 0xC0000022u -> true | _ -> false)
                    // COW write on page 3 privatizes ONLY page 3
                    check failed 16L (match NtFileService.writeSectionView b vCOW (3L * 4096L) [| 0xAAuy; 0xBBuy |] with Ok 2 -> true | _ -> false)
                    check failed 17L (vCOW.CowFaultCount = 1 && vCOW.PrivatePages.[3].IsSome && vCOW.PrivatePages.[0].IsNone)
                    match NtFileService.readSectionView vCOW (3L * 4096L) 2,
                          NtFileService.readSectionView vRO (3L * 4096L) 2 with
                    | Ok cs, Ok rs ->
                        check failed 18L (cs.[0].Data.[cs.[0].Offset] = 0xAAuy && rs.[0].Data.[rs.[0].Offset] = byte (1 + ((3 * 4096) * 17) % 251))
                    | _ -> check failed 19L false
                    check failed 20L (NtFileService.unmapViewOfSection a vRO = 0u)
                    check failed 21L (NtFileService.unmapViewOfSection b vCOW = 0u)
                    check failed 22L (vRO.SharedPages.[0].PinCount = 0)
                | _ -> check failed 23L false

                let stats = NtFileService.zeroCopyStats vol
                check failed 24L (stats.SectionMapsFastPath = 2L && stats.SectionSharedPagesMapped = 32L && stats.SectionCowFaults = 1L && stats.IntermediateCopiesAvoided > 0L)
                NtFileService.revoke a
                NtFileService.revoke b
            | _ -> check failed 25L false
        CowFs.close cow
    if failed.[0] = 0L then 42L else failed.[0]

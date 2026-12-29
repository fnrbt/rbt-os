#load "../services/storage/block_lease.fs"
open System
open BlockLease

let mutable passed = 0
let mutable failed = 0

let check (name: string) (cond: bool) =
    if cond then
        passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s" name

let expectOk (name: string) (r: BlockResult<'T>) : 'T =
    match r with
    | Ok v ->
        passed <- passed + 1
        v
    | Err e ->
        failed <- failed + 1
        failwithf "FAIL: %s expected Ok, got Err %A" name e

let expectErr (name: string) (want: BlockError) (r: BlockResult<'T>) =
    match r with
    | Err e when e = want ->
        passed <- passed + 1
    | other ->
        failed <- failed + 1
        printfn "FAIL: %s expected Err %A, got %A" name want other

let makePattern (seed: byte) : byte[] =
    let b = Array.zeroCreate<byte> BlockSize
    for i = 0 to BlockSize - 1 do
        b.[i] <- byte ((int seed * 31 + i * 17 + (i >>> 8) * 13) &&& 0xFF)
    b

let isAllZero (b: byte[]) (off: int) (len: int) : bool =
    let mutable ok = true
    for i = 0 to len - 1 do
        if b.[off + i] <> 0uy then ok <- false
    ok

let bytesEqual (a: byte[]) (aOff: int) (b: byte[]) (bOff: int) (len: int) : bool =
    let mutable ok = true
    for i = 0 to len - 1 do
        if a.[aOff + i] <> b.[bOff + i] then ok <- false
    ok

// Inspectable raw disk wrapper allowing direct byte corruption and fault injection.
type FaultyDisk(totalBlocks: int) =
    let blocks = Array.init totalBlocks (fun _ -> Array.zeroCreate<byte> BlockSize)
    let mutable failWriteAfter = -1
    let mutable failFlush = false
    let mutable writes = 0
    let mutable flushes = 0
    let mutable failWritesOnRange : (int64 * int64) option = None
    let mutable failRangeCountdown = 0

    member _.Blocks = blocks
    member _.Writes = writes
    member _.Flushes = flushes
    member _.ResetCounters() =
        writes <- 0
        flushes <- 0
    member _.SetFailWriteAfter(n: int) = failWriteAfter <- n
    member _.SetFailFlush(v: bool) = failFlush <- v
    member _.FailNextWriteOnRange(lo: int64, hi: int64, afterHits: int) =
        failWritesOnRange <- Some (lo, hi)
        failRangeCountdown <- afterHits
    member _.ClearFaults() =
        failWriteAfter <- -1
        failFlush <- false
        failWritesOnRange <- None
        failRangeCountdown <- 0

    member _.CorruptByte(blk: int, off: int) =
        blocks.[blk].[off] <- blocks.[blk].[off] ^^^ 0x5Auy

    member _.ReadRaw(blk: int) : byte[] = Array.copy blocks.[blk]
    member _.WriteRaw(blk: int, data: byte[]) =
        Array.Copy(data, 0, blocks.[blk], 0, BlockSize)

    member _.SubBackend(truncatedBlocks: int64) : BlockBackend =
        { TotalBlocks = truncatedBlocks
          ReadBlock = fun blk dst dstOff ->
              if blk < 0L || blk >= truncatedBlocks || dstOff < 0 || dst.Length - dstOff < BlockSize then false
              else
                  Array.Copy(blocks.[int blk], 0, dst, dstOff, BlockSize)
                  true
          WriteBlock = fun blk src srcOff ->
              if blk < 0L || blk >= truncatedBlocks || srcOff < 0 || src.Length - srcOff < BlockSize then false
              else
                  Array.Copy(src, srcOff, blocks.[int blk], 0, BlockSize)
                  true
          Flush = fun () -> not failFlush }

    member _.Backend : BlockBackend =
        { TotalBlocks = int64 totalBlocks
          ReadBlock = fun blk dst dstOff ->
              if blk < 0L || blk >= int64 totalBlocks || dstOff < 0 || dst.Length - dstOff < BlockSize then false
              else
                  Array.Copy(blocks.[int blk], 0, dst, dstOff, BlockSize)
                  true
          WriteBlock = fun blk src srcOff ->
              if blk < 0L || blk >= int64 totalBlocks || srcOff < 0 || src.Length - srcOff < BlockSize then false
              else
                  let rangeBlocked =
                      match failWritesOnRange with
                      | Some (lo, hi) when blk >= lo && blk <= hi ->
                          if failRangeCountdown = 0 then true
                          else
                              failRangeCountdown <- failRangeCountdown - 1
                              false
                      | _ -> false
                  if rangeBlocked || failWriteAfter = 0 then false
                  else
                      if failWriteAfter > 0 then failWriteAfter <- failWriteAfter - 1
                      Array.Copy(src, srcOff, blocks.[int blk], 0, BlockSize)
                      writes <- writes + 1
                      true
          Flush = fun () ->
              if failFlush then false
              else
                  flushes <- flushes + 1
                  true }

printfn "=== BlockLease test suite ==="

// ---------------------------------------------------------------------------
// 1. Format validation & blank mount rejection
// ---------------------------------------------------------------------------
do
    let ram = createRamBackend 64
    expectErr "format maxVolumes=0" InvalidArg (format ram 0)
    expectErr "format maxVolumes=-1" InvalidArg (format ram -1)
    expectErr "format tiny 4 blocks" InvalidArg (format (createRamBackend 4) 1)
    expectErr "format 0 blocks" InvalidArg (format (createRamBackend 0) 1)
    expectErr "format maxVolumes exceeds space" InvalidArg (format (createRamBackend 16) 5000)
    expectErr "mount blank disk" CorruptMetadata (mount (createRamBackend 64))
    expectErr "mount tiny disk" CorruptMetadata (mount (createRamBackend 3))

    // Minimum valid pool: 5 blocks (2 sb + 2*1 table + 1 data block)
    let tiny = createRamBackend 5
    let p = expectOk "format 5-block min pool" (format tiny 1)
    let o = expectOk "create 1-block vol on min pool" (createVolume p 1 1)
    expectErr "second vol fails PoolFull on min pool" PoolFull (createVolume p 0 1)
    expectOk "delete min pool vol" (deleteVolume o) |> ignore

// ---------------------------------------------------------------------------
// 2. RAM backend bounds & isolation
// ---------------------------------------------------------------------------
do
    let ram = createRamBackend 8
    let buf = Array.zeroCreate<byte> BlockSize
    let shortBuf = Array.zeroCreate<byte> (BlockSize - 1)
    check "ram total blocks" (ram.TotalBlocks = 8L)
    check "ram read negative" (not (ram.ReadBlock -1L buf 0))
    check "ram read past end" (not (ram.ReadBlock 8L buf 0))
    check "ram write negative" (not (ram.WriteBlock -1L buf 0))
    check "ram write past end" (not (ram.WriteBlock 8L buf 0))
    check "ram read short buf" (not (ram.ReadBlock 0L shortBuf 0))
    check "ram write short buf" (not (ram.WriteBlock 0L shortBuf 0))
    check "ram read bad offset" (not (ram.ReadBlock 0L buf 1))
    check "ram write bad offset" (not (ram.WriteBlock 0L buf -1))
    check "ram flush ok" (ram.Flush ())

// ---------------------------------------------------------------------------
// 3. Basic format / mount / read / write / flush with offsets
// ---------------------------------------------------------------------------
do
    let disk = FaultyDisk(64)
    let p = expectOk "format 64" (format disk.Backend 8)
    let o1 = expectOk "create vol1" (createVolume p 3 6)
    let id1 = volumeId o1
    check "first volumeId is 1" (id1 = 1L)
    let s = expectOk "delegate rw" (delegateSession o1 true)
    check "initial capacity 3" (expectOk "cap" (capacity s) = 3)

    // Write with non-zero source offset and read with non-zero destination offset.
    let pat0 = makePattern 0x11uy
    let pat1 = makePattern 0x22uy
    let srcWide = Array.zeroCreate<byte> (BlockSize + 37)
    Array.Copy(pat0, 0, srcWide, 13, BlockSize)
    expectOk "write blk0 offset" (writeBlock s 0 srcWide 13) |> ignore
    expectOk "write blk1" (writeBlock s 1 pat1 0) |> ignore
    expectOk "flush" (flush s) |> ignore

    // Bounds checks
    let dst = Array.zeroCreate<byte> (BlockSize + 25)
    expectErr "read neg lba" OutOfBounds (readBlock s -1 dst 0)
    expectErr "read oob lba" OutOfBounds (readBlock s 3 dst 0)
    expectErr "write neg lba" OutOfBounds (writeBlock s -1 pat0 0)
    expectErr "write oob lba" OutOfBounds (writeBlock s 3 pat0 0)
    expectErr "read bad dstOff" InvalidArg (readBlock s 0 dst 26)
    expectErr "read neg dstOff" InvalidArg (readBlock s 0 dst -1)
    expectErr "write bad srcOff" InvalidArg (writeBlock s 0 pat0 1)

    // Unmount & remount: data and metadata persist identically.
    let p2 = expectOk "remount 64" (mount disk.Backend)
    let o2 = expectOk "openOwner id1" (openOwner p2 id1)
    expectErr "openOwner missing" NotFound (openOwner p2 99L)
    expectErr "openOwner 0" NotFound (openOwner p2 0L)
    let s2 = expectOk "delegate ro after mount" (delegateSession o2 false)
    expectOk "read blk0 offset" (readBlock s2 0 dst 19) |> ignore
    check "blk0 roundtrip" (bytesEqual pat0 0 dst 19 BlockSize)
    expectOk "read blk1" (readBlock s2 1 dst 0) |> ignore
    check "blk1 roundtrip" (bytesEqual pat1 0 dst 0 BlockSize)
    expectOk "read blk2 zeroed" (readBlock s2 2 dst 0) |> ignore
    check "blk2 all zero" (isAllZero dst 0 BlockSize)

// ---------------------------------------------------------------------------
// 4. Owner vs ReadOnly vs Writable SessionGrants & revokeSessions
// ---------------------------------------------------------------------------
do
    let disk = FaultyDisk(64)
    let p = expectOk "format auth" (format disk.Backend 8)
    let o = expectOk "create vol" (createVolume p 2 5)
    let ro = expectOk "delegate ro" (delegateSession o false)
    let rw = expectOk "delegate rw" (delegateSession o true)
    let pat = makePattern 0x44uy
    let dst = Array.zeroCreate<byte> BlockSize

    expectErr "ro write denied" ReadOnly (writeBlock ro 0 pat 0)
    expectErr "ro grow denied" ReadOnly (grow ro 3)
    expectErr "ro discard denied" ReadOnly (discard ro 0 1)
    expectErr "ro flush denied" ReadOnly (flush ro)
    expectOk "ro read ok" (readBlock ro 0 dst 0) |> ignore
    check "ro cap ok" (expectOk "ro cap" (capacity ro) = 2)

    expectOk "rw write ok" (writeBlock rw 0 pat 0) |> ignore
    expectOk "rw read ok" (readBlock rw 0 dst 0) |> ignore
    check "rw roundtrip" (bytesEqual pat 0 dst 0 BlockSize)
    expectErr "rw grow shrink rejected" InvalidArg (grow rw 1)
    expectOk "rw grow ok" (grow rw 4) |> ignore
    check "cap after grow" (expectOk "ro cap sees 4" (capacity ro) = 4)
    expectErr "rw grow over MaxBlocks" QuotaExceeded (grow rw 6)

    // Revoke all sessions; both ro and rw must immediately fail.
    expectOk "revokeSessions" (revokeSessions o) |> ignore
    expectErr "ro cap revoked" Revoked (capacity ro)
    expectErr "ro read revoked" Revoked (readBlock ro 0 dst 0)
    expectErr "rw cap revoked" Revoked (capacity rw)
    expectErr "rw read revoked" Revoked (readBlock rw 0 dst 0)
    expectErr "rw write revoked" Revoked (writeBlock rw 0 pat 0)
    expectErr "rw flush revoked" Revoked (flush rw)
    expectErr "rw grow revoked" Revoked (grow rw 5)
    expectErr "rw discard revoked" Revoked (discard rw 0 1)

    // Owner remains live and can delegate a fresh session!
    let rw2 = expectOk "delegate rw2 after revoke" (delegateSession o true)
    expectOk "rw2 reads existing data" (readBlock rw2 0 dst 0) |> ignore
    check "rw2 data intact" (bytesEqual pat 0 dst 0 BlockSize)
    expectErr "old rw still revoked" Revoked (capacity rw)

    // Remount preserves revoked generation & data.
    let p2 = expectOk "remount after revoke" (mount disk.Backend)
    let o2 = expectOk "reopen owner" (openOwner p2 (volumeId o))
    let s2 = expectOk "re-delegate" (delegateSession o2 false)
    check "remounted cap 4" (expectOk "cap 4" (capacity s2) = 4)
    expectOk "remounted read" (readBlock s2 0 dst 0) |> ignore
    check "remounted data intact" (bytesEqual pat 0 dst 0 BlockSize)

// ---------------------------------------------------------------------------
// 5. Resize grow / shrink & discard
// ---------------------------------------------------------------------------
do
    let disk = FaultyDisk(64)
    let p = expectOk "format resize" (format disk.Backend 4)
    let o = expectOk "create vol 0/5" (createVolume p 0 5)
    let s = expectOk "delegate rw" (delegateSession o true)
    let dst = Array.zeroCreate<byte> BlockSize
    check "0-block initial vol" (expectOk "cap 0" (capacity s) = 0)
    expectErr "read empty vol" OutOfBounds (readBlock s 0 dst 0)

    expectOk "resize 0 -> 4" (resize o 4) |> ignore
    for i = 0 to 3 do
        expectOk (sprintf "write %d" i) (writeBlock s i (makePattern (byte (0x50 + i))) 0) |> ignore

    // Discard middle blocks [1..2]
    expectErr "discard neg start" OutOfBounds (discard s -1 1)
    expectErr "discard neg count" OutOfBounds (discard s 0 -1)
    expectErr "discard oob" OutOfBounds (discard s 3 2)
    expectOk "discard empty" (discard s 4 0) |> ignore
    expectOk "discard 1..2" (discard s 1 2) |> ignore
    expectOk "read 0 after discard" (readBlock s 0 dst 0) |> ignore
    check "blk 0 untouched" (bytesEqual (makePattern 0x50uy) 0 dst 0 BlockSize)
    expectOk "read 1 after discard" (readBlock s 1 dst 0) |> ignore
    check "blk 1 zeroed" (isAllZero dst 0 BlockSize)
    expectOk "read 2 after discard" (readBlock s 2 dst 0) |> ignore
    check "blk 2 zeroed" (isAllZero dst 0 BlockSize)
    expectOk "read 3 after discard" (readBlock s 3 dst 0) |> ignore
    check "blk 3 untouched" (bytesEqual (makePattern 0x53uy) 0 dst 0 BlockSize)

    // Shrink 4 -> 1, verify tail inaccessible, grow 1 -> 5, verify newly grown blocks are ZEROED!
    expectOk "resize shrink 4 -> 1" (resize o 1) |> ignore
    check "cap after shrink 1" (expectOk "cap 1" (capacity s) = 1)
    expectErr "read shrunk blk 1" OutOfBounds (readBlock s 1 dst 0)
    expectOk "resize grow 1 -> 5" (resize o 5) |> ignore
    expectOk "read blk 0 after regrow" (readBlock s 0 dst 0) |> ignore
    check "blk 0 survived shrink/regrow" (bytesEqual (makePattern 0x50uy) 0 dst 0 BlockSize)
    for i = 1 to 4 do
        expectOk (sprintf "read regrown %d" i) (readBlock s i dst 0) |> ignore
        check (sprintf "regrown blk %d is zero" i) (isAllZero dst 0 BlockSize)
    expectErr "resize > MaxBlocks" QuotaExceeded (resize o 6)
    expectErr "resize negative" InvalidArg (resize o -1)

    // Remount and confirm resized state.
    let p2 = expectOk "remount resize" (mount disk.Backend)
    let o2 = expectOk "openOwner resize" (openOwner p2 (volumeId o))
    let s2 = expectOk "delegate ro" (delegateSession o2 false)
    check "remount cap 5" (expectOk "cap 5" (capacity s2) = 5)

// ---------------------------------------------------------------------------
// 6. Sibling isolation, PoolFull, deleteVolume reclamation & zeroing on reuse
// ---------------------------------------------------------------------------
do
    // 16 total blocks: 2 sb + 2*1 table = 4 metadata -> 12 data blocks.
    let disk = FaultyDisk(16)
    let p = expectOk "format 16" (format disk.Backend 4)
    expectErr "initial > max" InvalidArg (createVolume p 5 4)
    expectErr "max = 0" InvalidArg (createVolume p 0 0)
    expectErr "initial > pool" PoolFull (createVolume p 13 13)

    let oA = expectOk "create A (6/10)" (createVolume p 6 10)
    let oB = expectOk "create B (6/10)" (createVolume p 6 10)
    expectErr "pool full on C" PoolFull (createVolume p 1 2)
    expectErr "pool full on grow A" PoolFull (resize oA 7)

    let sA = expectOk "sess A" (delegateSession oA true)
    let sB = expectOk "sess B" (delegateSession oB true)
    let secret = makePattern 0xAAuy
    let other = makePattern 0xBBuy
    for i = 0 to 5 do
        expectOk "write A" (writeBlock sA i secret 0) |> ignore
        expectOk "write B" (writeBlock sB i other 0) |> ignore

    // Revoking A must NOT disturb B.
    expectOk "revoke A" (revokeSessions oA) |> ignore
    expectErr "sA revoked" Revoked (capacity sA)
    let dst = Array.zeroCreate<byte> BlockSize
    expectOk "sB still reads" (readBlock sB 0 dst 0) |> ignore
    check "sB untouched by A revoke" (bytesEqual other 0 dst 0 BlockSize)

    // Delete A via a second owner handle; original ownerA must also become Revoked!
    let oA2 = expectOk "openOwner A2" (openOwner p (volumeId oA))
    let oldIdA = volumeId oA
    expectOk "delete A" (deleteVolume oA2) |> ignore
    expectErr "oA revoked after delete" Revoked (delegateSession oA true)
    expectErr "oA2 revoked after delete" Revoked (resize oA2 1)
    expectErr "openOwner deleted A" NotFound (openOwner p oldIdA)

    // Reclaim all 6 blocks into C; verify IDs never reuse and zero secret leakage!
    let oC = expectOk "create C (6/6) reusing freed blocks" (createVolume p 6 6)
    check "new volumeId strictly greater" (volumeId oC > volumeId oB && volumeId oC > oldIdA)
    let sC = expectOk "sess C" (delegateSession oC true)
    for i = 0 to 5 do
        expectOk "read C" (readBlock sC i dst 0) |> ignore
        check (sprintf "reclaimed blk %d zeroed (no secret leak)" i) (isAllZero dst 0 BlockSize)

    // B is completely untouched throughout!
    for i = 0 to 5 do
        expectOk "read B" (readBlock sB i dst 0) |> ignore
        check (sprintf "sibling B blk %d intact" i) (bytesEqual other 0 dst 0 BlockSize)

    // Remount and confirm no leaked blocks (still 12/12 allocated, 0 free).
    let p2 = expectOk "remount full" (mount disk.Backend)
    expectErr "still full after remount" PoolFull (createVolume p2 1 1)
    let oB2 = expectOk "open B remount" (openOwner p2 (volumeId oB))
    let oC2 = expectOk "open C remount" (openOwner p2 (volumeId oC))
    expectOk "delete B" (deleteVolume oB2) |> ignore
    expectOk "delete C" (deleteVolume oC2) |> ignore
    let oD = expectOk "create D using full 12 blocks" (createVolume p2 12 12)
    check "D cap 12" (expectOk "cap D" (capacity (expectOk "sD" (delegateSession oD false))) = 12)

// ---------------------------------------------------------------------------
// 7. Crash recovery: torn superblock, mid-table crash, double corruption
// ---------------------------------------------------------------------------
do
    let disk = FaultyDisk(64)
    let p = expectOk "format crash" (format disk.Backend 8)
    // Commit #2 (slot 1): create vol1 with 2 blocks, write known pattern.
    let o1 = expectOk "create vol1" (createVolume p 2 8)
    let s1 = expectOk "sess1" (delegateSession o1 true)
    let pat1 = makePattern 0x71uy
    expectOk "write vol1 blk0" (writeBlock s1 0 pat1 0) |> ignore
    expectOk "flush vol1" (flush s1) |> ignore

    // Commit #3 (slot 0): create vol2 with 2 blocks.
    let o2 = expectOk "create vol2" (createVolume p 2 8)
    let id1, id2 = volumeId o1, volumeId o2
    let s2 = expectOk "sess2" (delegateSession o2 true)
    let pat2 = makePattern 0x72uy
    expectOk "write vol2 blk0" (writeBlock s2 0 pat2 0) |> ignore

    // Verify slot 0 is currently active (seq=3) and slot 1 has seq=2.
    // Simulate a torn write of commit #4 into slot 1's table BEFORE slot 1's sb is written!
    // Block 3 is table slot 1 (tableBlocks=1: sb0=0, sb1=1, tbl0=2, tbl1=3).
    disk.FailNextWriteOnRange(3L, 3L, 0)
    expectErr "mid-table crash commit fails IoError" IoError (resize o2 4)
    disk.ClearFaults()

    // In-memory state must remain consistent (vol2 still has 2 blocks).
    check "vol2 in-memory cap rolled back to 2" (expectOk "cap2" (capacity s2) = 2)

    // Remount after mid-table crash: slot 0 (seq=3) is still intact with BOTH vol1 & vol2!
    let pAfterMid = expectOk "mount after mid-table crash" (mount disk.Backend)
    let ro1 = expectOk "s1 after mid-table" (delegateSession (expectOk "o1 after mid" (openOwner pAfterMid id1)) false)
    let ro2 = expectOk "s2 after mid-table" (delegateSession (expectOk "o2 after mid" (openOwner pAfterMid id2)) false)
    let dst = Array.zeroCreate<byte> BlockSize
    expectOk "read vol1 after mid" (readBlock ro1 0 dst 0) |> ignore
    check "vol1 intact after mid-table crash" (bytesEqual pat1 0 dst 0 BlockSize)
    expectOk "read vol2 after mid" (readBlock ro2 0 dst 0) |> ignore
    check "vol2 intact after mid-table crash" (bytesEqual pat2 0 dst 0 BlockSize)
    check "vol2 cap still 2 after mid-table crash" (expectOk "cap2m" (capacity ro2) = 2)

    // Now simulate a clean commit #4 (slot 1), then corrupt slot 1's superblock (torn sb!).
    let o2live = expectOk "o2 live" (openOwner pAfterMid id2)
    expectOk "commit #4 resize vol2 -> 5" (resize o2live 5) |> ignore
    let s2live = expectOk "s2 live" (delegateSession o2live false)
    check "vol2 is 5 before torn sb" (expectOk "cap5" (capacity s2live) = 5)
    disk.CorruptByte(1, 12) // corrupt seq field in newer superblock slot 1

    let pAfterTorn = expectOk "mount recovers older valid sb" (mount disk.Backend)
    let o2rec = expectOk "open vol2 recovered" (openOwner pAfterTorn id2)
    let s2rec = expectOk "sess vol2 recovered" (delegateSession o2rec false)
    check "recovered vol2 back to pre-commit cap 2" (expectOk "cap2rec" (capacity s2rec) = 2)
    expectOk "read vol2 recovered" (readBlock s2rec 0 dst 0) |> ignore
    check "vol2 data intact after torn sb" (bytesEqual pat2 0 dst 0 BlockSize)

    // Corrupt BOTH superblocks -> mount MUST reject with CorruptMetadata.
    disk.CorruptByte(0, 20)
    expectErr "both sb corrupt rejected" CorruptMetadata (mount disk.Backend)

    // Test reformat over a disk that previously had a high-seq superblock in slot 1!
    let pFresh = expectOk "reformat clean" (format disk.Backend 8)
    let oFresh = expectOk "create on reformatted" (createVolume pFresh 1 4)
    check "reformatted volumeId restarts at 1" (volumeId oFresh = 1L)
    let pFreshMount = expectOk "remount reformatted" (mount disk.Backend)
    check "reformatted vol exists" (match openOwner pFreshMount 1L with Ok _ -> true | Err _ -> false)

// ---------------------------------------------------------------------------
// 8. Primary sb valid but its metadata table corrupt -> fallback vs reject
// ---------------------------------------------------------------------------
do
    let disk = FaultyDisk(64)
    let p = expectOk "format tblcorrupt" (format disk.Backend 4)
    // Only seq=1 exists (slot 0); corrupt table slot 0 (block 2).
    disk.CorruptByte(2, 10)
    expectErr "single commit table corrupt" CorruptMetadata (mount disk.Backend)

    // Now reformat, commit seq=2 (slot 1), corrupt table slot 1 (block 3) -> falls back to seq=1!
    let p2 = expectOk "reformat tblcorrupt2" (format disk.Backend 4)
    let _o = expectOk "create seq=2" (createVolume p2 2 4)
    disk.CorruptByte(3, 40)
    let pRec = expectOk "mount falls back when newer table corrupt" (mount disk.Backend)
    expectErr "seq=2 vol not present on seq=1 fallback" NotFound (openOwner pRec 1L)

    // Truncated backend check
    expectErr "truncated backend rejected" CorruptMetadata (mount (disk.SubBackend 32L))

// ---------------------------------------------------------------------------
// 9. Flush & zero-on-alloc failure rollback
// ---------------------------------------------------------------------------
do
    let disk = FaultyDisk(16)
    let p = expectOk "format iofail" (format disk.Backend 4)
    let o = expectOk "create 2" (createVolume p 2 6)
    let s = expectOk "sess" (delegateSession o true)

    // Flush failure propagates cleanly.
    disk.SetFailFlush(true)
    expectErr "flush failure returns IoError" IoError (flush s)
    expectErr "create fails on flush error" IoError (createVolume p 1 2)
    disk.ClearFaults()

    // Data block zeroing failure on grow rolls back cleanly (no leaked blocks!).
    // Data starts at block 4; vol1 holds 2 blocks, so next grow allocates starting at block 6.
    disk.FailNextWriteOnRange(4L, 15L, 0)
    expectErr "grow zero fail returns IoError" IoError (resize o 4)
    disk.ClearFaults()
    check "vol still cap 2 after zero fail" (expectOk "cap2" (capacity s) = 2)
    // Verify remaining 10 data blocks are all still allocatable!
    expectOk "all 10 remaining blocks still free" (createVolume p 10 10) |> ignore

// ---------------------------------------------------------------------------
// 10. Multi-block metadata table (tableBlocks >= 2)
// ---------------------------------------------------------------------------
do
    // 1500 blocks, maxVolumes=32 => rawBytes = 32 + 1024 + 1498*4 = 7048 => tableBlocks = 2!
    let disk = FaultyDisk(1500)
    let p = expectOk "format multiblock" (format disk.Backend 32)
    let owners = Array.zeroCreate<OwnerGrant> 20
    for i = 0 to 19 do
        let o = expectOk (sprintf "create multi %d" i) (createVolume p 60 64)
        owners.[i] <- o
        let s = expectOk (sprintf "sess multi %d" i) (delegateSession o true)
        expectOk "write first" (writeBlock s 0 (makePattern (byte (i + 1))) 0) |> ignore
        expectOk "write last" (writeBlock s 59 (makePattern (byte (i + 101))) 0) |> ignore

    // 20 * 60 = 1200 blocks => metadata spans well past 4096 bytes into block #2 of table!
    let p2 = expectOk "remount multiblock" (mount disk.Backend)
    let dst = Array.zeroCreate<byte> BlockSize
    for i = 0 to 19 do
        let o = expectOk (sprintf "open multi %d" i) (openOwner p2 (volumeId owners.[i]))
        let s = expectOk "ro multi" (delegateSession o false)
        check (sprintf "multi cap %d" i) (expectOk "cap60" (capacity s) = 60)
        expectOk "read first" (readBlock s 0 dst 0) |> ignore
        check (sprintf "multi first %d" i) (bytesEqual (makePattern (byte (i + 1))) 0 dst 0 BlockSize)
        expectOk "read last" (readBlock s 59 dst 0) |> ignore
        check (sprintf "multi last %d" i) (bytesEqual (makePattern (byte (i + 101))) 0 dst 0 BlockSize)

    // Flip a byte in the second block of the active metadata table (either block 3 or block 5)
    // and ensure recovery falls back to prior commit (cannot silently accept corrupt block 2!).
    // Commit #21 adds one more volume so BOTH table slots have valid prior/current snapshots.
    let o21 = expectOk "create vol 21" (createVolume p2 1 1)
    let id21 = volumeId o21
    // Corrupt block 3 (second block of slot 0) AND block 5 (second block of slot 1) => mount MUST fail!
    disk.CorruptByte(3, 100)
    disk.CorruptByte(5, 100)
    expectErr "both multiblock tables corrupt in 2nd block" CorruptMetadata (mount disk.Backend)
    ignore id21

printfn "=== Summary: %d passed, %d failed ===" passed failed
if failed > 0 then exit 1

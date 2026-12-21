[<AutoOpen>]
module Jfs

// ============================================================================
// Simple Journaling Filesystem (JFS)
// ============================================================================

// --- Constants ---
let jfsMagic       = 0x4A465331  // "JFS1"
let jfsVersion     = 1
let jlogMagic      = 0x4A4C4F47  // "JLOG"
let jdesMagic      = 0x4A444553  // "JDES"
let jcmtMagic      = 0x4A434D54  // "JCMT"
let xatrMagic      = 0x58415452  // "XATR"

let jfsSbSec        = 0
let jfsJournalSuper = 1
let jfsJournalStart = 2
let jfsJournalSecs  = 1024
let jfsInodeBmpStart = 1026
let jfsBlockBmpStart = 1027
let jfsBlockBmpSecs  = 9
let jfsInodeTblStart = 1036
let jfsInodeTblSecs  = 1024
let jfsDataStart     = 2060
let jfsMaxInodes     = 4096
let jfsInodeSize     = 128
let jfsDirEntSize    = 64
let jfsDirEntsPerSec = 8   // 512 / 64

// Inode types
let jfsTypeFree = 0
let jfsTypeFile = 1
let jfsTypeDir  = 2

// --- JFS process ---
// Memory pages are pre-allocated by BSP and passed in to avoid SMP lock contention.
// jfsMem: 19 contiguous pages laid out as:
//   page 0:   scratch
//   page 1:   scratch2
//   page 2:   inodeBmp
//   page 3-4: blockBmp (2 pages)
//   page 5-6: txnBuf (2 pages)
//   page 7-14: txnPages (8 pages)
//   page 15:  inoBuf (128 bytes used)
//   page 16:  root file pointer pages, prior inode, directory block numbers
//   page 17:  jfsRead partial-sector temp
//   page 18:  spare
// 1 if sector 0 carries the JFS magic or is all zero (blank disk), else 0
// (MBR/GPT/FAT boot sector, unreadable, or unknown data).
let jfsDiskIsOurs (secRead: int -> KPtr -> int) (buf: KPtr) =
    if secRead 0 buf = 0 then 0
    elif kRd32 buf 0<bytes> = jfsMagic then 1
    else
        let mutable nz = 0
        let mutable i = 0
        while i < 512 do
            if kRd8 buf ((i) * 1<bytes>) <> 0 then nz <- 1
            i <- i + 1
        if nz = 0 then 1 else 0

let mutable jfsCopied = 0   // bytes copied on FS_READ (partial sectors or scatter buffers)

[<Literal>]
let FS_HANDLE_MODE = 0x40000000

// Private whole-file protocol. Both use the root mount, never a client inode.
// GET [op, mount, nameLen, name...] -> FS_READ reply or [FS_ABSENT].
// PUT [op, mount, nameLen, handle, name...] -> [committed].
let FS_PUT = 15
let FS_GET = 16
let FS_PUT_AT = 17
let FS_ABSENT = 2
let jfsPutLimit = (12 + 128 + 128 * 128) * 512

// A message carrying a buf owns its reference only once queued. On failure
// both are still the caller's: 0 = no grant, -1 = could not queue.
let fsTrySendBufMsg (ring: int) (msg: int) (h: int) =
    let reader = ringReaderSerial ring
    if reader < 0 || bufGiveTo h reader <> 1 then 0
    elif ringTryWriteWake ring msg = 1 then 1
    else
        bufReclaim h reader
        -1

let fsSendReply (ring: int) (msg: int) =
    if ringTryWriteWake ring msg <> 1 then msgRelease msg

// FS_READ and handle-mode VFS_READ share [status][n][handle]. Consumes h.
let fsSendReadReply (ring: int) (h: int) (n: int) =
    let resp = msgAlloc 12
    if resp = 0 then
        if h <> 0 then bufRelease h
    else
        let mutable sent = 0
        if h <> 0 then
            msgWriteI32 resp 0 1
            msgWriteI32 resp 4 n
            msgWriteI32 resp 8 h
            sent <- fsTrySendBufMsg ring resp h
            if sent <> 1 then bufRelease h
        if sent = 0 then
            msgWriteI32 resp 0 0
            msgWriteI32 resp 4 0
            msgWriteI32 resp 8 0
            fsSendReply ring resp
        elif sent < 0 then msgRelease resp

// partRing delivers (partition index + 1) once the block driver is up; 0 = none
let jfsProc (tag: string) (partRing: int) (jfsMem: KPtr) =
    putS "[JFS] enter\n"

    // Read FS ring addresses from jfsMem page 18 (stored by kernel before spawn)
    let fsReqRing = int (kRd64 jfsMem ((18 * 4096) * 1<bytes>))
    let fsRespRing = int (kRd64 jfsMem ((18 * 4096 + 8) * 1<bytes>))

    let scratch = jfsMem
    let scratch2 = kAdd jfsMem ((4096) * 1<bytes>)
    let inodeBmp = kAdd jfsMem ((2 * 4096) * 1<bytes>)
    let blockBmp = kAdd jfsMem ((3 * 4096) * 1<bytes>)
    let txnBuf = kAdd jfsMem ((5 * 4096) * 1<bytes>)
    let txnPages = kAdd jfsMem ((7 * 4096) * 1<bytes>)
    let mutable txnCount = 0

    putS "[JFS] memory allocated\n"

    let mutable sbFreeInodes = 0
    let mutable sbFreeBlocks = 0
    let mutable sbMountCount = 0
    let mutable fsTotalSectors = 0
    let mutable fsDataSectors = 0

    let mutable jfsSeq = 0
    let mutable jfsHead = 0
    let mutable jfsTail = 0

    // Helper: modulo (no % operator)
    let jfsMod (n: int) (d: int) = n - (n / d) * d

    // bdev handle on our partition (os/bdev.fs); opened before any I/O
    let mutable bdh = 0
    let mutable rootDisk = false
    let mutable needsRecovery = false
    let mutable dirtyBlockMaps = 0
    let mutable txnFailed = false
    let mutable savedInodes = 0
    let mutable savedBlocks = 0
    let mutable allocHint = 1

    // Sector I/O on plain memory (metadata pages): through the handle's
    // bounce buf. 1 = ok.
    let secRead (lba: int) (dst: KPtr) =
        if bdh = 0 then 0
        elif bdevRead512K bdh lba dst = 0 then 1
        else 0

    let secWrite (lba: int) (src: KPtr) =
        if bdh = 0 then 0
        elif bdevWrite512K bdh lba src = 0 then 1
        else 0

    // Sector read straight into a buf (file data): the driver DMAs into the
    // caller's buf at boff, no copy (on 512-byte-block disks).
    let secReadBuf (lba: int) (bh: int) (boff: int) =
        if bdh = 0 then 0
        elif bdevRead512N bdh lba 1 bh boff = 0 then 1
        else 0

    // ---------------------------------------------------------------
    // Phase 1: mkfs
    // ---------------------------------------------------------------
    let jfsMkfs () =
        putS "[JFS] mkfs: sb\n"
        // Zero superblock
        kZero scratch (512 * 1<bytes>)
        kWr32 scratch 0<bytes> jfsMagic
        kWr32 scratch ((4) * 1<bytes>) jfsVersion
        kWr32 scratch ((8) * 1<bytes>) fsTotalSectors
        kWr32 scratch ((12) * 1<bytes>) jfsInodeBmpStart
        kWr32 scratch ((16) * 1<bytes>) jfsBlockBmpStart
        kWr32 scratch ((20) * 1<bytes>) jfsBlockBmpSecs
        kWr32 scratch ((24) * 1<bytes>) jfsInodeTblStart
        kWr32 scratch ((28) * 1<bytes>) jfsInodeTblSecs
        kWr32 scratch ((32) * 1<bytes>) jfsDataStart
        kWr32 scratch ((36) * 1<bytes>) fsDataSectors
        kWr32 scratch ((40) * 1<bytes>) jfsJournalStart
        kWr32 scratch ((44) * 1<bytes>) jfsJournalSecs
        kWr32 scratch ((48) * 1<bytes>) jfsMaxInodes
        kWr32 scratch ((52) * 1<bytes>) (jfsMaxInodes - 2) // freeInodes (0 reserved, 1=root)
        kWr32 scratch ((56) * 1<bytes>) (fsDataSectors - 1) // freeBlocks (root dir gets 1)
        kWr32 scratch ((60) * 1<bytes>) 1              // rootInode = 1
        kWr32 scratch ((64) * 1<bytes>) 512            // blockSize
        kWr32 scratch ((68) * 1<bytes>) 0              // mountCount
        kWr32 scratch ((72) * 1<bytes>) 0              // state = clean
        // Publish the magic only after the complete empty tree is durable.
        kCopy scratch2 scratch 512<bytes>
        let mutable ok = 1

        // Zero journal superblock
        kZero scratch (512 * 1<bytes>)
        kWr32 scratch 0<bytes> jlogMagic
        kWr32 scratch ((4) * 1<bytes>) 0   // head
        kWr32 scratch ((8) * 1<bytes>) 0   // tail
        kWr32 scratch ((12) * 1<bytes>) 0  // seq
        kWr32 scratch ((16) * 1<bytes>) 0  // state = clean
        ok <- (secWrite jfsJournalSuper scratch) &&& ok

        // Zero inode bitmap (1 sector)
        kZero scratch (512 * 1<bytes>)
        // Mark inode 0 and 1 as used (bits 0 and 1)
        kWr8 scratch 0<bytes> 3  // binary 00000011
        ok <- (secWrite jfsInodeBmpStart scratch) &&& ok

        // Block bitmap sector 0: mark block 0 as used (root dir data block)
        // A blank sector zero does not imply the other maps are zero.
        kZero scratch (512 * 1<bytes>)
        kWr8 scratch 0<bytes> 1  // bit 0
        ok <- (secWrite jfsBlockBmpStart scratch) &&& ok
        kZero scratch 512<bytes>
        for i = 1 to jfsBlockBmpSecs - 1 do
            if ok = 1 then ok <- secWrite (jfsBlockBmpStart + i) scratch

        // Inode table: only write sector 0 (contains root inode at offset 128)
        // Unallocated inodes are initialized when first published.
        kZero scratch (512 * 1<bytes>)
        // Inode 0: leave as free (all zeros)
        // Inode 1: root directory
        let ri = kAdd scratch ((jfsInodeSize) * 1<bytes>)// offset 128 in first sector
        kWr16 ri 0<bytes> jfsTypeDir          // type = dir
        kWr16 ri ((2) * 1<bytes>) 0             // flags
        kWr32 ri ((4) * 1<bytes>) 1             // linkCount
        kWr32 ri ((8) * 1<bytes>) 0             // size = 0 (empty dir)
        kWr32 ri ((12) * 1<bytes>) 1            // blocks = 1
        kWr64 ri ((16) * 1<bytes>) (int64 (cycles ())) // ctime
        kWr64 ri ((24) * 1<bytes>) (int64 (cycles ())) // mtime
        kWr32 ri ((32) * 1<bytes>) 0            // direct[0] = block 0
        let mutable di = 1
        while di < 12 do
            kWr32 ri ((32 + di * 4) * 1<bytes>) 0
            di <- di + 1
        kWr32 ri ((80) * 1<bytes>) 0   // indirect
        kWr32 ri ((84) * 1<bytes>) 0   // dblIndirect
        kWr32 ri ((88) * 1<bytes>) 0   // xattrBlock
        ok <- (secWrite jfsInodeTblStart scratch) &&& ok

        // Zero root dir data block
        kZero scratch (512 * 1<bytes>)
        // Add "." entry pointing to inode 1
        kWr32 scratch 0<bytes> 1              // inode = 1
        kWr16 scratch ((4) * 1<bytes>) 2        // entryType = dir
        kWr16 scratch ((6) * 1<bytes>) 1        // nameLen = 1
        kWr8 scratch ((8) * 1<bytes>) 46        // '.'
        // Add ".." entry pointing to inode 1 (root's parent is itself)
        kWr32 scratch ((jfsDirEntSize) * 1<bytes>) 1
        kWr16 scratch ((jfsDirEntSize + 4) * 1<bytes>) 2
        kWr16 scratch ((jfsDirEntSize + 6) * 1<bytes>) 2
        kWr8 scratch ((jfsDirEntSize + 8) * 1<bytes>) 46   // '.'
        kWr8 scratch ((jfsDirEntSize + 9) * 1<bytes>) 46   // '.'
        if ok = 1 && secWrite jfsDataStart scratch = 1 && bdevFlush bdh = 0 &&
           secWrite jfsSbSec scratch2 = 1 && bdevFlush bdh = 0 then 1 else 0

    // ---------------------------------------------------------------
    // Phase 2: Bitmap + inode management
    // ---------------------------------------------------------------

    // Load bitmaps from disk into memory
    let loadBitmaps () =
        let mutable ok = secRead jfsInodeBmpStart inodeBmp
        let mutable si = 0
        while si < jfsBlockBmpSecs && ok = 1 do
            ok <- secRead (jfsBlockBmpStart + si) (kAdd blockBmp (si * 512<bytes>))
            si <- si + 1
        ok

    // Test bit in bitmap buffer
    let bmpTest (bmpAddr: KPtr) (bit: int) =
        let byteOff = bit / 8
        let bitOff = jfsMod bit 8
        let b = kRd8 bmpAddr ((byteOff) * 1<bytes>)
        (b >>> bitOff) &&& 1

    // Set bit in bitmap buffer
    let bmpSet (bmpAddr: KPtr) (bit: int) =
        let byteOff = bit / 8
        let bitOff = jfsMod bit 8
        let b = kRd8 bmpAddr ((byteOff) * 1<bytes>)
        kWr8 bmpAddr ((byteOff) * 1<bytes>) (b ||| (1 <<< bitOff))

    // Clear bit in bitmap buffer
    let bmpClear (bmpAddr: KPtr) (bit: int) =
        let byteOff = bit / 8
        let bitOff = jfsMod bit 8
        let b = kRd8 bmpAddr ((byteOff) * 1<bytes>)
        kWr8 bmpAddr ((byteOff) * 1<bytes>) (b &&& ~~~(1 <<< bitOff))

    // Allocate an inode from bitmap -> returns inode number or -1
    let jfsInodeAlloc () =
        let mutable i = 2  // 0 = reserved, 1 = root
        let mutable found = -1
        while i < jfsMaxInodes && found = -1 do
            if bmpTest inodeBmp i = 0 then
                found <- i
            i <- i + 1
        if found >= 0 then
            bmpSet inodeBmp found
            sbFreeInodes <- sbFreeInodes - 1
        found

    let jfsInodeFree (ino: int) =
        bmpClear inodeBmp ino
        sbFreeInodes <- sbFreeInodes + 1

    // Allocate a data block -> returns block index (0-based) or -1
    let jfsBlockAllocFrom (first: int) =
        // Only blocks within the partition and backed by the bitmap are allocatable.
        let maxBits = fsDataSectors
        let mutable i = first
        let mutable found = -1
        while i < maxBits && found = -1 do
            if bmpTest blockBmp i = 0 then
                found <- i
            i <- i + 1
        if found >= 0 then
            bmpSet blockBmp found
            dirtyBlockMaps <- dirtyBlockMaps ||| (1 <<< (found / 4096))
            sbFreeBlocks <- sbFreeBlocks - 1
        found

    let jfsBlockAlloc () =
        let block = jfsBlockAllocFrom allocHint
        if block > 0 then allocHint <- block + 1
        block

    let validBlock block = block > 0 && block < fsDataSectors && bmpTest blockBmp block = 1
    let jfsBlockFree (blk: int) =
        if not (validBlock blk) then txnFailed <- true
        else
            bmpClear blockBmp blk
            dirtyBlockMaps <- dirtyBlockMaps ||| (1 <<< (blk / 4096))
            sbFreeBlocks <- sbFreeBlocks + 1

    // Inode sector and offset
    let inodeSec (ino: int) = jfsInodeTblStart + ino / 4
    let inodeOff (ino: int) = (jfsMod ino 4) * jfsInodeSize

    let inoBuf = kAdd jfsMem (15 * pageBytes)

    // Read inode into buf (128 bytes at buf)
    let jfsInodeRead (ino: int) (buf: KPtr) =
        let ok =
            if needsRecovery || ino <= 0 || ino >= jfsMaxInodes || bmpTest inodeBmp ino = 0 then 0
            else secRead (inodeSec ino) scratch2
        if ok = 1 then
            let off = inodeOff ino
            let mutable i = 0
            while i < jfsInodeSize do
                kWr64 buf ((i) * 1<bytes>) (kRd64 scratch2 ((off + i) * 1<bytes>))
                i <- i + 8
            1
        else 0

    // One transaction at a time. Stage the latest image of each sector once,
    // including shared inode sectors and indirect blocks being extended.
    let jfsTxnBegin () =
        txnCount <- 0
        dirtyBlockMaps <- 0
        txnFailed <- needsRecovery
        savedInodes <- sbFreeInodes
        savedBlocks <- sbFreeBlocks
        allocHint <- 1

    let stagedIndex sector =
        let mutable i = 0
        while i < txnCount && kRd32 txnBuf (i * 8<bytes>) <> sector do i <- i + 1
        i

    let stagedPage i = kAdd txnPages (i * 512<bytes>)

    let stageSector sector readOld =
        let i = stagedIndex sector
        if i < txnCount then stagedPage i
        elif txnFailed || i >= 64 || sector < 0 || sector >= fsTotalSectors ||
             (sector > 0 && sector < jfsInodeBmpStart) then
            txnFailed <- true
            kptrNull
        else
            let page = stagedPage i
            if readOld && secRead sector page = 0 then
                txnFailed <- true
                kptrNull
            else
                kWr32 txnBuf (i * 8<bytes>) sector
                txnCount <- txnCount + 1
                page

    let jfsTxnAddBlock sector src =
        let page = stageSector sector false
        if not (kIsNull page) then kCopy page src 512<bytes>

    let stageInode ino src =
        let page = stageSector (inodeSec ino) true
        if kIsNull page then false
        else
            kCopy (kAdd page (inodeOff ino * 1<bytes>)) src (jfsInodeSize * 1<bytes>)
            true

    // Commit transaction: write journal + checkpoint
    let jfsTxnCommit () =
        if txnCount = 0 then 1
        else
        // Check journal has space: need txnCount + 2 sectors (desc + data + commit)
        let needed = txnCount + 2
        // Simple: we always write from head, wrap if needed
        // For simplicity, if head + needed > journalSecs, wrap head to 0
        let mutable h = jfsHead
        if h + needed > jfsJournalSecs then
            h <- 0

        // 1. Write descriptor block
        kZero scratch (512 * 1<bytes>)
        kWr32 scratch 0<bytes> jdesMagic
        kWr32 scratch ((4) * 1<bytes>) jfsSeq
        kWr32 scratch ((8) * 1<bytes>) txnCount
        let mutable ti = 0
        while ti < txnCount do
            kWr32 scratch ((12 + ti * 4) * 1<bytes>) (kRd32 txnBuf ((ti * 8) * 1<bytes>))
            ti <- ti + 1
        let mutable ok = secWrite (jfsJournalStart + h) scratch
        if ok = 0 then 0
        else

        // 2. Write data blocks
        ti <- 0
        while ti < txnCount && ok = 1 do
            ok <- secWrite (jfsJournalStart + h + 1 + ti) (kAdd txnPages (ti * 512<bytes>))
            ti <- ti + 1
        if ok = 0 then 0
        else

        // 3. Compute checksum (XOR of all 32-bit words in descriptor + data)
        let mutable csum = 0
        let mutable wi = 0
        while wi < 512 do
            csum <- csum ^^^ (kRd32 scratch ((wi) * 1<bytes>))
            wi <- wi + 4
        ti <- 0
        while ti < txnCount do
            wi <- 0
            while wi < 512 do
                csum <- csum ^^^ (kRd32 txnPages ((ti * 512 + wi) * 1<bytes>))
                wi <- wi + 4
            ti <- ti + 1

        // 4. Write commit block
        kZero scratch (512 * 1<bytes>)
        kWr32 scratch 0<bytes> jcmtMagic
        kWr32 scratch ((4) * 1<bytes>) jfsSeq
        kWr32 scratch ((8) * 1<bytes>) csum
        ok <- secWrite (jfsJournalStart + h + 1 + txnCount) scratch
        if ok = 0 || bdevFlush bdh <> 0 then 0
        else

        // Publish the committed transaction before checkpointing its home sectors.
        // A crash during checkpoint leaves this range available for replay.
        kZero scratch 512<bytes>
        kWr32 scratch 0<bytes> jlogMagic
        kWr32 scratch 4<bytes> (jfsMod (h + needed) jfsJournalSecs)
        kWr32 scratch 8<bytes> h
        kWr32 scratch 12<bytes> jfsSeq
        kWr32 scratch 16<bytes> 1
        ok <- secWrite jfsJournalSuper scratch
        if ok = 0 || bdevFlush bdh <> 0 then 0
        else

        // 5. Checkpoint: write metadata to real locations
        ti <- 0
        while ti < txnCount && ok = 1 do
            let targetSec = kRd32 txnBuf ((ti * 8) * 1<bytes>)
            ok <- secWrite targetSec (kAdd txnPages (ti * 512<bytes>))
            ti <- ti + 1
        if ok = 0 || bdevFlush bdh <> 0 then 0
        else

        // 6. Advance head, update journal superblock
        jfsHead <- jfsMod (h + needed) jfsJournalSecs
        jfsTail <- jfsHead  // after checkpoint, tail = head (all replayed)
        jfsSeq <- jfsSeq + 1

        kZero scratch (512 * 1<bytes>)
        kWr32 scratch 0<bytes> jlogMagic
        kWr32 scratch ((4) * 1<bytes>) jfsHead
        kWr32 scratch ((8) * 1<bytes>) jfsTail
        kWr32 scratch ((12) * 1<bytes>) jfsSeq
        kWr32 scratch ((16) * 1<bytes>) 0  // clean
        if secWrite jfsJournalSuper scratch = 1 && bdevFlush bdh = 0 then
            txnCount <- 0
            1
        else 0

    // The inode, directory edits, block maps and counters share one commit.
    // Before publication failed allocations can be rolled back. Once any
    // journal write fails, never reuse the log until mount has resolved it.
    let commitFile ino inodeMapChanged =
        if ino > 0 && not txnFailed && stageInode ino inoBuf then
            if savedInodes <> sbFreeInodes || savedBlocks <> sbFreeBlocks then
                let sb = stageSector jfsSbSec true
                if not (kIsNull sb) then
                    kWr32 sb 52<bytes> sbFreeInodes
                    kWr32 sb 56<bytes> sbFreeBlocks
            if inodeMapChanged then jfsTxnAddBlock jfsInodeBmpStart inodeBmp
            for i = 0 to jfsBlockBmpSecs - 1 do
                if dirtyBlockMaps &&& (1 <<< i) <> 0 then
                    jfsTxnAddBlock (jfsBlockBmpStart + i) (kAdd blockBmp (i * 512<bytes>))
        else txnFailed <- true
        if txnFailed then
            if (dirtyBlockMaps <> 0 || savedInodes <> sbFreeInodes) && loadBitmaps () = 0 then needsRecovery <- true
            sbFreeInodes <- savedInodes
            sbFreeBlocks <- savedBlocks
            false
        elif jfsTxnCommit () <> 1 then
            needsRecovery <- true
            false
        else true

    // Older scratch images report all partition sectors, including those
    // beyond bitmap coverage. Never follow those pointers. Provisioned root
    // geometry is exact. The same checks apply to a journaled superblock.
    let validSuper page =
        let data = kRd32 page 36<bytes>
        kRd32 page 0<bytes> = jfsMagic && kRd32 page 4<bytes> = jfsVersion &&
        data > 0 && data <= 2147483647 - jfsDataStart && kRd32 page 8<bytes> = jfsDataStart + data &&
        (data = fsDataSectors || (not rootDisk && data > fsDataSectors && fsDataSectors = jfsBlockBmpSecs * 4096)) &&
        kRd32 page 12<bytes> = jfsInodeBmpStart && kRd32 page 16<bytes> = jfsBlockBmpStart &&
        kRd32 page 20<bytes> = jfsBlockBmpSecs && kRd32 page 24<bytes> = jfsInodeTblStart &&
        kRd32 page 28<bytes> = jfsInodeTblSecs && kRd32 page 32<bytes> = jfsDataStart &&
        kRd32 page 40<bytes> = jfsJournalStart && kRd32 page 44<bytes> = jfsJournalSecs &&
        kRd32 page 48<bytes> = jfsMaxInodes && kRd32 page 60<bytes> = 1 && kRd32 page 64<bytes> = 512

    // Journal replay at mount time
    let jfsJournalReplay () =
        let ok = secRead jfsJournalSuper scratch
        if ok = 0 then 0
        else
        let magic = kRd32 scratch 0<bytes>
        if magic <> jlogMagic then 0
        else
        let mutable h = kRd32 scratch ((4) * 1<bytes>)
        let mutable t = kRd32 scratch ((8) * 1<bytes>)
        let mutable seq = kRd32 scratch ((12) * 1<bytes>)
        let state = kRd32 scratch ((16) * 1<bytes>)
        jfsHead <- h
        jfsTail <- t
        jfsSeq <- seq
        if h < 0 || h >= jfsJournalSecs || t < 0 || t >= jfsJournalSecs then 0
        elif state = 0 then (if h = t then 1 else 0)
        elif state <> 1 || h = t then 0
        else
        // Scan from tail to head
        let mutable pos = t
        let mutable ok2 = 1
        while pos <> h && ok2 = 1 do
            // Read descriptor
            let dOk = secRead (jfsJournalStart + pos) scratch
            if dOk = 0 then ok2 <- 0
            else
            let dm = kRd32 scratch 0<bytes>
            if dm <> jdesMagic then
                ok2 <- 0  // corrupted, stop
            else
            let dseq = kRd32 scratch ((4) * 1<bytes>)
            let cnt = kRd32 scratch ((8) * 1<bytes>)
            // Every commit is checkpointed synchronously. There can only be
            // one published record. Validate every target before *any* write.
            if cnt <= 0 || cnt > 64 || dseq <> seq ||
               jfsMod (pos + cnt + 2) jfsJournalSecs <> h then ok2 <- 0
            let mutable index = 0
            while index < cnt && ok2 = 1 do
                let target = kRd32 scratch (12<bytes> + index * 4<bytes>)
                if target < 0 || target >= fsTotalSectors || (target > 0 && target < jfsInodeBmpStart) then ok2 <- 0
                for prev = 0 to index - 1 do
                    if target = kRd32 scratch (12<bytes> + prev * 4<bytes>) then ok2 <- 0
                index <- index + 1
            // Read data blocks into txnPages
            let mutable di = 0
            let mutable rok = 1
            while di < cnt && rok = 1 && ok2 = 1 do
                rok <- secRead (jfsJournalStart + jfsMod (pos + 1 + di) jfsJournalSecs) (kAdd txnPages (di * 512<bytes>))
                if rok = 1 && kRd32 scratch (12<bytes> + di * 4<bytes>) = jfsSbSec &&
                   not (validSuper (stagedPage di)) then rok <- 0
                di <- di + 1
            if rok = 0 || ok2 = 0 then ok2 <- 0
            else
            // Read commit block
            let cOk = secRead (jfsJournalStart + jfsMod (pos + 1 + cnt) jfsJournalSecs) scratch2
            if cOk = 0 then ok2 <- 0
            else
            let cm = kRd32 scratch2 0<bytes>
            let cseq = kRd32 scratch2 ((4) * 1<bytes>)
            let ecsum = kRd32 scratch2 ((8) * 1<bytes>)
            if cm <> jcmtMagic || cseq <> dseq then
                ok2 <- 0  // incomplete txn, stop
            else
            // Verify checksum
            let mutable csum = 0
            let mutable wi = 0
            while wi < 512 do
                csum <- csum ^^^ (kRd32 scratch ((wi) * 1<bytes>))
                wi <- wi + 4
            di <- 0
            while di < cnt do
                wi <- 0
                while wi < 512 do
                    csum <- csum ^^^ (kRd32 txnPages ((di * 512 + wi) * 1<bytes>))
                    wi <- wi + 4
                di <- di + 1
            if csum <> ecsum then
                ok2 <- 0  // checksum mismatch
            else
            // Replay: write data to target sectors
            di <- 0
            while di < cnt && ok2 = 1 do
                let tgt = kRd32 scratch ((12 + di * 4) * 1<bytes>)
                if secWrite tgt (stagedPage di) = 0 then ok2 <- 0
                di <- di + 1
            pos <- jfsMod (pos + 2 + cnt) jfsJournalSecs
        if ok2 = 0 || bdevFlush bdh <> 0 then 0
        else
        // Reset journal
        jfsTail <- jfsHead
        jfsSeq <- jfsSeq + 1
        kZero scratch (512 * 1<bytes>)
        kWr32 scratch 0<bytes> jlogMagic
        kWr32 scratch ((4) * 1<bytes>) jfsHead
        kWr32 scratch ((8) * 1<bytes>) jfsHead  // tail = head
        kWr32 scratch ((12) * 1<bytes>) jfsSeq
        kWr32 scratch ((16) * 1<bytes>) 0  // clean
        if secWrite jfsJournalSuper scratch = 1 && bdevFlush bdh = 0 then 1 else 0

    // ---------------------------------------------------------------
    // Phase 2b: Mount
    // ---------------------------------------------------------------
    let jfsMount () =
        // Read and validate superblock
        putS "[JFS] mount: reading sb\n"
        let ok = secRead jfsSbSec scratch
        putS "[JFS] mount: secRead ok="
        putd ok
        nl ()
        if ok = 0 then
            putS "[JFS] mount: read sb fail\n"
            0
        else
        let magic = kRd32 scratch 0<bytes>
        putS "[JFS] mount: magic="
        putd magic
        nl ()
        // A scratch filesystem may occupy only a prefix of a larger disk.
        let storedData = kRd32 scratch 36<bytes>
        if not rootDisk && storedData > 0 && storedData < fsDataSectors then
            fsDataSectors <- storedData
            fsTotalSectors <- jfsDataStart + storedData
        if not (validSuper scratch) then
            putS "[JFS] mount: invalid superblock\n"
            0
        else
        // Replay journal
        putS "[JFS] mount: replaying journal\n"
        let jok = jfsJournalReplay ()
        putS "[JFS] mount: journal="
        putd jok
        nl ()
        if jok = 0 then
            putS "[JFS] mount: journal replay fail\n"
            0
        else
        // Load bitmaps
        putS "[JFS] mount: loading bitmaps\n"
        let bok = loadBitmaps ()
        putS "[JFS] mount: bitmaps="
        putd bok
        nl ()
        if bok = 0 || bmpTest inodeBmp 0 = 0 || bmpTest inodeBmp 1 = 0 || bmpTest blockBmp 0 = 0 ||
           secRead jfsSbSec scratch = 0 then
            putS "[JFS] mount: load bmp/sb fail\n"
            0
        else
        // Legacy writes did not maintain the counters. Rebuild them from
        // authoritative allocation bits, and reject drift on strict roots.
        let available map count =
            let mutable free = count
            for i = 0 to count - 1 do free <- free - bmpTest map i
            free
        sbFreeInodes <- available inodeBmp jfsMaxInodes
        sbFreeBlocks <- available blockBmp fsDataSectors
        sbMountCount <- kRd32 scratch 68<bytes> + 1
        if rootDisk && (sbFreeInodes <> kRd32 scratch 52<bytes> || sbFreeBlocks <> kRd32 scratch 56<bytes>) then 0
        else 1

    let markMounted () =
        if rootDisk && secRead jfsSbSec scratch = 0 then false
        else
            kWr32 scratch 52<bytes> sbFreeInodes
            kWr32 scratch 56<bytes> sbFreeBlocks
            kWr32 scratch 68<bytes> sbMountCount
            kWr32 scratch 72<bytes> 1  // state = dirty
            secWrite jfsSbSec scratch = 1 && bdevFlush bdh = 0

    // ---------------------------------------------------------------
    // Phase 4: Directories
    // ---------------------------------------------------------------

    // Compare name at nameAddr (nameLen bytes) with dir entry name
    let nameEq (nameAddr: KPtr) (nameLen: int) (entAddr: KPtr) =
        let eLen = kRd16 entAddr ((6) * 1<bytes>) &&& 0xFFFF
        if eLen <> nameLen then 0
        else
            let mutable i = 0
            let mutable eq = 1
            while i < nameLen && eq = 1 do
                if kRd8 nameAddr ((i) * 1<bytes>) <> kRd8 entAddr ((8 + i) * 1<bytes>) then
                    eq <- 0
                i <- i + 1
            eq

    // Zero is a hole; -1 is an error, never a request to allocate. An
    // indirect read must not turn a media failure into a new mapping.
    let indirectAt block index =
        if block = 0 then 0
        elif not (validBlock block) || secRead (jfsDataStart + block) scratch2 = 0 then -1
        else kRd32 scratch2 (index * 4<bytes>)

    let jfsGetBlock ino logBlk =
        let block =
            if logBlk < 0 || logBlk >= 140 + 128 * 128 then -1
            elif logBlk < 12 then kRd32 inoBuf (32<bytes> + logBlk * 4<bytes>)
            elif logBlk < 140 then indirectAt (kRd32 inoBuf 80<bytes>) (logBlk - 12)
            else
                let rel = logBlk - 140
                let ind = indirectAt (kRd32 inoBuf 84<bytes>) (rel / 128)
                indirectAt ind (rel % 128)
        if block = 0 then (if ino = 1 && logBlk = 0 then jfsDataStart else 0)
        elif validBlock block then jfsDataStart + block
        else -1

    // Return a pointer in the staged parent, allocating and zeroing a new
    // indirect page only when absent. Never mutate a live pointer on disk.
    let stageIndirect parent index =
        if kIsNull parent then kptrNull
        else
            let old = kRd32 parent 0<bytes>
            let block = if old = 0 then jfsBlockAlloc () else old
            if not (validBlock block) then kptrNull
            else
                let page = stageSector (jfsDataStart + block) (old <> 0)
                if kIsNull page then kptrNull
                else
                    if old = 0 then
                        kWr32 parent 0<bytes> block
                        kZero page 512<bytes>
                    kAdd page (index * 4<bytes>)

    let stagePointer logBlk =
        if logBlk < 0 || logBlk >= 140 + 128 * 128 then kptrNull
        elif logBlk < 12 then kAdd inoBuf (32<bytes> + logBlk * 4<bytes>)
        elif logBlk < 140 then stageIndirect (kAdd inoBuf 80<bytes>) (logBlk - 12)
        else
            let rel = logBlk - 140
            let parent = stageIndirect (kAdd inoBuf 84<bytes>) (rel / 128)
            stageIndirect parent (rel % 128)

    // A failed read must never be mistaken for an absent file. Keep the
    // first free slot for insertion while scanning for an existing name.
    let findEntry (dirIno: int) (nameAddr: KPtr) (nameLen: int) =
        let mutable failed = jfsInodeRead dirIno inoBuf <> 1 || kRd16 inoBuf 0<bytes> <> jfsTypeDir
        let nBlocks = kRd32 inoBuf 12<bytes>
        if nBlocks < 0 || nBlocks > 12 + 128 + 128 * 128 ||
           (rootDisk && (nBlocks < 1 || nBlocks > 12 + 128)) then failed <- true
        let mutable found = 0
        let mutable slot = -1
        let mutable off = 0
        let mutable bi = 0
        while not failed && bi < nBlocks && found = 0 do
            let sec = jfsGetBlock dirIno bi
            if sec < jfsDataStart || sec >= fsTotalSectors || bmpTest blockBmp (sec - jfsDataStart) = 0 ||
               secRead sec scratch <> 1 then failed <- true
            else
                let mutable i = 0
                while i < jfsDirEntsPerSec && found = 0 && not failed do
                    let ent = kAdd scratch (i * jfsDirEntSize * 1<bytes>)
                    let ino = kRd32 ent 0<bytes>
                    let len = kRd16 ent 6<bytes>
                    if ino = 0 then
                        if slot < 0 then
                            slot <- sec
                            off <- i * jfsDirEntSize
                    elif ino < 1 || ino >= jfsMaxInodes || len < 1 || len > 56 || bmpTest inodeBmp ino = 0 then
                        failed <- true
                    elif nameEq nameAddr nameLen ent = 1 then
                        found <- ino
                        slot <- sec
                        off <- i * jfsDirEntSize
                    i <- i + 1
            bi <- bi + 1
        struct ((if failed then -1 else found), slot, off)

    let jfsDirLookup (dirIno: int) (nameAddr: KPtr) (nameLen: int) =
        let struct (found, _, _) = findEntry dirIno nameAddr nameLen
        if found > 0 then found else -1

    // Called after findEntry with the directory still in inoBuf. Only the
    // transaction publishes its new entry and (if extended) block count.
    let stageEntry dirIno slot off nameAddr nameLen ino typ =
        let mutable sec = slot
        let mutable ok = true
        if slot >= 0 then ok <- secRead slot scratch = 1
        else
            let count = kRd32 inoBuf 12<bytes>
            let block = jfsBlockAlloc ()
            let ptr = if block <= 0 || (rootDisk && count >= 140) then kptrNull else stagePointer count
            ok <- not (kIsNull ptr) && kRd32 ptr 0<bytes> = 0
            if ok then
                kWr32 ptr 0<bytes> block
                kWr32 inoBuf 12<bytes> (count + 1)
                ok <- stageInode dirIno inoBuf
                sec <- jfsDataStart + block
                kZero scratch 512<bytes>
        if ok then
            let ent = kAdd scratch (off * 1<bytes>)
            kZero ent (jfsDirEntSize * 1<bytes>)
            kWr32 ent 0<bytes> ino
            kWr16 ent 4<bytes> typ
            kWr16 ent 6<bytes> nameLen
            kCopy (kAdd ent 8<bytes>) nameAddr (nameLen * 1<bytes>)
            jfsTxnAddBlock sec scratch
        ok

    // A partially read directory is neither empty nor a successful listing.
    let jfsDirFold dirIno init f =
        if jfsInodeRead dirIno inoBuf = 0 || kRd16 inoBuf 0<bytes> <> jfsTypeDir then -1
        else
            let n = kRd32 inoBuf 12<bytes>
            let mutable acc = if n < 1 || n > 140 + 128 * 128 then -1 else init
            let mutable i = 0
            while i < n && acc >= 0 do
                let sec = jfsGetBlock dirIno i
                if sec < jfsDataStart || secRead sec scratch = 0 then acc <- -1
                else
                    for j = 0 to jfsDirEntsPerSec - 1 do
                        let ent = kAdd scratch (j * jfsDirEntSize * 1<bytes>)
                        let ino = kRd32 ent 0<bytes>
                        if ino <> 0 && acc >= 0 then
                            let size = kRd16 ent 6<bytes>
                            if ino < 1 || ino >= jfsMaxInodes || size < 1 || size > 56 then acc <- -1
                            else acc <- f acc ent
                i <- i + 1
            acc

    // The caller has loaded inoBuf and clipped the read to EOF.
    let jfsRead (ino: int) (offset: int) (bufH: int) (len: int) =
        let direct = bufIsContig bufH = 1
        let mutable bytesLeft = len
        let mutable pos = offset
        let mutable outOff = 0
        let mutable readOk = 1
        while bytesLeft > 0 && readOk = 1 do
            let logBlk = pos / 512
            let blkOff = jfsMod pos 512
            let sec = jfsGetBlock ino logBlk
            if sec < 0 then readOk <- 0
            elif sec = 0 then
                let n = min (512 - blkOff) bytesLeft
                bufFill bufH outOff n 0
                pos <- pos + n
                outOff <- outOff + n
                bytesLeft <- bytesLeft - n
            else
                if direct && blkOff = 0 && bytesLeft >= 512 then
                    // whole sector: DMA straight into the caller's buffer
                    if secReadBuf sec bufH outOff = 0 then readOk <- 0
                    else
                        pos <- pos + 512
                        outOff <- outOff + 512
                        bytesLeft <- bytesLeft - 512
                else
                    // An unaligned read may straddle two output chunks.
                    let tmpBuf = kAdd jfsMem ((17 * 4096) * 1<bytes>)
                    let rrc = secRead sec tmpBuf
                    if rrc = 0 then readOk <- 0
                    else
                        let copyLen = if 512 - blkOff < bytesLeft then 512 - blkOff else bytesLeft
                        let mutable at = 0
                        while at < copyLen do
                            let n = min (bufSpan bufH (outOff + at)) (copyLen - at)
                            kCopy (bufAtPtr bufH (outOff + at) n) (kAdd tmpBuf ((blkOff + at) * 1<bytes>)) (n * 1<bytes>)
                            at <- at + n
                        jfsCopied <- jfsCopied + copyLen
                        pos <- pos + copyLen
                        outOff <- outOff + copyLen
                        bytesLeft <- bytesLeft - copyLen
        if readOk = 1 then outOff else -1

    // Stage data as well as metadata for ordinary ranged writes. A slice of
    // at most 48 sectors leaves room for the inode, superblock, all nine
    // bitmap sectors and up to three indirect pages. Return only committed
    // bytes when a later slice runs out of space.
    let jfsWrite ino offset data len =
        if jfsInodeRead ino inoBuf = 0 || kRd16 inoBuf 0<bytes> <> jfsTypeFile then -1
        else
            let mutable doneBytes = 0
            let mutable ok = true
            while doneBytes < len && ok do
                jfsTxnBegin ()
                let start = offset + doneBytes
                let limit = min (offset + len) ((start / 512 + 48) * 512)
                let mutable pos = start
                while pos < limit && ok do
                    let logBlk = pos / 512
                    let off = pos % 512
                    let n = min (512 - off) (limit - pos)
                    let ptr = stagePointer logBlk
                    if kIsNull ptr then ok <- false
                    else
                        let old = kRd32 ptr 0<bytes>
                        let block = if old = 0 then jfsBlockAlloc () else old
                        if not (validBlock block) then ok <- false
                        else
                            let dst = stageSector (jfsDataStart + block) (old <> 0 && n < 512)
                            if kIsNull dst then ok <- false
                            else
                                if old = 0 then
                                    kWr32 ptr 0<bytes> block
                                    if n < 512 then kZero dst 512<bytes>
                                kCopy (kAdd dst (off * 1<bytes>)) (kAdd data ((pos - offset) * 1<bytes>)) (n * 1<bytes>)
                                pos <- pos + n
                if ok then
                    if pos > kRd32 inoBuf 8<bytes> then
                        kWr32 inoBuf 8<bytes> pos
                        kWr32 inoBuf 12<bytes> ((pos + 511) / 512)
                    kWr64 inoBuf 24<bytes> (int64 (cycles ()))
                ok <- commitFile (if ok then ino else -1) false
                if ok then doneBytes <- pos - offset
            if ok || doneBytes > 0 then doneBytes else -1

    // Phase 6: High-level ops
    // ---------------------------------------------------------------

    // Start a new inode without publishing an empty file. The caller stages
    // the final inode and allocation maps before the directory becomes live.
    let startFile dirIno slot off nameAddr nameLen typ =
        let ino = jfsInodeAlloc ()
        if ino < 0 || not (stageEntry dirIno slot off nameAddr nameLen ino typ) then -1
        else
            kZero inoBuf (jfsInodeSize * 1<bytes>)
            kWr16 inoBuf 0<bytes> typ
            kWr32 inoBuf 4<bytes> 1
            let now = int64 (cycles ())
            kWr64 inoBuf 16<bytes> now
            kWr64 inoBuf 24<bytes> now
            ino

    let jfsCreate (dirIno: int) (nameAddr: KPtr) (nameLen: int) (typ: int) =
        let struct (found, slot, off) = findEntry dirIno nameAddr nameLen
        if needsRecovery || found < 0 || nameLen < 1 || nameLen > 56 then -1
        elif found > 0 then
            if typ = jfsTypeFile && jfsInodeRead found inoBuf = 1 && kRd16 inoBuf 0<bytes> = typ then found
            else -1
        else
            jfsTxnBegin ()
            let ino = startFile dirIno slot off nameAddr nameLen typ
            let mutable ok = ino > 0 && (typ = jfsTypeFile || typ = jfsTypeDir)
            if ok && typ = jfsTypeDir then
                let block = jfsBlockAlloc ()
                ok <- block > 0
                if ok then
                    kWr32 inoBuf 12<bytes> 1
                    kWr32 inoBuf 32<bytes> block
                    kZero scratch 512<bytes>
                    kWr32 scratch 0<bytes> ino
                    kWr16 scratch 4<bytes> jfsTypeDir
                    kWr16 scratch 6<bytes> 1
                    kWr8 scratch 8<bytes> 46
                    kWr32 scratch 64<bytes> dirIno
                    kWr16 scratch 68<bytes> jfsTypeDir
                    kWr16 scratch 70<bytes> 2
                    kWr16 scratch 72<bytes> 0x2E2E
                    jfsTxnAddBlock (jfsDataStart + block) scratch
            if commitFile (if ok then ino else -1) true then ino else -1

    // A dense root file can span all 12 + 128 + 128*128 data blocks.
    // Stream the tree one leaf at a time. Fresh pointer pages, like fresh
    // data, are unreachable until the journal publishes the inode + maps.
    // They need the pre-publication flush, not space in the 64-sector log.
    let leaf = kAdd jfsMem (16 * pageBytes)
    let branches = kAdd leaf 512<bytes>
    let prior = kAdd leaf 1024<bytes>
    let blockAt map i = kRd32 map (i * 4<bytes>)

    let loadFile ino =
        if ino < 2 || jfsInodeRead ino inoBuf <> 1 || kRd16 inoBuf 0<bytes> <> jfsTypeFile then -1
        else
            let len = kRd32 inoBuf 8<bytes>
            let n = kRd32 inoBuf 12<bytes>
            if len < 0 || len > jfsPutLimit || n <> (len + 511) / 512 ||
               kRd32 inoBuf 4<bytes> <> 1 || kRd32 inoBuf 88<bytes> <> 0 ||
               (n > 12) <> (kRd32 inoBuf 80<bytes> <> 0) ||
               (n > 140) <> (kRd32 inoBuf 84<bytes> <> 0) then -1
            else len

    // visit covers metadata AND data; process sees only data. The same
    // traversal verifies ownership on mount, reads, builds and retires trees.
    let walkFile node building visit process =
        let count = kRd32 node 12<bytes>
        let pointer slot =
            if building then
                let b = jfsBlockAlloc ()
                if b > 0 then kWr32 slot 0<bytes> b
                b
            else
                let b = kRd32 slot 0<bytes>
                if visit b then b else -1
        let openPage slot page =
            let b = pointer slot
            if b <= 0 then false
            elif building then
                kZero page 512<bytes>
                true
            else secRead (jfsDataStart + b) page = 1
        let closePage slot page =
            not building || secWrite (jfsDataStart + kRd32 slot 0<bytes>) page = 1
        let data page first n =
            let mutable i = 0
            while i < n && pointer (kAdd page (i * 4<bytes>)) > 0 do i <- i + 1
            i = n && process page first n
        let indirect slot first =
            openPage slot leaf && data leaf first (min 128 (count - first)) && closePage slot leaf
        let mutable ok = data (kAdd node 32<bytes>) 0 (min 12 count)
        if ok && count > 12 then ok <- indirect (kAdd node 80<bytes>) 12
        if ok && count > 140 then
            let dbl = kAdd node 84<bytes>
            ok <- openPage dbl branches
            let mutable i = 0
            while ok && 140 + i * 128 < count do
                ok <- indirect (kAdd branches (i * 4<bytes>)) (140 + i * 128)
                i <- i + 1
            ok <- ok && closePage dbl branches
        ok

    let noTransfer _ _ _ = true

    // bdev requires a contiguous DMA buffer. Only a scatter allocation
    // needs a bounce buffer; one 128-sector leaf bounds its size.
    let transferFile writing h len =
        let dma = if bufIsContig h = 1 then h else bufAlloc 65536
        let transfer page first count =
            let mutable i = 0
            let mutable ok = true
            while ok && i < count do
                let block = blockAt page i
                let off = (first + i) * 512
                let limit = if dma = h then count else min count (i + bufSpan h off / 512)
                let mutable n = 1
                while i + n < limit && blockAt page (i + n) = block + n do n <- n + 1
                let offset = if dma = h then off else 0
                let size = n * 512
                if dma <> h && writing then
                    kCopy (bufAddrPtr dma) (bufAtPtr h off size) (size * 1<bytes>)
                ok <-
                    if writing then bdevWrite512N bdh (jfsDataStart + block) n dma offset = 0
                    else bdevRead512N bdh (jfsDataStart + block) n dma offset = 0
                if ok && dma <> h && not writing then
                    kCopy (bufAtPtr h off size) (bufAddrPtr dma) (size * 1<bytes>)
                i <- i + n
            ok
        if dma = 0 then false
        else
            let padding = (len + 511) / 512 * 512 - len
            if writing && padding > 0 then kZero (bufAtPtr h len padding) (padding * 1<bytes>)
            let ok = walkFile inoBuf writing validBlock transfer
            if dma <> h then bufRelease dma
            ok

    let replaceData h len =
        let count = (len + 511) / 512
        let tables = if count <= 12 then 0 elif count <= 140 then 1 else 2 + (count - 140 + 127) / 128
        if count + tables > sbFreeBlocks then false
        else
            kCopy prior inoBuf (jfsInodeSize * 1<bytes>)
            kZero (kAdd inoBuf 32<bytes>) 56<bytes>
            kWr32 inoBuf 8<bytes> len
            kWr32 inoBuf 12<bytes> count
            kWr64 inoBuf 24<bytes> (int64 (cycles ()))
            // No allocations after freeing the first old block. Any failure
            // while retiring the old tree rolls back the in-memory bitmaps.
            let retire b =
                jfsBlockFree b
                not txnFailed
            transferFile true h len && walkFile prior false retire noTransfer

    let putFileAt dirIno name nameLen h =
        let len = bufLen h
        let struct (found, slot, off) = findEntry dirIno name nameLen
        if found < 0 || len > jfsPutLimit || (found > 0 && loadFile found < 0) then false
        else
            jfsTxnBegin ()
            let ino = if found > 0 then found else startFile dirIno slot off name nameLen jfsTypeFile
            let staged = ino > 0 && replaceData h len
            commitFile (if staged then ino else -1) (found = 0)

    let putFile name nameLen h = putFileAt 1 name nameLen h

    // Unlink is one transaction: directory slot, inode and all ownership
    // bits. Even a late I/O error walking an indirect tree aborts the edit.
    let freePointers page offset count =
        for i = 0 to count - 1 do
            let block = kRd32 page (offset + i * 4<bytes>)
            if block <> 0 then jfsBlockFree block

    let freeIndirect block =
        if block <> 0 then
            if not (validBlock block) || secRead (jfsDataStart + block) scratch2 = 0 then txnFailed <- true
            else
                freePointers scratch2 0<bytes> 128
                jfsBlockFree block

    let freeFile () =
        freePointers inoBuf 32<bytes> 12
        freeIndirect (kRd32 inoBuf 80<bytes>)
        let dbl = kRd32 inoBuf 84<bytes>
        if dbl <> 0 then
            if not (validBlock dbl) || secRead (jfsDataStart + dbl) scratch = 0 then txnFailed <- true
            else
                for i = 0 to 127 do
                    if not txnFailed then freeIndirect (kRd32 scratch (i * 4<bytes>))
                jfsBlockFree dbl
        let xb = kRd32 inoBuf 88<bytes>
        if xb <> 0 then jfsBlockFree xb

    let jfsUnlink dirIno nameAddr nameLen directory =
        let struct (ino, slot, off) = findEntry dirIno nameAddr nameLen
        let countChild acc ent =
            let size = kRd16 ent 6<bytes>
            if kRd8 ent 8<bytes> = 46 && (size = 1 || (size = 2 && kRd8 ent 9<bytes> = 46)) then acc
            else acc + 1
        let dot = (nameLen = 1 || nameLen = 2) && kRd8 nameAddr 0<bytes> = 46 &&
                  (nameLen = 1 || kRd8 nameAddr 1<bytes> = 46)
        if ino < 2 || dot || ino = dirIno || jfsInodeRead ino inoBuf = 0 ||
           kRd16 inoBuf 0<bytes> <> (if directory then jfsTypeDir else jfsTypeFile) ||
           (directory && jfsDirFold ino 0 countChild <> 0) then 0
        else
            jfsTxnBegin ()
            let page = stageSector slot true
            let links = kRd32 inoBuf 4<bytes>
            if kIsNull page || links < 1 then txnFailed <- true
            else
                kZero (kAdd page (off * 1<bytes>)) 64<bytes>
                if links = 1 then
                    freeFile ()
                    jfsInodeFree ino
                    kZero inoBuf (jfsInodeSize * 1<bytes>)
                else kWr32 inoBuf 4<bytes> (links - 1)
            if commitFile ino (links = 1) then 1 else 0

    // A single xattr sector holds packed byte-length key/value records.
    // Validate each extent before copying or modifying the sector.
    let loadAttrs ino =
        if jfsInodeRead ino inoBuf = 0 then -1
        else
            let block = kRd32 inoBuf 88<bytes>
            if block = 0 then 0
            elif not (validBlock block) || secRead (jfsDataStart + block) scratch = 0 ||
                 kRd32 scratch 0<bytes> <> xatrMagic then -1
            else
                let count = kRd32 scratch 4<bytes>
                let mutable pos = 8<bytes>
                let mutable i = 0
                while i < count && pos <= 510<bytes> do
                    pos <- pos + (2 + kRd8 scratch pos + kRd8 scratch (pos + 1<bytes>)) * 1<bytes>
                    i <- i + 1
                if i <> count || pos > 512<bytes> then -1 else count

    let attrMatches pos key len =
        let mutable i = 0
        while i < len && kRd8 scratch (pos + (i + 2) * 1<bytes>) = kRd8 key (i * 1<bytes>) do i <- i + 1
        i = len

    let jfsGetxattr ino key len dest =
        let count = loadAttrs ino
        let mutable pos = 8<bytes>
        let mutable found = -1
        let mutable i = 0
        while i < count && found < 0 do
            let kl = kRd8 scratch pos
            let vl = kRd8 scratch (pos + 1<bytes>)
            if kl = len && attrMatches pos key len then
                kCopy dest (kAdd scratch (pos + (2 + kl) * 1<bytes>)) (vl * 1<bytes>)
                found <- vl
            pos <- pos + (2 + kl + vl) * 1<bytes>
            i <- i + 1
        found

    let updateAttr ino key len value size remove =
        let count = loadAttrs ino
        if count < 0 || len < 1 || len > 255 || size < 0 || size > 255 then 0
        else
            kZero scratch2 512<bytes>
            kWr32 scratch2 0<bytes> xatrMagic
            let mutable pos = 8<bytes>
            let mutable dst = 8<bytes>
            let mutable kept = 0
            for i = 0 to count - 1 do
                let kl = kRd8 scratch pos
                let n = (2 + kl + kRd8 scratch (pos + 1<bytes>)) * 1<bytes>
                if kl <> len || not (attrMatches pos key len) then
                    kCopy (kAdd scratch2 dst) (kAdd scratch pos) n
                    dst <- dst + n
                    kept <- kept + 1
                pos <- pos + n
            if remove && kept = count then 1
            elif not remove && dst + (2 + len + size) * 1<bytes> > 512<bytes> then 0
            else
                if not remove then
                    kWr8 scratch2 dst len
                    kWr8 scratch2 (dst + 1<bytes>) size
                    kCopy (kAdd scratch2 (dst + 2<bytes>)) key (len * 1<bytes>)
                    kCopy (kAdd scratch2 (dst + (2 + len) * 1<bytes>)) value (size * 1<bytes>)
                    kept <- kept + 1
                jfsTxnBegin ()
                let old = kRd32 inoBuf 88<bytes>
                if kept = 0 then
                    jfsBlockFree old
                    kWr32 inoBuf 88<bytes> 0
                else
                    let block = if old = 0 then jfsBlockAlloc () else old
                    if block <= 0 then txnFailed <- true
                    else
                        kWr32 inoBuf 88<bytes> block
                        kWr32 scratch2 4<bytes> kept
                        jfsTxnAddBlock (jfsDataStart + block) scratch2
                if commitFile ino false then 1 else 0

    let jfsListxattr ino buf =
        let count = loadAttrs ino
        if count > 0 then kCopy buf (kAdd scratch 8<bytes>) 504<bytes>
        count

    // A provisioned root has only flat regular files. Validate the complete
    // allocation graph before allowing writes: an unallocated or aliased
    // block must not be mistaken for free space by copy-on-write.
    let rootValid () =
        let seenInodes = txnPages
        let seenBlocks = kAdd txnPages 512<bytes>
        kZero seenInodes ((1 + jfsBlockBmpSecs) * 512<bytes>)
        bmpSet seenInodes 0
        bmpSet seenInodes 1
        let mutable blocks = 0
        let mutable files = 0
        let mutable valid = true
        let visit b =
            if b < 0 || b >= fsDataSectors || bmpTest blockBmp b = 0 || bmpTest seenBlocks b = 1 then valid <- false
            else
                bmpSet seenBlocks b
                blocks <- blocks + 1
        let dir = kAdd leaf 2048<bytes>
        if jfsInodeRead 1 inoBuf <> 1 || kRd16 inoBuf 0<bytes> <> jfsTypeDir then false
        else
            let count = kRd32 inoBuf 12<bytes>
            if count < 1 || count > 12 + 128 || kRd32 inoBuf 32<bytes> <> 0 then valid <- false
            if count > 12 then visit (kRd32 inoBuf 80<bytes>)
            let mutable i = 0
            while valid && i < count do
                let sec = jfsGetBlock 1 i
                visit (sec - jfsDataStart)
                if valid then kWr32 dir (i * 4<bytes>) sec
                i <- i + 1
            i <- 0
            while valid && i < count do
                if secRead (blockAt dir i) scratch <> 1 then valid <- false
                let mutable j = 0
                while valid && j < jfsDirEntsPerSec do
                    let e = kAdd scratch (j * jfsDirEntSize * 1<bytes>)
                    let ino = kRd32 e 0<bytes>
                    let size = kRd16 e 6<bytes>
                    if i = 0 && j < 2 then
                        valid <- ino = 1 && kRd16 e 4<bytes> = jfsTypeDir && size = j + 1 &&
                                 kRd8 e 8<bytes> = 46 && (j = 0 || kRd8 e 9<bytes> = 46)
                    elif ino <> 0 then
                        valid <- ino >= 2 && ino < jfsMaxInodes && kRd16 e 4<bytes> = jfsTypeFile &&
                                 size > 0 && size <= 56 && bmpTest inodeBmp ino = 1 && bmpTest seenInodes ino = 0
                        if valid then
                            bmpSet seenInodes ino
                            files <- files + 1
                            valid <- loadFile ino >= 0 && walkFile inoBuf false (fun b -> visit b; valid) noTransfer
                    j <- j + 1
                i <- i + 1
            valid && files + 2 + sbFreeInodes = jfsMaxInodes && blocks + sbFreeBlocks = fsDataSectors

    // Wait for the block driver: it sends our partition (index + 1)
    let pv = sync (Recv partRing) 0
    if pv > 0 then
        let pi = pv - 1
        rootDisk <- partKind pi = PART_ROOT_JFS
        if not rootDisk || (rootEnvEnabled && partWritable pi = 1) then bdh <- bdevOpen pi
        let spb = bdevBlockSize (partDev pi) / 512
        let blocks = partLen64 pi
        let maxSectors = jfsDataStart + jfsBlockBmpSecs * 512 * 8
        if spb > 0 then
            // Cap before multiplying, so even very large devices cannot overflow.
            if blocks >= (int64 maxSectors + int64 spb - 1L) / int64 spb then
                fsTotalSectors <- maxSectors
            else
                fsTotalSectors <- int (blocks * int64 spb)
            if fsTotalSectors > jfsDataStart then
                fsDataSectors <- fsTotalSectors - jfsDataStart
    putS "[JFS] blk ready h="
    putx bdh
    nl ()

    // Only legacy scratch media may be formatted when blank. Environment
    // media must have been explicitly provisioned; never try mkfs on failure.
    let mountable =
        if fsDataSectors = 0 || jfsDiskIsOurs secRead scratch = 0 then false
        elif kRd32 scratch 0<bytes> = jfsMagic then true
        else not rootDisk && jfsMkfs () = 1
    if not mountable || jfsMount () = 0 || (rootDisk && not (rootValid ())) || not (markMounted ()) then
        putS "[JFS] "
        putS tag
        putS " mount FAIL\n"
        bdevClose bdh
        ringTryWriteWake fsRespRing 0 |> ignore
    else
    putS "[JFS] mount OK\n"

    let readBuf = kAdd jfsMem (18 * pageBytes) // ring handles have been consumed

    let replyStatus m status =
        msgWriteI32 m 0 status
        fsSendReply fsRespRing m

    let getFile m name n =
        let struct (ino, _, _) = findEntry 1 name n
        if ino = 0 then replyStatus m FS_ABSENT
        else
            let len = loadFile ino
            let h = if len < 0 then 0 else bufAlloc (max 1 len)
            if h = 0 || not (transferFile false h len) then
                if h <> 0 then bufRelease h
                replyStatus m 0
            else
                bufSetLen h len
                msgWriteI32 m 0 1
                msgWriteI32 m 4 len
                msgWriteI32 m 8 h
                if fsTrySendBufMsg fsRespRing m h <> 1 then
                    bufRelease h
                    replyStatus m 0

    // FS_READ: whole sectors DMA into a fresh buf. Grant it to the requester.
    let jfsReadBuf (ino: int) (offset: int) (len: int) =
        let size =
            if len < 0 || offset < 0 || offset > 0x7FFFFFFF - len || jfsInodeRead ino inoBuf = 0 then -1
            else kRd32 inoBuf 8<bytes>
        let count = if size < 0 || size > jfsPutLimit then -1 else min len (max 0 (size - offset))
        let h = if count < 0 then 0 else bufAlloc count
        let n = if h = 0 then -1 else jfsRead ino offset h count
        if n < 0 then
            if h <> 0 then bufRelease h
            fsSendReadReply fsRespRing 0 0
        else
            bufSetLen h n
            fsSendReadReply fsRespRing h n

    // Addressable sectors: 12 direct, 128 single-indirect, 128*128 double-indirect.
    let writeRangeValid (offset: int) (len: int) =
        offset >= 0 && offset <= jfsPutLimit - len

    // FS_WRITE handle mode: take the granted buf and write each contiguous
    // span, advancing the file offset by the bytes actually written.
    let jfsWriteBuf (ino: int) (offset: int) (h: int) (len: int) =
        if h = 0 || bufTake h <> 1 then -1
        else
            let mutable written = -1
            if len <= bufLen h && writeRangeValid offset len then
                let mutable off = 0
                let mutable ok = true
                while ok && off < len do
                    let n = min (bufSpan h off) (len - off)
                    let src = if n > 0 then bufAtPtr h off n else kptrNull
                    if kIsNull src then ok <- false
                    else
                        let w = jfsWrite ino (offset + off) src n
                        if w > 0 then off <- off + w
                        ok <- w = n
                written <- if ok || off > 0 then off else -1
            bufRelease h
            written

    // Publish the request reader before notifying VFS of readiness.
    bufCapStrict ()
    ringSetReader fsReqRing
    let _ = ringTryWriteWake fsRespRing 1
    ()

    // IPC dispatch loop
    putS "[JFS] dispatch loop\n"
    let mutable jfsRunning = 1
    while jfsRunning = 1 do
        let reqMsg = sync (Recv fsReqRing) 0
        if reqMsg > 0 then
            let op = msgReadI32 reqMsg 0
            if op = FS_PUT || op = FS_GET then
                let size = msgSize reqMsg
                let n = if size >= 12 then msgReadI32 reqMsg 8 else 0
                let header = if op = FS_PUT then 16 else 12
                let valid = rootDisk && not needsRecovery && n > 0 && n <= 56 && size = header + n
                if op = FS_PUT then
                    let h = if size >= 16 then msgReadI32 reqMsg 12 else 0
                    let held = h <> 0 && bufTakeGrant h = 1
                    let ok = valid && held && bufRefs h = 1 && putFile (msgAtK reqMsg header n) n h
                    if held then bufRelease h
                    replyStatus reqMsg (if ok then 1 else 0)
                elif valid then getFile reqMsg (msgAtK reqMsg header n) n
                else replyStatus reqMsg 0
            elif rootDisk then replyStatus reqMsg 0
            elif op = FS_PUT_AT then
                // FS_PUT_AT: [op][dirIno][nameLen][handle][name...] -> [status]
                // Whole-file atomic replace/create within a subdirectory (non-root JFS).
                let size = msgSize reqMsg
                let dirIno = if size >= 16 then msgReadI32 reqMsg 4 else 0
                let n = if size >= 16 then msgReadI32 reqMsg 8 else 0
                let h = if size >= 16 then msgReadI32 reqMsg 12 else 0
                let held = h <> 0 && bufTakeGrant h = 1
                let valid =
                    not needsRecovery && dirIno >= 1 && dirIno < jfsMaxInodes &&
                    n > 0 && n <= 56 && size = 16 + n
                let ok = valid && held && bufRefs h = 1 && putFileAt dirIno (msgAtK reqMsg 16 n) n h
                if held then bufRelease h
                replyStatus reqMsg (if ok then 1 else 0)
            elif op = 1 then
                // FS_LOOKUP: [op][dirIno][nameLen][name...]
                let dirIno = msgReadI32 reqMsg 4
                let nameLen = msgReadI32 reqMsg 8
                let nameAddr = kAdd (msgPayloadK reqMsg) ((12) * 1<bytes>)
                let ino = jfsDirLookup dirIno nameAddr nameLen
                let resp = msgAlloc 8
                if resp > 0 then
                    msgWriteI32 resp 0 (if ino >= 0 then 1 else 0)
                    msgWriteI32 resp 4 (if ino >= 0 then ino else 0)
                    let _ = ringTryWriteWake fsRespRing resp
                    ()
                msgRelease reqMsg
            else if op = 2 then
                // FS_READ: [op][ino][offset][len] -> [status][n][bufHandle]
                jfsReadBuf (msgReadI32 reqMsg 4) (msgReadI32 reqMsg 8) (msgReadI32 reqMsg 12)
                msgRelease reqMsg
            else if op = 3 then
                // FS_WRITE: [op][ino][offset][len][data...] or
                // [op][ino][offset][len|FS_HANDLE_MODE][handle].
                let size = msgSize reqMsg
                let written =
                    if size < 16 then -1
                    else
                        let ino = msgReadI32 reqMsg 4
                        let offset = msgReadI32 reqMsg 8
                        let flags = msgReadI32 reqMsg 12
                        let len = flags &&& (FS_HANDLE_MODE - 1)
                        if flags &&& FS_HANDLE_MODE <> 0 then
                            if size < 20 then -1
                            else jfsWriteBuf ino offset (msgReadI32 reqMsg 16) len
                        elif flags < 0 || len > size - 16 || not (writeRangeValid offset len) then -1
                        else jfsWrite ino offset (msgAtK reqMsg 16 len) len
                let resp = msgAlloc 8
                if resp > 0 then
                    msgWriteI32 resp 0 (if written >= 0 then 1 else 0)
                    msgWriteI32 resp 4 (if written >= 0 then written else 0)
                    fsSendReply fsRespRing resp
                msgRelease reqMsg
            else if op = 4 then
                // FS_CREATE: [op][dirIno][nameLen][type][name...]
                let dirIno = msgReadI32 reqMsg 4
                let nameLen = msgReadI32 reqMsg 8
                let typ = msgReadI32 reqMsg 12
                let nameAddr = kAdd (msgPayloadK reqMsg) ((16) * 1<bytes>)
                let ino = jfsCreate dirIno nameAddr nameLen typ
                let resp = msgAlloc 8
                if resp > 0 then
                    msgWriteI32 resp 0 (if ino >= 0 then 1 else 0)
                    msgWriteI32 resp 4 (if ino >= 0 then ino else 0)
                    let _ = ringTryWriteWake fsRespRing resp
                    ()
                msgRelease reqMsg
            else if op = 5 then
                // FS_DELETE: [op][dirIno][nameLen][name...]
                let dirIno = msgReadI32 reqMsg 4
                let nameLen = msgReadI32 reqMsg 8
                let nameAddr = kAdd (msgPayloadK reqMsg) ((12) * 1<bytes>)
                let res = jfsUnlink dirIno nameAddr nameLen false
                let resp = msgAlloc 4
                if resp > 0 then
                    msgWriteI32 resp 0 (if res > 0 then 1 else 0)
                    let _ = ringTryWriteWake fsRespRing resp
                    ()
                msgRelease reqMsg
            else if op = 6 then
                // FS_MKDIR: [op][dirIno][nameLen][name...]
                let dirIno = msgReadI32 reqMsg 4
                let nameLen = msgReadI32 reqMsg 8
                let nameAddr = kAdd (msgPayloadK reqMsg) ((12) * 1<bytes>)
                let ino = jfsCreate dirIno nameAddr nameLen jfsTypeDir
                let resp = msgAlloc 8
                if resp > 0 then
                    msgWriteI32 resp 0 (if ino >= 0 then 1 else 0)
                    msgWriteI32 resp 4 (if ino >= 0 then ino else 0)
                    let _ = ringTryWriteWake fsRespRing resp
                    ()
                msgRelease reqMsg
            else if op = 7 then
                // FS_RMDIR: [op][dirIno][nameLen][name...]
                let dirIno = msgReadI32 reqMsg 4
                let nameLen = msgReadI32 reqMsg 8
                let nameAddr = kAdd (msgPayloadK reqMsg) ((12) * 1<bytes>)
                let res = jfsUnlink dirIno nameAddr nameLen true
                let resp = msgAlloc 4
                if resp > 0 then
                    msgWriteI32 resp 0 (if res > 0 then 1 else 0)
                    let _ = ringTryWriteWake fsRespRing resp
                    ()
                msgRelease reqMsg
            else if op = 8 then
                // FS_LIST: [op][dirIno]
                let dirIno = msgReadI32 reqMsg 4
                kZero readBuf (4096 * 1<bytes>)
                let entCount = jfsDirFold dirIno 0 (fun acc ent ->
                    let eIno = kRd32 ent 0<bytes>
                    let eType = kRd16 ent ((4) * 1<bytes>)
                    let eLen = kRd16 ent ((6) * 1<bytes>) &&& 0xFFFF
                    let off = acc * 64
                    if off + 64 <= 4096 then
                        kWr32 readBuf ((off) * 1<bytes>) eIno
                        kWr16 readBuf ((off + 4) * 1<bytes>) eType
                        kWr16 readBuf ((off + 6) * 1<bytes>) eLen
                        let mutable ni = 0
                        while ni < eLen && ni < 56 do
                            kWr8 readBuf ((off + 8 + ni) * 1<bytes>) (kRd8 ent ((8 + ni) * 1<bytes>))
                            ni <- ni + 1
                        acc + 1
                    else acc
                )
                let resp = msgAlloc (8 + max 0 entCount * 64)
                if resp > 0 then
                    msgWriteI32 resp 0 (if entCount >= 0 then 1 else 0)
                    msgWriteI32 resp 4 (max 0 entCount)
                    let rp = kAdd (msgPayloadK resp) ((8) * 1<bytes>)
                    let mutable i = 0
                    while i < entCount * 64 do
                        kWr8 rp ((i) * 1<bytes>) (kRd8 readBuf ((i) * 1<bytes>))
                        i <- i + 1
                    let _ = ringTryWriteWake fsRespRing resp
                    ()
                msgRelease reqMsg
            else if op = 9 then
                // FS_STAT: [op][ino]
                let ino = msgReadI32 reqMsg 4
                let sok = jfsInodeRead ino inoBuf
                let resp = msgAlloc 12
                if resp > 0 then
                    if sok = 1 then
                        msgWriteI32 resp 0 1
                        msgWriteI32 resp 4 (kRd16 inoBuf 0<bytes>)
                        msgWriteI32 resp 8 (kRd32 inoBuf ((8) * 1<bytes>))
                    else
                        msgWriteI32 resp 0 0
                        msgWriteI32 resp 4 0
                        msgWriteI32 resp 8 0
                    let _ = ringTryWriteWake fsRespRing resp
                    ()
                msgRelease reqMsg
            else if op = 10 then
                // FS_GETXATTR: [op][ino][keyLen][key...]
                let ino = msgReadI32 reqMsg 4
                let keyLen = msgReadI32 reqMsg 8
                let keyAddr = kAdd (msgPayloadK reqMsg) ((12) * 1<bytes>)
                kZero readBuf (256 * 1<bytes>)
                let valLen = jfsGetxattr ino keyAddr keyLen readBuf
                let vl = if valLen > 0 then valLen else 0
                let resp = msgAlloc (8 + vl)
                if resp > 0 then
                    msgWriteI32 resp 0 (if valLen >= 0 then 1 else 0)
                    msgWriteI32 resp 4 (if valLen >= 0 then valLen else 0)
                    let rp = kAdd (msgPayloadK resp) ((8) * 1<bytes>)
                    let mutable i = 0
                    while i < vl do
                        kWr8 rp ((i) * 1<bytes>) (kRd8 readBuf ((i) * 1<bytes>))
                        i <- i + 1
                    let _ = ringTryWriteWake fsRespRing resp
                    ()
                msgRelease reqMsg
            else if op = 11 then
                // FS_SETXATTR: [op][ino][keyLen][valLen][key...][val...]
                let ino = msgReadI32 reqMsg 4
                let keyLen = msgReadI32 reqMsg 8
                let valLen = msgReadI32 reqMsg 12
                let keyAddr = kAdd (msgPayloadK reqMsg) ((16) * 1<bytes>)
                let valAddr = kAdd (msgPayloadK reqMsg) ((16 + keyLen) * 1<bytes>)
                let status = updateAttr ino keyAddr keyLen valAddr valLen false
                let resp = msgAlloc 4
                if resp > 0 then
                    msgWriteI32 resp 0 status
                    let _ = ringTryWriteWake fsRespRing resp
                    ()
                msgRelease reqMsg
            else if op = 12 then
                // FS_REMOVEXATTR: [op][ino][keyLen][key...]
                let ino = msgReadI32 reqMsg 4
                let keyLen = msgReadI32 reqMsg 8
                let keyAddr = kAdd (msgPayloadK reqMsg) ((12) * 1<bytes>)
                let status = updateAttr ino keyAddr keyLen kptrNull 0 true
                let resp = msgAlloc 4
                if resp > 0 then
                    msgWriteI32 resp 0 status
                    let _ = ringTryWriteWake fsRespRing resp
                    ()
                msgRelease reqMsg
            else if op = 13 then
                // FS_LISTXATTR: [op][ino]
                let ino = msgReadI32 reqMsg 4
                kZero readBuf (512 * 1<bytes>)
                let count = jfsListxattr ino readBuf
                // Calculate total size of entries
                let mutable totalSz = 0
                let mutable pos = 0
                let mutable ci = 0
                let cnt = if count > 0 then count else 0
                while ci < cnt do
                    let kl = kRd8 readBuf ((pos) * 1<bytes>)
                    let vl = kRd8 readBuf ((pos + 1) * 1<bytes>)
                    totalSz <- totalSz + 2 + kl + vl
                    pos <- pos + 2 + kl + vl
                    ci <- ci + 1
                let resp = msgAlloc (8 + totalSz)
                if resp > 0 then
                    msgWriteI32 resp 0 (if count >= 0 then 1 else 0)
                    msgWriteI32 resp 4 cnt
                    let rp = kAdd (msgPayloadK resp) ((8) * 1<bytes>)
                    let mutable i = 0
                    while i < totalSz do
                        kWr8 rp ((i) * 1<bytes>) (kRd8 readBuf ((i) * 1<bytes>))
                        i <- i + 1
                    let _ = ringTryWriteWake fsRespRing resp
                    ()
                msgRelease reqMsg
            else
                // Unknown op
                let resp = msgAlloc 4
                if resp > 0 then
                    msgWriteI32 resp 0 0
                    let _ = ringTryWriteWake fsRespRing resp
                    ()
                msgRelease reqMsg
        () // end while iteration

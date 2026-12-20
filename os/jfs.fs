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
//   page 16:  pathBuf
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

let mutable jfsCopied = 0   // bytes JFS copied on the read path (partial sectors only)

[<Literal>]
let FS_HANDLE_MODE = 0x40000000

// Private whole-file protocol. Both use the root mount, never a client inode.
// GET [op, mount, nameLen, name...] -> FS_READ reply or [FS_ABSENT].
// PUT [op, mount, nameLen, handle, name...] -> [committed].
let FS_PUT = 15
let FS_GET = 16
let FS_ABSENT = 2
let jfsPutLimit = 65536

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
        putS "[JFS] mkfs: writing sb\n"
        let mutable ok = secWrite jfsSbSec scratch
        putS "[JFS] mkfs: sb done\n"
        if ok = 0 then putS "[JFS] mkfs: sb write fail\n"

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
        // Sectors 1-8 are all zeros (disk pre-zeroed)
        kZero scratch (512 * 1<bytes>)
        kWr8 scratch 0<bytes> 1  // bit 0
        ok <- (secWrite jfsBlockBmpStart scratch) &&& ok

        // Inode table: only write sector 0 (contains root inode at offset 128)
        // Remaining sectors are all zeros (disk pre-zeroed)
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
        ok <- (secWrite jfsDataStart scratch) &&& ok
        ok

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

    // Flush bitmaps to disk
    let flushInodeBmp () = secWrite jfsInodeBmpStart inodeBmp
    let flushBlockBmp () =
        let mutable si = 0
        let mutable ok = 1
        while si < jfsBlockBmpSecs do
            ok <- secWrite (jfsBlockBmpStart + si) (kAdd blockBmp (si * 512<bytes>))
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

    let jfsBlockAlloc () = jfsBlockAllocFrom 0

    let jfsBlockFree (blk: int) =
        bmpClear blockBmp blk
        dirtyBlockMaps <- dirtyBlockMaps ||| (1 <<< (blk / 4096))
        sbFreeBlocks <- sbFreeBlocks + 1

    // Inode sector and offset
    let inodeSec (ino: int) = jfsInodeTblStart + ino / 4
    let inodeOff (ino: int) = (jfsMod ino 4) * jfsInodeSize

    // Read inode into buf (128 bytes at buf)
    let jfsInodeRead (ino: int) (buf: KPtr) =
        let ok = secRead (inodeSec ino) scratch2
        if ok = 1 then
            let off = inodeOff ino
            let mutable i = 0
            while i < jfsInodeSize do
                kWr64 buf ((i) * 1<bytes>) (kRd64 scratch2 ((off + i) * 1<bytes>))
                i <- i + 8
            1
        else 0

    // Write inode from buf (128 bytes at buf) to disk
    let jfsInodeWriteDirect (ino: int) (buf: KPtr) =
        let sec = inodeSec ino
        let ok = secRead sec scratch2
        if ok = 1 then
            let off = inodeOff ino
            let mutable i = 0
            while i < jfsInodeSize do
                kWr64 scratch2 ((off + i) * 1<bytes>) (kRd64 buf ((i) * 1<bytes>))
                i <- i + 8
            secWrite sec scratch2
        else 0

    // ---------------------------------------------------------------
    // Phase 3: Journal
    // ---------------------------------------------------------------

    let jfsTxnBegin () =
        txnCount <- 0
        dirtyBlockMaps <- 0

    // Add a dirty metadata sector to the transaction
    // Copies 512 bytes from src into txn data area
    let jfsTxnAddBlock (sector: int) (src: KPtr) =
        if txnCount < 64 then
            // Store target sector
            kWr32 txnBuf ((txnCount * 8) * 1<bytes>) sector
            // Copy data into txnPages
            let dst = kAdd txnPages ((txnCount * 512) * 1<bytes>)
            let mutable i = 0
            while i < 512 do
                kWr64 dst ((i) * 1<bytes>) (kRd64 src ((i) * 1<bytes>))
                i <- i + 8
            txnCount <- txnCount + 1

    // Stage without writing the inode's home sector first. A new file can
    // share an inode sector with the directory being extended in this txn.
    let stageInode (ino: int) (src: KPtr) =
        let sec = inodeSec ino
        let mutable i = 0
        while i < txnCount && kRd32 txnBuf (i * 8<bytes>) <> sec do i <- i + 1
        if i = txnCount && secRead sec scratch2 = 1 then jfsTxnAddBlock sec scratch2
        if i = txnCount then false
        else
            kCopy (kAdd txnPages ((i * 512 + inodeOff ino) * 1<bytes>)) src (jfsInodeSize * 1<bytes>)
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
        ok <- secWrite jfsJournalSuper scratch
        if ok = 1 then txnCount <- 0
        ok

    // Journal replay at mount time
    let jfsJournalReplay () =
        let ok = secRead jfsJournalSuper scratch
        if ok = 0 then 0
        else
        let magic = kRd32 scratch 0<bytes>
        if magic <> jlogMagic then (if rootDisk then 0 else 1)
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
            if cnt <= 0 || cnt > 64 ||
               (rootDisk && (dseq <> seq || jfsMod (pos + cnt + 2) jfsJournalSecs <> h)) then ok2 <- 0
            // Read data blocks into txnPages
            let mutable di = 0
            let mutable rok = 1
            while di < cnt && rok = 1 && ok2 = 1 do
                rok <- secRead (jfsJournalStart + jfsMod (pos + 1 + di) jfsJournalSecs) (kAdd txnPages (di * 512<bytes>))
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
                if tgt < 0 || tgt >= fsTotalSectors || (tgt > 0 && tgt < jfsInodeBmpStart) ||
                   secWrite tgt (kAdd txnPages (di * 512<bytes>)) = 0 then ok2 <- 0
                di <- di + 1
            pos <- jfsMod (pos + 2 + cnt) jfsJournalSecs
        if ok2 = 0 || bdevFlush bdh <> 0 then 0
        else
        // Reset journal
        jfsTail <- jfsHead
        kZero scratch (512 * 1<bytes>)
        kWr32 scratch 0<bytes> jlogMagic
        kWr32 scratch ((4) * 1<bytes>) jfsHead
        kWr32 scratch ((8) * 1<bytes>) jfsHead  // tail = head
        kWr32 scratch ((12) * 1<bytes>) jfsSeq
        kWr32 scratch ((16) * 1<bytes>) 0  // clean
        secWrite jfsJournalSuper scratch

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
        if magic <> jfsMagic || (rootDisk &&
            (kRd32 scratch 4<bytes> <> jfsVersion || kRd32 scratch 8<bytes> <> fsTotalSectors ||
             kRd32 scratch 12<bytes> <> jfsInodeBmpStart || kRd32 scratch 16<bytes> <> jfsBlockBmpStart ||
             kRd32 scratch 20<bytes> <> jfsBlockBmpSecs || kRd32 scratch 24<bytes> <> jfsInodeTblStart ||
             kRd32 scratch 28<bytes> <> jfsInodeTblSecs || kRd32 scratch 32<bytes> <> jfsDataStart ||
             kRd32 scratch 36<bytes> <> fsDataSectors || kRd32 scratch 40<bytes> <> jfsJournalStart ||
             kRd32 scratch 44<bytes> <> jfsJournalSecs || kRd32 scratch 48<bytes> <> jfsMaxInodes ||
             kRd32 scratch 60<bytes> <> 1 || kRd32 scratch 64<bytes> <> 512)) then
            putS "[JFS] mount: invalid superblock\n"
            0
        else
        let diskDataSectors = kRd32 scratch ((36) * 1<bytes>)
        if diskDataSectors < fsDataSectors then
            fsDataSectors <- diskDataSectors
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
        if bok = 0 || bmpTest inodeBmp 1 = 0 || bmpTest blockBmp 0 = 0 || secRead jfsSbSec scratch = 0 then
            putS "[JFS] mount: load bmp/sb fail\n"
            0
        else
        sbFreeInodes <- kRd32 scratch 52<bytes>
        sbFreeBlocks <- kRd32 scratch 56<bytes>
        sbMountCount <- kRd32 scratch 68<bytes> + 1
        1

    let markMounted () =
        if rootDisk && secRead jfsSbSec scratch = 0 then false
        else
            kWr32 scratch 68<bytes> sbMountCount
            kWr32 scratch 72<bytes> 1  // state = dirty
            secWrite jfsSbSec scratch = 1 && (not rootDisk || bdevFlush bdh = 0)

    // ---------------------------------------------------------------
    // Phase 4: Directories
    // ---------------------------------------------------------------

    // Inode buffer for directory operations (128 bytes) — pre-allocated page 15
    let inoBuf = kAdd jfsMem ((15 * 4096) * 1<bytes>)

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

    // Get the absolute sector for logical block N of an inode (read from inoBuf)
    // Returns absolute sector number or -1
    let jfsGetBlock (ino: int) (logBlk: int) =
        if logBlk < 12 then
            // Block zero belongs to the root directory; elsewhere zero means absent.
            let blk = kRd32 inoBuf ((32 + logBlk * 4) * 1<bytes>)
            if blk = 0 && ino = 1 && logBlk = 0 then jfsDataStart
            elif blk = 0 then -1
            else jfsDataStart + blk
        else if logBlk < 12 + 128 then
            // Single indirect
            let indBlk = kRd32 inoBuf ((80) * 1<bytes>)
            if indBlk = 0 then -1
            else
                let ioff = logBlk - 12
                let ok = secRead (jfsDataStart + indBlk) scratch2
                if ok = 0 then -1
                else
                    let blk = kRd32 scratch2 ((ioff * 4) * 1<bytes>)
                    if blk = 0 then -1
                    else jfsDataStart + blk
        else
            // Double indirect
            let dblBlk = kRd32 inoBuf ((84) * 1<bytes>)
            if dblBlk = 0 then -1
            else
                let rem = logBlk - 12 - 128
                let l1 = rem / 128
                let l2 = jfsMod rem 128
                let ok = secRead (jfsDataStart + dblBlk) scratch2
                if ok = 0 then -1
                else
                    let indBlk = kRd32 scratch2 ((l1 * 4) * 1<bytes>)
                    if indBlk = 0 then -1
                    else
                        let ok2 = secRead (jfsDataStart + indBlk) scratch2
                        if ok2 = 0 then -1
                        else
                            let blk = kRd32 scratch2 ((l2 * 4) * 1<bytes>)
                            if blk = 0 then -1
                            else jfsDataStart + blk

    // Set logical block N in inode to point to data block blkIdx
    // Allocates indirect blocks as needed. inoBuf must be loaded.
    // Returns 1 on success, 0 on failure
    let jfsSetBlock (logBlk: int) (blkIdx: int) =
        if logBlk < 12 then
            kWr32 inoBuf ((32 + logBlk * 4) * 1<bytes>) blkIdx
            1
        else if logBlk < 12 + 128 then
            let mutable indBlk = kRd32 inoBuf ((80) * 1<bytes>)
            if indBlk = 0 then
                // Allocate indirect block
                indBlk <- jfsBlockAlloc ()
                if indBlk < 0 then 0
                else
                    kWr32 inoBuf ((80) * 1<bytes>) indBlk
                    kZero scratch2 512<bytes>
                    kWr32 scratch2 ((logBlk - 12) * 4<bytes>) blkIdx
                    secWrite (jfsDataStart + indBlk) scratch2
            else
                let ioff = logBlk - 12
                let ok = secRead (jfsDataStart + indBlk) scratch2
                if ok = 0 then 0
                else
                    kWr32 scratch2 ((ioff * 4) * 1<bytes>) blkIdx
                    secWrite (jfsDataStart + indBlk) scratch2
        else
            // Double indirect - allocate as needed
            let mutable dblBlk = kRd32 inoBuf ((84) * 1<bytes>)
            if dblBlk = 0 then
                dblBlk <- jfsBlockAlloc ()
                if dblBlk < 0 then 0
                else
                    kWr32 inoBuf ((84) * 1<bytes>) dblBlk
                    kZero scratch2 (512 * 1<bytes>)
                    let _ = secWrite (jfsDataStart + dblBlk) scratch2
                    let rem = logBlk - 12 - 128
                    let l1 = rem / 128
                    let l2 = jfsMod rem 128
                    let ok = secRead (jfsDataStart + dblBlk) scratch2
                    if ok = 0 then 0
                    else
                        let mutable indBlk = kRd32 scratch2 ((l1 * 4) * 1<bytes>)
                        if indBlk = 0 then
                            indBlk <- jfsBlockAlloc ()
                            if indBlk < 0 then 0
                            else
                                kWr32 scratch2 ((l1 * 4) * 1<bytes>) indBlk
                                let _ = secWrite (jfsDataStart + dblBlk) scratch2
                                kZero scratch2 (512 * 1<bytes>)
                                let _ = secWrite (jfsDataStart + indBlk) scratch2
                                let ok2 = secRead (jfsDataStart + indBlk) scratch2
                                if ok2 = 0 then 0
                                else
                                    kWr32 scratch2 ((l2 * 4) * 1<bytes>) blkIdx
                                    secWrite (jfsDataStart + indBlk) scratch2
                        else
                            let ok2 = secRead (jfsDataStart + indBlk) scratch2
                            if ok2 = 0 then 0
                            else
                                kWr32 scratch2 ((l2 * 4) * 1<bytes>) blkIdx
                                secWrite (jfsDataStart + indBlk) scratch2
            else
                let rem = logBlk - 12 - 128
                let l1 = rem / 128
                let l2 = jfsMod rem 128
                let ok = secRead (jfsDataStart + dblBlk) scratch2
                if ok = 0 then 0
                else
                    let mutable indBlk = kRd32 scratch2 ((l1 * 4) * 1<bytes>)
                    if indBlk = 0 then
                        indBlk <- jfsBlockAlloc ()
                        if indBlk < 0 then 0
                        else
                            kWr32 scratch2 ((l1 * 4) * 1<bytes>) indBlk
                            let _ = secWrite (jfsDataStart + dblBlk) scratch2
                            kZero scratch2 (512 * 1<bytes>)
                            let _ = secWrite (jfsDataStart + indBlk) scratch2
                            let ok2 = secRead (jfsDataStart + indBlk) scratch2
                            if ok2 = 0 then 0
                            else
                                kWr32 scratch2 ((l2 * 4) * 1<bytes>) blkIdx
                                secWrite (jfsDataStart + indBlk) scratch2
                    else
                        let ok2 = secRead (jfsDataStart + indBlk) scratch2
                        if ok2 = 0 then 0
                        else
                            kWr32 scratch2 ((l2 * 4) * 1<bytes>) blkIdx
                            secWrite (jfsDataStart + indBlk) scratch2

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
                    elif nameEq nameAddr nameLen ent = 1 then found <- ino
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
            ok <- block > 0 && (not rootDisk || count < 12 + 128) &&
                  count < 12 + 128 + 128 * 128 && jfsSetBlock count block = 1
            if ok then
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

    // Remove a directory entry by name
    let jfsDirRemove (dirIno: int) (nameAddr: KPtr) (nameLen: int) =
        let ok = jfsInodeRead dirIno inoBuf
        if ok = 0 then 0
        else
        let nBlocks = kRd32 inoBuf ((12) * 1<bytes>)
        let mutable bi = 0
        let mutable removed = 0
        while bi < nBlocks && removed = 0 do
            let sec = jfsGetBlock dirIno bi
            if sec >= 0 then
                let rok = secRead sec scratch
                if rok = 1 then
                    let mutable ei = 0
                    while ei < jfsDirEntsPerSec && removed = 0 do
                        let ent = kAdd scratch ((ei * jfsDirEntSize) * 1<bytes>)
                        let eIno = kRd32 ent 0<bytes>
                        if eIno > 0 then
                            if nameEq nameAddr nameLen ent = 1 then
                                // Zero the inode field to mark deleted
                                kWr32 ent 0<bytes> 0
                                jfsTxnBegin ()
                                jfsTxnAddBlock sec scratch
                                let _ = jfsTxnCommit ()
                                removed <- 1
                        ei <- ei + 1
            bi <- bi + 1
        removed

    // Fold over directory entries: f(acc, entryAddr) -> acc
    // entryAddr points into scratch buffer: inode@0, type@4, nameLen@6, name@8
    let jfsDirFold (dirIno: int) (init: int) (f: int -> KPtr -> int) =
        let ok = jfsInodeRead dirIno inoBuf
        if ok = 0 then init
        else
        let nBlocks = kRd32 inoBuf ((12) * 1<bytes>)
        let mutable bi = 0
        let mutable acc = init
        while bi < nBlocks do
            let sec = jfsGetBlock dirIno bi
            if sec >= 0 then
                let rok = secRead sec scratch
                if rok = 1 then
                    let mutable ei = 0
                    while ei < jfsDirEntsPerSec do
                        let ent = kAdd scratch ((ei * jfsDirEntSize) * 1<bytes>)
                        let eIno = kRd32 ent 0<bytes>
                        if eIno > 0 then
                            acc <- f acc ent
                        ei <- ei + 1
            bi <- bi + 1
        acc

    // ---------------------------------------------------------------
    // Phase 5: Path resolution + file I/O
    // ---------------------------------------------------------------

    // Temporary buffer for path component extraction — pre-allocated page 16
    let pathBuf = kAdd jfsMem ((16 * 4096) * 1<bytes>)

    // Lookup path like "/a/b/c" -> inode number
    // pathAddr: address of path bytes, pathLen: length
    let jfsLookupPath (pathAddr: KPtr) (pathLen: int) =
        let mutable ino = 1  // start at root
        let mutable pos = 0
        let mutable ok = 1
        // Skip leading '/'
        if pathLen > 0 && kRd8 pathAddr 0<bytes> = 47 then
            pos <- 1
        while pos < pathLen && ok = 1 do
            // Extract component until next '/' or end
            let mutable cLen = 0
            while pos + cLen < pathLen && kRd8 pathAddr ((pos + cLen) * 1<bytes>) <> 47 do
                kWr8 pathBuf ((cLen) * 1<bytes>) (kRd8 pathAddr ((pos + cLen) * 1<bytes>))
                cLen <- cLen + 1
            if cLen > 0 then
                let found = jfsDirLookup ino pathBuf cLen
                if found < 0 then ok <- 0
                else ino <- found
            pos <- pos + cLen + 1  // skip the '/' separator
        if ok = 1 then ino else -1

    // Read file data: returns bytes read
    let jfsRead (ino: int) (offset: int) (bufH: int) (len: int) =
        let buf = bufAddrPtr bufH
        if jfsInodeRead ino inoBuf = 0 then -1
        else
        let fileSize = kRd32 inoBuf ((8) * 1<bytes>)
        let mutable bytesLeft = len
        if offset + bytesLeft > fileSize then
            bytesLeft <- fileSize - offset
        if bytesLeft <= 0 then 0
        else
        let mutable pos = offset
        let mutable outOff = 0
        let mutable readOk = 1
        while bytesLeft > 0 && readOk = 1 do
            let logBlk = pos / 512
            let blkOff = jfsMod pos 512
            let sec = jfsGetBlock ino logBlk
            if sec < 0 then readOk <- 0
            else
                if blkOff = 0 && bytesLeft >= 512 then
                    // whole sector: DMA straight into the caller's buffer
                    if secReadBuf sec bufH outOff = 0 then readOk <- 0
                    else
                        pos <- pos + 512
                        outOff <- outOff + 512
                        bytesLeft <- bytesLeft - 512
                else
                    // partial sector: DMA into a private temp page, copy the
                    // piece (page 17 is only this temp now: FS_READ output
                    // goes to a buf, so it no longer aliases the result)
                    let tmpBuf = kAdd jfsMem ((17 * 4096) * 1<bytes>)
                    let rrc = secRead sec tmpBuf
                    if rrc = 0 then readOk <- 0
                    else
                        let copyLen = if 512 - blkOff < bytesLeft then 512 - blkOff else bytesLeft
                        // int32-port: int addresses until jfs.fs moves to KPtr buffers
                        kCopy (kAdd buf (outOff * 1<bytes>)) (kAdd tmpBuf (blkOff * 1<bytes>)) (copyLen * 1<bytes>)
                        jfsCopied <- jfsCopied + copyLen
                        pos <- pos + copyLen
                        outOff <- outOff + copyLen
                        bytesLeft <- bytesLeft - copyLen
        if readOk = 1 then outOff else -1

    // Write file data (ordered mode: data first, then journal metadata)
    // Returns bytes written
    let jfsWrite (ino: int) (offset: int) (data: KPtr) (len: int) =
        let ok = jfsInodeRead ino inoBuf
        if ok = 0 then -1
        else
        let mutable pos = offset
        let mutable inOff = 0
        let mutable bytesLeft = len
        let mutable writeOk = 1
        while bytesLeft > 0 && writeOk = 1 do
            let logBlk = pos / 512
            let blkOff = jfsMod pos 512
            // Ensure block is allocated
            let mutable sec = jfsGetBlock ino logBlk
            if sec < 0 then
                // Allocate new block
                let nb = jfsBlockAlloc ()
                if nb < 0 then writeOk <- 0
                else
                    let _ = jfsSetBlock logBlk nb
                    sec <- jfsDataStart + nb
                    let nBlocks = kRd32 inoBuf ((12) * 1<bytes>)
                    if logBlk >= nBlocks then
                        kWr32 inoBuf ((12) * 1<bytes>) (logBlk + 1)
                    // Zero new block
                    kZero scratch (512 * 1<bytes>)
                    let _ = secWrite sec scratch
                    ()
            if writeOk = 1 then
                // Read-modify-write for partial blocks
                let copyLen = if 512 - blkOff < bytesLeft then 512 - blkOff else bytesLeft
                if blkOff > 0 || copyLen < 512 then
                    let _ = secRead sec scratch
                    ()
                else
                    kZero scratch (512 * 1<bytes>)
                let mutable ci = 0
                while ci < copyLen do
                    kWr8 scratch ((blkOff + ci) * 1<bytes>) (kRd8 data ((inOff + ci) * 1<bytes>))
                    ci <- ci + 1
                // Write data directly (ordered mode)
                let wok = secWrite sec scratch
                if wok = 0 then writeOk <- 0
                else
                    pos <- pos + copyLen
                    inOff <- inOff + copyLen
                    bytesLeft <- bytesLeft - copyLen

        if writeOk = 1 then
            // Update inode size if we extended the file
            let oldSize = kRd32 inoBuf ((8) * 1<bytes>)
            if offset + len > oldSize then
                kWr32 inoBuf ((8) * 1<bytes>) (offset + len)
            kWr64 inoBuf ((24) * 1<bytes>) (int64 (cycles ()))  // update mtime
            // Journal the inode + bitmap changes
            jfsTxnBegin ()
            let _ = jfsInodeWriteDirect ino inoBuf
            let _ = secRead (inodeSec ino) scratch2
            jfsTxnAddBlock (inodeSec ino) scratch2
            let _ = flushBlockBmp ()
            let _ = jfsTxnCommit ()
            inOff
        else -1

    // ---------------------------------------------------------------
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

    let commitFile ino created freeInodes freeBlocks =
        let staged = ino > 0 && stageInode ino inoBuf && (not rootDisk || secRead jfsSbSec scratch = 1)
        if not staged then
            // No transaction was published. Discard tentative allocations.
            sbFreeInodes <- freeInodes
            sbFreeBlocks <- freeBlocks
            if loadBitmaps () = 0 then needsRecovery <- true
            false
        else
            if rootDisk then
                kWr32 scratch 52<bytes> sbFreeInodes
                kWr32 scratch 56<bytes> sbFreeBlocks
                jfsTxnAddBlock jfsSbSec scratch
            if created then jfsTxnAddBlock jfsInodeBmpStart inodeBmp
            for i = 0 to jfsBlockBmpSecs - 1 do
                if dirtyBlockMaps &&& (1 <<< i) <> 0 then
                    jfsTxnAddBlock (jfsBlockBmpStart + i) (kAdd blockBmp (i * 512<bytes>))
            // If a commit or the final clean-log flush failed, only replay
            // can tell which version is authoritative. Do not reuse the log.
            if jfsTxnCommit () <> 1 || (rootDisk && bdevFlush bdh <> 0) then
                needsRecovery <- true
                false
            else true

    let jfsCreate (dirIno: int) (nameAddr: KPtr) (nameLen: int) (typ: int) =
        let struct (found, slot, off) = findEntry dirIno nameAddr nameLen
        if needsRecovery || found < 0 || nameLen < 1 || nameLen > 56 then -1
        elif found > 0 then
            if typ = jfsTypeFile && jfsInodeRead found inoBuf = 1 && kRd16 inoBuf 0<bytes> = typ then found
            else -1
        else
            let fi = sbFreeInodes
            let fb = sbFreeBlocks
            jfsTxnBegin ()
            let ino = startFile dirIno slot off nameAddr nameLen typ
            if commitFile ino true fi fb then ino else -1

    // Root files fit in the direct and single-indirect pointers. Page 16 is
    // otherwise used only by path parsing. Keep the old mapping live while
    // writing new blocks, so a reset before publication retains the old file.
    let oldMap = pathBuf
    let newMap = kAdd pathBuf 1024<bytes>
    let blockAt map i = kRd32 map (i * 4<bytes>)
    let validBlock block = block > 0 && block < fsDataSectors && bmpTest blockBmp block = 1

    let loadFile ino =
        if ino < 2 || jfsInodeRead ino inoBuf <> 1 || kRd16 inoBuf 0<bytes> <> jfsTypeFile then -1
        else
            let len = kRd32 inoBuf 8<bytes>
            let n = kRd32 inoBuf 12<bytes>
            let ind = kRd32 inoBuf 80<bytes>
            if len < 0 || len > jfsPutLimit || n <> (len + 511) / 512 || kRd32 inoBuf 84<bytes> <> 0 then -1
            elif n > 12 && (not (validBlock ind) || secRead (jfsDataStart + ind) (kAdd oldMap 48<bytes>) <> 1) then -1
            elif n <= 12 && ind <> 0 then -1
            else
                kCopy oldMap (kAdd inoBuf 32<bytes>) 48<bytes>
                let mutable i = 0
                while i < n && validBlock (blockAt oldMap i) do i <- i + 1
                if i = n then len else -1

    // Data buffers are page-rounded. Write zero padding in the last sector
    // and DMA each contiguous run directly rather than copying via scratch.
    let transferFile writing map h len =
        let count = (len + 511) / 512
        if writing && count * 512 > len then
            kZero (kAdd (bufAddrPtr h) (len * 1<bytes>)) ((count * 512 - len) * 1<bytes>)
        let mutable first = 0
        let mutable status = 0
        while first < count && status = 0 do
            let block = blockAt map first
            let mutable n = 1
            while first + n < count && blockAt map (first + n) = block + n do n <- n + 1
            status <-
                if writing then bdevWrite512N bdh (jfsDataStart + block) n h (first * 512)
                else bdevRead512N bdh (jfsDataStart + block) n h (first * 512)
            first <- first + n
        status = 0

    let replaceData h len =
        let count = (len + 511) / 512
        let oldCount = kRd32 inoBuf 12<bytes>
        let oldInd = kRd32 inoBuf 80<bytes>
        kZero newMap (if count > 12 then 560<bytes> else 48<bytes>)
        let mutable next = 1
        let mutable i = 0
        while i < count && next > 0 do
            let block = jfsBlockAllocFrom next
            kWr32 newMap (i * 4<bytes>) block
            next <- block + 1
            i <- i + 1
        let ind = if next > 0 && count > 12 then jfsBlockAllocFrom next else 0
        if next <= 0 || ind < 0 || not (transferFile true newMap h len) then false
        else
            if ind > 0 then jfsTxnAddBlock (jfsDataStart + ind) (kAdd newMap 48<bytes>)
            for j = 0 to oldCount - 1 do jfsBlockFree (blockAt oldMap j)
            if oldInd > 0 then jfsBlockFree oldInd
            kWr32 inoBuf 8<bytes> len
            kWr32 inoBuf 12<bytes> count
            kWr64 inoBuf 24<bytes> (int64 (cycles ()))
            kCopy (kAdd inoBuf 32<bytes>) newMap 48<bytes>
            kWr32 inoBuf 80<bytes> ind
            true

    let putFile name nameLen h =
        let len = bufLen h
        let struct (found, slot, off) = findEntry 1 name nameLen
        if found < 0 || len > jfsPutLimit || (found > 0 && loadFile found < 0) then false
        else
            let fi = sbFreeInodes
            let fb = sbFreeBlocks
            jfsTxnBegin ()
            let ino = if found > 0 then found else startFile 1 slot off name nameLen jfsTypeFile
            let staged = ino > 0 && replaceData h len
            commitFile (if staged then ino else -1) (found = 0) fi fb

    // Free all data blocks owned by an inode (inoBuf must be loaded)
    let jfsFreeBlocks (ino: int) =
        let ok = jfsInodeRead ino inoBuf
        if ok = 0 then ()
        else
        // Free direct blocks
        let mutable di = 0
        while di < 12 do
            let blk = kRd32 inoBuf ((32 + di * 4) * 1<bytes>)
            if blk > 0 then jfsBlockFree blk
            di <- di + 1
        // Free single indirect
        let indBlk = kRd32 inoBuf ((80) * 1<bytes>)
        if indBlk > 0 then
            let rok = secRead (jfsDataStart + indBlk) scratch
            if rok = 1 then
                let mutable ii = 0
                while ii < 128 do
                    let blk = kRd32 scratch ((ii * 4) * 1<bytes>)
                    if blk > 0 then jfsBlockFree blk
                    ii <- ii + 1
            jfsBlockFree indBlk
        // Free double indirect
        let dblBlk = kRd32 inoBuf ((84) * 1<bytes>)
        if dblBlk > 0 then
            let rok = secRead (jfsDataStart + dblBlk) scratch
            if rok = 1 then
                let mutable l1i = 0
                while l1i < 128 do
                    let ib = kRd32 scratch ((l1i * 4) * 1<bytes>)
                    if ib > 0 then
                        let rok2 = secRead (jfsDataStart + ib) scratch2
                        if rok2 = 1 then
                            let mutable l2i = 0
                            while l2i < 128 do
                                let blk = kRd32 scratch2 ((l2i * 4) * 1<bytes>)
                                if blk > 0 then jfsBlockFree blk
                                l2i <- l2i + 1
                        jfsBlockFree ib
                    l1i <- l1i + 1
            jfsBlockFree dblBlk
        // Free xattr block
        let xb = kRd32 inoBuf ((88) * 1<bytes>)
        if xb > 0 then jfsBlockFree xb

    // Unlink a file from directory
    let jfsUnlink (dirIno: int) (nameAddr: KPtr) (nameLen: int) =
        // Find the inode first
        let ino = jfsDirLookup dirIno nameAddr nameLen
        if ino < 0 then 0
        else
        // Remove dir entry
        let rok = jfsDirRemove dirIno nameAddr nameLen
        if rok = 0 then 0
        else
        // Read inode, decrement link count
        let ok = jfsInodeRead ino inoBuf
        if ok = 0 then 0
        else
        let lc = kRd32 inoBuf ((4) * 1<bytes>) - 1
        if lc <= 0 then
            // Free all blocks
            jfsFreeBlocks ino
            jfsInodeFree ino
            // Zero the inode on disk
            kZero inoBuf (jfsInodeSize * 1<bytes>)
            let _ = jfsInodeWriteDirect ino inoBuf
            jfsTxnBegin ()
            let _ = secRead (inodeSec ino) scratch2
            jfsTxnAddBlock (inodeSec ino) scratch2
            let _ = flushInodeBmp ()
            let _ = flushBlockBmp ()
            let _ = jfsTxnCommit ()
            1
        else
            kWr32 inoBuf ((4) * 1<bytes>) lc
            let _ = jfsInodeWriteDirect ino inoBuf
            jfsTxnBegin ()
            let _ = secRead (inodeSec ino) scratch2
            jfsTxnAddBlock (inodeSec ino) scratch2
            let _ = jfsTxnCommit ()
            1

    // Make a subdirectory
    let jfsMkdir (dirIno: int) (nameAddr: KPtr) (nameLen: int) =
        let ino = jfsCreate dirIno nameAddr nameLen jfsTypeDir
        if ino < 0 then -1
        else
        // Allocate a data block for "." and ".."
        let blk = jfsBlockAlloc ()
        if blk < 0 then -1
        else
        // Set up the dir inode with one block
        let _ = jfsInodeRead ino inoBuf
        kWr32 inoBuf ((12) * 1<bytes>) 1   // blocks = 1
        kWr32 inoBuf ((32) * 1<bytes>) blk // direct[0]
        let _ = jfsInodeWriteDirect ino inoBuf
        // Write "." and ".." entries
        kZero scratch (512 * 1<bytes>)
        // "."
        kWr32 scratch 0<bytes> ino
        kWr16 scratch ((4) * 1<bytes>) jfsTypeDir
        kWr16 scratch ((6) * 1<bytes>) 1
        kWr8 scratch ((8) * 1<bytes>) 46
        // ".."
        kWr32 scratch ((jfsDirEntSize) * 1<bytes>) dirIno
        kWr16 scratch ((jfsDirEntSize + 4) * 1<bytes>) jfsTypeDir
        kWr16 scratch ((jfsDirEntSize + 6) * 1<bytes>) 2
        kWr8 scratch ((jfsDirEntSize + 8) * 1<bytes>) 46
        kWr8 scratch ((jfsDirEntSize + 9) * 1<bytes>) 46
        let _ = secWrite (jfsDataStart + blk) scratch
        // Journal
        jfsTxnBegin ()
        jfsTxnAddBlock (jfsDataStart + blk) scratch
        let _ = secRead (inodeSec ino) scratch2
        jfsTxnAddBlock (inodeSec ino) scratch2
        let _ = flushBlockBmp ()
        let _ = jfsTxnCommit ()
        ino

    // Remove an empty directory
    let jfsRmdir (dirIno: int) (nameAddr: KPtr) (nameLen: int) =
        let ino = jfsDirLookup dirIno nameAddr nameLen
        if ino < 0 then 0
        else
        // Verify it's empty (only "." and ".." entries)
        let cnt = jfsDirFold ino 0 (fun acc ent ->
            let eLen = kRd16 ent ((6) * 1<bytes>) &&& 0xFFFF
            let b0 = kRd8 ent ((8) * 1<bytes>)
            // Skip "." and ".."
            if eLen = 1 && b0 = 46 then acc
            else if eLen = 2 && b0 = 46 && kRd8 ent ((9) * 1<bytes>) = 46 then acc
            else acc + 1
        )
        if cnt > 0 then
            putS "[JFS] rmdir: not empty\n"
            0
        else
        jfsUnlink dirIno nameAddr nameLen

    // ---------------------------------------------------------------
    // Phase 7: Attributes
    // ---------------------------------------------------------------
    let jfsGetattr (ino: int) (buf: KPtr) =
        jfsInodeRead ino buf

    let jfsSetattr (ino: int) (buf: KPtr) =
        let ok = jfsInodeWriteDirect ino buf
        if ok = 1 then
            jfsTxnBegin ()
            let _ = secRead (inodeSec ino) scratch2
            jfsTxnAddBlock (inodeSec ino) scratch2
            jfsTxnCommit ()
        else 0

    // Get extended attribute
    let jfsGetxattr (ino: int) (keyAddr: KPtr) (keyLen: int) (valBuf: KPtr) =
        let ok = jfsInodeRead ino inoBuf
        if ok = 0 then -1
        else
        let xb = kRd32 inoBuf ((88) * 1<bytes>)
        if xb = 0 then -1
        else
        let rok = secRead (jfsDataStart + xb) scratch
        if rok = 0 then -1
        else
        let magic = kRd32 scratch 0<bytes>
        if magic <> xatrMagic then -1
        else
        let count = kRd32 scratch ((4) * 1<bytes>)
        let mutable pos = 8
        let mutable found = -1
        let mutable ai = 0
        while ai < count && found = -1 do
            let kl = kRd8 scratch ((pos) * 1<bytes>)
            let vl = kRd8 scratch ((pos + 1) * 1<bytes>)
            if kl = keyLen then
                let mutable ki = 0
                let mutable eq = 1
                while ki < kl && eq = 1 do
                    if kRd8 scratch ((pos + 2 + ki) * 1<bytes>) <> kRd8 keyAddr ((ki) * 1<bytes>) then eq <- 0
                    ki <- ki + 1
                if eq = 1 then
                    // Copy value
                    let mutable vi = 0
                    while vi < vl do
                        kWr8 valBuf ((vi) * 1<bytes>) (kRd8 scratch ((pos + 2 + kl + vi) * 1<bytes>))
                        vi <- vi + 1
                    found <- vl
            pos <- pos + 2 + kl + vl
            ai <- ai + 1
        found

    // Set extended attribute
    let jfsSetxattr (ino: int) (keyAddr: KPtr) (keyLen: int) (valAddr: KPtr) (valLen: int) =
        let ok = jfsInodeRead ino inoBuf
        if ok = 0 then 0
        else
        let mutable xb = kRd32 inoBuf ((88) * 1<bytes>)
        if xb = 0 then
            // Allocate xattr block
            xb <- jfsBlockAlloc ()
            if xb < 0 then 0
            else
                kWr32 inoBuf ((88) * 1<bytes>) xb
                let _ = jfsInodeWriteDirect ino inoBuf
                kZero scratch (512 * 1<bytes>)
                kWr32 scratch 0<bytes> xatrMagic
                kWr32 scratch ((4) * 1<bytes>) 1  // count = 1
                kWr8 scratch ((8) * 1<bytes>) keyLen
                kWr8 scratch ((9) * 1<bytes>) valLen
                let mutable ki = 0
                while ki < keyLen do
                    kWr8 scratch ((10 + ki) * 1<bytes>) (kRd8 keyAddr ((ki) * 1<bytes>))
                    ki <- ki + 1
                let mutable vi = 0
                while vi < valLen do
                    kWr8 scratch ((10 + keyLen + vi) * 1<bytes>) (kRd8 valAddr ((vi) * 1<bytes>))
                    vi <- vi + 1
                jfsTxnBegin ()
                jfsTxnAddBlock (jfsDataStart + xb) scratch
                let _ = secRead (inodeSec ino) scratch2
                jfsTxnAddBlock (inodeSec ino) scratch2
                let _ = flushBlockBmp ()
                jfsTxnCommit ()
        else
            // Read existing xattr block, find key or append
            let rok = secRead (jfsDataStart + xb) scratch
            if rok = 0 then 0
            else
            let magic = kRd32 scratch 0<bytes>
            if magic <> xatrMagic then 0
            else
            let mutable count = kRd32 scratch ((4) * 1<bytes>)
            // Rebuild: copy all entries except matching key, then append new
            kZero scratch2 (512 * 1<bytes>)
            kWr32 scratch2 0<bytes> xatrMagic
            let mutable srcPos = 8
            let mutable dstPos = 8
            let mutable newCount = 0
            let mutable si = 0
            while si < count do
                let kl = kRd8 scratch ((srcPos) * 1<bytes>)
                let vl = kRd8 scratch ((srcPos + 1) * 1<bytes>)
                // Check if this is the key we're replacing
                let mutable isMatch = 0
                if kl = keyLen then
                    let mutable ki = 0
                    let mutable eq = 1
                    while ki < kl && eq = 1 do
                        if kRd8 scratch ((srcPos + 2 + ki) * 1<bytes>) <> kRd8 keyAddr ((ki) * 1<bytes>) then eq <- 0
                        ki <- ki + 1
                    if eq = 1 then isMatch <- 1
                if isMatch = 0 then
                    // Copy entry
                    let entLen = 2 + kl + vl
                    let mutable ci = 0
                    while ci < entLen do
                        kWr8 scratch2 ((dstPos + ci) * 1<bytes>) (kRd8 scratch ((srcPos + ci) * 1<bytes>))
                        ci <- ci + 1
                    dstPos <- dstPos + entLen
                    newCount <- newCount + 1
                srcPos <- srcPos + 2 + kl + vl
                si <- si + 1
            // Append new entry
            kWr8 scratch2 ((dstPos) * 1<bytes>) keyLen
            kWr8 scratch2 ((dstPos + 1) * 1<bytes>) valLen
            let mutable ki = 0
            while ki < keyLen do
                kWr8 scratch2 ((dstPos + 2 + ki) * 1<bytes>) (kRd8 keyAddr ((ki) * 1<bytes>))
                ki <- ki + 1
            let mutable vi = 0
            while vi < valLen do
                kWr8 scratch2 ((dstPos + 2 + keyLen + vi) * 1<bytes>) (kRd8 valAddr ((vi) * 1<bytes>))
                vi <- vi + 1
            newCount <- newCount + 1
            kWr32 scratch2 ((4) * 1<bytes>) newCount
            jfsTxnBegin ()
            jfsTxnAddBlock (jfsDataStart + xb) scratch2
            jfsTxnCommit ()

    // ---------------------------------------------------------------
    // Phase 8: Extended attribute helpers + IPC dispatch
    // ---------------------------------------------------------------

    // Remove extended attribute
    let jfsRemovexattr (ino: int) (keyAddr: KPtr) (keyLen: int) =
        let ok = jfsInodeRead ino inoBuf
        if ok = 0 then 0
        else
        let xb = kRd32 inoBuf ((88) * 1<bytes>)
        if xb = 0 then 1  // no xattrs = success
        else
        let rok = secRead (jfsDataStart + xb) scratch
        if rok = 0 then 0
        else
        let magic = kRd32 scratch 0<bytes>
        if magic <> xatrMagic then 0
        else
        let count = kRd32 scratch ((4) * 1<bytes>)
        kZero scratch2 (512 * 1<bytes>)
        kWr32 scratch2 0<bytes> xatrMagic
        let mutable srcPos = 8
        let mutable dstPos = 8
        let mutable newCount = 0
        let mutable si = 0
        while si < count do
            let kl = kRd8 scratch ((srcPos) * 1<bytes>)
            let vl = kRd8 scratch ((srcPos + 1) * 1<bytes>)
            let mutable isMatch = 0
            if kl = keyLen then
                let mutable ki = 0
                let mutable eq = 1
                while ki < kl && eq = 1 do
                    if kRd8 scratch ((srcPos + 2 + ki) * 1<bytes>) <> kRd8 keyAddr ((ki) * 1<bytes>) then eq <- 0
                    ki <- ki + 1
                if eq = 1 then isMatch <- 1
            if isMatch = 0 then
                let entLen = 2 + kl + vl
                let mutable ci = 0
                while ci < entLen do
                    kWr8 scratch2 ((dstPos + ci) * 1<bytes>) (kRd8 scratch ((srcPos + ci) * 1<bytes>))
                    ci <- ci + 1
                dstPos <- dstPos + entLen
                newCount <- newCount + 1
            srcPos <- srcPos + 2 + kl + vl
            si <- si + 1
        kWr32 scratch2 ((4) * 1<bytes>) newCount
        jfsTxnBegin ()
        jfsTxnAddBlock (jfsDataStart + xb) scratch2
        jfsTxnCommit ()
        1

    // List all extended attributes — writes entries to buf, returns count
    // Entry format in buf: [keyLen:1][valLen:1][key bytes][val bytes]
    let jfsListxattr (ino: int) (buf: KPtr) =
        let ok = jfsInodeRead ino inoBuf
        if ok = 0 then -1
        else
        let xb = kRd32 inoBuf ((88) * 1<bytes>)
        if xb = 0 then 0
        else
        let rok = secRead (jfsDataStart + xb) scratch
        if rok = 0 then -1
        else
        let magic = kRd32 scratch 0<bytes>
        if magic <> xatrMagic then -1
        else
        let count = kRd32 scratch ((4) * 1<bytes>)
        let mutable srcPos = 8
        let mutable dstPos = 0
        let mutable ci = 0
        while ci < count do
            let kl = kRd8 scratch ((srcPos) * 1<bytes>)
            let vl = kRd8 scratch ((srcPos + 1) * 1<bytes>)
            let entLen = 2 + kl + vl
            let mutable ei = 0
            while ei < entLen do
                kWr8 buf ((dstPos + ei) * 1<bytes>) (kRd8 scratch ((srcPos + ei) * 1<bytes>))
                ei <- ei + 1
            dstPos <- dstPos + entLen
            srcPos <- srcPos + entLen
            ci <- ci + 1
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
        let dir = kAdd pathBuf 2048<bytes>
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
                            valid <- loadFile ino >= 0
                            if valid then
                                let n = kRd32 inoBuf 12<bytes>
                                if n > 12 then visit (kRd32 inoBuf 80<bytes>)
                                for k = 0 to n - 1 do visit (blockAt oldMap k)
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
            if h = 0 || not (transferFile false oldMap h len) then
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
        let h = if len < 0 || offset < 0 || offset > 0x7FFFFFFF - len then 0 else bufAlloc (max 1 len)
        let n = if h = 0 then -1 else jfsRead ino offset h len
        if n < 0 then
            if h <> 0 then bufRelease h
            fsSendReadReply fsRespRing 0 0
        else
            bufSetLen h n
            fsSendReadReply fsRespRing h n

    // Addressable sectors: 12 direct, 128 single-indirect, 128*128 double-indirect.
    let writeRangeValid (offset: int) (len: int) =
        offset >= 0 && offset <= (12 + 128 + 128 * 128) * 512 - len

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
                    let ok = valid && held && bufIsContig h = 1 && putFile (msgAtK reqMsg header n) n h
                    if held then bufRelease h
                    replyStatus reqMsg (if ok then 1 else 0)
                elif valid then getFile reqMsg (msgAtK reqMsg header n) n
                else replyStatus reqMsg 0
            elif rootDisk then replyStatus reqMsg 0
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
                let res = jfsUnlink dirIno nameAddr nameLen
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
                let ino = jfsMkdir dirIno nameAddr nameLen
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
                let res = jfsRmdir dirIno nameAddr nameLen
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
                let resp = msgAlloc (8 + entCount * 64)
                if resp > 0 then
                    msgWriteI32 resp 0 1
                    msgWriteI32 resp 4 entCount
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
                let _ = jfsSetxattr ino keyAddr keyLen valAddr valLen
                let resp = msgAlloc 4
                if resp > 0 then
                    msgWriteI32 resp 0 1
                    let _ = ringTryWriteWake fsRespRing resp
                    ()
                msgRelease reqMsg
            else if op = 12 then
                // FS_REMOVEXATTR: [op][ino][keyLen][key...]
                let ino = msgReadI32 reqMsg 4
                let keyLen = msgReadI32 reqMsg 8
                let keyAddr = kAdd (msgPayloadK reqMsg) ((12) * 1<bytes>)
                let _ = jfsRemovexattr ino keyAddr keyLen
                let resp = msgAlloc 4
                if resp > 0 then
                    msgWriteI32 resp 0 1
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

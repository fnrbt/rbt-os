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
let jfsDataSectors   = 67572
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
let jfsDiskIsOurs (secRead: int -> int -> int) (buf: int) =
    if secRead 0 buf = 0 then 0
    elif ptrRead32 buf = jfsMagic then 1
    else
        let mutable nz = 0
        let mutable i = 0
        while i < 512 do
            if ptrRead8 (buf + i) <> 0 then nz <- 1
            i <- i + 1
        if nz = 0 then 1 else 0

let mutable jfsCopied = 0   // bytes JFS copied on the read path (partial sectors only)

// partRing delivers (partition index + 1) once the block driver is up; 0 = none
// Hand a buf to the registered reader of a ring (track M capabilities):
// 1 = granted; 0 = no reader (left to the audit's implicit path).
let jfsGiveReader (ring: int) (h: int) : int =
    let s = ringReaderSerial ring
    if s >= 0 then bufGiveTo h s else 0

let jfsProc (tag: string) (partRing: int) (jfsMem: int) =
    putS "[JFS] enter\n"

    // Read FS ring addresses from jfsMem page 18 (stored by kernel before spawn)
    let fsReqRing = ptrRead64 (jfsMem + 18 * 4096)
    let fsRespRing = ptrRead64 (jfsMem + 18 * 4096 + 8)

    let scratch = jfsMem
    let scratch2 = jfsMem + 4096
    let inodeBmp = jfsMem + 2 * 4096
    let blockBmp = jfsMem + 3 * 4096
    let txnBuf = jfsMem + 5 * 4096
    let txnPages = jfsMem + 7 * 4096
    let mutable txnCount = 0

    putS "[JFS] mem="; putd jfsMem; nl ()

    let mutable sbFreeInodes = 0
    let mutable sbFreeBlocks = 0
    let mutable sbMountCount = 0

    let mutable jfsSeq = 0
    let mutable jfsHead = 0
    let mutable jfsTail = 0

    // Helper: modulo (no % operator)
    let jfsMod (n: int) (d: int) = n - (n / d) * d

    // bdev handle on our partition (os/bdev.fs); opened before any I/O
    let mutable bdh = 0

    // Sector I/O on plain memory (metadata pages): through the handle's
    // bounce buf. 1 = ok.
    let secRead (lba: int) (dst: int) =
        if bdh = 0 then 0
        elif bdevRead512 bdh lba dst = 0 then 1
        else 0

    let secWrite (lba: int) (src: int) =
        if bdh = 0 then 0
        elif bdevWrite512 bdh lba src = 0 then 1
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
        memzero scratch 512
        ptrWrite32 scratch jfsMagic
        ptrWrite32 (scratch + 4) jfsVersion
        ptrWrite32 (scratch + 8) 69632          // totalSectors
        ptrWrite32 (scratch + 12) jfsInodeBmpStart
        ptrWrite32 (scratch + 16) jfsBlockBmpStart
        ptrWrite32 (scratch + 20) jfsBlockBmpSecs
        ptrWrite32 (scratch + 24) jfsInodeTblStart
        ptrWrite32 (scratch + 28) jfsInodeTblSecs
        ptrWrite32 (scratch + 32) jfsDataStart
        ptrWrite32 (scratch + 36) jfsDataSectors
        ptrWrite32 (scratch + 40) jfsJournalStart
        ptrWrite32 (scratch + 44) jfsJournalSecs
        ptrWrite32 (scratch + 48) jfsMaxInodes
        ptrWrite32 (scratch + 52) (jfsMaxInodes - 2) // freeInodes (0 reserved, 1=root)
        ptrWrite32 (scratch + 56) (jfsDataSectors - 1) // freeBlocks (root dir gets 1)
        ptrWrite32 (scratch + 60) 1              // rootInode = 1
        ptrWrite32 (scratch + 64) 512            // blockSize
        ptrWrite32 (scratch + 68) 0              // mountCount
        ptrWrite32 (scratch + 72) 0              // state = clean
        putS "[JFS] mkfs: writing sb\n"
        let mutable ok = secWrite jfsSbSec scratch
        putS "[JFS] mkfs: sb done\n"
        if ok = 0 then putS "[JFS] mkfs: sb write fail\n"

        // Zero journal superblock
        memzero scratch 512
        ptrWrite32 scratch jlogMagic
        ptrWrite32 (scratch + 4) 0   // head
        ptrWrite32 (scratch + 8) 0   // tail
        ptrWrite32 (scratch + 12) 0  // seq
        ptrWrite32 (scratch + 16) 0  // state = clean
        ok <- secWrite jfsJournalSuper scratch

        // Zero inode bitmap (1 sector)
        memzero scratch 512
        // Mark inode 0 and 1 as used (bits 0 and 1)
        ptrWrite8 scratch 3  // binary 00000011
        ok <- secWrite jfsInodeBmpStart scratch

        // Block bitmap sector 0: mark block 0 as used (root dir data block)
        // Sectors 1-8 are all zeros (disk pre-zeroed)
        memzero scratch 512
        ptrWrite8 scratch 1  // bit 0
        ok <- secWrite jfsBlockBmpStart scratch

        // Inode table: only write sector 0 (contains root inode at offset 128)
        // Remaining sectors are all zeros (disk pre-zeroed)
        memzero scratch 512
        // Inode 0: leave as free (all zeros)
        // Inode 1: root directory
        let ri = scratch + jfsInodeSize  // offset 128 in first sector
        ptrWrite16 ri jfsTypeDir          // type = dir
        ptrWrite16 (ri + 2) 0             // flags
        ptrWrite32 (ri + 4) 1             // linkCount
        ptrWrite32 (ri + 8) 0             // size = 0 (empty dir)
        ptrWrite32 (ri + 12) 1            // blocks = 1
        ptrWrite64 (ri + 16) (cpuRdtsc ()) // ctime
        ptrWrite64 (ri + 24) (cpuRdtsc ()) // mtime
        ptrWrite32 (ri + 32) 0            // direct[0] = block 0
        let mutable di = 1
        while di < 12 do
            ptrWrite32 (ri + 32 + di * 4) 0
            di <- di + 1
        ptrWrite32 (ri + 80) 0   // indirect
        ptrWrite32 (ri + 84) 0   // dblIndirect
        ptrWrite32 (ri + 88) 0   // xattrBlock
        ok <- secWrite jfsInodeTblStart scratch

        // Zero root dir data block
        memzero scratch 512
        // Add "." entry pointing to inode 1
        ptrWrite32 scratch 1              // inode = 1
        ptrWrite16 (scratch + 4) 2        // entryType = dir
        ptrWrite16 (scratch + 6) 1        // nameLen = 1
        ptrWrite8 (scratch + 8) 46        // '.'
        // Add ".." entry pointing to inode 1 (root's parent is itself)
        ptrWrite32 (scratch + jfsDirEntSize) 1
        ptrWrite16 (scratch + jfsDirEntSize + 4) 2
        ptrWrite16 (scratch + jfsDirEntSize + 6) 2
        ptrWrite8 (scratch + jfsDirEntSize + 8) 46   // '.'
        ptrWrite8 (scratch + jfsDirEntSize + 9) 46   // '.'
        ok <- secWrite jfsDataStart scratch
        1

    // ---------------------------------------------------------------
    // Phase 2: Bitmap + inode management
    // ---------------------------------------------------------------

    // Load bitmaps from disk into memory
    let loadBitmaps () =
        let mutable ok = secRead jfsInodeBmpStart inodeBmp
        let mutable si = 0
        while si < jfsBlockBmpSecs do
            ok <- secRead (jfsBlockBmpStart + si) (blockBmp + si * 512)
            si <- si + 1
        ok

    // Flush bitmaps to disk
    let flushInodeBmp () = secWrite jfsInodeBmpStart inodeBmp
    let flushBlockBmp () =
        let mutable si = 0
        let mutable ok = 1
        while si < jfsBlockBmpSecs do
            ok <- secWrite (jfsBlockBmpStart + si) (blockBmp + si * 512)
            si <- si + 1
        ok

    // Test bit in bitmap buffer
    let bmpTest (bmpAddr: int) (bit: int) =
        let byteOff = bit / 8
        let bitOff = jfsMod bit 8
        let b = ptrRead8 (bmpAddr + byteOff)
        (b >>> bitOff) &&& 1

    // Set bit in bitmap buffer
    let bmpSet (bmpAddr: int) (bit: int) =
        let byteOff = bit / 8
        let bitOff = jfsMod bit 8
        let b = ptrRead8 (bmpAddr + byteOff)
        ptrWrite8 (bmpAddr + byteOff) (b ||| (1 <<< bitOff))

    // Clear bit in bitmap buffer
    let bmpClear (bmpAddr: int) (bit: int) =
        let byteOff = bit / 8
        let bitOff = jfsMod bit 8
        let b = ptrRead8 (bmpAddr + byteOff)
        ptrWrite8 (bmpAddr + byteOff) (b &&& ~~~(1 <<< bitOff))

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
    let jfsBlockAlloc () =
        let maxBits = jfsDataSectors
        let mutable i = 0
        let mutable found = -1
        while i < maxBits && found = -1 do
            if bmpTest blockBmp i = 0 then
                found <- i
            i <- i + 1
        if found >= 0 then
            bmpSet blockBmp found
            sbFreeBlocks <- sbFreeBlocks - 1
        found

    let jfsBlockFree (blk: int) =
        bmpClear blockBmp blk
        sbFreeBlocks <- sbFreeBlocks + 1

    // Inode sector and offset
    let inodeSec (ino: int) = jfsInodeTblStart + ino / 4
    let inodeOff (ino: int) = (jfsMod ino 4) * jfsInodeSize

    // Read inode into buf (128 bytes at buf)
    let jfsInodeRead (ino: int) (buf: int) =
        let ok = secRead (inodeSec ino) scratch2
        if ok = 1 then
            let off = inodeOff ino
            let mutable i = 0
            while i < jfsInodeSize do
                ptrWrite64 (buf + i) (ptrRead64 (scratch2 + off + i))
                i <- i + 8
            1
        else 0

    // Write inode from buf (128 bytes at buf) to disk
    let jfsInodeWriteDirect (ino: int) (buf: int) =
        let sec = inodeSec ino
        let ok = secRead sec scratch2
        if ok = 1 then
            let off = inodeOff ino
            let mutable i = 0
            while i < jfsInodeSize do
                ptrWrite64 (scratch2 + off + i) (ptrRead64 (buf + i))
                i <- i + 8
            secWrite sec scratch2
        else 0

    // ---------------------------------------------------------------
    // Phase 3: Journal
    // ---------------------------------------------------------------

    let jfsTxnBegin () =
        txnCount <- 0

    // Add a dirty metadata sector to the transaction
    // Copies 512 bytes from src into txn data area
    let jfsTxnAddBlock (sector: int) (src: int) =
        if txnCount < 64 then
            // Store target sector
            ptrWrite32 (txnBuf + txnCount * 8) sector
            // Copy data into txnPages
            let dst = txnPages + txnCount * 512
            let mutable i = 0
            while i < 512 do
                ptrWrite64 (dst + i) (ptrRead64 (src + i))
                i <- i + 8
            txnCount <- txnCount + 1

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
        memzero scratch 512
        ptrWrite32 scratch jdesMagic
        ptrWrite32 (scratch + 4) jfsSeq
        ptrWrite32 (scratch + 8) txnCount
        let mutable ti = 0
        while ti < txnCount do
            ptrWrite32 (scratch + 12 + ti * 4) (ptrRead32 (txnBuf + ti * 8))
            ti <- ti + 1
        let mutable ok = secWrite (jfsJournalStart + h) scratch
        if ok = 0 then 0
        else

        // 2. Write data blocks
        ti <- 0
        while ti < txnCount && ok = 1 do
            ok <- secWrite (jfsJournalStart + h + 1 + ti) (txnPages + ti * 512)
            ti <- ti + 1
        if ok = 0 then 0
        else

        // 3. Compute checksum (XOR of all 32-bit words in descriptor + data)
        let mutable csum = 0
        let mutable wi = 0
        while wi < 512 do
            csum <- csum ^^^ (ptrRead32 (scratch + wi))
            wi <- wi + 4
        ti <- 0
        while ti < txnCount do
            wi <- 0
            while wi < 512 do
                csum <- csum ^^^ (ptrRead32 (txnPages + ti * 512 + wi))
                wi <- wi + 4
            ti <- ti + 1

        // 4. Write commit block
        memzero scratch 512
        ptrWrite32 scratch jcmtMagic
        ptrWrite32 (scratch + 4) jfsSeq
        ptrWrite32 (scratch + 8) csum
        ok <- secWrite (jfsJournalStart + h + 1 + txnCount) scratch
        if ok = 0 then 0
        else

        // 5. Checkpoint: write metadata to real locations
        ti <- 0
        while ti < txnCount && ok = 1 do
            let targetSec = ptrRead32 (txnBuf + ti * 8)
            ok <- secWrite targetSec (txnPages + ti * 512)
            ti <- ti + 1
        if ok = 0 then 0
        else

        // 6. Advance head, update journal superblock
        jfsHead <- jfsMod (h + needed) jfsJournalSecs
        jfsTail <- jfsHead  // after checkpoint, tail = head (all replayed)
        jfsSeq <- jfsSeq + 1

        memzero scratch 512
        ptrWrite32 scratch jlogMagic
        ptrWrite32 (scratch + 4) jfsHead
        ptrWrite32 (scratch + 8) jfsTail
        ptrWrite32 (scratch + 12) jfsSeq
        ptrWrite32 (scratch + 16) 0  // clean
        ok <- secWrite jfsJournalSuper scratch
        txnCount <- 0
        1

    // Journal replay at mount time
    let jfsJournalReplay () =
        let ok = secRead jfsJournalSuper scratch
        if ok = 0 then 0
        else
        let magic = ptrRead32 scratch
        if magic <> jlogMagic then 1  // no journal, ok
        else
        let mutable h = ptrRead32 (scratch + 4)
        let mutable t = ptrRead32 (scratch + 8)
        let mutable seq = ptrRead32 (scratch + 12)
        let state = ptrRead32 (scratch + 16)
        jfsHead <- h
        jfsTail <- t
        jfsSeq <- seq
        if state = 0 then 1  // clean, nothing to replay
        else
        // Scan from tail to head
        let mutable pos = t
        let mutable ok2 = 1
        while pos <> h && ok2 = 1 do
            // Read descriptor
            let dOk = secRead (jfsJournalStart + pos) scratch
            if dOk = 0 then ok2 <- 0
            else
            let dm = ptrRead32 scratch
            if dm <> jdesMagic then
                ok2 <- 0  // corrupted, stop
            else
            let dseq = ptrRead32 (scratch + 4)
            let cnt = ptrRead32 (scratch + 8)
            // Read data blocks into txnPages
            let mutable di = 0
            let mutable rok = 1
            while di < cnt && rok = 1 do
                rok <- secRead (jfsJournalStart + jfsMod (pos + 1 + di) jfsJournalSecs) (txnPages + di * 512)
                di <- di + 1
            if rok = 0 then ok2 <- 0
            else
            // Read commit block
            let cOk = secRead (jfsJournalStart + jfsMod (pos + 1 + cnt) jfsJournalSecs) scratch2
            if cOk = 0 then ok2 <- 0
            else
            let cm = ptrRead32 scratch2
            let cseq = ptrRead32 (scratch2 + 4)
            let ecsum = ptrRead32 (scratch2 + 8)
            if cm <> jcmtMagic || cseq <> dseq then
                ok2 <- 0  // incomplete txn, stop
            else
            // Verify checksum
            let mutable csum = 0
            let mutable wi = 0
            while wi < 512 do
                csum <- csum ^^^ (ptrRead32 (scratch + wi))
                wi <- wi + 4
            di <- 0
            while di < cnt do
                wi <- 0
                while wi < 512 do
                    csum <- csum ^^^ (ptrRead32 (txnPages + di * 512 + wi))
                    wi <- wi + 4
                di <- di + 1
            if csum <> ecsum then
                ok2 <- 0  // checksum mismatch
            else
            // Replay: write data to target sectors
            di <- 0
            while di < cnt do
                let tgt = ptrRead32 (scratch + 12 + di * 4)
                let _ = secWrite tgt (txnPages + di * 512)
                di <- di + 1
            pos <- jfsMod (pos + 2 + cnt) jfsJournalSecs
        // Reset journal
        jfsTail <- jfsHead
        memzero scratch 512
        ptrWrite32 scratch jlogMagic
        ptrWrite32 (scratch + 4) jfsHead
        ptrWrite32 (scratch + 8) jfsHead  // tail = head
        ptrWrite32 (scratch + 12) jfsSeq
        ptrWrite32 (scratch + 16) 0  // clean
        let _ = secWrite jfsJournalSuper scratch
        1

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
        let magic = ptrRead32 scratch
        putS "[JFS] mount: magic="
        putd magic
        nl ()
        if magic <> jfsMagic then
            putS "[JFS] mount: bad magic\n"
            0
        else
        sbFreeInodes <- ptrRead32 (scratch + 52)
        sbFreeBlocks <- ptrRead32 (scratch + 56)
        sbMountCount <- ptrRead32 (scratch + 68) + 1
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
        if bok = 0 then
            putS "[JFS] mount: load bmp fail\n"
            0
        else
        // Mark dirty
        putS "[JFS] mount: marking dirty\n"
        let _ = secRead jfsSbSec scratch
        ptrWrite32 (scratch + 68) sbMountCount
        ptrWrite32 (scratch + 72) 1  // state = dirty
        let _ = secWrite jfsSbSec scratch
        putS "[JFS] mount: done\n"
        1

    // ---------------------------------------------------------------
    // Phase 4: Directories
    // ---------------------------------------------------------------

    // Inode buffer for directory operations (128 bytes) — pre-allocated page 15
    let inoBuf = jfsMem + 15 * 4096

    // Compare name at nameAddr (nameLen bytes) with dir entry name
    let nameEq (nameAddr: int) (nameLen: int) (entAddr: int) =
        let eLen = ptrRead16 (entAddr + 6) &&& 0xFFFF
        if eLen <> nameLen then 0
        else
            let mutable i = 0
            let mutable eq = 1
            while i < nameLen && eq = 1 do
                if ptrRead8 (nameAddr + i) <> ptrRead8 (entAddr + 8 + i) then
                    eq <- 0
                i <- i + 1
            eq

    // Get the absolute sector for logical block N of an inode (read from inoBuf)
    // Returns absolute sector number or -1
    let jfsGetBlock (logBlk: int) =
        if logBlk < 12 then
            // Direct block
            let blk = ptrRead32 (inoBuf + 32 + logBlk * 4)
            if blk = 0 then -1
            else jfsDataStart + blk
        else if logBlk < 12 + 128 then
            // Single indirect
            let indBlk = ptrRead32 (inoBuf + 80)
            if indBlk = 0 then -1
            else
                let ioff = logBlk - 12
                let ok = secRead (jfsDataStart + indBlk) scratch2
                if ok = 0 then -1
                else
                    let blk = ptrRead32 (scratch2 + ioff * 4)
                    if blk = 0 then -1
                    else jfsDataStart + blk
        else
            // Double indirect
            let dblBlk = ptrRead32 (inoBuf + 84)
            if dblBlk = 0 then -1
            else
                let rem = logBlk - 12 - 128
                let l1 = rem / 128
                let l2 = jfsMod rem 128
                let ok = secRead (jfsDataStart + dblBlk) scratch2
                if ok = 0 then -1
                else
                    let indBlk = ptrRead32 (scratch2 + l1 * 4)
                    if indBlk = 0 then -1
                    else
                        let ok2 = secRead (jfsDataStart + indBlk) scratch2
                        if ok2 = 0 then -1
                        else
                            let blk = ptrRead32 (scratch2 + l2 * 4)
                            if blk = 0 then -1
                            else jfsDataStart + blk

    // Set logical block N in inode to point to data block blkIdx
    // Allocates indirect blocks as needed. inoBuf must be loaded.
    // Returns 1 on success, 0 on failure
    let jfsSetBlock (logBlk: int) (blkIdx: int) =
        if logBlk < 12 then
            ptrWrite32 (inoBuf + 32 + logBlk * 4) blkIdx
            1
        else if logBlk < 12 + 128 then
            let mutable indBlk = ptrRead32 (inoBuf + 80)
            if indBlk = 0 then
                // Allocate indirect block
                indBlk <- jfsBlockAlloc ()
                if indBlk < 0 then 0
                else
                    ptrWrite32 (inoBuf + 80) indBlk
                    // Zero the indirect block on disk
                    memzero scratch2 512
                    let _ = secWrite (jfsDataStart + indBlk) scratch2
                    let ioff = logBlk - 12
                    let ok = secRead (jfsDataStart + indBlk) scratch2
                    if ok = 0 then 0
                    else
                        ptrWrite32 (scratch2 + ioff * 4) blkIdx
                        secWrite (jfsDataStart + indBlk) scratch2
            else
                let ioff = logBlk - 12
                let ok = secRead (jfsDataStart + indBlk) scratch2
                if ok = 0 then 0
                else
                    ptrWrite32 (scratch2 + ioff * 4) blkIdx
                    secWrite (jfsDataStart + indBlk) scratch2
        else
            // Double indirect - allocate as needed
            let mutable dblBlk = ptrRead32 (inoBuf + 84)
            if dblBlk = 0 then
                dblBlk <- jfsBlockAlloc ()
                if dblBlk < 0 then 0
                else
                    ptrWrite32 (inoBuf + 84) dblBlk
                    memzero scratch2 512
                    let _ = secWrite (jfsDataStart + dblBlk) scratch2
                    let rem = logBlk - 12 - 128
                    let l1 = rem / 128
                    let l2 = jfsMod rem 128
                    let ok = secRead (jfsDataStart + dblBlk) scratch2
                    if ok = 0 then 0
                    else
                        let mutable indBlk = ptrRead32 (scratch2 + l1 * 4)
                        if indBlk = 0 then
                            indBlk <- jfsBlockAlloc ()
                            if indBlk < 0 then 0
                            else
                                ptrWrite32 (scratch2 + l1 * 4) indBlk
                                let _ = secWrite (jfsDataStart + dblBlk) scratch2
                                memzero scratch2 512
                                let _ = secWrite (jfsDataStart + indBlk) scratch2
                                let ok2 = secRead (jfsDataStart + indBlk) scratch2
                                if ok2 = 0 then 0
                                else
                                    ptrWrite32 (scratch2 + l2 * 4) blkIdx
                                    secWrite (jfsDataStart + indBlk) scratch2
                        else
                            let ok2 = secRead (jfsDataStart + indBlk) scratch2
                            if ok2 = 0 then 0
                            else
                                ptrWrite32 (scratch2 + l2 * 4) blkIdx
                                secWrite (jfsDataStart + indBlk) scratch2
            else
                let rem = logBlk - 12 - 128
                let l1 = rem / 128
                let l2 = jfsMod rem 128
                let ok = secRead (jfsDataStart + dblBlk) scratch2
                if ok = 0 then 0
                else
                    let mutable indBlk = ptrRead32 (scratch2 + l1 * 4)
                    if indBlk = 0 then
                        indBlk <- jfsBlockAlloc ()
                        if indBlk < 0 then 0
                        else
                            ptrWrite32 (scratch2 + l1 * 4) indBlk
                            let _ = secWrite (jfsDataStart + dblBlk) scratch2
                            memzero scratch2 512
                            let _ = secWrite (jfsDataStart + indBlk) scratch2
                            let ok2 = secRead (jfsDataStart + indBlk) scratch2
                            if ok2 = 0 then 0
                            else
                                ptrWrite32 (scratch2 + l2 * 4) blkIdx
                                secWrite (jfsDataStart + indBlk) scratch2
                    else
                        let ok2 = secRead (jfsDataStart + indBlk) scratch2
                        if ok2 = 0 then 0
                        else
                            ptrWrite32 (scratch2 + l2 * 4) blkIdx
                            secWrite (jfsDataStart + indBlk) scratch2

    // Directory lookup: find name in directory inode -> returns inode or -1
    let jfsDirLookup (dirIno: int) (nameAddr: int) (nameLen: int) =
        let ok = jfsInodeRead dirIno inoBuf
        if ok = 0 then -1
        else
        let nBlocks = ptrRead32 (inoBuf + 12)  // blocks field
        let mutable bi = 0
        let mutable found = -1
        while bi < nBlocks && found = -1 do
            let sec = jfsGetBlock bi
            if sec >= 0 then
                let rok = secRead sec scratch
                if rok = 1 then
                    let mutable ei = 0
                    while ei < jfsDirEntsPerSec && found = -1 do
                        let ent = scratch + ei * jfsDirEntSize
                        let eIno = ptrRead32 ent
                        if eIno > 0 then
                            if nameEq nameAddr nameLen ent = 1 then
                                found <- eIno
                        ei <- ei + 1
            bi <- bi + 1
        found

    // Add a directory entry to dirIno
    let jfsDirAdd (dirIno: int) (nameAddr: int) (nameLen: int) (ino: int) (typ: int) =
        let ok = jfsInodeRead dirIno inoBuf
        if ok = 0 then 0
        else
        let mutable nBlocks = ptrRead32 (inoBuf + 12)
        // Scan existing blocks for a free slot
        let mutable bi = 0
        let mutable slotSec = -1
        let mutable slotOff = -1
        while bi < nBlocks && slotSec = -1 do
            let sec = jfsGetBlock bi
            if sec >= 0 then
                let rok = secRead sec scratch
                if rok = 1 then
                    let mutable ei = 0
                    while ei < jfsDirEntsPerSec && slotSec = -1 do
                        let ent = scratch + ei * jfsDirEntSize
                        let eIno = ptrRead32 ent
                        if eIno = 0 then
                            slotSec <- sec
                            slotOff <- ei * jfsDirEntSize
                        ei <- ei + 1
            bi <- bi + 1

        // If no free slot, allocate a new block
        if slotSec = -1 then
            let nb = jfsBlockAlloc ()
            if nb < 0 then 0
            else
                let _ = jfsSetBlock nBlocks nb
                nBlocks <- nBlocks + 1
                ptrWrite32 (inoBuf + 12) nBlocks
                let _ = jfsInodeWriteDirect dirIno inoBuf
                // Zero the new block
                memzero scratch 512
                slotSec <- jfsDataStart + nb
                slotOff <- 0
                let _ = secWrite slotSec scratch
                // Now write entry
                let ent = scratch + slotOff
                ptrWrite32 ent ino
                ptrWrite16 (ent + 4) typ
                ptrWrite16 (ent + 6) nameLen
                let mutable ni = 0
                while ni < nameLen && ni < 56 do
                    ptrWrite8 (ent + 8 + ni) (ptrRead8 (nameAddr + ni))
                    ni <- ni + 1
                // Zero rest of name
                while ni < 56 do
                    ptrWrite8 (ent + 8 + ni) 0
                    ni <- ni + 1
                // Journal: dir block + inode
                jfsTxnBegin ()
                jfsTxnAddBlock slotSec scratch
                // Re-read and add dir inode to txn
                let _ = secRead (inodeSec dirIno) scratch2
                jfsTxnAddBlock (inodeSec dirIno) scratch2
                let _ = flushInodeBmp ()
                let _ = flushBlockBmp ()
                jfsTxnCommit ()
        else
            // Read the sector with the free slot
            let rok = secRead slotSec scratch
            if rok = 0 then 0
            else
                let ent = scratch + slotOff
                ptrWrite32 ent ino
                ptrWrite16 (ent + 4) typ
                ptrWrite16 (ent + 6) nameLen
                let mutable ni = 0
                while ni < nameLen && ni < 56 do
                    ptrWrite8 (ent + 8 + ni) (ptrRead8 (nameAddr + ni))
                    ni <- ni + 1
                while ni < 56 do
                    ptrWrite8 (ent + 8 + ni) 0
                    ni <- ni + 1
                jfsTxnBegin ()
                jfsTxnAddBlock slotSec scratch
                jfsTxnCommit ()

    // Remove a directory entry by name
    let jfsDirRemove (dirIno: int) (nameAddr: int) (nameLen: int) =
        let ok = jfsInodeRead dirIno inoBuf
        if ok = 0 then 0
        else
        let nBlocks = ptrRead32 (inoBuf + 12)
        let mutable bi = 0
        let mutable removed = 0
        while bi < nBlocks && removed = 0 do
            let sec = jfsGetBlock bi
            if sec >= 0 then
                let rok = secRead sec scratch
                if rok = 1 then
                    let mutable ei = 0
                    while ei < jfsDirEntsPerSec && removed = 0 do
                        let ent = scratch + ei * jfsDirEntSize
                        let eIno = ptrRead32 ent
                        if eIno > 0 then
                            if nameEq nameAddr nameLen ent = 1 then
                                // Zero the inode field to mark deleted
                                ptrWrite32 ent 0
                                jfsTxnBegin ()
                                jfsTxnAddBlock sec scratch
                                let _ = jfsTxnCommit ()
                                removed <- 1
                        ei <- ei + 1
            bi <- bi + 1
        removed

    // Fold over directory entries: f(acc, entryAddr) -> acc
    // entryAddr points into scratch buffer: inode@0, type@4, nameLen@6, name@8
    let jfsDirFold (dirIno: int) (init: int) (f: int -> int -> int) =
        let ok = jfsInodeRead dirIno inoBuf
        if ok = 0 then init
        else
        let nBlocks = ptrRead32 (inoBuf + 12)
        let mutable bi = 0
        let mutable acc = init
        while bi < nBlocks do
            let sec = jfsGetBlock bi
            if sec >= 0 then
                let rok = secRead sec scratch
                if rok = 1 then
                    let mutable ei = 0
                    while ei < jfsDirEntsPerSec do
                        let ent = scratch + ei * jfsDirEntSize
                        let eIno = ptrRead32 ent
                        if eIno > 0 then
                            acc <- f acc ent
                        ei <- ei + 1
            bi <- bi + 1
        acc

    // ---------------------------------------------------------------
    // Phase 5: Path resolution + file I/O
    // ---------------------------------------------------------------

    // Temporary buffer for path component extraction — pre-allocated page 16
    let pathBuf = jfsMem + 16 * 4096

    // Lookup path like "/a/b/c" -> inode number
    // pathAddr: address of path bytes, pathLen: length
    let jfsLookupPath (pathAddr: int) (pathLen: int) =
        let mutable ino = 1  // start at root
        let mutable pos = 0
        let mutable ok = 1
        // Skip leading '/'
        if pathLen > 0 && ptrRead8 pathAddr = 47 then
            pos <- 1
        while pos < pathLen && ok = 1 do
            // Extract component until next '/' or end
            let mutable cLen = 0
            while pos + cLen < pathLen && ptrRead8 (pathAddr + pos + cLen) <> 47 do
                ptrWrite8 (pathBuf + cLen) (ptrRead8 (pathAddr + pos + cLen))
                cLen <- cLen + 1
            if cLen > 0 then
                let found = jfsDirLookup ino pathBuf cLen
                if found < 0 then ok <- 0
                else ino <- found
            pos <- pos + cLen + 1  // skip the '/' separator
        if ok = 1 then ino else -1

    // Read file data: returns bytes read
    let jfsRead (ino: int) (offset: int) (bufH: int) (len: int) =
        let buf = bufAddr bufH
        let ok = jfsInodeRead ino inoBuf
        if ok = 0 then -1
        else
        let fileSize = ptrRead32 (inoBuf + 8)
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
            let sec = jfsGetBlock logBlk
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
                    let tmpBuf = jfsMem + 17 * 4096
                    let rrc = secRead sec tmpBuf
                    if rrc = 0 then readOk <- 0
                    else
                        let copyLen = if 512 - blkOff < bytesLeft then 512 - blkOff else bytesLeft
                        memCopy (buf + outOff) (tmpBuf + blkOff) copyLen
                        jfsCopied <- jfsCopied + copyLen
                        pos <- pos + copyLen
                        outOff <- outOff + copyLen
                        bytesLeft <- bytesLeft - copyLen
        outOff

    // Write file data (ordered mode: data first, then journal metadata)
    // Returns bytes written
    let jfsWrite (ino: int) (offset: int) (data: int) (len: int) =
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
            let mutable sec = jfsGetBlock logBlk
            if sec < 0 then
                // Allocate new block
                let nb = jfsBlockAlloc ()
                if nb < 0 then writeOk <- 0
                else
                    let _ = jfsSetBlock logBlk nb
                    sec <- jfsDataStart + nb
                    let nBlocks = ptrRead32 (inoBuf + 12)
                    if logBlk >= nBlocks then
                        ptrWrite32 (inoBuf + 12) (logBlk + 1)
                    // Zero new block
                    memzero scratch 512
                    let _ = secWrite sec scratch
                    ()
            if writeOk = 1 then
                // Read-modify-write for partial blocks
                let copyLen = if 512 - blkOff < bytesLeft then 512 - blkOff else bytesLeft
                if blkOff > 0 || copyLen < 512 then
                    let _ = secRead sec scratch
                    ()
                else
                    memzero scratch 512
                let mutable ci = 0
                while ci < copyLen do
                    ptrWrite8 (scratch + blkOff + ci) (ptrRead8 (data + inOff + ci))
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
            let oldSize = ptrRead32 (inoBuf + 8)
            if offset + len > oldSize then
                ptrWrite32 (inoBuf + 8) (offset + len)
            ptrWrite64 (inoBuf + 24) (cpuRdtsc ())  // update mtime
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

    // Create a file or directory in dirIno, returns new inode or -1
    let jfsCreate (dirIno: int) (nameAddr: int) (nameLen: int) (typ: int) =
        let ino = jfsInodeAlloc ()
        if ino < 0 then -1
        else
        // Initialize the new inode
        memzero inoBuf jfsInodeSize
        ptrWrite16 inoBuf typ
        ptrWrite32 (inoBuf + 4) 1   // linkCount = 1
        ptrWrite32 (inoBuf + 8) 0   // size = 0
        ptrWrite32 (inoBuf + 12) 0  // blocks = 0
        ptrWrite64 (inoBuf + 16) (cpuRdtsc ())  // ctime
        ptrWrite64 (inoBuf + 24) (cpuRdtsc ())  // mtime
        let _ = jfsInodeWriteDirect ino inoBuf
        // Add directory entry
        let _ = jfsDirAdd dirIno nameAddr nameLen ino typ
        // Flush inode bitmap
        let _ = flushInodeBmp ()
        ino

    // Free all data blocks owned by an inode (inoBuf must be loaded)
    let jfsFreeBlocks (ino: int) =
        let ok = jfsInodeRead ino inoBuf
        if ok = 0 then ()
        else
        // Free direct blocks
        let mutable di = 0
        while di < 12 do
            let blk = ptrRead32 (inoBuf + 32 + di * 4)
            if blk > 0 then jfsBlockFree blk
            di <- di + 1
        // Free single indirect
        let indBlk = ptrRead32 (inoBuf + 80)
        if indBlk > 0 then
            let rok = secRead (jfsDataStart + indBlk) scratch
            if rok = 1 then
                let mutable ii = 0
                while ii < 128 do
                    let blk = ptrRead32 (scratch + ii * 4)
                    if blk > 0 then jfsBlockFree blk
                    ii <- ii + 1
            jfsBlockFree indBlk
        // Free double indirect
        let dblBlk = ptrRead32 (inoBuf + 84)
        if dblBlk > 0 then
            let rok = secRead (jfsDataStart + dblBlk) scratch
            if rok = 1 then
                let mutable l1i = 0
                while l1i < 128 do
                    let ib = ptrRead32 (scratch + l1i * 4)
                    if ib > 0 then
                        let rok2 = secRead (jfsDataStart + ib) scratch2
                        if rok2 = 1 then
                            let mutable l2i = 0
                            while l2i < 128 do
                                let blk = ptrRead32 (scratch2 + l2i * 4)
                                if blk > 0 then jfsBlockFree blk
                                l2i <- l2i + 1
                        jfsBlockFree ib
                    l1i <- l1i + 1
            jfsBlockFree dblBlk
        // Free xattr block
        let xb = ptrRead32 (inoBuf + 88)
        if xb > 0 then jfsBlockFree xb

    // Unlink a file from directory
    let jfsUnlink (dirIno: int) (nameAddr: int) (nameLen: int) =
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
        let lc = ptrRead32 (inoBuf + 4) - 1
        if lc <= 0 then
            // Free all blocks
            jfsFreeBlocks ino
            jfsInodeFree ino
            // Zero the inode on disk
            memzero inoBuf jfsInodeSize
            let _ = jfsInodeWriteDirect ino inoBuf
            jfsTxnBegin ()
            let _ = secRead (inodeSec ino) scratch2
            jfsTxnAddBlock (inodeSec ino) scratch2
            let _ = flushInodeBmp ()
            let _ = flushBlockBmp ()
            let _ = jfsTxnCommit ()
            1
        else
            ptrWrite32 (inoBuf + 4) lc
            let _ = jfsInodeWriteDirect ino inoBuf
            jfsTxnBegin ()
            let _ = secRead (inodeSec ino) scratch2
            jfsTxnAddBlock (inodeSec ino) scratch2
            let _ = jfsTxnCommit ()
            1

    // Make a subdirectory
    let jfsMkdir (dirIno: int) (nameAddr: int) (nameLen: int) =
        let ino = jfsCreate dirIno nameAddr nameLen jfsTypeDir
        if ino < 0 then -1
        else
        // Allocate a data block for "." and ".."
        let blk = jfsBlockAlloc ()
        if blk < 0 then -1
        else
        // Set up the dir inode with one block
        let _ = jfsInodeRead ino inoBuf
        ptrWrite32 (inoBuf + 12) 1   // blocks = 1
        ptrWrite32 (inoBuf + 32) blk // direct[0]
        let _ = jfsInodeWriteDirect ino inoBuf
        // Write "." and ".." entries
        memzero scratch 512
        // "."
        ptrWrite32 scratch ino
        ptrWrite16 (scratch + 4) jfsTypeDir
        ptrWrite16 (scratch + 6) 1
        ptrWrite8 (scratch + 8) 46
        // ".."
        ptrWrite32 (scratch + jfsDirEntSize) dirIno
        ptrWrite16 (scratch + jfsDirEntSize + 4) jfsTypeDir
        ptrWrite16 (scratch + jfsDirEntSize + 6) 2
        ptrWrite8 (scratch + jfsDirEntSize + 8) 46
        ptrWrite8 (scratch + jfsDirEntSize + 9) 46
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
    let jfsRmdir (dirIno: int) (nameAddr: int) (nameLen: int) =
        let ino = jfsDirLookup dirIno nameAddr nameLen
        if ino < 0 then 0
        else
        // Verify it's empty (only "." and ".." entries)
        let cnt = jfsDirFold ino 0 (fun acc ent ->
            let eLen = ptrRead16 (ent + 6) &&& 0xFFFF
            let b0 = ptrRead8 (ent + 8)
            // Skip "." and ".."
            if eLen = 1 && b0 = 46 then acc
            else if eLen = 2 && b0 = 46 && ptrRead8 (ent + 9) = 46 then acc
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
    let jfsGetattr (ino: int) (buf: int) =
        jfsInodeRead ino buf

    let jfsSetattr (ino: int) (buf: int) =
        let ok = jfsInodeWriteDirect ino buf
        if ok = 1 then
            jfsTxnBegin ()
            let _ = secRead (inodeSec ino) scratch2
            jfsTxnAddBlock (inodeSec ino) scratch2
            jfsTxnCommit ()
        else 0

    // Get extended attribute
    let jfsGetxattr (ino: int) (keyAddr: int) (keyLen: int) (valBuf: int) =
        let ok = jfsInodeRead ino inoBuf
        if ok = 0 then -1
        else
        let xb = ptrRead32 (inoBuf + 88)
        if xb = 0 then -1
        else
        let rok = secRead (jfsDataStart + xb) scratch
        if rok = 0 then -1
        else
        let magic = ptrRead32 scratch
        if magic <> xatrMagic then -1
        else
        let count = ptrRead32 (scratch + 4)
        let mutable pos = 8
        let mutable found = -1
        let mutable ai = 0
        while ai < count && found = -1 do
            let kl = ptrRead8 (scratch + pos)
            let vl = ptrRead8 (scratch + pos + 1)
            if kl = keyLen then
                let mutable ki = 0
                let mutable eq = 1
                while ki < kl && eq = 1 do
                    if ptrRead8 (scratch + pos + 2 + ki) <> ptrRead8 (keyAddr + ki) then eq <- 0
                    ki <- ki + 1
                if eq = 1 then
                    // Copy value
                    let mutable vi = 0
                    while vi < vl do
                        ptrWrite8 (valBuf + vi) (ptrRead8 (scratch + pos + 2 + kl + vi))
                        vi <- vi + 1
                    found <- vl
            pos <- pos + 2 + kl + vl
            ai <- ai + 1
        found

    // Set extended attribute
    let jfsSetxattr (ino: int) (keyAddr: int) (keyLen: int) (valAddr: int) (valLen: int) =
        let ok = jfsInodeRead ino inoBuf
        if ok = 0 then 0
        else
        let mutable xb = ptrRead32 (inoBuf + 88)
        if xb = 0 then
            // Allocate xattr block
            xb <- jfsBlockAlloc ()
            if xb < 0 then 0
            else
                ptrWrite32 (inoBuf + 88) xb
                let _ = jfsInodeWriteDirect ino inoBuf
                memzero scratch 512
                ptrWrite32 scratch xatrMagic
                ptrWrite32 (scratch + 4) 1  // count = 1
                ptrWrite8 (scratch + 8) keyLen
                ptrWrite8 (scratch + 9) valLen
                let mutable ki = 0
                while ki < keyLen do
                    ptrWrite8 (scratch + 10 + ki) (ptrRead8 (keyAddr + ki))
                    ki <- ki + 1
                let mutable vi = 0
                while vi < valLen do
                    ptrWrite8 (scratch + 10 + keyLen + vi) (ptrRead8 (valAddr + vi))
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
            let magic = ptrRead32 scratch
            if magic <> xatrMagic then 0
            else
            let mutable count = ptrRead32 (scratch + 4)
            // Rebuild: copy all entries except matching key, then append new
            memzero scratch2 512
            ptrWrite32 scratch2 xatrMagic
            let mutable srcPos = 8
            let mutable dstPos = 8
            let mutable newCount = 0
            let mutable si = 0
            while si < count do
                let kl = ptrRead8 (scratch + srcPos)
                let vl = ptrRead8 (scratch + srcPos + 1)
                // Check if this is the key we're replacing
                let mutable isMatch = 0
                if kl = keyLen then
                    let mutable ki = 0
                    let mutable eq = 1
                    while ki < kl && eq = 1 do
                        if ptrRead8 (scratch + srcPos + 2 + ki) <> ptrRead8 (keyAddr + ki) then eq <- 0
                        ki <- ki + 1
                    if eq = 1 then isMatch <- 1
                if isMatch = 0 then
                    // Copy entry
                    let entLen = 2 + kl + vl
                    let mutable ci = 0
                    while ci < entLen do
                        ptrWrite8 (scratch2 + dstPos + ci) (ptrRead8 (scratch + srcPos + ci))
                        ci <- ci + 1
                    dstPos <- dstPos + entLen
                    newCount <- newCount + 1
                srcPos <- srcPos + 2 + kl + vl
                si <- si + 1
            // Append new entry
            ptrWrite8 (scratch2 + dstPos) keyLen
            ptrWrite8 (scratch2 + dstPos + 1) valLen
            let mutable ki = 0
            while ki < keyLen do
                ptrWrite8 (scratch2 + dstPos + 2 + ki) (ptrRead8 (keyAddr + ki))
                ki <- ki + 1
            let mutable vi = 0
            while vi < valLen do
                ptrWrite8 (scratch2 + dstPos + 2 + keyLen + vi) (ptrRead8 (valAddr + vi))
                vi <- vi + 1
            newCount <- newCount + 1
            ptrWrite32 (scratch2 + 4) newCount
            jfsTxnBegin ()
            jfsTxnAddBlock (jfsDataStart + xb) scratch2
            jfsTxnCommit ()

    // ---------------------------------------------------------------
    // Phase 8: Extended attribute helpers + IPC dispatch
    // ---------------------------------------------------------------

    // Remove extended attribute
    let jfsRemovexattr (ino: int) (keyAddr: int) (keyLen: int) =
        let ok = jfsInodeRead ino inoBuf
        if ok = 0 then 0
        else
        let xb = ptrRead32 (inoBuf + 88)
        if xb = 0 then 1  // no xattrs = success
        else
        let rok = secRead (jfsDataStart + xb) scratch
        if rok = 0 then 0
        else
        let magic = ptrRead32 scratch
        if magic <> xatrMagic then 0
        else
        let count = ptrRead32 (scratch + 4)
        memzero scratch2 512
        ptrWrite32 scratch2 xatrMagic
        let mutable srcPos = 8
        let mutable dstPos = 8
        let mutable newCount = 0
        let mutable si = 0
        while si < count do
            let kl = ptrRead8 (scratch + srcPos)
            let vl = ptrRead8 (scratch + srcPos + 1)
            let mutable isMatch = 0
            if kl = keyLen then
                let mutable ki = 0
                let mutable eq = 1
                while ki < kl && eq = 1 do
                    if ptrRead8 (scratch + srcPos + 2 + ki) <> ptrRead8 (keyAddr + ki) then eq <- 0
                    ki <- ki + 1
                if eq = 1 then isMatch <- 1
            if isMatch = 0 then
                let entLen = 2 + kl + vl
                let mutable ci = 0
                while ci < entLen do
                    ptrWrite8 (scratch2 + dstPos + ci) (ptrRead8 (scratch + srcPos + ci))
                    ci <- ci + 1
                dstPos <- dstPos + entLen
                newCount <- newCount + 1
            srcPos <- srcPos + 2 + kl + vl
            si <- si + 1
        ptrWrite32 (scratch2 + 4) newCount
        jfsTxnBegin ()
        jfsTxnAddBlock (jfsDataStart + xb) scratch2
        jfsTxnCommit ()
        1

    // List all extended attributes — writes entries to buf, returns count
    // Entry format in buf: [keyLen:1][valLen:1][key bytes][val bytes]
    let jfsListxattr (ino: int) (buf: int) =
        let ok = jfsInodeRead ino inoBuf
        if ok = 0 then -1
        else
        let xb = ptrRead32 (inoBuf + 88)
        if xb = 0 then 0
        else
        let rok = secRead (jfsDataStart + xb) scratch
        if rok = 0 then -1
        else
        let magic = ptrRead32 scratch
        if magic <> xatrMagic then -1
        else
        let count = ptrRead32 (scratch + 4)
        let mutable srcPos = 8
        let mutable dstPos = 0
        let mutable ci = 0
        while ci < count do
            let kl = ptrRead8 (scratch + srcPos)
            let vl = ptrRead8 (scratch + srcPos + 1)
            let entLen = 2 + kl + vl
            let mutable ei = 0
            while ei < entLen do
                ptrWrite8 (buf + dstPos + ei) (ptrRead8 (scratch + srcPos + ei))
                ei <- ei + 1
            dstPos <- dstPos + entLen
            srcPos <- srcPos + entLen
            ci <- ci + 1
        count

    // Wait for the block driver: it sends our partition (index + 1)
    let pv = sync (Recv partRing) 0
    if pv > 0 then bdh <- bdevOpen (pv - 1)
    putS "[JFS] blk ready h="
    putx bdh
    nl ()

    // Never format a disk that holds something else: on a real PC the USB
    // stick we booted from (GPT/MBR + ESP) or any user drive would be wiped.
    // Only a disk that is already JFS or whose sector 0 is blank is ours.
    if jfsDiskIsOurs secRead scratch = 0 then
        putS "[JFS] "
        putS tag
        putS " disk has a partition table or foreign filesystem: left untouched\n"
    else

    // Format + mount (retry on mount failure — first write can fail due to USB timing)
    putS "[JFS] calling mkfs\n"
    let mkOk = jfsMkfs ()
    if mkOk = 0 then
        putS "[JFS] "
        putS tag
        putS " mkfs FAIL\n"
    else
    putS "[JFS] mkfs OK\n"

    putS "[JFS] calling mount\n"
    let mutable mntOk = jfsMount ()
    if mntOk = 0 then
        // Retry: re-format and mount (first USB write can fail due to device timing)
        putS "[JFS] mount retry\n"
        let _ = jfsMkfs ()
        mntOk <- jfsMount ()
    if mntOk = 0 then
        putS "[JFS] "
        putS tag
        putS " mount FAIL\n"
    else
    putS "[JFS] mount OK\n"

    let readBuf = pageAlloc ()   // LIST/XATTR staging (page 17 is the jfsRead temp)

    // FS_READ: data goes into a fresh buf (whole sectors by DMA, no copy);
    // the response carries its handle: [status][bytesRead][bufHandle].
    // Ownership of the handle passes to the requester.
    let jfsReadBuf (ino: int) (offset: int) (len: int) : int =
        let h = bufAlloc (if len < 1 then 1 else len)
        let n = if h = 0 then -1 else jfsRead ino offset h len
        if n < 0 && h <> 0 then bufRelease h
        if n >= 0 then bufSetLen h n
        if n >= 0 then
            let _ = jfsGiveReader fsRespRing h
            ()
        let resp = msgAlloc 12
        if resp > 0 then
            msgWriteI32 resp 0 (if n >= 0 then 1 else 0)
            msgWriteI32 resp 4 (if n >= 0 then n else 0)
            msgWriteI32 resp 8 (if n >= 0 then h else 0)
        resp

    // FS_WRITE handle mode: write len bytes from a buf the VFS gave us
    // (taken here, released when done); chunk by chunk for scatter bufs.
    let jfsWriteBuf (ino: int) (offset: int) (h: int) (len: int) : int =
        let _ = bufTake h
        let mutable off = 0
        let mutable ok = 1
        while ok = 1 && off < len do
            let sp = bufSpan h off
            let k = if sp < len - off then sp else len - off
            let a = if k > 0 then bufAt h off k else 0
            if a = 0 then ok <- 0
            else
                let w = jfsWrite ino (offset + off) a k
                if w <> k then ok <- 0
                if w > 0 then off <- off + w
        bufRelease h
        if ok = 1 then off else (if off > 0 then off else -1)

    // Signal VFS that we're ready (we read the request ring: bufs the VFS
    // passes in FS_WRITE handle mode are granted to us)
    ringSetReader fsReqRing
    bufCapStrict ()
    let _ = ringTryWriteWake fsRespRing 1
    ()

    // IPC dispatch loop
    putS "[JFS] dispatch loop\n"
    let mutable jfsRunning = 1
    while jfsRunning = 1 do
        let reqMsg = sync (Recv fsReqRing) 0
        if reqMsg > 0 then
            let op = msgReadI32 reqMsg 0
            if op = 1 then
                // FS_LOOKUP: [op][dirIno][nameLen][name...]
                let dirIno = msgReadI32 reqMsg 4
                let nameLen = msgReadI32 reqMsg 8
                let nameAddr = msgPayload reqMsg + 12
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
                let resp = jfsReadBuf (msgReadI32 reqMsg 4) (msgReadI32 reqMsg 8) (msgReadI32 reqMsg 12)
                if resp > 0 then
                    let _ = ringTryWriteWake fsRespRing resp
                    ()
                msgRelease reqMsg
            else if op = 3 then
                // FS_WRITE: [op][ino][offset][len][data...]
                let ino = msgReadI32 reqMsg 4
                let offset = msgReadI32 reqMsg 8
                let len0 = msgReadI32 reqMsg 12
                let len = len0 &&& 0x3FFFFFFF
                let dataAddr = msgPayload reqMsg + 16
                let written = if ((len0 >>> 30) &&& 1) = 1 then jfsWriteBuf ino offset (msgReadI32 reqMsg 16) len else jfsWrite ino offset dataAddr len
                let resp = msgAlloc 8
                if resp > 0 then
                    msgWriteI32 resp 0 (if written >= 0 then 1 else 0)
                    msgWriteI32 resp 4 (if written >= 0 then written else 0)
                    let _ = ringTryWriteWake fsRespRing resp
                    ()
                msgRelease reqMsg
            else if op = 4 then
                // FS_CREATE: [op][dirIno][nameLen][type][name...]
                let dirIno = msgReadI32 reqMsg 4
                let nameLen = msgReadI32 reqMsg 8
                let typ = msgReadI32 reqMsg 12
                let nameAddr = msgPayload reqMsg + 16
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
                let nameAddr = msgPayload reqMsg + 12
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
                let nameAddr = msgPayload reqMsg + 12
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
                let nameAddr = msgPayload reqMsg + 12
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
                memzero readBuf 4096
                let entCount = jfsDirFold dirIno 0 (fun acc ent ->
                    let eIno = ptrRead32 ent
                    let eType = ptrRead16 (ent + 4)
                    let eLen = ptrRead16 (ent + 6) &&& 0xFFFF
                    let off = acc * 64
                    if off + 64 <= 4096 then
                        ptrWrite32 (readBuf + off) eIno
                        ptrWrite16 (readBuf + off + 4) eType
                        ptrWrite16 (readBuf + off + 6) eLen
                        let mutable ni = 0
                        while ni < eLen && ni < 56 do
                            ptrWrite8 (readBuf + off + 8 + ni) (ptrRead8 (ent + 8 + ni))
                            ni <- ni + 1
                        acc + 1
                    else acc
                )
                let resp = msgAlloc (8 + entCount * 64)
                if resp > 0 then
                    msgWriteI32 resp 0 1
                    msgWriteI32 resp 4 entCount
                    let rp = msgPayload resp + 8
                    let mutable i = 0
                    while i < entCount * 64 do
                        ptrWrite8 (rp + i) (ptrRead8 (readBuf + i))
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
                        msgWriteI32 resp 4 (ptrRead16 inoBuf)
                        msgWriteI32 resp 8 (ptrRead32 (inoBuf + 8))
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
                let keyAddr = msgPayload reqMsg + 12
                memzero readBuf 256
                let valLen = jfsGetxattr ino keyAddr keyLen readBuf
                let vl = if valLen > 0 then valLen else 0
                let resp = msgAlloc (8 + vl)
                if resp > 0 then
                    msgWriteI32 resp 0 (if valLen >= 0 then 1 else 0)
                    msgWriteI32 resp 4 (if valLen >= 0 then valLen else 0)
                    let rp = msgPayload resp + 8
                    let mutable i = 0
                    while i < vl do
                        ptrWrite8 (rp + i) (ptrRead8 (readBuf + i))
                        i <- i + 1
                    let _ = ringTryWriteWake fsRespRing resp
                    ()
                msgRelease reqMsg
            else if op = 11 then
                // FS_SETXATTR: [op][ino][keyLen][valLen][key...][val...]
                let ino = msgReadI32 reqMsg 4
                let keyLen = msgReadI32 reqMsg 8
                let valLen = msgReadI32 reqMsg 12
                let keyAddr = msgPayload reqMsg + 16
                let valAddr = msgPayload reqMsg + 16 + keyLen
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
                let keyAddr = msgPayload reqMsg + 12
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
                memzero readBuf 512
                let count = jfsListxattr ino readBuf
                // Calculate total size of entries
                let mutable totalSz = 0
                let mutable pos = 0
                let mutable ci = 0
                let cnt = if count > 0 then count else 0
                while ci < cnt do
                    let kl = ptrRead8 (readBuf + pos)
                    let vl = ptrRead8 (readBuf + pos + 1)
                    totalSz <- totalSz + 2 + kl + vl
                    pos <- pos + 2 + kl + vl
                    ci <- ci + 1
                let resp = msgAlloc (8 + totalSz)
                if resp > 0 then
                    msgWriteI32 resp 0 (if count >= 0 then 1 else 0)
                    msgWriteI32 resp 4 cnt
                    let rp = msgPayload resp + 8
                    let mutable i = 0
                    while i < totalSz do
                        ptrWrite8 (rp + i) (ptrRead8 (readBuf + i))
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


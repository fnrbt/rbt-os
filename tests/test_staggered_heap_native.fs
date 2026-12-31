/// Freestanding native test of StaggeredHeap (os/staggered_heap.fs) compiled & executed
/// directly via patched `rbtc --run --buffer 2097152 --dump 12`.
///
/// Proves in real compiled x86_64 native code (0 undefs, 0 .NET BCL dependencies):
///   1. 8 isolated managed heaps sharing 1 single global free half ((8 + 1) * H = 576 KiB,
///      NOT 16 * H = 1024 KiB; 43.75% RAM saved).
///   2. XIP-Flash-style low ArenaBase < ctx[0..7] < banks[0..8] with shared RO literals
///      and valid positive 32-bit compressed offsets.
///   3. MPU/PMP region map/unmap isolation (zero aliasing across all 9 banks).
///   4. Exclusive GC lock & contention rejection.
///   5. Interleaved allocations & collections across all 8 heaps (32 staggered flips).
///   6. 100%-live bank evacuation (all 8,192 qwords = 65,536 bytes live & preserved).
///   7. Word-by-word security scrub verification before every next borrower.
///   8. Transient rt_copy_graph forwarding-table borrow & scrub release.
module TestStaggeredHeapNative

open StaggeredHeap

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

[<CompilerIntrinsic("ptr_read64")>]
let rd64 (addr: int64) : int64 = 0L

[<CompilerIntrinsic("ptr_write64")>]
let wr64 (addr: int64) (v: int64) : unit = ()

let zeroWords (addr: int64) (bytes: int64) : unit =
    let mutable off = 0L
    while off < bytes do
        wr64 (addr + off) 0L
        off <- off + 8L

let countNonZeroWords (addr: int64) (bytes: int64) : int64 =
    let mutable off = 0L
    let mutable nz = 0L
    while off < bytes do
        if rd64 (addr + off) <> 0L then nz <- nz + 1L
        off <- off + 8L
    nz

let expectedWord (procId: int) (gen: int) (w: int) : int64 =
    ((int64 procId + 1L) <<< 48) ||| ((int64 gen + 1L) <<< 32) ||| (int64 w * 0x9E37L + 0x55AA1234L)

let main (buf: int64) : int64 =
    // Reserve first 128 bytes of buf for result dump words w0..w15.
    let arenaBase = (buf + 4096L) &&& ~~~4095L
    let K = 8
    let H = 65536L // 64 KiB per bank -> 9 banks = 576 KiB
    let wordsPerBank = int (H / 8L)

    // 1. XIP-Flash-style low ArenaBase validation (0x0804_0000 Flash -> 0x2000_0000 SRAM)
    let xipFlash = 0x0804_0000L
    let mcuSram = 0x2000_0000L
    let xipOk =
        validateOffset32 xipFlash (mcuSram + 16384L) 49152L
        && not (validateOffset32 xipFlash xipFlash 49152L)
        && not (validateOffset32 mcuSram xipFlash 49152L)
        && not (validateOffset32 0L 0x1_0000_0000L 49152L)

    // 2. Real native arena layout:
    //   [arenaBase + 0x00000] : null word (8B) + Shared RO Literals (64B)
    //   [arenaBase + 0x01000] : 8 process headers (4 KiB each)  -> arenaBase < ctx[p]
    //   [arenaBase + 0x09000] : 8 table blocks (4 KiB each)
    //   [arenaBase + 0x12000] : 9 physical banks (576 KiB)      -> arenaBase < ctx[p] < banks[b]
    let permStart = arenaBase + 8L
    let permEnd = arenaBase + 72L
    let litMagic = 0x5849505F4C495431L
    wr64 permStart litMagic
    wr64 (permStart + 8L) 0x123456789ABCDEF0L

    let banksBase = arenaBase + 0x12000L
    let pool = createContiguousPool K H arenaBase permStart permEnd banksBase

    let mpuOwner = Array.zeroCreate (K + 1)
    let mutable bi = 0
    while bi <= K do
        mpuOwner.[bi] <- -1
        bi <- bi + 1

    let mutable mpuViolations = 0L
    let mutable leakWords = 0L
    let mutable dataErrors = 0L

    let findBankIdx (addr: int64) =
        let mutable i = 0
        let mutable found = -1
        while i <= K && found < 0 do
            if pool.BankAddrs.[i] = addr then found <- i
            i <- i + 1
        found

    let ops : StaggeredOps =
        { Read64 = rd64
          Write64 = wr64
          ZeroBytes = zeroWords
          OnMapBank = fun procId bankBase bankBytes ->
              let idx = findBankIdx bankBase
              if idx < 0 || bankBytes <> H || mpuOwner.[idx] <> -1 then
                  mpuViolations <- mpuViolations + 1L
              else
                  mpuOwner.[idx] <- procId
          OnUnmapBank = fun procId bankBase bankBytes ->
              let idx = findBankIdx bankBase
              if idx < 0 || bankBytes <> H || mpuOwner.[idx] <> procId then
                  mpuViolations <- mpuViolations + 1L
              else
                  mpuOwner.[idx] <- -1 }

    let ctxs = Array.zeroCreate K
    let mutable initOk = 1L
    let mutable p = 0
    while p < K do
        let hdrBase = arenaBase + 0x1000L + int64 p * 4096L
        let ctx = hdrBase + NativeHostSize
        let tblBase = arenaBase + 0x9000L + int64 p * 4096L
        ctxs.[p] <- ctx
        if not (arenaBase < ctx && ctx < activeBankOf pool p) then initOk <- 0L
        if not (initProcessContext pool ops p ctx arenaBase tblBase 64L (tblBase + 1024L) (tblBase + 1536L) 16L 0x1111L 0x2222L) then
            initOk <- 0L
        p <- p + 1

    // Fill all 8 heaps 100% live (all 8,192 qwords = 65,536 bytes each)
    let procGen = Array.zeroCreate K
    p <- 0
    while p < K do
        let fromAddr = activeBankOf pool p
        let mutable w = 0
        while w < wordsPerBank do
            wr64 (fromAddr + int64 w * 8L) (expectedWord p 0 w)
            w <- w + 1
        p <- p + 1

    // Run 32 interleaved 100%-live collections across all 8 heaps sharing 1 free half!
    let mutable round = 0
    while round < 4 do
        p <- 0
        while p < K do
            let ctx = ctxs.[p]
            let oldFrom = activeBankOf pool p
            let toBase = acquireToSpaceByCtx pool ops ctx H
            if toBase = 0L then
                dataErrors <- dataErrors + 1L
            else
                // Pre-borrow security check: every single qword MUST be 0L!
                leakWords <- leakWords + countNonZeroWords toBase H
                // Contention check: peer process cannot acquire while GC lock is held!
                let peer = (p + 1) % K
                if acquireToSpaceByCtx pool ops ctxs.[peer] H <> 0L then
                    dataErrors <- dataErrors + 100L
                // 100%-live evacuation: verify & copy all 8,192 qwords!
                let g = procGen.[p]
                let ng = g + 1
                let mutable w = 0
                while w < wordsPerBank do
                    let got = rd64 (oldFrom + int64 w * 8L)
                    if got <> expectedWord p g w then dataErrors <- dataErrors + 1L
                    wr64 (toBase + int64 w * 8L) (expectedWord p ng w)
                    w <- w + 1
                procGen.[p] <- ng
                wr64 (ctx + CtxYoungFromBase) toBase
                wr64 (ctx + CtxAllocPtr) (toBase + H)
                wr64 (ctx + CtxAllocEnd) (toBase + H)
                if not (releaseFromSpaceByCtx pool ops ctx oldFrom H) then
                    dataErrors <- dataErrors + 1L
                // Post-release scrub + YoungTo = 0 + invariant check!
                leakWords <- leakWords + countNonZeroWords oldFrom H
                if rd64 (ctx + CtxYoungToBase) <> 0L then dataErrors <- dataErrors + 1L
                if not (verifyPoolInvariants pool) then dataErrors <- dataErrors + 1L
            p <- p + 1
        round <- round + 1

    // Transient rt_copy_graph forwarding-table borrow + scrub release
    let activeBefore = activeBankOf pool 5
    let tmp = acquireToSpaceByCtx pool ops ctxs.[5] H
    if tmp = 0L then dataErrors <- dataErrors + 1L
    else
        leakWords <- leakWords + countNonZeroWords tmp H
        wr64 tmp 0x5555AAAA5555AAAAL
        wr64 (tmp + H - 8L) 0xAAAA5555AAAA5555L
        if not (releaseFromSpaceByCtx pool ops ctxs.[5] tmp H) then dataErrors <- dataErrors + 1L
        if activeBankOf pool 5 <> activeBefore then dataErrors <- dataErrors + 1L
        leakWords <- leakWords + countNonZeroWords tmp H

    // Verify all 8 heaps still hold 100%-live exact payloads after all 32 flips
    p <- 0
    while p < K do
        let b = activeBankOf pool p
        let mutable w = 0
        while w < wordsPerBank do
            if rd64 (b + int64 w * 8L) <> expectedWord p 4 w then
                dataErrors <- dataErrors + 1L
            w <- w + 1
        p <- p + 1

    let litOk = if rd64 permStart = litMagic && rd64 (permStart + 8L) = 0x123456789ABCDEF0L then 1L else 0L
    let invOk = if verifyPoolInvariants pool then 1L else 0L

    // Dump summary words to buf[0..11]
    wr64 (buf + 0L) (totalRamBytes pool)          // w0: 589824 (9 * 64 KiB)
    wr64 (buf + 8L) (savedRamBytes pool)          // w1: 458752 (7 * 64 KiB saved)
    wr64 (buf + 16L) pool.AcquireCount            // w2: 33
    wr64 (buf + 24L) pool.ReleaseCount            // w3: 33
    wr64 (buf + 32L) pool.ContentionRejects       // w4: 32
    wr64 (buf + 40L) pool.ScrubbedBytes           // w5: 2162688 (33 * 64 KiB)
    wr64 (buf + 48L) leakWords                    // w6: 0
    wr64 (buf + 56L) mpuViolations                // w7: 0
    wr64 (buf + 64L) dataErrors                   // w8: 0
    wr64 (buf + 72L) (if xipOk then 1L else 0L)   // w9: 1
    wr64 (buf + 80L) litOk                        // w10: 1
    wr64 (buf + 88L) invOk                        // w11: 1

    if initOk = 1L && xipOk && litOk = 1L && invOk = 1L
       && leakWords = 0L && mpuViolations = 0L && dataErrors = 0L
       && pool.AcquireCount = 33L && pool.ReleaseCount = 33L && pool.ContentionRejects = 32L
    then 1L
    else 0L

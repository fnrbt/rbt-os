#load "../os/staggered_heap.fs"

#nowarn "9"

open System
open System.Runtime.InteropServices
open Microsoft.FSharp.NativeInterop
open StaggeredHeap

let mutable passed = 0
let mutable failed = 0

let check (name: string) (cond: bool) =
    if cond then passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s" name

// ============================================================================
// Test 1: XIP-Flash-style low ArenaBase offset validation (Cortex-M / RV32)
//   XIP Flash literals at 0x0804_0000, SRAM at 0x2000_0000 (512 KiB).
//   Distance = 0x17FC_0000 (~383 MiB < 4 GiB) -> valid positive 32-bit offsets!
// ============================================================================
let xipFlashBase = 0x0804_0000L
let sramBase = 0x2000_0000L
let mcuBankBytes = 49152L // 48 KiB semispace
let mcuPool = createContiguousPool 8 mcuBankBytes xipFlashBase (xipFlashBase + 8L) (xipFlashBase + 32768L) (sramBase + 16384L)

check "XIP Flash -> SRAM 8-proc pool uses (8+1)*48KiB = 432 KiB" (totalRamBytes mcuPool = 9L * mcuBankBytes)
check "Naive 2-space would use 16*48KiB = 768 KiB" (naiveTwoSpaceRamBytes mcuPool = 16L * mcuBankBytes)
check "Staggered pool saves 7*48KiB = 336 KiB (43.75%)" (savedRamBytes mcuPool = 7L * mcuBankBytes)
check "MCU pool invariants hold on creation" (verifyPoolInvariants mcuPool)
check "validateOffset32 accepts XIP->SRAM bank" (validateOffset32 xipFlashBase (sramBase + 16384L) mcuBankBytes)
check "validateOffset32 rejects null offset (0)" (not (validateOffset32 xipFlashBase xipFlashBase mcuBankBytes))
check "validateOffset32 rejects negative offset (bank < arenaBase)" (not (validateOffset32 sramBase xipFlashBase mcuBankBytes))
check "validateOffset32 rejects >4 GiB offset" (not (validateOffset32 0L 0x1_0000_0000L mcuBankBytes))
check "validateOffset32 rejects unaligned bank" (not (validateOffset32 xipFlashBase (sramBase + 3L) mcuBankBytes))

// ============================================================================
// Test 2: Real Unmanaged Memory — 8 Isolated Heaps + 1 Shared Free Half
//   Verifies:
//     - (8 + 1) * H physical bank RAM (64 KiB banks = 576 KiB vs 1024 KiB)
//     - XIP-style low ArenaBase < ctx[0..7] < banks[0..8] with shared RO literals
//     - MPU/PMP OnMapBank / OnUnmapBank isolation (no bank ever aliased to 2 procs)
//     - Exclusive GC lock + contention rejection
//     - Interleaved collections across all 8 processes (32 cycles)
//     - 100%-live bank evacuation (every single 64-bit word live & preserved)
//     - Word-by-word security scrub (every returned old from-space 100% zeroed
//       BEFORE the next process borrows it)
//     - Transient non-flipping rt_copy_graph borrow + scrub release
// ============================================================================
let K = 8
let H = 65536L // 64 KiB per bank
let wordsPerBank = int (H / 8L)
let arenaBytes = 0x10_0000 // 1 MiB total unmanaged arena (fits low RO literals + 8 ctxs + 9*64KiB banks!)
let arenaPtr = NativeMemory.AlignedAlloc(unativeint arenaBytes, 4096un)
try
    NativeMemory.Clear(arenaPtr, unativeint arenaBytes)
    let arenaBase = int64 (NativePtr.toNativeInt (NativePtr.ofVoidPtr<byte> arenaPtr))

    // Layout inside unmanaged arena:
    //   [arenaBase + 0x00000] : null word (8B) + Shared RO Literals (64B)  <-- ArenaBase (lowest!)
    //   [arenaBase + 0x01000] : 8 process headers (each 4 KiB: NativeHost + Context) -> HeapBase < ctx[p]
    //   [arenaBase + 0x09000] : 8 per-process table blocks (each 4 KiB: cleaners/fired/roots)
    //   [arenaBase + 0x12000] : 9 physical banks (9 * 64 KiB = 576 KiB) -> HeapBase < ctx[p] < banks[b]
    let permStart = arenaBase + 8L
    let permEnd = arenaBase + 72L
    // Write recognizable RO literal pattern at arenaBase + 8 (shared across all 8 processes!)
    let literalMagic = 0x5849505F4C495431L // "XIP_LIT1"
    Marshal.WriteInt64(nativeint permStart, literalMagic)
    Marshal.WriteInt64(nativeint (permStart + 8L), 0xCAFEBABE_DEADBEEFL)

    let banksBase = arenaBase + 0x12000L
    let pool = createContiguousPool K H arenaBase permStart permEnd banksBase

    // Simulated MPU/PMP hardware region tracker: owner[bankIdx] = -1 (unmapped) or procId.
    let mpuOwner = Array.create (K + 1) -1
    let mutable mpuViolations = 0
    let mutable preBorrowLeakWords = 0L

    let findBankIdx (addr: int64) =
        let mutable found = -1
        for i = 0 to K do
            if pool.BankAddrs.[i] = addr then found <- i
        found

    let ops : StaggeredOps =
        { Read64 = fun addr -> Marshal.ReadInt64(nativeint addr)
          Write64 = fun addr v -> Marshal.WriteInt64(nativeint addr, v)
          ZeroBytes = fun addr bytes -> NativeMemory.Clear(NativePtr.toVoidPtr (NativePtr.ofNativeInt<byte> (nativeint addr)), unativeint bytes)
          OnMapBank = fun procId bankBase bankBytes ->
              let idx = findBankIdx bankBase
              if idx < 0 || bankBytes <> H || mpuOwner.[idx] <> -1 then
                  mpuViolations <- mpuViolations + 1
              else
                  mpuOwner.[idx] <- procId
          OnUnmapBank = fun procId bankBase bankBytes ->
              let idx = findBankIdx bankBase
              if idx < 0 || bankBytes <> H || mpuOwner.[idx] <> procId then
                  mpuViolations <- mpuViolations + 1
              else
                  mpuOwner.[idx] <- -1 }

    // Initialize all 8 process contexts with XIP-style low HeapBase = arenaBase < ctx < banks!
    let ctxs = Array.zeroCreate K
    let mutable initAllOk = true
    for p = 0 to K - 1 do
        let hdrBase = arenaBase + 0x1000L + int64 p * 4096L
        let ctx = hdrBase + NativeHostSize
        let tblBase = arenaBase + 0x9000L + int64 p * 4096L
        ctxs.[p] <- ctx
        check (sprintf "proc %d satisfies ArenaBase < ctx < activeBank" p)
            (arenaBase < ctx && ctx < activeBankOf pool p)
        let ok = initProcessContext pool ops p ctx arenaBase tblBase 64L (tblBase + 1024L) (tblBase + 1536L) 16L 0x1111L 0x2222L
        if not ok then initAllOk <- false

    check "All 8 process contexts initialized with low ArenaBase" initAllOk
    check "MPU maps exactly 8 active banks and leaves free bank unmapped"
        (mpuViolations = 0 && mpuOwner.[K] = -1 && ([| 0 .. K - 1 |] |> Array.forall (fun p -> mpuOwner.[p] = p)))
    check "All 8 contexts have YoungToBase = 0 when idle"
        (ctxs |> Array.forall (fun c -> ops.Read64 (c + CtxYoungToBase) = 0L))
    check "All 8 contexts have HeapBase = arenaBase (shared low XIP base)"
        (ctxs |> Array.forall (fun c -> ops.Read64 (c + CtxHeapBase) = arenaBase))
    check "All 8 contexts share PermStart/PermEnd pointing to RO literals"
        (ctxs |> Array.forall (fun c -> ops.Read64 (c + HostPermStart) = permStart && ops.Read64 (c + HostPermEnd) = permEnd))

    // Helper: verify every single 64-bit word of a bank is 0L.
    let countNonZeroWords (bankAddr: int64) : int64 =
        let mutable nz = 0L
        for w = 0 to wordsPerBank - 1 do
            if Marshal.ReadInt64(nativeint (bankAddr + int64 w * 8L)) <> 0L then
                nz <- nz + 1L
        nz

    // Fill each process's active bank with unique secret payload (100% full!).
    let expectedWord (procId: int) (gen: int) (w: int) : int64 =
        ((int64 procId + 1L) <<< 48) ||| ((int64 gen + 1L) <<< 32) ||| (int64 w * 0x9E37L + 0x55AA1234L)

    let procGen = Array.zeroCreate K
    for p = 0 to K - 1 do
        let fromAddr = activeBankOf pool p
        for w = 0 to wordsPerBank - 1 do
            ops.Write64 (fromAddr + int64 w * 8L) (expectedWord p 0 w)

    // Interleaved collections across all 8 processes (32 total staggered GC flips):
    // Includes 100%-live evacuation on EVERY flip and strict contention check during GC!
    let mutable dataErrors = 0
    let mutable lockRejectWorked = true
    for round = 0 to 3 do
        for p = 0 to K - 1 do
            let ctx = ctxs.[p]
            let oldFrom = activeBankOf pool p
            let toBase = acquireToSpaceByCtx pool ops ctx H
            if toBase = 0L then dataErrors <- dataErrors + 1
            else
                // Verify security scrub: borrowed bank MUST be 100% zeroed before use!
                preBorrowLeakWords <- preBorrowLeakWords + countNonZeroWords toBase
                // Verify exclusive GC lock: another process attempting to acquire MUST be rejected!
                let other = (p + 1) % K
                if acquireToSpaceByCtx pool ops ctxs.[other] H <> 0L then
                    lockRejectWorked <- false
                // 100%-LIVE EVACUATION: copy ALL 8,192 qwords (65,536 bytes = 100.0% live!)
                // from oldFrom -> toBase, verifying every word from previous generation,
                // then mutating to next generation.
                let g = procGen.[p]
                let ng = g + 1
                for w = 0 to wordsPerBank - 1 do
                    let got = ops.Read64 (oldFrom + int64 w * 8L)
                    if got <> expectedWord p g w then dataErrors <- dataErrors + 1
                    ops.Write64 (toBase + int64 w * 8L) (expectedWord p ng w)
                procGen.[p] <- ng
                // Simulate Cheney flip in ctx
                ops.Write64 (ctx + CtxYoungFromBase) toBase
                ops.Write64 (ctx + CtxAllocPtr) (toBase + H)
                ops.Write64 (ctx + CtxAllocEnd) (toBase + H)
                // Release & security-scrub oldFrom back to the single global free half!
                let relOk = releaseFromSpaceByCtx pool ops ctx oldFrom H
                if not relOk then dataErrors <- dataErrors + 1
                // Verify oldFrom is NOW 100% zeroed and unmapped and YoungToBase = 0!
                if countNonZeroWords oldFrom <> 0L then preBorrowLeakWords <- preBorrowLeakWords + 1L
                if ops.Read64 (ctx + CtxYoungToBase) <> 0L then dataErrors <- dataErrors + 1
                if not (verifyPoolInvariants pool) then dataErrors <- dataErrors + 1

    check "32 interleaved 100%-live staggered GCs across 8 heaps: 0 data errors" (dataErrors = 0)
    check "Exclusive GC lock rejected all 32 concurrent acquire attempts" (lockRejectWorked && pool.ContentionRejects = 32L)
    check "Security scrub: 0 leaked non-zero words across all 32 bank handoffs (2 MiB scrubbed)"
        (preBorrowLeakWords = 0L && pool.ScrubbedBytes = 32L * H)
    check "MPU isolation: 0 aliasing or double-map/unmap violations" (mpuViolations = 0)
    check "AcquireCount = ReleaseCount = 32" (pool.AcquireCount = 32L && pool.ReleaseCount = 32L)
    check "Shared RO literals at low ArenaBase remained untouched"
        (ops.Read64 permStart = literalMagic && ops.Read64 (permStart + 8L) = 0xCAFEBABE_DEADBEEFL)

    // Verify transient non-flipping borrow (rt_copy_graph forwarding table) + scrub release
    let activeBeforeCopy = activeBankOf pool 3
    let tmpTable = acquireToSpaceByCtx pool ops ctxs.[3] H
    check "Transient rt_copy_graph borrow returns free bank" (tmpTable <> 0L && countNonZeroWords tmpTable = 0L)
    ops.Write64 tmpTable 0xDEAD12345678L
    ops.Write64 (tmpTable + H - 8L) 0xBEEF87654321L
    let cancelOk = releaseFromSpaceByCtx pool ops ctxs.[3] tmpTable H
    check "Transient borrow release restores active bank, scrubs table, preserves invariants"
        (cancelOk && activeBankOf pool 3 = activeBeforeCopy && countNonZeroWords tmpTable = 0L && verifyPoolInvariants pool && mpuViolations = 0)

    // Final verification: all 8 processes' active banks still hold 100% intact data of gen 4!
    let mutable finalVerifyErrors = 0
    for p = 0 to K - 1 do
        let b = activeBankOf pool p
        for w = 0 to wordsPerBank - 1 do
            if ops.Read64 (b + int64 w * 8L) <> expectedWord p 4 w then
                finalVerifyErrors <- finalVerifyErrors + 1
    check "All 8 isolated heaps retain 100%-live exact payloads after 32 interleaved flips" (finalVerifyErrors = 0)
finally
    NativeMemory.AlignedFree arenaPtr

printfn "STAGGERED_HEAP_FSX PASS=%d FAIL=%d" passed failed
if failed > 0 then exit 1

module ClockPage

// ============================================================================
// Canonical Mapped Read-Only Kernel Clock & Per-Process Status Page
// (KUSER_SHARED_DATA companion / RBT vDSO).
//
// Two fixed canonical user virtual addresses are mapped read-only (USER=1,
// WRITE=0, NX=1) into every Ring-3 address space (native RBT, musl/.NET PAL,
// and NT/Win64):
//
//   1. clockPageVa      = 0x803FFFE000L  (global kernel-updated RO clock page)
//   2. procStatusPageVa = 0x803FFFF000L  (per-process RO status page, holding
//                                         win32_msg_seq & win32_pending)
//
// Both addresses sit above defaultStackVa + 4096 (0x803FF01000L) and below
// MmUserProbeAddress (0x8040000000L), so user allocations/protect/free can
// never remap or make them writable.
//
// Seqlock protocol on RbtClockPage:
//   - Writer increments `version` to odd, fences, updates fields, fences,
//     increments `version` to even.
//   - Ring-3 readers spin while `version` is odd, sample fields + RDTSC,
//     fence, and re-read `version`; retry if changed. Zero syscalls (~5 ns).
// ============================================================================

#if !HOST_TEST
open Units
open Raw
open Addr
open Time
open Hw
open Page
#endif

// Fixed canonical Ring-3 virtual addresses (inside PML4[1] PDPT[0] PD[511]).
[<Literal>]
let clockPageVa : int64 = 0x803FFFE000L
[<Literal>]
let procStatusPageVa : int64 = 0x803FFFF000L
[<Literal>]
let clockPagePtIndex : int = 510
[<Literal>]
let procStatusPtIndex : int = 511
[<Literal>]
let clockPagePdIndex : int = 511

// Magic numbers matching user/dotnet-pal/rbt_pal.h, user/nt/native.h,
// and user/win/win_protocol.h byte-for-byte.
[<Literal>]
let clockMagic : int64 = 0x524254434C4B3031L // "RBTCLK01"
[<Literal>]
let statusMagic : int64 = 0x5242545354413031L // "RBTSTA01"

// Clock page flags (offset +0x0C).
[<Literal>]
let clockFlagValid : int = 1
[<Literal>]
let clockFlagTscInvariant : int = 2
[<Literal>]
let clockFlagWallValid : int = 4

// Per-process status page flags (offset +0x0C).
[<Literal>]
let statusFlagWin32MsgSeq : int = 1

// Default NT QPC frequency in Hz (1 MHz = 1 us ticks, matching RBT NT QPC).
[<Literal>]
let defaultQpcFreqHz : int64 = 1000000L

// NT epoch offset from Unix epoch (1601-01-01 to 1970-01-01) in 100 ns units.
[<Literal>]
let ntEpochOffset100ns : int64 = 116444736000000000L

// Byte offsets inside the 4 KB RbtClockPage.
[<Literal>]
let offMagic = 0
[<Literal>]
let offVersion = 8
[<Literal>]
let offFlags = 12
[<Literal>]
let offTscFreqHz = 16
[<Literal>]
let offTscMult = 24
[<Literal>]
let offTscShift = 28
[<Literal>]
let offTscBase = 32
[<Literal>]
let offMonoNsBase = 40
[<Literal>]
let offWallUnixNsBase = 48
[<Literal>]
let offTickCountMs = 56
[<Literal>]
let offQpcFreqHz = 64
[<Literal>]
let offIrqTicks = 72
// Windows KUSER_SHARED_DATA mirror subset at +0x80.
[<Literal>]
let offKusdTickLow = 128
[<Literal>]
let offKusdInterrupt100ns = 136
[<Literal>]
let offKusdSystem100ns = 144
[<Literal>]
let offKusdTickCountQuad = 152

// Byte offsets inside the 4 KB RbtProcStatusPage.
[<Literal>]
let statusOffMagic = 0
[<Literal>]
let statusOffVersion = 8
[<Literal>]
let statusOffFlags = 12
[<Literal>]
let statusOffWin32MsgSeq = 16
[<Literal>]
let statusOffWin32Pending = 20
[<Literal>]
let statusOffProcessId = 24
[<Literal>]
let statusOffThreadMsgSeqBase = 32
[<Literal>]
let statusThreadSeqSlots = 64

// Strict RO + USER + PRESENT + NX + LOAN PTE flags (bit 1 WRITE strictly 0!).
let clockPteNx : int64 = 1L <<< 63
[<Literal>]
let clockPteLoan : int64 = 0x200L
let clockRoNxFlags : int64 = (1L <<< 63) ||| 0x200L ||| 5L
let clockRoNxOwnedFlags : int64 = (1L <<< 63) ||| 5L

/// Verify that a leaf PTE enforces strict Read-Only + User + Present + NX.
let isStrictReadOnlyUserNxPte (pte: int64) : bool =
#if HOST_TEST
    (pte &&& 1L <> 0L) &&
    (pte &&& 2L = 0L) &&
    (pte &&& 4L <> 0L) &&
    (pte &&& clockPteNx <> 0L)
#else
    if ArchHw.isArm64 then
        (pte &&& 1L <> 0L) &&
        (pte &&& 2L = 0L) &&
        (pte &&& 4L <> 0L) &&
        (pte &&& clockPteNx <> 0L)
    else
        ArchMmu.isStrictRoUserNxPte pte
#endif

/// Compute fixed-point `(tsc_mult, tsc_shift)` such that
///   delta_ns = (delta_tsc * tsc_mult) >> tsc_shift
/// fits `tsc_mult` in unsigned 32-bit with maximal precision (`shift <= 32`).
let calcMultShift (tscFreqHz: int64) : struct (int64 * int) =
    if tscFreqHz <= 0L then struct (0L, 0)
    else
        let mutable shift = 32
        let mutable mult = 0L
        let mutable found = false
        while shift >= 0 && not found do
            let num = 1000000000L <<< shift
            let m = (num + (tscFreqHz >>> 1)) / tscFreqHz
            if m > 0L && m <= 0xFFFFFFFFL then
                mult <- m
                found <- true
            else
                shift <- shift - 1
        if found then struct (mult, shift)
        else struct (1L, 0)

/// Exact overflow-free fixed-point scaling `(deltaTsc * mult) >> shift` in pure
/// signed 64-bit arithmetic (4 x 16-bit limbs x 32-bit mult).
let scaleTscDeltaNs (deltaTsc: int64) (mult: int64) (shift: int) : int64 =
    let m = mult &&& 0xFFFFFFFFL
    if deltaTsc <= 0L || m <= 0L || shift < 0 || shift >= 64 then 0L
    else
        let d0 = deltaTsc &&& 0xFFFFL
        let d1 = (deltaTsc >>> 16) &&& 0xFFFFL
        let d2 = (deltaTsc >>> 32) &&& 0xFFFFL
        let d3 = (deltaTsc >>> 48) &&& 0x7FFFL
        let p0 = d0 * m
        let w0 = p0 &&& 0xFFFFL
        let p1 = d1 * m + (p0 >>> 16)
        let w1 = p1 &&& 0xFFFFL
        let p2 = d2 * m + (p1 >>> 16)
        let w2 = p2 &&& 0xFFFFL
        let p3 = d3 * m + (p2 >>> 16)
        let lo48 = (w2 <<< 32) ||| (w1 <<< 16) ||| w0
        if shift = 0 then (p3 <<< 48) + lo48
        elif shift >= 48 then p3 >>> (shift - 48)
        else (p3 <<< (48 - shift)) + (lo48 >>> shift)

#if HOST_TEST
// ============================================================================
// Host-test byte-array backing (identical layout and seqlock semantics).
// ============================================================================

let private rd32 (buf: byte[]) (off: int) : int =
    (int buf.[off]) |||
    (int buf.[off + 1] <<< 8) |||
    (int buf.[off + 2] <<< 16) |||
    (int buf.[off + 3] <<< 24)

let private wr32 (buf: byte[]) (off: int) (v: int) : unit =
    buf.[off]     <- byte (v &&& 0xFF)
    buf.[off + 1] <- byte ((v >>> 8) &&& 0xFF)
    buf.[off + 2] <- byte ((v >>> 16) &&& 0xFF)
    buf.[off + 3] <- byte ((v >>> 24) &&& 0xFF)

let private rd64 (buf: byte[]) (off: int) : int64 =
    let lo = int64 (rd32 buf off) &&& 0xFFFFFFFFL
    let hi = int64 (rd32 buf (off + 4))
    lo ||| (hi <<< 32)

let private wr64 (buf: byte[]) (off: int) (v: int64) : unit =
    wr32 buf off (int (v &&& 0xFFFFFFFFL))
    wr32 buf (off + 4) (int ((v >>> 32) &&& 0xFFFFFFFFL))

type HostClockState = {
    Page: byte[]
    mutable FreqHz: int64
    mutable Mult: int64
    mutable Shift: int
    mutable Tsc0: int64
    mutable WallOffsetNs: int64
    mutable LastMonoNs: int64
    mutable IrqTicks: int64
}

let hostCreateClockPage (tscFreqHz: int64) (tsc0: int64) (wallUnixNs: int64) : HostClockState =
    let page = Array.zeroCreate<byte> 4096
    let struct (mult, shift) = calcMultShift tscFreqHz
    let flags =
        clockFlagValid ||| clockFlagTscInvariant |||
        (if wallUnixNs > 0L then clockFlagWallValid else 0)
    wr64 page offMagic clockMagic
    wr32 page offVersion 1
    wr32 page offFlags flags
    wr64 page offTscFreqHz tscFreqHz
    wr32 page offTscMult (int mult)
    wr32 page offTscShift shift
    wr64 page offTscBase tsc0
    wr64 page offMonoNsBase 0L
    wr64 page offWallUnixNsBase wallUnixNs
    wr64 page offTickCountMs 0L
    wr64 page offQpcFreqHz defaultQpcFreqHz
    wr64 page offIrqTicks 0L
    wr32 page offKusdTickLow 0
    wr64 page offKusdInterrupt100ns 0L
    wr64 page offKusdSystem100ns (ntEpochOffset100ns + wallUnixNs / 100L)
    wr64 page offKusdTickCountQuad 0L
    wr32 page offVersion 2
    { Page = page; FreqHz = tscFreqHz; Mult = mult; Shift = shift
      Tsc0 = tsc0; WallOffsetNs = wallUnixNs; LastMonoNs = 0L; IrqTicks = 0L }

let hostUpdateClockPage (st: HostClockState) (nowTsc: int64) (irqCount: int64) : unit =
    let page = st.Page
    let ver = rd32 page offVersion
    wr32 page offVersion (ver + 1)
    let rawNs = scaleTscDeltaNs (nowTsc - st.Tsc0) st.Mult st.Shift
    let monoNs = if rawNs > st.LastMonoNs then rawNs else st.LastMonoNs
    st.LastMonoNs <- monoNs
    st.IrqTicks <- irqCount
    let wallNs = st.WallOffsetNs + monoNs
    let tickMs = monoNs / 1000000L
    wr64 page offTscBase nowTsc
    wr64 page offMonoNsBase monoNs
    wr64 page offWallUnixNsBase wallNs
    wr64 page offTickCountMs tickMs
    wr64 page offIrqTicks irqCount
    wr32 page offKusdTickLow (int (tickMs &&& 0xFFFFFFFFL))
    wr64 page offKusdInterrupt100ns (monoNs / 100L)
    wr64 page offKusdSystem100ns (ntEpochOffset100ns + wallNs / 100L)
    wr64 page offKusdTickCountQuad tickMs
    wr32 page offVersion (ver + 2)

/// Simulate Ring-3 seqlock read at `nowTsc` (returns `Some monoNs` or `None` if odd/invalid).
let hostTryReadMonoNs (page: byte[]) (nowTsc: int64) : int64 option =
    let v1 = rd32 page offVersion
    if (v1 &&& 1) <> 0 then None
    elif rd64 page offMagic <> clockMagic || (rd32 page offFlags &&& clockFlagValid) = 0 then None
    else
        let tscBase = rd64 page offTscBase
        let monoBase = rd64 page offMonoNsBase
        let mult = int64 (rd32 page offTscMult) &&& 0xFFFFFFFFL
        let shift = rd32 page offTscShift
        let v2 = rd32 page offVersion
        if v1 <> v2 then None
        else
            let delta = if nowTsc >= tscBase then nowTsc - tscBase else 0L
            Some (monoBase + scaleTscDeltaNs delta mult shift)

let hostCreateStatusPage (pid: int64) : byte[] =
    let page = Array.zeroCreate<byte> 4096
    wr64 page statusOffMagic statusMagic
    wr32 page statusOffVersion 1
    wr32 page statusOffFlags statusFlagWin32MsgSeq
    wr32 page statusOffWin32MsgSeq 0
    wr32 page statusOffWin32Pending 0
    wr64 page statusOffProcessId pid
    page

let hostNotifyWin32Msg (page: byte[]) : int =
    let next = rd32 page statusOffWin32MsgSeq + 1
    wr32 page statusOffWin32Pending 1
    wr32 page statusOffWin32MsgSeq next
    next

let hostClearWin32Pending (page: byte[]) : unit =
    wr32 page statusOffWin32Pending 0

let hostReadWin32MsgSeq (page: byte[]) : int = rd32 page statusOffWin32MsgSeq
let hostReadWin32Pending (page: byte[]) : int = rd32 page statusOffWin32Pending

#else
// ============================================================================
// Native RBT-OS kernel clock page (4 KB RO physical frame + shared RO PT).
// ============================================================================

let mutable private clockFrame : KPtr = kptrNull
let mutable private sharedClockPt : KPtr = kptrNull
let mutable private clockFreqHz : int64 = 0L
let mutable private clockMult : int64 = 0L
let mutable private clockShift : int = 0
let mutable private clockTsc0 : int64 = 0L
let mutable private clockWallOffsetNs : int64 = 0L
let mutable private clockLastMonoNs : int64 = 0L
let mutable private clockLastIrqTicks : int64 = -1L
let mutable private clockLastRefreshTsc : int64 = 0L
let mutable private clockInitialized : bool = false

let isReady () : bool = clockInitialized && clockFrame <> kptrNull
let frameKva () : KPtr = clockFrame
let framePaddr () : PAddr = if clockFrame = kptrNull then paddrOf 0L else paddrOfKva clockFrame

/// Borrowed PDE entry pointing to a shared RO page table that maps only
/// `clockPageVa` (`0x803FFFE000L`) with strict RO+USER+NX+LOAN permissions.
/// Used by delegated roots (`EngineApp`) without allocating per-app tables.
let sharedClockPdeEntry () : int64 =
    if sharedClockPt = kptrNull then 0L
    elif ArchHw.isArm64 then
        (int64 (paddrOfKva sharedClockPt) &&& 0x000FFFFFFFFFF000L) ||| clockPteLoan ||| 5L
    else ArchMmu.sharedRoPde (paddrOfKva sharedClockPt)

let private writeSnapshotLocked (nowTsc: int64) (irqCount: int64) : unit =
    if clockFrame <> kptrNull then
        let ver = kRd32 clockFrame (offVersion * 1<bytes>)
        kWr32 clockFrame (offVersion * 1<bytes>) (ver + 1)
        ArchHw.dmb ()
        let rawNs = scaleTscDeltaNs (nowTsc - clockTsc0) clockMult clockShift
        let monoNs = if rawNs > clockLastMonoNs then rawNs else clockLastMonoNs
        clockLastMonoNs <- monoNs
        let wallNs = clockWallOffsetNs + monoNs
        let tickMs = monoNs / 1000000L
        let flags =
            clockFlagValid ||| clockFlagTscInvariant |||
            (if clockWallOffsetNs > 0L then clockFlagWallValid else 0)
        kWr64 clockFrame (offMagic * 1<bytes>) clockMagic
        kWr32 clockFrame (offFlags * 1<bytes>) flags
        kWr64 clockFrame (offTscFreqHz * 1<bytes>) clockFreqHz
        kWr32 clockFrame (offTscMult * 1<bytes>) (int clockMult)
        kWr32 clockFrame (offTscShift * 1<bytes>) clockShift
        kWr64 clockFrame (offTscBase * 1<bytes>) nowTsc
        kWr64 clockFrame (offMonoNsBase * 1<bytes>) monoNs
        kWr64 clockFrame (offWallUnixNsBase * 1<bytes>) wallNs
        kWr64 clockFrame (offTickCountMs * 1<bytes>) tickMs
        kWr64 clockFrame (offQpcFreqHz * 1<bytes>) defaultQpcFreqHz
        kWr64 clockFrame (offIrqTicks * 1<bytes>) irqCount
        kWr32 clockFrame (offKusdTickLow * 1<bytes>) (int (tickMs &&& 0xFFFFFFFFL))
        kWr64 clockFrame (offKusdInterrupt100ns * 1<bytes>) (monoNs / 100L)
        kWr64 clockFrame (offKusdSystem100ns * 1<bytes>) (ntEpochOffset100ns + wallNs / 100L)
        kWr64 clockFrame (offKusdTickCountQuad * 1<bytes>) tickMs
        ArchHw.dmb ()
        kWr32 clockFrame (offVersion * 1<bytes>) (ver + 2)
        clockLastIrqTicks <- irqCount
        clockLastRefreshTsc <- nowTsc

/// Initialize the global RO kernel clock page right after counter calibration.
let init (tscFreqHz: int64) (tsc0: int64) : unit =
    if tscFreqHz > 0L then
        if clockFrame = kptrNull then
            let f = pageAllocK ()
            if f = kptrNull then kernelPanic "clock page allocation failed"
            kZero f pageBytes
            clockFrame <- f
        if sharedClockPt = kptrNull then
            let pt = pageAllocK ()
            if pt = kptrNull then kernelPanic "clock page table allocation failed"
            kZero pt pageBytes
            let leaf =
                if ArchHw.isArm64 then
                    (int64 (paddrOfKva clockFrame) &&& 0x000FFFFFFFFFF000L) ||| clockRoNxFlags
                else
                    ArchMmu.roUserNxPte (paddrOfKva clockFrame) true
            kWr64 pt ((clockPagePtIndex * 8) * 1<bytes>) leaf
            sharedClockPt <- pt
        let struct (mult, shift) = calcMultShift tscFreqHz
        clockFreqHz <- tscFreqHz
        clockMult <- mult
        clockShift <- shift
        clockTsc0 <- tsc0
        clockLastMonoNs <- 0L
        clockInitialized <- true
        writeSnapshotLocked (ArchHw.rdCounter ()) 0L

/// Record the RTC wall-clock Unix epoch time (in nanoseconds) once read at boot.
let setWallUnixNs (unixNs: int64) : unit =
    if unixNs > 0L && isReady () then
        let nowTsc = ArchHw.rdCounter ()
        let elapsedNs = scaleTscDeltaNs (nowTsc - clockTsc0) clockMult clockShift
        clockWallOffsetNs <- unixNs - elapsedNs
        writeSnapshotLocked nowTsc (if clockLastIrqTicks < 0L then 0L else clockLastIrqTicks)

/// Refresh `tick_count_ms` and the seqlock clock anchor when a timer IRQ has
/// fired or at least ~1 ms has elapsed since the previous refresh (caller must be BSP).
let refresh (irqCounter: KPtr) : unit =
    if isReady () then
        let irqCount = if irqCounter = kptrNull then clockLastIrqTicks + 1L else kRd64 irqCounter 0<bytes>
        let nowTsc = ArchHw.rdCounter ()
        let elapsedTsc = nowTsc - clockLastRefreshTsc
        let oneMsTsc = if lyrTimeTscPerUs > 0L then lyrTimeTscPerUs * 1000L else 1000000L
        if irqCount <> clockLastIrqTicks || elapsedTsc >= oneMsTsc then
            writeSnapshotLocked nowTsc irqCount

/// Allocate and initialize a per-process RO status page (`win32_msg_seq`).
let allocProcStatusPage (pid: int64) : KPtr =
    let page = pageAllocK ()
    if page <> kptrNull then
        kZero page pageBytes
        kWr64 page (statusOffMagic * 1<bytes>) statusMagic
        kWr32 page (statusOffVersion * 1<bytes>) 1
        kWr32 page (statusOffFlags * 1<bytes>) statusFlagWin32MsgSeq
        kWr32 page (statusOffWin32MsgSeq * 1<bytes>) 0
        kWr32 page (statusOffWin32Pending * 1<bytes>) 0
        kWr64 page (statusOffProcessId * 1<bytes>) pid
    page

/// Atomically publish a new Win32/Prism surface event on a process's RO status page.
let notifyWin32Msg (statusPage: KPtr) : unit =
    if statusPage <> kptrNull then
        kWr32 statusPage (statusOffWin32Pending * 1<bytes>) 1
        ArchHw.dmb ()
        let next = kRd32 statusPage (statusOffWin32MsgSeq * 1<bytes>) + 1
        kWr32 statusPage (statusOffWin32MsgSeq * 1<bytes>) next

/// Bump a specific thread's message sequence slot (`tid & 63`) in addition to the process seq.
let notifyWin32ThreadMsg (statusPage: KPtr) (tid: int) : unit =
    if statusPage <> kptrNull then
        let slot = statusOffThreadMsgSeqBase + (tid &&& (statusThreadSeqSlots - 1)) * 4
        let nextT = kRd32 statusPage (slot * 1<bytes>) + 1
        kWr32 statusPage (slot * 1<bytes>) nextT
        notifyWin32Msg statusPage

/// Mark the Win32 message queue empty after confirming no unread events remain.
let clearWin32Pending (statusPage: KPtr) : unit =
    if statusPage <> kptrNull then
        ArchHw.dmb ()
        kWr32 statusPage (statusOffWin32Pending * 1<bytes>) 0

/// Free a per-process status page on process teardown.
let freeProcStatusPage (statusPage: KPtr) : unit =
    if statusPage <> kptrNull then
        pageFreeK statusPage

/// Read `len` bytes from the live kernel clock page into `dst[dstOff..]` (for diagnostics / readGuest).
let copyClockBytes (offset: int) (dst: byte[]) (dstOff: int) (len: int) : bool =
    if not (isReady ()) || offset < 0 || len < 0 || offset + len > int pageBytes ||
       dstOff < 0 || dstOff + len > dst.Length then false
    else
        for i = 0 to len - 1 do
            dst.[dstOff + i] <- byte (kRd8 clockFrame ((offset + i) * 1<bytes>))
        true

/// Read `len` bytes from a per-process status page into `dst[dstOff..]`.
let copyStatusBytes (statusPage: KPtr) (offset: int) (dst: byte[]) (dstOff: int) (len: int) : bool =
    if statusPage = kptrNull || offset < 0 || len < 0 || offset + len > int pageBytes ||
       dstOff < 0 || dstOff + len > dst.Length then false
    else
        for i = 0 to len - 1 do
            dst.[dstOff + i] <- byte (kRd8 statusPage ((offset + i) * 1<bytes>))
        true
#endif

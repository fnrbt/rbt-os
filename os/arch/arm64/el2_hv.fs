module ArchHv

// ============================================================================
// ARM64 EL2 Hardware Hypervisor (nVHE split: EL1 host kernel + thin EL2 stub).
//
// Follows os/ARCHITECTURE.md strictly:
//   - [<NoAlloc>] is reserved strictly for low-level EL2 trap / world-switch /
//     Stage-2 MMU primitives.
//   - VMM orchestration, virtual devices (vGICv3, vAIC hook, vPL011, vPSCI),
//     and FDT generation stay idiomatic managed F# with off-heap guest RAM.
//
// Supports BOTH 4 KiB (QEMU virt / Pi 5 / RK3588) and 16 KiB (Apple Silicon
// M1-M3) Stage-2 translation tables, hardware GICv3 list-register injection
// (ICH_LR0..3_EL2), virtual Generic Timer (CNTV_*_EL0 / PPI 27), PSCI v1.0,
// and boots unmodified ARM64 Linux kernels directly inside RBT-OS EL2.
// ============================================================================

open Raw

// ---- EL2 Hypercall & HAL Ops (slots 35..41 in os/arch/arm64/virt.S) --------

[<Literal>]
let HV_PING_MAGIC = 0x52425432L // "RBT2"

[<Literal>]
let SYSREG_ID_AA64MMFR0 = 0L
[<Literal>]
let SYSREG_ICH_VTR = 1L
[<Literal>]
let SYSREG_MIDR = 2L
[<Literal>]
let SYSREG_MPIDR = 3L
[<Literal>]
let SYSREG_CNTFRQ = 4L
[<Literal>]
let SYSREG_CNTVCT = 5L

[<NoAlloc>]
let el2Available () : bool =
#if HOST_TEST
    false
#else
    archHalCall0 35 <> 0L
#endif

[<NoAlloc>]
let el2Ping () : int64 =
#if HOST_TEST
    0L
#else
    archHalCall0 36
#endif

[<NoAlloc>]
let el2VcpuRunRaw (ctxPa: PAddr) : int =
#if HOST_TEST
    let _ = ctxPa
    -1
#else
    int (archHalCall1 37 (int64 ctxPa))
#endif

[<NoAlloc>]
let el2TlbiS2 (vttbr: uint64) (ipa: uint64) : unit =
#if HOST_TEST
    let _ = vttbr
    let _ = ipa
    ()
#else
    archHalCall2 38 (int64 vttbr) (int64 ipa) |> ignore
#endif

[<NoAlloc>]
let el2ReadSysreg (sel: int64) : uint64 =
#if HOST_TEST
    let _ = sel
    0UL
#else
    uint64 (archHalCall1 39 sel)
#endif

[<NoAlloc>]
let el2CacheCleanRange (basePa: PAddr) (bytes: int64) : unit =
#if HOST_TEST
    let _ = basePa
    let _ = bytes
    ()
#else
    if bytes > 0L then archHalCall2 40 (int64 basePa) bytes |> ignore
#endif

// ---- HvArm64VcpuCtx byte offsets (must match os/arch/arm64/el2_hv.S) -------

[<Literal>]
let CTX_G_ELR_EL2 = 0x100
[<Literal>]
let CTX_G_SPSR_EL2 = 0x108
[<Literal>]
let CTX_G_SP_EL0 = 0x110
[<Literal>]
let CTX_G_SP_EL1 = 0x118
[<Literal>]
let CTX_G_ELR_EL1 = 0x120
[<Literal>]
let CTX_G_SPSR_EL1 = 0x128
[<Literal>]
let CTX_G_SCTLR_EL1 = 0x130
[<Literal>]
let CTX_G_TTBR0_EL1 = 0x138
[<Literal>]
let CTX_G_TTBR1_EL1 = 0x140
[<Literal>]
let CTX_G_TCR_EL1 = 0x148
[<Literal>]
let CTX_G_MAIR_EL1 = 0x150
[<Literal>]
let CTX_G_VBAR_EL1 = 0x160
[<Literal>]
let CTX_G_CPACR_EL1 = 0x170
[<Literal>]
let CTX_G_TPIDR_EL0 = 0x178
[<Literal>]
let CTX_G_TPIDR_EL1 = 0x180
[<Literal>]
let CTX_G_CNTV_CTL = 0x1C0
[<Literal>]
let CTX_G_CNTV_CVAL = 0x1C8

[<Literal>]
let CTX_VTTBR_EL2 = 0x200
[<Literal>]
let CTX_VTCR_EL2 = 0x208
[<Literal>]
let CTX_HCR_EL2 = 0x210
[<Literal>]
let CTX_CNTVOFF_EL2 = 0x218
[<Literal>]
let CTX_VPIDR_EL2 = 0x220
[<Literal>]
let CTX_VMPIDR_EL2 = 0x228
[<Literal>]
let CTX_GIC_ENABLED = 0x230
[<Literal>]
let CTX_ICH_HCR_EL2 = 0x238
[<Literal>]
let CTX_ICH_VMCR_EL2 = 0x240
[<Literal>]
let CTX_ICH_AP1R0_EL2 = 0x248
[<Literal>]
let CTX_ICH_LR0_EL2 = 0x250
[<Literal>]
let CTX_ICH_LR1_EL2 = 0x258
[<Literal>]
let CTX_ICH_LR2_EL2 = 0x260
[<Literal>]
let CTX_ICH_LR3_EL2 = 0x268
[<Literal>]
let CTX_ICH_ELRSR_EL2 = 0x270
[<Literal>]
let CTX_ICH_MISR_EL2 = 0x278

[<Literal>]
let CTX_EXIT_VEC = 0x280
[<Literal>]
let CTX_ESR_EL2 = 0x288
[<Literal>]
let CTX_FAR_EL2 = 0x290
[<Literal>]
let CTX_HPFAR_EL2 = 0x298

// HCR_EL2 guest execution bits:
//   VM(0) | SWIO(1) | FMO(3) | IMO(4) | AMO(5) | TWI(13) | TSC(19) | RW(31)
[<Literal>]
let HCR_GUEST_BASE = 0x8008203BUL
[<Literal>]
let HCR_VI_BIT = 0x80UL       // HCR_EL2.VI (virtual IRQ pending, used by vAIC / non-GICv3)
[<Literal>]
let HCR_VF_BIT = 0x40UL       // HCR_EL2.VF (virtual FIQ pending, used by vAIC)

// ============================================================================
// Stage-2 MMU (4 KiB standard ARM64 AND 16 KiB Apple Silicon M1-M3)
// ============================================================================

module S2Mmu =

    [<Literal>]
    let Granule4K = 0
    [<Literal>]
    let Granule16K = 1

    // Stage-2 descriptor type bits [1:0]
    [<Literal>]
    let DescInvalid = 0UL
    [<Literal>]
    let DescBlock = 1UL
    [<Literal>]
    let DescTable = 3UL
    [<Literal>]
    let DescPage = 3UL

    // Stage-2 MemAttr [5:2] (direct encoding, no MAIR)
    [<Literal>]
    let MemAttrDevice_nGnRnE = 0x0UL
    [<Literal>]
    let MemAttrDevice_nGnRE = 0x1UL
    [<Literal>]
    let MemAttrNormalNC = 0x5UL
    [<Literal>]
    let MemAttrNormalWB = 0xFUL

    // Stage-2 S2AP [7:6]
    [<Literal>]
    let S2ApNone = 0UL
    [<Literal>]
    let S2ApRO = 1UL
    [<Literal>]
    let S2ApWO = 2UL
    [<Literal>]
    let S2ApRW = 3UL

    // Stage-2 Shareability [9:8]
    [<Literal>]
    let ShNone = 0UL
    [<Literal>]
    let ShOuter = 2UL
    [<Literal>]
    let ShInner = 3UL

    [<Literal>]
    let AfBit = 0x400UL                  // bit 10: Access Flag
    [<Literal>]
    let XnBit = 0x0040000000000000UL     // bit 54: Execute-Never

    [<NoAlloc>]
    let pageShift (granule: int) : int =
        if granule = Granule16K then 14 else 12

    [<NoAlloc>]
    let pageSize (granule: int) : uint64 =
        if granule = Granule16K then 16384UL else 4096UL

    [<NoAlloc>]
    let pageMask (granule: int) : uint64 =
        pageSize granule - 1UL

    [<NoAlloc>]
    let entriesPerTable (granule: int) : int =
        if granule = Granule16K then 2048 else 512

    [<NoAlloc>]
    let levelBits (granule: int) : int =
        if granule = Granule16K then 11 else 9

    [<NoAlloc>]
    let levelShift (granule: int) (level: int) : int =
        if granule = Granule16K then
            if level = 0 then 47
            elif level = 1 then 36
            elif level = 2 then 25
            else 14
        else
            if level = 0 then 39
            elif level = 1 then 30
            elif level = 2 then 21
            else 12

    [<NoAlloc>]
    let l2BlockSize (granule: int) : uint64 =
        // 4 KiB -> 2 MiB (1 << 21); 16 KiB -> 32 MiB (1 << 25)
        if granule = Granule16K then 0x2000000UL else 0x200000UL

    [<NoAlloc>]
    let oaMask (granule: int) : uint64 =
        if granule = Granule16K then 0x0000FFFFFFFFC000UL
        else 0x0000FFFFFFFFF000UL

    [<NoAlloc>]
    let levelIndex (granule: int) (level: int) (ipa: uint64) : int =
        let sh = levelShift granule level
        let maxEntries = if granule = Granule16K && level = 0 then 2UL else uint64 (entriesPerTable granule)
        int ((ipa >>> sh) &&& (maxEntries - 1UL))

    /// Starting translation level for a single unconcatenated Stage-2 root table.
    /// 4 KiB:  ipaBits <= 30 -> L2 (SL0=0), <= 39 -> L1 (SL0=1), <= 48 -> L0 (SL0=2).
    /// 16 KiB: ipaBits <= 36 -> L2 (SL0=0), <= 47 -> L1 (SL0=1), 48 -> L0 (SL0=2).
    [<NoAlloc>]
    let startLevel (granule: int) (ipaBits: int) : int =
        if ipaBits < 24 || ipaBits > 48 then -1
        elif granule = Granule16K then
            if ipaBits <= 36 then 2
            elif ipaBits <= 47 then 1
            else 0
        else
            if ipaBits <= 30 then 2
            elif ipaBits <= 39 then 1
            else 0

    /// VTCR_EL2.SL0 encoding for `startLevel`: L2 -> 0, L1 -> 1, L0 -> 2.
    [<NoAlloc>]
    let vtcrSl0 (startLvl: int) : uint64 =
        if startLvl = 2 then 0UL
        elif startLvl = 1 then 1UL
        else 2UL

    /// Encode VTCR_EL2 for 4 KiB or 16 KiB Stage-2 walks (WBWA Inner Shareable, RES1 bit 31).
    /// `ps`: Physical Address Size encoding (0=32b, 1=36b, 2=40b, 3=42b, 4=44b, 5=48b).
    [<NoAlloc>]
    let encodeVtcr (granule: int) (ipaBits: int) (ps: uint64) (vmid16: bool) : uint64 =
        let sl = startLevel granule ipaBits
        if sl < 0 || ps > 5UL then 0UL
        else
            let t0sz = uint64 (64 - ipaBits) &&& 0x3FUL
            let sl0 = vtcrSl0 sl
            let tg0 = if granule = Granule16K then 2UL else 0UL
            let irgn0 = 1UL // WBWA
            let orgn0 = 1UL // WBWA
            let sh0 = 3UL   // Inner Shareable
            let vs = if vmid16 then 1UL <<< 19 else 0UL
            let res1 = 1UL <<< 31
            t0sz
            ||| (sl0 <<< 6)
            ||| (irgn0 <<< 8)
            ||| (orgn0 <<< 10)
            ||| (sh0 <<< 12)
            ||| (tg0 <<< 14)
            ||| ((ps &&& 7UL) <<< 16)
            ||| vs
            ||| res1

    /// Encode VTTBR_EL2: VMID in [63:48], Stage-2 root PA in [47:0].
    [<NoAlloc>]
    let encodeVttbr (vmid: int) (rootPa: uint64) (vmid16: bool) : uint64 =
        let mask = if vmid16 then 0xFFFFUL else 0xFFUL
        ((uint64 vmid &&& mask) <<< 48) ||| (rootPa &&& 0x0000FFFFFFFFFFFFUL)

    /// Build a Stage-2 L3 page leaf descriptor.
    [<NoAlloc>]
    let makeLeafPage (hpa: uint64) (memAttr: uint64) (s2ap: uint64) (sh: uint64) (xn: bool) (granule: int) : uint64 =
        let paMasked = hpa &&& oaMask granule
        let xnBit = if xn then XnBit else 0UL
        paMasked
        ||| xnBit
        ||| AfBit
        ||| ((sh &&& 3UL) <<< 8)
        ||| ((s2ap &&& 3UL) <<< 6)
        ||| ((memAttr &&& 0xFUL) <<< 2)
        ||| DescPage

    /// Build a Stage-2 L2 block leaf descriptor (2 MiB for 4 KiB granule, 32 MiB for 16 KiB granule).
    [<NoAlloc>]
    let makeLeafBlockL2 (hpa: uint64) (memAttr: uint64) (s2ap: uint64) (sh: uint64) (xn: bool) (granule: int) : uint64 =
        let bMask = ~~~(l2BlockSize granule - 1UL) &&& 0x0000FFFFFFFFFFFFUL
        let xnBit = if xn then XnBit else 0UL
        (hpa &&& bMask)
        ||| xnBit
        ||| AfBit
        ||| ((sh &&& 3UL) <<< 8)
        ||| ((s2ap &&& 3UL) <<< 6)
        ||| ((memAttr &&& 0xFUL) <<< 2)
        ||| DescBlock

    [<NoAlloc>]
    let leafRamPage (hpa: uint64) (writable: bool) (executable: bool) (granule: int) : uint64 =
        makeLeafPage hpa MemAttrNormalWB (if writable then S2ApRW else S2ApRO) ShInner (not executable) granule

    [<NoAlloc>]
    let leafRamBlockL2 (hpa: uint64) (writable: bool) (executable: bool) (granule: int) : uint64 =
        makeLeafBlockL2 hpa MemAttrNormalWB (if writable then S2ApRW else S2ApRO) ShInner (not executable) granule

    [<NoAlloc>]
    let leafDevicePage (hpa: uint64) (granule: int) : uint64 =
        makeLeafPage hpa MemAttrDevice_nGnRE S2ApRW ShOuter true granule

    [<NoAlloc>]
    let private rd64Pa (pa: uint64) : uint64 =
        uint64 (kRd64 (kvaOfPaddr (paddrOf (int64 pa))) 0<bytes>)

    [<NoAlloc>]
    let private wr64Pa (pa: uint64) (v: uint64) : unit =
        kWr64 (kvaOfPaddr (paddrOf (int64 pa))) 0<bytes> (int64 v)

    [<NoAlloc>]
    let private s2Barrier () : unit =
#if HOST_TEST
        mfence ()
#else
        ArchHw.dsb ()
#endif

    [<NoAlloc>]
    let private zeroTablePa (pa: uint64) (granule: int) : unit =
        let sz = pageSize granule
        let mutable off = 0UL
        while off < sz do
            wr64Pa (pa + off) 0UL
            off <- off + 8UL

    /// Map a single L3 page (4 KiB or 16 KiB) in a Stage-2 table tree using `allocTable` callback.
    /// Splits an existing L2 block leaf safely if one already covers `ipa`.
    let mapPage
        (granule: int) (ipaBits: int) (rootPa: uint64)
        (ipa: uint64) (hpa: uint64) (desc: uint64)
        (allocTable: unit -> uint64) : bool =
        let pMask = pageMask granule
        let sl = startLevel granule ipaBits
        if sl < 0 || rootPa = 0UL || (rootPa &&& pMask) <> 0UL || (ipa &&& pMask) <> 0UL || (hpa &&& pMask) <> 0UL then
            false
        elif ipaBits < 48 && ipa >= (1UL <<< ipaBits) then
            false
        else
            let mutable tablePa = rootPa
            let mutable lvl = sl
            let mutable ok = true
            while ok && lvl < 3 do
                let idx = levelIndex granule lvl ipa
                let slotPa = tablePa + uint64 idx * 8UL
                let entry = rd64Pa slotPa
                let kind = entry &&& 3UL
                if kind = DescTable then
                    tablePa <- entry &&& oaMask granule
                    lvl <- lvl + 1
                elif kind = DescInvalid then
                    let child = allocTable ()
                    if child = 0UL || (child &&& pMask) <> 0UL then
                        ok <- false
                    else
                        zeroTablePa child granule
                        s2Barrier ()
                        wr64Pa slotPa ((child &&& oaMask granule) ||| DescTable)
                        s2Barrier ()
                        tablePa <- child
                        lvl <- lvl + 1
                elif kind = DescBlock && lvl = 2 then
                    // Split existing L2 block into L3 pages preserving attributes
                    let child = allocTable ()
                    if child = 0UL || (child &&& pMask) <> 0UL then
                        ok <- false
                    else
                        let bSz = l2BlockSize granule
                        let pSz = pageSize granule
                        let baseHpa = entry &&& ~~~(bSz - 1UL) &&& 0x0000FFFFFFFFFFFFUL
                        let leafAttrs = (entry &&& ~~~0x0000FFFFFFFFFFFFUL) ||| (entry &&& 0xFFCUL) ||| DescPage
                        let count = entriesPerTable granule
                        let mutable i = 0
                        while i < count do
                            wr64Pa (child + uint64 i * 8UL) ((baseHpa + uint64 i * pSz) ||| leafAttrs)
                            i <- i + 1
                        s2Barrier ()
                        wr64Pa slotPa ((child &&& oaMask granule) ||| DescTable)
                        s2Barrier ()
                        tablePa <- child
                        lvl <- lvl + 1
                else
                    ok <- false
            if not ok then false
            else
                let idx3 = levelIndex granule 3 ipa
                wr64Pa (tablePa + uint64 idx3 * 8UL) desc
                s2Barrier ()
                true

    /// Map one L2 block (2 MiB for 4 KiB granule, 32 MiB for 16 KiB granule).
    let mapBlockL2
        (granule: int) (ipaBits: int) (rootPa: uint64)
        (ipa: uint64) (hpa: uint64) (desc: uint64)
        (allocTable: unit -> uint64) : bool =
        let pMask = pageMask granule
        let bMask = l2BlockSize granule - 1UL
        let sl = startLevel granule ipaBits
        if sl < 0 || sl > 2 || rootPa = 0UL || (rootPa &&& pMask) <> 0UL || (ipa &&& bMask) <> 0UL || (hpa &&& bMask) <> 0UL then
            false
        elif ipaBits < 48 && ipa >= (1UL <<< ipaBits) then
            false
        else
            let mutable tablePa = rootPa
            let mutable lvl = sl
            let mutable ok = true
            while ok && lvl < 2 do
                let idx = levelIndex granule lvl ipa
                let slotPa = tablePa + uint64 idx * 8UL
                let entry = rd64Pa slotPa
                let kind = entry &&& 3UL
                if kind = DescTable then
                    tablePa <- entry &&& oaMask granule
                    lvl <- lvl + 1
                elif kind = DescInvalid then
                    let child = allocTable ()
                    if child = 0UL || (child &&& pMask) <> 0UL then
                        ok <- false
                    else
                        zeroTablePa child granule
                        s2Barrier ()
                        wr64Pa slotPa ((child &&& oaMask granule) ||| DescTable)
                        s2Barrier ()
                        tablePa <- child
                        lvl <- lvl + 1
                else
                    ok <- false
            if not ok then false
            else
                let idx2 = levelIndex granule 2 ipa
                let slotPa = tablePa + uint64 idx2 * 8UL
                let existing = rd64Pa slotPa
                // Refuse to overwrite an existing L3 table pointer (would leak table page)
                if (existing &&& 3UL) = DescTable then false
                else
                    wr64Pa slotPa desc
                    s2Barrier ()
                    true

    /// Unmap a single L3 page (sets descriptor to 0). Returns true if a valid L3 page was cleared.
    [<NoAlloc>]
    let unmapPage (granule: int) (ipaBits: int) (rootPa: uint64) (ipa: uint64) : bool =
        let sl = startLevel granule ipaBits
        if sl < 0 || rootPa = 0UL || (ipa &&& pageMask granule) <> 0UL then false
        elif ipaBits < 48 && ipa >= (1UL <<< ipaBits) then false
        else
            let mutable tablePa = rootPa
            let mutable lvl = sl
            let mutable ok = true
            while ok && lvl < 3 do
                let idx = levelIndex granule lvl ipa
                let entry = rd64Pa (tablePa + uint64 idx * 8UL)
                if (entry &&& 3UL) = DescTable then
                    tablePa <- entry &&& oaMask granule
                    lvl <- lvl + 1
                else
                    ok <- false
            if not ok then false
            else
                let slotPa = tablePa + uint64 (levelIndex granule 3 ipa) * 8UL
                let entry = rd64Pa slotPa
                if (entry &&& 3UL) <> DescPage then false
                else
                    wr64Pa slotPa 0UL
                    s2Barrier ()
                    true

    /// Walk a Stage-2 page table to translate `ipa` -> `(found, hpa, desc, leafLevel)`.
    let walk (granule: int) (ipaBits: int) (rootPa: uint64) (ipa: uint64) : struct (bool * uint64 * uint64 * int) =
        let sl = startLevel granule ipaBits
        if sl < 0 || rootPa = 0UL || (ipaBits < 48 && ipa >= (1UL <<< ipaBits)) then
            struct (false, 0UL, 0UL, -1)
        else
            let mutable tablePa = rootPa
            let mutable lvl = sl
            let mutable found = false
            let mutable resultHpa = 0UL
            let mutable resultDesc = 0UL
            let mutable resultLvl = -1
            let mutable walking = true
            while walking do
                let idx = levelIndex granule lvl ipa
                let entry = rd64Pa (tablePa + uint64 idx * 8UL)
                let kind = entry &&& 3UL
                if kind = DescInvalid then
                    walking <- false
                elif lvl = 3 then
                    if kind = DescPage then
                        let pMask = pageMask granule
                        resultHpa <- (entry &&& oaMask granule) ||| (ipa &&& pMask)
                        resultDesc <- entry
                        resultLvl <- 3
                        found <- true
                    walking <- false
                elif kind = DescBlock then
                    let span = 1UL <<< levelShift granule lvl
                    let offMask = span - 1UL
                    resultHpa <- (entry &&& ~~~offMask &&& 0x0000FFFFFFFFFFFFUL) ||| (ipa &&& offMask)
                    resultDesc <- entry
                    resultLvl <- lvl
                    found <- true
                    walking <- false
                elif kind = DescTable then
                    tablePa <- entry &&& oaMask granule
                    lvl <- lvl + 1
                else
                    walking <- false
            struct (found, resultHpa, resultDesc, resultLvl)

    /// Walk Stage-2 and return host PA only if the entire `[ipa, ipa + len)` lies in one mapped leaf.
    let hostRangePa (granule: int) (ipaBits: int) (rootPa: uint64) (ipa: uint64) (len: uint64) : uint64 =
        if len = 0UL then 0UL
        else
            let struct (ok, hpa, _, lvl) = walk granule ipaBits rootPa ipa
            if not ok then 0UL
            else
                let span = 1UL <<< levelShift granule lvl
                let off = ipa &&& (span - 1UL)
                if len <= span - off then hpa else 0UL

    /// VMID allocator (8-bit VMIDs 1..255; VMID 0 is reserved for host EL1).
    type VmidPool = { mutable NextVmid: int; MaxVmid: int; InUse: bool[] }

    let createVmidPool (vmid16: bool) : VmidPool =
        let cap = if vmid16 then 256 else 256
        { NextVmid = 1; MaxVmid = cap - 1; InUse = Array.zeroCreate cap }

    let allocVmid (pool: VmidPool) : int =
        let mutable found = 0
        let mutable tried = 0
        while found = 0 && tried < pool.MaxVmid do
            let cand = pool.NextVmid
            pool.NextVmid <- if cand >= pool.MaxVmid then 1 else cand + 1
            if not pool.InUse.[cand] then
                pool.InUse.[cand] <- true
                found <- cand
            tried <- tried + 1
        found

    let freeVmid (pool: VmidPool) (vmid: int) : unit =
        if vmid >= 1 && vmid <= pool.MaxVmid then
            pool.InUse.[vmid] <- false

// ============================================================================
// ESR_EL2 Exit Decoder (Stage-2 Aborts, HVC/SMC, WFI/WFE, Sysreg traps)
// ============================================================================

module EsrDecode =

    [<Literal>]
    let EC_UNKNOWN = 0x00
    [<Literal>]
    let EC_WFI_WFE = 0x01
    [<Literal>]
    let EC_HVC64 = 0x16
    [<Literal>]
    let EC_SMC64 = 0x17
    [<Literal>]
    let EC_SYSREG = 0x18
    [<Literal>]
    let EC_IABT_LOWER = 0x20
    [<Literal>]
    let EC_DABT_LOWER = 0x24

    [<Struct>]
    type DataAbortInfo =
        { Ipa: uint64
          Size: int         // 1, 2, 4, or 8 bytes
          IsWrite: bool
          SignExtend: bool
          RegIdx: int       // 0..30, or 31 for XZR/WZR
          Is64Bit: bool
          Isv: bool         // Instruction Syndrome Valid
          Dfsc: int }       // Data Fault Status Code (0x04..0x07 translation, 0x0C..0x0F perm)

    [<Struct>]
    type SysregInfo =
        { Op0: int
          Op1: int
          CRn: int
          CRm: int
          Op2: int
          Rt: int
          IsRead: bool }

    [<NoAlloc>]
    let ecOf (esr: uint64) : int = int ((esr >>> 26) &&& 0x3FUL)

    [<NoAlloc>]
    let issOf (esr: uint64) : uint64 = esr &&& 0x1FFFFFFUL

    [<NoAlloc>]
    let il32 (esr: uint64) : bool = ((esr >>> 25) &&& 1UL) <> 0UL

    /// Compute exact faulting IPA from HPFAR_EL2 (FIPA[43:4] = IPA[51:12]) and FAR_EL2[11:0].
    [<NoAlloc>]
    let faultIpa (hpfar: uint64) (far: uint64) : uint64 =
        ((hpfar &&& 0x00000FFFFFFFFFF0UL) <<< 8) ||| (far &&& 0xFFFUL)

    let decodeDataAbort (esr: uint64) (far: uint64) (hpfar: uint64) : DataAbortInfo =
        let iss = issOf esr
        let isv = ((iss >>> 24) &&& 1UL) <> 0UL
        let sas = int ((iss >>> 22) &&& 3UL)
        let sse = ((iss >>> 21) &&& 1UL) <> 0UL
        let srt = int ((iss >>> 16) &&& 0x1FUL)
        let sf = ((iss >>> 15) &&& 1UL) <> 0UL
        let wnr = ((iss >>> 6) &&& 1UL) <> 0UL
        let dfsc = int (iss &&& 0x3FUL)
        { Ipa = faultIpa hpfar far
          Size = 1 <<< sas
          IsWrite = wnr
          SignExtend = sse
          RegIdx = srt
          Is64Bit = sf
          Isv = isv
          Dfsc = dfsc }

    [<NoAlloc>]
    let isWfe (esr: uint64) : bool = (issOf esr &&& 1UL) <> 0UL

    [<NoAlloc>]
    let hvcImm16 (esr: uint64) : int = int (issOf esr &&& 0xFFFFUL)

    let decodeSysreg (esr: uint64) : SysregInfo =
        let iss = issOf esr
        { Op0 = int ((iss >>> 20) &&& 3UL)
          Op2 = int ((iss >>> 17) &&& 7UL)
          Op1 = int ((iss >>> 14) &&& 7UL)
          CRn = int ((iss >>> 10) &&& 0xFUL)
          Rt = int ((iss >>> 5) &&& 0x1FUL)
          CRm = int ((iss >>> 1) &&& 0xFUL)
          IsRead = (iss &&& 1UL) <> 0UL }

    [<NoAlloc>]
    let signExtend (value: uint64) (size: int) (is64: bool) : uint64 =
        let signed =
            if size = 1 then uint64 (int64 (sbyte (value &&& 0xFFUL)))
            elif size = 2 then uint64 (int64 (int16 (value &&& 0xFFFFUL)))
            elif size = 4 then uint64 (int64 (int32 (value &&& 0xFFFFFFFFUL)))
            else value
        if is64 then signed else signed &&& 0xFFFFFFFFUL

// ============================================================================
// Virtual GICv3 (GICD + GICR MMIO & ICH_LR0..3_EL2 hardware injection)
// + Apple Silicon M1-M3 Virtual AIC hook (VAic)
// ============================================================================

module VGicV3 =

    [<Literal>]
    let GICD_BASE = 0x08000000UL
    [<Literal>]
    let GICD_SIZE = 0x00010000UL
    [<Literal>]
    let GICR_BASE = 0x080A0000UL
    [<Literal>]
    let GICR_STRIDE = 0x00020000UL
    [<Literal>]
    let MAX_INTIDS = 128
    [<Literal>]
    let VTIMER_PPI = 27
    [<Literal>]
    let UART_SPI = 33

    // ICH_LR bit fields (ARM GICv3 Architecture Specification)
    [<Literal>]
    let LR_STATE_SHIFT = 62
    [<Literal>]
    let LR_STATE_INVALID = 0UL
    [<Literal>]
    let LR_STATE_PENDING = 1UL
    [<Literal>]
    let LR_STATE_ACTIVE = 2UL
    [<Literal>]
    let LR_GROUP1 = 0x1000000000000000UL // bit 60 = Group 1 NS

    type State =
        { NumVcpus: int
          mutable DistCtlr: uint32
          mutable RedistCtlr: uint32
          mutable RedistWaker: uint32
          Enabled: uint32[]     // 4 words = 128 INTIDs (word 0 = SGI/PPI 0..31, words 1..3 = SPI 32..127)
          Pending: uint32[]     // 4 words = 128 INTIDs
          Active: uint32[]      // 4 words = 128 INTIDs
          Group1: uint32[]      // 4 words = 128 INTIDs (default 0xFFFFFFFF)
          Priority: byte[]      // 128 bytes (default 0xA0)
          Config: uint32[]      // 8 words (2 bits per INTID)
          Router: uint64[] }    // 128 words (SPI affinity routing)

    let create (numVcpus: int) : State =
        let n = if numVcpus < 1 then 1 else numVcpus
        { NumVcpus = n
          DistCtlr = 0x10u // ARE_NS = 1
          RedistCtlr = 0u
          RedistWaker = 0u
          Enabled = Array.zeroCreate 4
          Pending = Array.zeroCreate 4
          Active = Array.zeroCreate 4
          Group1 = [| 0xFFFFFFFFu; 0xFFFFFFFFu; 0xFFFFFFFFu; 0xFFFFFFFFu |]
          Priority = Array.create MAX_INTIDS 0xA0uy
          Config = Array.zeroCreate 8
          Router = Array.zeroCreate MAX_INTIDS }

    let isEnabled (g: State) (intid: int) : bool =
        if intid < 0 || intid >= MAX_INTIDS then false
        else (g.Enabled.[intid >>> 5] &&& (1u <<< (intid &&& 31))) <> 0u

    let isPending (g: State) (intid: int) : bool =
        if intid < 0 || intid >= MAX_INTIDS then false
        else (g.Pending.[intid >>> 5] &&& (1u <<< (intid &&& 31))) <> 0u

    let setPending (g: State) (intid: int) : unit =
        if intid >= 0 && intid < MAX_INTIDS then
            let w = intid >>> 5
            g.Pending.[w] <- g.Pending.[w] ||| (1u <<< (intid &&& 31))

    let clearPending (g: State) (intid: int) : unit =
        if intid >= 0 && intid < MAX_INTIDS then
            let w = intid >>> 5
            g.Pending.[w] <- g.Pending.[w] &&& ~~~(1u <<< (intid &&& 31))

    let hasPendingEnabled (g: State) : bool =
        let mutable any = false
        let mutable w = 0
        while w < 4 && not any do
            if (g.Pending.[w] &&& g.Enabled.[w]) <> 0u then any <- true
            w <- w + 1
        any

    [<NoAlloc>]
    let encodeLr (intid: int) (priority: byte) : uint64 =
        (LR_STATE_PENDING <<< LR_STATE_SHIFT)
        ||| LR_GROUP1
        ||| (uint64 priority <<< 48)
        ||| (uint64 intid &&& 0xFFFFFFFFUL)

    [<NoAlloc>]
    let lrState (lr: uint64) : uint64 = (lr >>> LR_STATE_SHIFT) &&& 3UL

    [<NoAlloc>]
    let lrIntid (lr: uint64) : int = int (lr &&& 0xFFFFFFFFUL)

    /// Sync pending+enabled virtual interrupts into the 4 hardware ICH_LR0..3_EL2 slots.
    /// Avoids duplicate injection of any INTID that is already Pending or Active in a live LR.
    let syncToLrs (g: State) (lrs: uint64[]) : int =
        let mutable injected = 0
        // Scan all 4 words of Pending & Enabled
        let mutable w = 0
        while w < 4 do
            let mutable mask = g.Pending.[w] &&& g.Enabled.[w]
            while mask <> 0u do
                let mutable bit = 0
                while bit < 32 && (mask &&& (1u <<< bit)) = 0u do bit <- bit + 1
                let intid = (w <<< 5) ||| bit
                mask <- mask &&& ~~~(1u <<< bit)
                // Check if already present in any live LR
                let mutable present = false
                let mutable freeSlot = -1
                let mutable s = 0
                while s < 4 do
                    let lr = lrs.[s]
                    let st = lrState lr
                    if st = LR_STATE_INVALID then
                        if freeSlot < 0 then freeSlot <- s
                    elif lrIntid lr = intid then
                        present <- true
                    s <- s + 1
                if not present && freeSlot >= 0 then
                    lrs.[freeSlot] <- encodeLr intid g.Priority.[intid]
                    clearPending g intid
                    injected <- injected + 1
            w <- w + 1
        injected

    let private readPriority (g: State) (baseOff: int) (size: int) : uint64 =
        let mutable v = 0UL
        let mutable i = 0
        while i < size do
            let idx = baseOff + i
            let b = if idx >= 0 && idx < MAX_INTIDS then uint64 g.Priority.[idx] else 0xA0UL
            v <- v ||| (b <<< (i * 8))
            i <- i + 1
        v

    let private writePriority (g: State) (baseOff: int) (size: int) (value: uint64) : unit =
        let mutable i = 0
        while i < size do
            let idx = baseOff + i
            if idx >= 0 && idx < MAX_INTIDS then
                g.Priority.[idx] <- byte ((value >>> (i * 8)) &&& 0xFFUL)
            i <- i + 1

    /// GICD MMIO read (offset relative to GICD_BASE = 0x08000000).
    let distRead (g: State) (off: uint64) (size: int) : uint64 =
        let o = int off
        if o = 0x0000 then uint64 (g.DistCtlr ||| 0x10u) // ARE_NS=1, RWP=0
        elif o = 0x0004 then
            // GICD_TYPER: ITLinesNumber=3 (128 INTIDs), IDbits=9 (10-bit INTIDs)
            0x00480003UL
        elif o = 0x0008 then 0x0102043BUL // GICD_IIDR (ARM Ltd)
        elif o = 0xFFE8 then 0x30UL       // GICD_PIDR2: ArchRev = 3 (GICv3)
        elif o >= 0x0080 && o < 0x0090 then uint64 g.Group1.[(o - 0x0080) >>> 2]
        elif o >= 0x0100 && o < 0x0110 then uint64 g.Enabled.[(o - 0x0100) >>> 2]
        elif o >= 0x0180 && o < 0x0190 then uint64 g.Enabled.[(o - 0x0180) >>> 2]
        elif o >= 0x0200 && o < 0x0210 then uint64 g.Pending.[(o - 0x0200) >>> 2]
        elif o >= 0x0280 && o < 0x0290 then uint64 g.Pending.[(o - 0x0280) >>> 2]
        elif o >= 0x0300 && o < 0x0310 then uint64 g.Active.[(o - 0x0300) >>> 2]
        elif o >= 0x0380 && o < 0x0390 then uint64 g.Active.[(o - 0x0380) >>> 2]
        elif o >= 0x0400 && o < 0x0480 then readPriority g (o - 0x0400) size
        elif o >= 0x0C00 && o < 0x0C20 then uint64 g.Config.[(o - 0x0C00) >>> 2]
        elif o >= 0x6000 && o < 0x6400 then
            let idx = (o - 0x6000) >>> 3
            if idx >= 0 && idx < MAX_INTIDS then g.Router.[idx] else 0UL
        else 0UL

    /// GICD MMIO write (offset relative to GICD_BASE).
    let distWrite (g: State) (off: uint64) (size: int) (value: uint64) : unit =
        let o = int off
        let v32 = uint32 (value &&& 0xFFFFFFFFUL)
        if o = 0x0000 then g.DistCtlr <- (v32 &&& 0x37u) ||| 0x10u
        elif o >= 0x0080 && o < 0x0090 then g.Group1.[(o - 0x0080) >>> 2] <- v32
        elif o >= 0x0100 && o < 0x0110 then
            let w = (o - 0x0100) >>> 2
            g.Enabled.[w] <- g.Enabled.[w] ||| v32
        elif o >= 0x0180 && o < 0x0190 then
            let w = (o - 0x0180) >>> 2
            g.Enabled.[w] <- g.Enabled.[w] &&& ~~~v32
        elif o >= 0x0200 && o < 0x0210 then
            let w = (o - 0x0200) >>> 2
            g.Pending.[w] <- g.Pending.[w] ||| v32
        elif o >= 0x0280 && o < 0x0290 then
            let w = (o - 0x0280) >>> 2
            g.Pending.[w] <- g.Pending.[w] &&& ~~~v32
        elif o >= 0x0300 && o < 0x0310 then
            let w = (o - 0x0300) >>> 2
            g.Active.[w] <- g.Active.[w] ||| v32
        elif o >= 0x0380 && o < 0x0390 then
            let w = (o - 0x0380) >>> 2
            g.Active.[w] <- g.Active.[w] &&& ~~~v32
        elif o >= 0x0400 && o < 0x0480 then writePriority g (o - 0x0400) size value
        elif o >= 0x0C00 && o < 0x0C20 then g.Config.[(o - 0x0C00) >>> 2] <- v32
        elif o >= 0x6000 && o < 0x6400 then
            let idx = (o - 0x6000) >>> 3
            if idx >= 0 && idx < MAX_INTIDS then g.Router.[idx] <- value

    /// GICR MMIO read (offset relative to GICR_BASE = 0x080A0000).
    let redistRead (g: State) (off: uint64) (size: int) : uint64 =
        let cpuIdx = int (off / GICR_STRIDE)
        let localOff = int (off % GICR_STRIDE)
        if localOff < 0x10000 then
            // RD_base
            if localOff = 0x0000 then uint64 g.RedistCtlr
            elif localOff = 0x0004 then 0x0102043BUL // GICR_IIDR
            elif localOff = 0x0008 then
                let isLast = if cpuIdx >= g.NumVcpus - 1 then (1UL <<< 4) else 0UL
                let lo = (uint64 cpuIdx <<< 8) ||| isLast
                let hi = uint64 cpuIdx // Affinity = cpuIdx
                if size = 8 then lo ||| (hi <<< 32) else lo
            elif localOff = 0x000C then uint64 cpuIdx // high half of GICR_TYPER
            elif localOff = 0x0014 then uint64 g.RedistWaker
            elif localOff = 0xFFE8 then 0x30UL // GICR_PIDR2: ArchRev = 3 (GICv3)
            else 0UL
        else
            // SGI_base (+0x10000)
            let s = localOff - 0x10000
            if s = 0x0080 then uint64 g.Group1.[0]
            elif s = 0x0100 || s = 0x0180 then uint64 g.Enabled.[0]
            elif s = 0x0200 || s = 0x0280 then uint64 g.Pending.[0]
            elif s = 0x0300 || s = 0x0380 then uint64 g.Active.[0]
            elif s >= 0x0400 && s < 0x0420 then readPriority g (s - 0x0400) size
            elif s = 0x0C00 then uint64 g.Config.[0]
            elif s = 0x0C04 then uint64 g.Config.[1]
            else 0UL

    /// GICR MMIO write (offset relative to GICR_BASE).
    let redistWrite (g: State) (off: uint64) (size: int) (value: uint64) : unit =
        let localOff = int (off % GICR_STRIDE)
        let v32 = uint32 (value &&& 0xFFFFFFFFUL)
        if localOff < 0x10000 then
            if localOff = 0x0000 then g.RedistCtlr <- v32 &&& 1u
            elif localOff = 0x0014 then
                // GICR_WAKER: clearing ProcessorSleep (bit 1) immediately clears ChildrenAsleep (bit 2)
                if (v32 &&& 2u) = 0u then g.RedistWaker <- 0u
                else g.RedistWaker <- 6u
        else
            let s = localOff - 0x10000
            if s = 0x0080 then g.Group1.[0] <- v32
            elif s = 0x0100 then g.Enabled.[0] <- g.Enabled.[0] ||| v32
            elif s = 0x0180 then g.Enabled.[0] <- g.Enabled.[0] &&& ~~~v32
            elif s = 0x0200 then g.Pending.[0] <- g.Pending.[0] ||| v32
            elif s = 0x0280 then g.Pending.[0] <- g.Pending.[0] &&& ~~~v32
            elif s = 0x0300 then g.Active.[0] <- g.Active.[0] ||| v32
            elif s = 0x0380 then g.Active.[0] <- g.Active.[0] &&& ~~~v32
            elif s >= 0x0400 && s < 0x0420 then writePriority g (s - 0x0400) size value
            elif s = 0x0C00 then g.Config.[0] <- v32
            elif s = 0x0C04 then g.Config.[1] <- v32

// ============================================================================
// Virtual Apple Interrupt Controller (vAIC) Hook for Apple Silicon M1-M3
// ============================================================================

module VAic =

    [<Literal>]
    let AIC_INFO = 0x0004
    [<Literal>]
    let AIC_WHOAMI = 0x2000
    [<Literal>]
    let AIC_EVENT = 0x2004
    [<Literal>]
    let AIC_MASK_SET_BASE = 0x4100
    [<Literal>]
    let AIC_MASK_CLR_BASE = 0x4180

    type State =
        { mutable PendingMask: uint64
          mutable MaskedBits: uint64
          mutable TimerFiqPending: bool }

    let create () : State =
        { PendingMask = 0UL; MaskedBits = 0xFFFFFFFFFFFFFFFFUL; TimerFiqPending = false }

    let assertHwIrq (a: State) (irq: int) : unit =
        if irq >= 0 && irq < 64 then a.PendingMask <- a.PendingMask ||| (1UL <<< irq)

    let assertTimerFiq (a: State) (pending: bool) : unit =
        a.TimerFiqPending <- pending

    /// Compute HCR_EL2.VI / HCR_EL2.VF bits for bare-metal Apple Silicon EL2 guests.
    let hcrVirtualBits (a: State) : uint64 =
        let activeIrqs = a.PendingMask &&& ~~~a.MaskedBits
        let vi = if activeIrqs <> 0UL then HCR_VI_BIT else 0UL
        let vf = if a.TimerFiqPending then HCR_VF_BIT else 0UL
        vi ||| vf

    let mmioRead (a: State) (off: int) : uint32 =
        if off = AIC_INFO then 64u // 64 virtual IRQs
        elif off = AIC_WHOAMI then 0u
        elif off = AIC_EVENT then
            let active = a.PendingMask &&& ~~~a.MaskedBits
            if active = 0UL then 0u
            else
                let mutable bit = 0
                while bit < 64 && (active &&& (1UL <<< bit)) = 0UL do bit <- bit + 1
                a.PendingMask <- a.PendingMask &&& ~~~(1UL <<< bit)
                (1u <<< 16) ||| uint32 bit // EVENT_TYPE_HW=1 | irq
        else 0u

    let mmioWrite (a: State) (off: int) (value: uint32) : unit =
        if off = AIC_MASK_SET_BASE then a.MaskedBits <- a.MaskedBits ||| uint64 value
        elif off = AIC_MASK_CLR_BASE then a.MaskedBits <- a.MaskedBits &&& ~~~(uint64 value)

// ============================================================================
// Virtual PL011 UART (IPA 0x09000000, SPI 1 = INTID 33)
// ============================================================================

module VPl011 =

    [<Literal>]
    let BASE = 0x09000000UL
    [<Literal>]
    let SIZE = 0x00001000UL

    type State =
        { mutable Cr: uint32
          mutable LcrH: uint32
          mutable Ibrd: uint32
          mutable Fbrd: uint32
          mutable Ifls: uint32
          mutable Imsc: uint32
          mutable Ris: uint32
          LineBuf: byte[]
          mutable LineLen: int
          mutable TxCount: int64
          EmitLine: byte[] -> int -> unit }

    let create (emitLine: byte[] -> int -> unit) : State =
        { Cr = 0x301u
          LcrH = 0u
          Ibrd = 0u
          Fbrd = 0u
          Ifls = 0x12u
          Imsc = 0u
          Ris = 0x20u // TXRIS ready
          LineBuf = Array.zeroCreate 512
          LineLen = 0
          TxCount = 0L
          EmitLine = emitLine }

    let irqAsserted (u: State) : bool = (u.Ris &&& u.Imsc) <> 0u

    let flushLine (u: State) : unit =
        if u.LineLen > 0 then
            u.EmitLine u.LineBuf u.LineLen
            u.LineLen <- 0

    let mmioRead (u: State) (off: uint64) : uint64 =
        let o = int off
        if o = 0x00 then 0UL
        elif o = 0x18 then 0x90UL // FR: TXFE | RXFE (ready for TX, RX empty)
        elif o = 0x24 then uint64 u.Ibrd
        elif o = 0x28 then uint64 u.Fbrd
        elif o = 0x2C then uint64 u.LcrH
        elif o = 0x30 then uint64 u.Cr
        elif o = 0x34 then uint64 u.Ifls
        elif o = 0x38 then uint64 u.Imsc
        elif o = 0x3C then uint64 u.Ris
        elif o = 0x40 then uint64 (u.Ris &&& u.Imsc) // MIS
        elif o = 0xFE0 then 0x11UL // AMBA PrimeCell PL011 r1p4 PeriphID0..3
        elif o = 0xFE4 then 0x10UL
        elif o = 0xFE8 then 0x14UL
        elif o = 0xFEC then 0x00UL
        elif o = 0xFF0 then 0x0DUL // PrimeCellID0..3 = 0xB105F00D
        elif o = 0xFF4 then 0xF0UL
        elif o = 0xFF8 then 0x05UL
        elif o = 0xFFC then 0xB1UL
        else 0UL

    let mmioWrite (u: State) (off: uint64) (value: uint64) : unit =
        let o = int off
        let v32 = uint32 (value &&& 0xFFFFFFFFUL)
        if o = 0x00 then
            let ch = byte (v32 &&& 0xFFu)
            u.TxCount <- u.TxCount + 1L
            u.Ris <- u.Ris ||| 0x20u // TXRIS stays asserted (FIFO empty)
            if ch = 10uy then
                flushLine u
            elif ch <> 13uy && ch <> 0uy then
                if u.LineLen >= u.LineBuf.Length then flushLine u
                u.LineBuf.[u.LineLen] <- ch
                u.LineLen <- u.LineLen + 1
        elif o = 0x24 then u.Ibrd <- v32
        elif o = 0x28 then u.Fbrd <- v32
        elif o = 0x2C then u.LcrH <- v32
        elif o = 0x30 then u.Cr <- v32
        elif o = 0x34 then u.Ifls <- v32
        elif o = 0x38 then u.Imsc <- v32 &&& 0x7FFu
        elif o = 0x44 then u.Ris <- (u.Ris &&& ~~~v32) ||| 0x20u // ICR

// ============================================================================
// Virtual PSCI v1.0 & SMCCC v1.1 (HVC64 EC=0x16 & SMC64 EC=0x17)
// ============================================================================

module VPsci =

    [<Literal>]
    let SMCCC_VERSION = 0x80000000UL
    [<Literal>]
    let SMCCC_ARCH_FEATURES = 0x80000001UL
    [<Literal>]
    let PSCI_VERSION = 0x84000000UL
    [<Literal>]
    let PSCI_CPU_SUSPEND_32 = 0x84000001UL
    [<Literal>]
    let PSCI_CPU_OFF = 0x84000002UL
    [<Literal>]
    let PSCI_CPU_ON_32 = 0x84000003UL
    [<Literal>]
    let PSCI_AFFINITY_INFO_32 = 0x84000004UL
    [<Literal>]
    let PSCI_MIGRATE_INFO_TYPE = 0x84000006UL
    [<Literal>]
    let PSCI_SYSTEM_OFF = 0x84000008UL
    [<Literal>]
    let PSCI_SYSTEM_RESET = 0x84000009UL
    [<Literal>]
    let PSCI_FEATURES = 0x8400000AUL
    [<Literal>]
    let PSCI_CPU_SUSPEND_64 = 0xC4000001UL
    [<Literal>]
    let PSCI_CPU_ON_64 = 0xC4000003UL
    [<Literal>]
    let PSCI_AFFINITY_INFO_64 = 0xC4000004UL

    [<Literal>]
    let PSCI_SUCCESS = 0L
    [<Literal>]
    let PSCI_NOT_SUPPORTED = -1L
    [<Literal>]
    let PSCI_INVALID_PARAMETERS = -2L
    [<Literal>]
    let PSCI_ALREADY_ON = -4L

    type Action =
        | PsciContinue of retVal: int64
        | PsciCpuOn of targetMpidr: uint64 * entryIpa: uint64 * contextId: uint64 * retVal: int64
        | PsciCpuOff
        | PsciSystemOff
        | PsciSystemReset

    let handle (numVcpus: int) (fnId: uint64) (x1: uint64) (x2: uint64) (x3: uint64) : Action =
        let fid = fnId &&& 0xFFFFFFFFUL
        if fid = PSCI_VERSION then
            PsciContinue 0x00010000L // PSCI v1.0
        elif fid = SMCCC_VERSION then
            PsciContinue 0x00010001L // SMCCC v1.1
        elif fid = SMCCC_ARCH_FEATURES then
            let query = x1 &&& 0xFFFFFFFFUL
            PsciContinue (if query = SMCCC_VERSION then PSCI_SUCCESS else PSCI_NOT_SUPPORTED)
        elif fid = PSCI_FEATURES then
            let query = x1 &&& 0xFFFFFFFFUL
            let supported =
                query = PSCI_VERSION || query = PSCI_CPU_OFF || query = PSCI_CPU_ON_32 || query = PSCI_CPU_ON_64 ||
                query = PSCI_SYSTEM_OFF || query = PSCI_SYSTEM_RESET || query = PSCI_FEATURES ||
                query = PSCI_AFFINITY_INFO_32 || query = PSCI_AFFINITY_INFO_64 || query = PSCI_MIGRATE_INFO_TYPE ||
                query = PSCI_CPU_SUSPEND_32 || query = PSCI_CPU_SUSPEND_64 || query = SMCCC_VERSION
            PsciContinue (if supported then PSCI_SUCCESS else PSCI_NOT_SUPPORTED)
        elif fid = PSCI_MIGRATE_INFO_TYPE then
            PsciContinue 2L // Trusted OS not present
        elif fid = PSCI_CPU_SUSPEND_32 || fid = PSCI_CPU_SUSPEND_64 then
            PsciContinue PSCI_SUCCESS
        elif fid = PSCI_AFFINITY_INFO_32 || fid = PSCI_AFFINITY_INFO_64 then
            if x1 = 0UL then PsciContinue 0L // CPU 0 ON
            elif x1 < uint64 numVcpus then PsciContinue 1L // secondary OFF
            else PsciContinue PSCI_INVALID_PARAMETERS
        elif fid = PSCI_CPU_ON_32 || fid = PSCI_CPU_ON_64 then
            if x1 = 0UL then PsciContinue PSCI_ALREADY_ON
            elif x1 < uint64 numVcpus then PsciCpuOn (x1, x2, x3, PSCI_SUCCESS)
            else PsciContinue PSCI_INVALID_PARAMETERS
        elif fid = PSCI_CPU_OFF then
            PsciCpuOff
        elif fid = PSCI_SYSTEM_OFF then
            PsciSystemOff
        elif fid = PSCI_SYSTEM_RESET then
            PsciSystemReset
        else
            PsciContinue PSCI_NOT_SUPPORTED

// ============================================================================
// Pure-F# ARM64 Guest Flattened Device Tree (FDT v17) Builder
// ============================================================================

module GuestFdt =

    [<Literal>]
    let FDT_MAGIC = 0xD00DFEEDu
    [<Literal>]
    let FDT_BEGIN_NODE = 1u
    [<Literal>]
    let FDT_END_NODE = 2u
    [<Literal>]
    let FDT_PROP = 3u
    [<Literal>]
    let FDT_END = 9u

    type private Builder =
        { StructBuf: byte[]
          mutable StructLen: int
          StrBuf: byte[]
          mutable StrLen: int }

    let private emitU32 (buf: byte[]) (pos: int) (v: uint32) : unit =
        buf.[pos] <- byte ((v >>> 24) &&& 0xFFu)
        buf.[pos + 1] <- byte ((v >>> 16) &&& 0xFFu)
        buf.[pos + 2] <- byte ((v >>> 8) &&& 0xFFu)
        buf.[pos + 3] <- byte (v &&& 0xFFu)

    let private pushU32 (b: Builder) (v: uint32) : unit =
        emitU32 b.StructBuf b.StructLen v
        b.StructLen <- b.StructLen + 4

    let private pushBytesAligned (b: Builder) (data: byte[]) (len: int) : unit =
        let mutable i = 0
        while i < len do
            b.StructBuf.[b.StructLen + i] <- data.[i]
            i <- i + 1
        b.StructLen <- b.StructLen + len
        while (b.StructLen &&& 3) <> 0 do
            b.StructBuf.[b.StructLen] <- 0uy
            b.StructLen <- b.StructLen + 1

    let private asciiBytes (s: string) (withNul: bool) : byte[] =
        let len = if withNul then s.Length + 1 else s.Length
        let arr = Array.zeroCreate<byte> len
        let mutable i = 0
        while i < s.Length do
            arr.[i] <- byte s.[i]
            i <- i + 1
        arr

    let private internStr (b: Builder) (name: string) : uint32 =
        let off = b.StrLen
        let mutable i = 0
        while i < name.Length do
            b.StrBuf.[b.StrLen] <- byte name.[i]
            b.StrLen <- b.StrLen + 1
            i <- i + 1
        b.StrBuf.[b.StrLen] <- 0uy
        b.StrLen <- b.StrLen + 1
        uint32 off

    let private beginNode (b: Builder) (name: string) : unit =
        pushU32 b FDT_BEGIN_NODE
        let raw = asciiBytes name true
        pushBytesAligned b raw raw.Length

    let private endNode (b: Builder) : unit = pushU32 b FDT_END_NODE

    let private propRaw (b: Builder) (name: string) (data: byte[]) (len: int) : unit =
        let nameOff = internStr b name
        pushU32 b FDT_PROP
        pushU32 b (uint32 len)
        pushU32 b nameOff
        pushBytesAligned b data len

    let private propEmpty (b: Builder) (name: string) : unit =
        propRaw b name [||] 0

    let private propU32 (b: Builder) (name: string) (v: uint32) : unit =
        let d = Array.zeroCreate<byte> 4
        emitU32 d 0 v
        propRaw b name d 4

    let private propU32s (b: Builder) (name: string) (vals: uint32[]) : unit =
        let d = Array.zeroCreate<byte> (vals.Length * 4)
        let mutable i = 0
        while i < vals.Length do
            emitU32 d (i * 4) vals.[i]
            i <- i + 1
        propRaw b name d d.Length

    let private propU64 (b: Builder) (name: string) (v: uint64) : unit =
        propU32s b name [| uint32 (v >>> 32); uint32 (v &&& 0xFFFFFFFFUL) |]

    let private propStr (b: Builder) (name: string) (value: string) : unit =
        let raw = asciiBytes value true
        propRaw b name raw raw.Length

    let private propStrList (b: Builder) (name: string) (values: string[]) : unit =
        let mutable total = 0
        let mutable i = 0
        while i < values.Length do
            total <- total + values.[i].Length + 1
            i <- i + 1
        let d = Array.zeroCreate<byte> total
        let mutable pos = 0
        i <- 0
        while i < values.Length do
            let s = values.[i]
            let mutable j = 0
            while j < s.Length do
                d.[pos] <- byte s.[j]
                pos <- pos + 1
                j <- j + 1
            d.[pos] <- 0uy
            pos <- pos + 1
            i <- i + 1
        propRaw b name d d.Length

    /// Build a complete, Linux-validated ARM64 virt FDT (GICv3, arch_timer, PSCI v1.0, PL011, RAM, initrd).
    let build (ramBaseIpa: uint64) (ramSize: uint64) (numCpus: int) (bootargs: string) (initrdStart: uint64) (initrdEnd: uint64) : byte[] =
        let b =
            { StructBuf = Array.zeroCreate 8192
              StructLen = 0
              StrBuf = Array.zeroCreate 2048
              StrLen = 0 }
        let nCpus = if numCpus < 1 then 1 else numCpus

        beginNode b ""
        propStr b "compatible" "linux,dummy-virt"
        propStr b "model" "RBT-OS ARM64 EL2 Guest"
        propU32 b "#address-cells" 2u
        propU32 b "#size-cells" 2u
        propU32 b "interrupt-parent" 1u

        // /chosen
        beginNode b "chosen"
        propStr b "bootargs" bootargs
        propStr b "stdout-path" "/pl011@9000000"
        if initrdEnd > initrdStart then
            propU64 b "linux,initrd-start" initrdStart
            propU64 b "linux,initrd-end" initrdEnd
        endNode b

        // /memory@40000000
        beginNode b "memory@40000000"
        propStr b "device_type" "memory"
        propU32s b "reg"
            [| uint32 (ramBaseIpa >>> 32); uint32 (ramBaseIpa &&& 0xFFFFFFFFUL)
               uint32 (ramSize >>> 32); uint32 (ramSize &&& 0xFFFFFFFFUL) |]
        endNode b

        // /cpus
        beginNode b "cpus"
        propU32 b "#address-cells" 1u
        propU32 b "#size-cells" 0u
        let mutable c = 0
        while c < nCpus do
            beginNode b (if c = 0 then "cpu@0" elif c = 1 then "cpu@1" else "cpu@2")
            propStr b "device_type" "cpu"
            propStr b "compatible" "arm,cortex-a72"
            propU32 b "reg" (uint32 c)
            propStr b "enable-method" "psci"
            endNode b
            c <- c + 1
        endNode b

        // /psci
        beginNode b "psci"
        propStrList b "compatible" [| "arm,psci-1.0"; "arm,psci-0.2" |]
        propStr b "method" "hvc"
        endNode b

        // /intc@8000000 (GICv3)
        beginNode b "intc@8000000"
        propStr b "compatible" "arm,gic-v3"
        propU32 b "#interrupt-cells" 3u
        propU32 b "#address-cells" 2u
        propU32 b "#size-cells" 2u
        propEmpty b "interrupt-controller"
        propU32 b "phandle" 1u
        let gicrSize = uint64 nCpus * VGicV3.GICR_STRIDE
        propU32s b "reg"
            [| 0u; uint32 VGicV3.GICD_BASE; 0u; uint32 VGicV3.GICD_SIZE
               0u; uint32 VGicV3.GICR_BASE; 0u; uint32 gicrSize |]
        endNode b

        // /timer (ARMv8 Generic Timer: sec-phys PPI 13, ns-phys PPI 14, virt PPI 11=INTID 27, hyp PPI 10)
        beginNode b "timer"
        propStr b "compatible" "arm,armv8-timer"
        propEmpty b "always-on"
        propU32s b "interrupts"
            [| 1u; 13u; 8u
               1u; 14u; 8u
               1u; 11u; 8u
               1u; 10u; 8u |]
        endNode b

        // /apb-pclk (24 MHz fixed clock for PL011)
        beginNode b "apb-pclk"
        propStr b "compatible" "fixed-clock"
        propU32 b "#clock-cells" 0u
        propU32 b "clock-frequency" 24000000u
        propU32 b "phandle" 2u
        endNode b

        // /pl011@9000000 (SPI 1 = INTID 33)
        beginNode b "pl011@9000000"
        propStrList b "compatible" [| "arm,pl011"; "arm,primecell" |]
        propU32s b "reg" [| 0u; uint32 VPl011.BASE; 0u; uint32 VPl011.SIZE |]
        propU32s b "interrupts" [| 0u; 1u; 4u |] // SPI 1 (INTID 33), active-high level
        propU32s b "clocks" [| 2u; 2u |]
        propStrList b "clock-names" [| "uartclk"; "apb_pclk" |]
        endNode b

        endNode b // end root
        pushU32 b FDT_END

        // Assemble final FDT blob: 40B header + 16B empty memrsvmap + struct + strings
        let hdrSize = 40
        let rsvOff = 40
        let rsvSize = 16
        let structOff = rsvOff + rsvSize
        let strOff = structOff + b.StructLen
        let totalSize = (strOff + b.StrLen + 7) &&& ~~~7
        let out = Array.zeroCreate<byte> totalSize
        emitU32 out 0 FDT_MAGIC
        emitU32 out 4 (uint32 totalSize)
        emitU32 out 8 (uint32 structOff)
        emitU32 out 12 (uint32 strOff)
        emitU32 out 16 (uint32 rsvOff)
        emitU32 out 20 17u // version
        emitU32 out 24 16u // last_comp_version
        emitU32 out 28 0u  // boot_cpuid_phys
        emitU32 out 32 (uint32 b.StrLen)
        emitU32 out 36 (uint32 b.StructLen)
        let mutable i = 0
        while i < b.StructLen do
            out.[structOff + i] <- b.StructBuf.[i]
            i <- i + 1
        i <- 0
        while i < b.StrLen do
            out.[strOff + i] <- b.StrBuf.[i]
            i <- i + 1
        out

#if !HOST_TEST

// ============================================================================
// Live ARM64 EL2 VMM Execution (Proof A Self-Test Guest + Proof B Linux Boot)
// ============================================================================

let private ctxRd64 (ctx: KPtr) (off: int) : uint64 = uint64 (kRd64 ctx (off * 1<bytes>))
let private ctxWr64 (ctx: KPtr) (off: int) (v: uint64) : unit = kWr64 ctx (off * 1<bytes>) (int64 v)

let private ctxGpr (ctx: KPtr) (reg: int) : uint64 =
    if reg < 0 || reg >= 31 then 0UL else ctxRd64 ctx (reg * 8)

let private ctxSetGpr (ctx: KPtr) (reg: int) (v: uint64) : unit =
    if reg >= 0 && reg < 31 then ctxWr64 ctx (reg * 8) v

/// Report EL2 hypervisor boot status (called from os/kernel.fs on ARM64).
let reportBootStatus () : unit =
    if el2Available () then
        let ping = el2Ping ()
        let mmfr0 = el2ReadSysreg SYSREG_ID_AA64MMFR0
        let vtr = el2ReadSysreg SYSREG_ICH_VTR
        let lrs = if vtr <> 0UL then int (vtr &&& 0x1FUL) + 1 else 0
        putS "[HV-EL2] active CurrentEL=2 granule=4k vmid=1 ping="
        putx (int ping)
        putS " pa_range="
        putd (int (mmfr0 &&& 0xFUL))
        putS " gicv3_lrs="
        putd lrs
        nl ()
    else
        putS "[HV-EL2] unavailable (EL1)\n"

/// Stage-2 page table integration behind os/vmx.fs hvNpt* / hvMapGuest seam.
let private s2AllocTable4k () : uint64 =
    let p = pageAllocK ()
    if kIsNull p then 0UL else uint64 (int64 (paddrOfKva p))

let s2MapBlock2M (root: KPtr) (ipa: int64) (hpa: PAddr) : int =
    if kIsNull root || ipa < 0L then 0
    else
        let rPa = uint64 (int64 (paddrOfKva root))
        let hPa = uint64 (int64 hpa)
        let desc = S2Mmu.leafRamBlockL2 hPa true true S2Mmu.Granule4K
        if S2Mmu.mapBlockL2 S2Mmu.Granule4K 39 rPa (uint64 ipa) hPa desc s2AllocTable4k then 1 else 0

let s2MapPage4K (root: KPtr) (ipa: int64) (hpa: PAddr) : int =
    if kIsNull root || ipa < 0L then 0
    else
        let rPa = uint64 (int64 (paddrOfKva root))
        let hPa = uint64 (int64 hpa)
        let desc = S2Mmu.leafRamPage hPa true true S2Mmu.Granule4K
        if S2Mmu.mapPage S2Mmu.Granule4K 39 rPa (uint64 ipa) hPa desc s2AllocTable4k then 1 else 0

let s2MapMmio4K (root: KPtr) (ipa: int64) (hpa: PAddr) : int =
    if kIsNull root || ipa < 0L then 0
    else
        let rPa = uint64 (int64 (paddrOfKva root))
        let hPa = uint64 (int64 hpa)
        let desc = S2Mmu.leafDevicePage hPa S2Mmu.Granule4K
        if S2Mmu.mapPage S2Mmu.Granule4K 39 rPa (uint64 ipa) hPa desc s2AllocTable4k then 1 else 0

let s2HostRange (root: KPtr) (ipa: int64) (len: int64<bytes>) : KPtr =
    if kIsNull root || ipa < 0L || len <= 0L<bytes> then kptrNull
    else
        let rPa = uint64 (int64 (paddrOfKva root))
        let hPa = S2Mmu.hostRangePa S2Mmu.Granule4K 39 rPa (uint64 ipa) (uint64 (int64 len))
        if hPa = 0UL then kptrNull else kvaOfPaddr (paddrOf (int64 hPa))

let s2FreeTree (root: KPtr) : unit =
    if not (kIsNull root) then
        // 3-level 4 KiB Stage-2 tree (L1 -> L2 -> L3)
        let mutable i = 0
        while i < 512 do
            let e1 = uint64 (kRd64 root (i * 8<bytes>))
            if (e1 &&& 3UL) = S2Mmu.DescTable then
                let l2 = kvaOfPaddr (paddrOf (int64 (e1 &&& S2Mmu.oaMask S2Mmu.Granule4K)))
                let mutable j = 0
                while j < 512 do
                    let e2 = uint64 (kRd64 l2 (j * 8<bytes>))
                    if (e2 &&& 3UL) = S2Mmu.DescTable then
                        pageFreeK (kvaOfPaddr (paddrOf (int64 (e2 &&& S2Mmu.oaMask S2Mmu.Granule4K))))
                    j <- j + 1
                pageFreeK l2
            i <- i + 1
        pageFreeK root

// Proof A built-in AArch64 EL1 isolation & virtual hardware test guest:
//   1. Prints "HV-EL2 guest alive\n" via trapped vPL011 MMIO (0x09000000).
//   2. Builds Stage-1 identity map, enables SCTLR_EL1.M|C|I (Stage-1 + Stage-2!), prints confirmation.
//   3. Installs guest VBAR_EL1 at 0x40000800, enables PPI 27 in vGICR, configures ICC_*_EL1,
//      arms CNTV_TVAL_EL0, executes WFI -> receives real hardware ICH_LR0_EL2 PPI 27 IRQ!
//   4. Attempts malicious OOB read of host RBT-OS kernel PA 0x40200000 -> Stage-2 traps & denies!
//   5. Invokes PSCI SYSTEM_OFF (0x84000008) via HVC #0 -> clean VM exit!
let private proofAPart1 : uint32[] =
    [| 0xD2800000u; 0xF2A80040u; 0x9100001Fu; 0xD5381040u; 0xB26C0400u; 0xD5181040u;
       0xD5033FDFu; 0x10000B01u; 0x94000050u; 0xD2800002u; 0xF2A80022u; 0xAA0203E3u;
       0x91400444u; 0xA8817C7Fu; 0xEB04007Fu; 0x54FFFFC3u; 0xD28080A3u; 0xF9000043u;
       0xD280E023u; 0xF2A80003u; 0xF9000443u; 0xD5033F9Fu; 0xD2801FE3u; 0xD518A203u;
       0xD286A323u; 0xF2A01003u; 0xF2C00043u; 0xD5182043u; 0xD5182002u; 0xD5033FDFu;
       0xD508871Fu; 0xD5033F9Fu; 0xD5033FDFu; 0xD5381003u; 0xB2400063u; 0xB27E0063u;
       0xB2740063u; 0xD5181003u; 0xD5033FDFu; 0x100007A1u; 0x94000030u; 0x10003AE3u;
       0xD518C003u; 0xD5033FDFu; 0xD2900004u; 0xF2A80024u; 0xF900009Fu; 0xD2802005u;
       0xF2A10165u; 0x52A10006u; 0xB90000A6u; 0xD2800026u; 0xD518CCA6u; 0xD5033FDFu;
       0xD2801FE6u; 0xD5184606u; 0xD2800026u; 0xD518CCE6u; 0xD5033FDFu; 0xD2800006u;
       0xF2A00026u; 0xD51BE306u; 0xD2800026u; 0xD51BE326u; 0xD5033FDFu; 0xD50342FFu;
       0xD5033FDFu; 0xD503207Fu; 0xF9400086u; 0xF1006CDFu; 0x54FFFFA1u; 0xD50342DFu;
       0x30000461u; 0x9400000Fu; 0xD2800005u; 0xF2A80405u; 0xF94000A0u; 0xD2975A06u;
       0xF2BBD5A6u; 0xEB06001Fu; 0x540000C1u; 0x50000441u; 0x94000006u; 0x52800100u;
       0x72B08000u; 0xD4000002u; 0xD503205Fu; 0x17FFFFFFu; 0xD2800000u; 0xF2A12000u;
       0x38401422u; 0x34000062u; 0x39000002u; 0x17FFFFFDu; 0xD65F03C0u; 0x452D5648u;
       0x6720324Cu; 0x74736575u; 0x696C6120u; 0x000A6576u; 0x452D5648u; 0x7320324Cu;
       0x65676174u; 0x74732B31u; 0x32656761u; 0x756D6D20u; 0x0A4B4F20u; 0x2D564800u;
       0x20324C45u; 0x6D697476u; 0x69207265u; 0x4F207172u; 0x6928204Bu; 0x6469746Eu;
       0x2937323Du; 0x5648000Au; 0x324C452Du; 0x2D327320u; 0x20626F6Fu; 0x70617274u;
       0x20646570u; 0x000A4B4Fu |]

let private proofAVectorIrq : uint32[] =
    [| 0xA9BE07E0u; 0xA9010FE2u; 0xD538CC00u; 0xD2900001u; 0xF2A80021u; 0xF9000020u;
       0xD51BE33Fu; 0xD5033FDFu; 0xD518CC20u; 0xD5033FDFu; 0xA9410FE2u; 0xA8C207E0u;
       0xD69F03E0u |]

let private emitGuestConsoleLine (buf: byte[]) (len: int) : unit =
    putS "[G0] "
    let mutable i = 0
    while i < len do
        putc (int buf.[i])
        i <- i + 1
    nl ()

let private copyBytesToGuest (root: KPtr) (ipa: uint64) (src: byte[]) (len: int) : bool =
    let mutable done_ = 0
    let mutable ok = true
    while done_ < len && ok do
        let curIpa = ipa + uint64 done_
        let pageRem = int (0x200000UL - (curIpa &&& 0x1FFFFFUL))
        let chunk = min (len - done_) pageRem
        let dst = s2HostRange root (int64 curIpa) (int64 chunk * 1L<bytes>)
        if kIsNull dst then ok <- false
        else
            let mutable i = 0
            while i < chunk do
                kWr8 dst (i * 1<bytes>) (int src.[done_ + i])
                i <- i + 1
            el2CacheCleanRange (paddrOfKva dst) (int64 chunk)
            done_ <- done_ + chunk
    ok

let private copyStreamToGuest
    (root: KPtr) (ipa: uint64) (totalLen: int)
    (copyFn: int -> KPtr -> int -> bool) : bool =
    let mutable done_ = 0
    let mutable ok = true
    while done_ < totalLen && ok do
        let curIpa = ipa + uint64 done_
        let pageRem = int (0x200000UL - (curIpa &&& 0x1FFFFFUL))
        let chunk = min (totalLen - done_) pageRem
        let dst = s2HostRange root (int64 curIpa) (int64 chunk * 1L<bytes>)
        if kIsNull dst then ok <- false
        elif not (copyFn done_ dst chunk) then ok <- false
        else
            el2CacheCleanRange (paddrOfKva dst) (int64 chunk)
            done_ <- done_ + chunk
    ok

let private guestVtimerStatus (ctx: KPtr) : struct (bool * bool * uint64) =
    let ctl = ctxRd64 ctx CTX_G_CNTV_CTL
    let enabled = (ctl &&& 1UL) <> 0UL
    let masked = (ctl &&& 2UL) <> 0UL
    if not enabled || masked then struct (false, false, 0UL)
    else
        let cval = ctxRd64 ctx CTX_G_CNTV_CVAL
        let off = ctxRd64 ctx CTX_CNTVOFF_EL2
        let now = uint64 (ArchHw.rdCounter ()) - off
        if now >= cval then struct (true, true, 0UL)
        else struct (true, false, cval - now)

/// Execute a single ARM64 EL2 guest VM (mode 1 = Proof A self-test, mode 2 = real ARM64 Linux).
let runArm64Vm
    (mode: int) (ramMiB: int) (ncpu: int)
    (kernelSize: int) (initrdSize: int) (cmdlineSize: int)
    (copyKernel: int -> KPtr -> int -> bool)
    (copyInitrd: int -> KPtr -> int -> bool)
    (copyCmdline: int -> KPtr -> int -> bool) : bool =
    if not (el2Available ()) then
        putS "[HV-EL2] unavailable (EL1); refusing VM launch\n"
        false
    else
        let guestRamMiB =
            if mode = 1 then 2 // Proof A maps ONLY 2 MiB at 0x40000000..0x40200000 so 0x40200000 (host kernel) faults!
            elif ramMiB < 64 then 128
            elif ramMiB > 512 then 512
            else ramMiB
        let guestRamBase = 0x40000000UL
        let guestRamBytes = uint64 guestRamMiB * 0x100000UL
        let numChunks = guestRamMiB / 2
        let vmid = 1

        let s2Root = pageAllocK ()
        let ctx = pageAllocK ()
        if kIsNull s2Root || kIsNull ctx then
            if not (kIsNull s2Root) then pageFreeK s2Root
            if not (kIsNull ctx) then pageFreeK ctx
            putS "[HV-EL2] OOM allocating Stage-2 root or vCPU context\n"
            false
        else
            kZero s2Root 4096<bytes>
            kZero ctx 4096<bytes>

            // Allocate off-heap 2 MiB chunks for guest RAM and map ONLY guest RAM in Stage-2
            let chunks = Array.zeroCreate<PAddr> numChunks
            let mutable allocated = 0
            let mutable ramOk = true
            while allocated < numChunks && ramOk do
                let chunk = pageAllocGuestRamP ()
                if int64 chunk = 0L then ramOk <- false
                else
                    let ipa = int64 (guestRamBase + uint64 allocated * 0x200000UL)
                    if s2MapBlock2M s2Root ipa chunk = 0 then
                        pageFreeGuestRamP chunk
                        ramOk <- false
                    else
                        kZero (kvaOfPaddr chunk) 0x200000<bytes>
                        el2CacheCleanRange chunk 0x200000L
                        chunks.[allocated] <- chunk
                        allocated <- allocated + 1
            let cleanup () =
                let mutable k = 0
                while k < allocated do
                    pageFreeGuestRamP chunks.[k]
                    k <- k + 1
                s2FreeTree s2Root
                pageFreeK ctx

            if not ramOk then
                putS "[HV-EL2] OOM allocating guest RAM after MiB="
                putd (allocated * 2)
                nl ()
                cleanup ()
                false
            else
                // Configure VTCR_EL2 & VTTBR_EL2 for 4 KiB 39-bit Stage-2
                let mmfr0 = el2ReadSysreg SYSREG_ID_AA64MMFR0
                let rawPar = mmfr0 &&& 0xFUL
                let ps = if rawPar > 5UL then 2UL else rawPar
                let vtcr = S2Mmu.encodeVtcr S2Mmu.Granule4K 39 ps false
                let vttbr = S2Mmu.encodeVttbr vmid (uint64 (int64 (paddrOfKva s2Root))) false
                let vtr = el2ReadSysreg SYSREG_ICH_VTR
                let hasGicV3 = vtr <> 0UL

                putS "[HV-EL2] active CurrentEL=2 granule=4k vmid="
                putd vmid
                putS " ram="
                putd guestRamMiB
                putS "MiB vtcr="
                putxL (int64 vtcr)
                putS " vttbr="
                putxL (int64 vttbr)
                nl ()

                // Load guest payload (Proof A or Proof B Linux)
                let mutable entryIpa = guestRamBase
                let mutable fdtIpa = 0UL
                let mutable loadOk = true

                if mode = 1 then
                    // Proof A: load assembled EL1 isolation & virtual hardware test guest at 0x40000000
                    let dst = s2HostRange s2Root (int64 guestRamBase) 0x200000L<bytes>
                    if kIsNull dst then loadOk <- false
                    else
                        let mutable i = 0
                        while i < proofAPart1.Length do
                            kWr32 dst ((i * 4) * 1<bytes>) (int proofAPart1.[i])
                            i <- i + 1
                        i <- 0
                        while i < proofAVectorIrq.Length do
                            kWr32 dst ((0xA80 + i * 4) * 1<bytes>) (int proofAVectorIrq.[i])
                            i <- i + 1
                        el2CacheCleanRange (paddrOfKva dst) 0x1000L
                        entryIpa <- guestRamBase
                else
                    // Proof B: real unmodified ARM64 Linux kernel Image!
                    let kernelIpa = guestRamBase + 0x200000UL
                    if kernelSize < 64 then
                        putS "[HV-EL2] missing ARM64 Linux Image\n"
                        loadOk <- false
                    elif not (copyStreamToGuest s2Root kernelIpa kernelSize copyKernel) then
                        putS "[HV-EL2] failed to copy ARM64 Linux Image into guest RAM\n"
                        loadOk <- false
                    else
                        let hdr = s2HostRange s2Root (int64 kernelIpa) 64L<bytes>
                        let magic = uint32 (kRd32 hdr 0x38<bytes>)
                        let imgSize = uint64 (kRd64 hdr 0x10<bytes>)
                        if magic <> 0x644D5241u then
                            putS "[HV-EL2] bad ARM64 Image magic="
                            putx (int magic)
                            nl ()
                            loadOk <- false
                        else
                            putS "[HV-EL2] ARM64 Linux Image loaded at ipa="
                            putxL (int64 kernelIpa)
                            putS " bytes="
                            putd kernelSize
                            putS " image_size="
                            putxL (int64 imgSize)
                            nl ()
                            let foot = max (uint64 kernelSize) imgSize
                            let mutable initrdStart = 0UL
                            let mutable initrdEnd = 0UL
                            if initrdSize > 0 then
                                let aligned = (kernelIpa + foot + 0x3FFFFFUL) &&& ~~~0x1FFFFFUL
                                if aligned + uint64 initrdSize >= guestRamBase + guestRamBytes - 0x400000UL then
                                    putS "[HV-EL2] initrd does not fit in guest RAM\n"
                                    loadOk <- false
                                elif not (copyStreamToGuest s2Root aligned initrdSize copyInitrd) then
                                    putS "[HV-EL2] initrd copy failed\n"
                                    loadOk <- false
                                else
                                    initrdStart <- aligned
                                    initrdEnd <- aligned + uint64 initrdSize
                                    putS "[HV-EL2] initrd loaded at ipa="
                                    putxL (int64 initrdStart)
                                    putS " bytes="
                                    putd initrdSize
                                    nl ()
                            if loadOk then
                                let bootargs =
                                    if cmdlineSize > 0 && cmdlineSize < 1024 then
                                        let tmp = pageAllocK ()
                                        if kIsNull tmp then
                                            "console=ttyAMA0 earlycon=pl011,mmio32,0x09000000 nokaslr loglevel=7 rdinit=/init panic=-1"
                                        else
                                            let okC = copyCmdline 0 tmp cmdlineSize
                                            let s =
                                                if not okC then
                                                    "console=ttyAMA0 earlycon=pl011,mmio32,0x09000000 nokaslr loglevel=7 rdinit=/init panic=-1"
                                                else
                                                    let mutable n = cmdlineSize
                                                    while n > 0 && (kRd8 tmp ((n - 1) * 1<bytes>) = 0 || kRd8 tmp ((n - 1) * 1<bytes>) = 10) do
                                                        n <- n - 1
                                                    let chars = Array.zeroCreate<char> n
                                                    let mutable ci = 0
                                                    while ci < n do
                                                        chars.[ci] <- char (kRd8 tmp (ci * 1<bytes>))
                                                        ci <- ci + 1
                                                    System.String(chars)
                                            pageFreeK tmp
                                            s
                                    else
                                        "console=ttyAMA0 earlycon=pl011,mmio32,0x09000000 nokaslr loglevel=7 rdinit=/init panic=-1"
                                let fdtBytes = GuestFdt.build guestRamBase guestRamBytes 1 bootargs initrdStart initrdEnd
                                fdtIpa <- guestRamBase + guestRamBytes - 0x200000UL
                                if not (copyBytesToGuest s2Root fdtIpa fdtBytes fdtBytes.Length) then
                                    putS "[HV-EL2] FDT copy failed\n"
                                    loadOk <- false
                                else
                                    putS "[HV-EL2] guest FDT built at ipa="
                                    putxL (int64 fdtIpa)
                                    putS " bytes="
                                    putd fdtBytes.Length
                                    nl ()
                                    entryIpa <- kernelIpa

                if not loadOk then
                    cleanup ()
                    false
                else
                    // Initialize vCPU context for EL1h boot
                    ctxWr64 ctx CTX_VTTBR_EL2 vttbr
                    ctxWr64 ctx CTX_VTCR_EL2 vtcr
                    ctxWr64 ctx CTX_HCR_EL2 HCR_GUEST_BASE
                    ctxWr64 ctx CTX_CNTVOFF_EL2 (uint64 (ArchHw.rdCounter ()))
                    ctxWr64 ctx CTX_VPIDR_EL2 (el2ReadSysreg SYSREG_MIDR)
                    ctxWr64 ctx CTX_VMPIDR_EL2 0x80000000UL // MPIDR_EL1: CPU 0, U=0, RES1 bit 31
                    ctxWr64 ctx CTX_GIC_ENABLED (if hasGicV3 then 1UL else 0UL)
                    ctxWr64 ctx CTX_ICH_HCR_EL2 (if hasGicV3 then 1UL else 0UL)
                    ctxWr64 ctx CTX_ICH_VMCR_EL2 0UL
                    ctxWr64 ctx CTX_G_SCTLR_EL1 0x30D00800UL // MMU off, caches off, LE
                    ctxWr64 ctx CTX_G_ELR_EL2 entryIpa
                    ctxWr64 ctx CTX_G_SPSR_EL2 0x3C5UL // DAIF masked, EL1h
                    ctxSetGpr ctx 0 fdtIpa
                    ctxSetGpr ctx 1 0UL
                    ctxSetGpr ctx 2 0UL
                    ctxSetGpr ctx 3 0UL

                    // Flush Stage-2 TLB for this VMID before first entry
                    el2TlbiS2 vttbr 0UL

                    let vgic = VGicV3.create (if ncpu > 1 && mode = 1 then 1 else 1)
                    let vaic = VAic.create ()
                    let uart = VPl011.create emitGuestConsoleLine
                    let lrs = Array.zeroCreate<uint64> 4

                    // Snapshot host kernel first word at PA 0x40200000 before Proof A to verify zero tampering
                    let hostCanaryBefore =
                        if mode = 1 then kRd64 (kvaOfPaddr (paddrOf 0x40200000L)) 0<bytes> else 0L

                    let freq = ArchHw.counterFreqHz ()
                    let sliceTicks = if freq >= 1000L then freq / 200L else 100000L // 5 ms slice
                    let ctxPa = paddrOfKva ctx

                    let mutable running = true
                    let mutable cleanExit = false
                    let mutable exits = 0L
                    let mutable mmioExits = 0L
                    let mutable wfiExits = 0L
                    let mutable irqInjects = 0L
                    let mutable oobDenied = 0L
                    let maxExits = if mode = 1 then 100000L else 20000000L

                    while running && exits < maxExits do
                        // 1. Check virtual timer expiry and assert PPI 27 if expired
                        let struct (tArmed, tExpired, tDelta) = guestVtimerStatus ctx
                        if tExpired then
                            VGicV3.setPending vgic VGicV3.VTIMER_PPI
                            VAic.assertTimerFiq vaic true
                        else
                            VAic.assertTimerFiq vaic false

                        // 2. Assert virtual UART SPI 33 if UART interrupt is pending
                        if VPl011.irqAsserted uart then
                            VGicV3.setPending vgic VGicV3.UART_SPI

                        // 3. Sync vGICv3 pending interrupts into hardware ICH_LR0..3_EL2 (or vAIC HCR_EL2.VI/VF)
                        if hasGicV3 then
                            lrs.[0] <- ctxRd64 ctx CTX_ICH_LR0_EL2
                            lrs.[1] <- ctxRd64 ctx CTX_ICH_LR1_EL2
                            lrs.[2] <- ctxRd64 ctx CTX_ICH_LR2_EL2
                            lrs.[3] <- ctxRd64 ctx CTX_ICH_LR3_EL2
                            let nInj = VGicV3.syncToLrs vgic lrs
                            if nInj > 0 then irqInjects <- irqInjects + int64 nInj
                            ctxWr64 ctx CTX_ICH_LR0_EL2 lrs.[0]
                            ctxWr64 ctx CTX_ICH_LR1_EL2 lrs.[1]
                            ctxWr64 ctx CTX_ICH_LR2_EL2 lrs.[2]
                            ctxWr64 ctx CTX_ICH_LR3_EL2 lrs.[3]
                            ctxWr64 ctx CTX_HCR_EL2 HCR_GUEST_BASE
                        else
                            ctxWr64 ctx CTX_HCR_EL2 (HCR_GUEST_BASE ||| VAic.hcrVirtualBits vaic)

                        // 4. Arm host physical timer (PPI 30) to bound slice & wake on guest vTimer expiry
                        let wasEnabled = irqSaveDisable ()
                        let armTicks =
                            if tArmed && not tExpired && tDelta < uint64 sliceTicks then
                                max 1L (int64 tDelta)
                            else sliceTicks
                        ArchIrq.procTimerArmCount (int (min 0x7FFFFFFFL armTicks))

                        // 5. World-switch into guest EL1/EL0 via EL2 hypercall!
                        let exitVec = el2VcpuRunRaw ctxPa
                        ArchIrq.procTimerStopArch ()
                        irqRestore wasEnabled
                        exits <- exits + 1L

                        if exitVec < 0 then
                            putS "[HV-EL2] vCPU run returned error\n"
                            running <- false
                        elif exitVec = 1 || exitVec = 2 then
                            // Host physical IRQ/FIQ interrupted guest; let host scheduler run briefly
                            if (exits &&& 63L) = 0L then yield_ ()
                        elif exitVec = 3 then
                            putS "[HV-EL2] guest SError exit at pc=0x"
                            putxL (int64 (ctxRd64 ctx CTX_G_ELR_EL2))
                            nl ()
                            running <- false
                        else
                            // Synchronous trap (exitVec = 0)
                            let esr = ctxRd64 ctx CTX_ESR_EL2
                            let far = ctxRd64 ctx CTX_FAR_EL2
                            let hpfar = ctxRd64 ctx CTX_HPFAR_EL2
                            let ec = EsrDecode.ecOf esr
                            let pc = ctxRd64 ctx CTX_G_ELR_EL2

                            if ec = EsrDecode.EC_DABT_LOWER then
                                mmioExits <- mmioExits + 1L
                                let da = EsrDecode.decodeDataAbort esr far hpfar
                                let ipa = da.Ipa
                                // Dispatch emulated MMIO ranges: PL011, GICD, GICR
                                if ipa >= VPl011.BASE && ipa < VPl011.BASE + VPl011.SIZE then
                                    let off = ipa - VPl011.BASE
                                    if da.IsWrite then
                                        VPl011.mmioWrite uart off (ctxGpr ctx da.RegIdx)
                                    else
                                        let v = VPl011.mmioRead uart off
                                        let res = if da.SignExtend then EsrDecode.signExtend v da.Size da.Is64Bit else v
                                        ctxSetGpr ctx da.RegIdx res
                                    ctxWr64 ctx CTX_G_ELR_EL2 (pc + 4UL)
                                elif ipa >= VGicV3.GICD_BASE && ipa < VGicV3.GICD_BASE + VGicV3.GICD_SIZE then
                                    let off = ipa - VGicV3.GICD_BASE
                                    if da.IsWrite then
                                        VGicV3.distWrite vgic off da.Size (ctxGpr ctx da.RegIdx)
                                    else
                                        let v = VGicV3.distRead vgic off da.Size
                                        let res = if da.SignExtend then EsrDecode.signExtend v da.Size da.Is64Bit else v
                                        ctxSetGpr ctx da.RegIdx res
                                    ctxWr64 ctx CTX_G_ELR_EL2 (pc + 4UL)
                                elif ipa >= VGicV3.GICR_BASE && ipa < VGicV3.GICR_BASE + uint64 vgic.NumVcpus * VGicV3.GICR_STRIDE then
                                    let off = ipa - VGicV3.GICR_BASE
                                    if da.IsWrite then
                                        VGicV3.redistWrite vgic off da.Size (ctxGpr ctx da.RegIdx)
                                    else
                                        let v = VGicV3.redistRead vgic off da.Size
                                        let res = if da.SignExtend then EsrDecode.signExtend v da.Size da.Is64Bit else v
                                        ctxSetGpr ctx da.RegIdx res
                                    ctxWr64 ctx CTX_G_ELR_EL2 (pc + 4UL)
                                else
                                    // Unmapped IPA (out-of-bounds host RAM probe or unknown MMIO) -> DENY!
                                    oobDenied <- oobDenied + 1L
                                    if oobDenied <= 8L then
                                        putS "[HV-EL2] s2-isolation DENIED "
                                        putS (if da.IsWrite then "write" else "read")
                                        putS " ipa="
                                        putxL (int64 ipa)
                                        putS " dfsc="
                                        putx da.Dfsc
                                        putS " pc="
                                        putxL (int64 pc)
                                        nl ()
                                    if not da.IsWrite && da.Isv then
                                        // Return explicit denial sentinel for Proof A, 0 for unknown MMIO probes
                                        ctxSetGpr ctx da.RegIdx (if mode = 1 then 0xDEADBAD0UL else 0UL)
                                    ctxWr64 ctx CTX_G_ELR_EL2 (pc + 4UL)

                            elif ec = EsrDecode.EC_HVC64 || ec = EsrDecode.EC_SMC64 then
                                // HVC64: ELR_EL2 already points after HVC. SMC64: must advance ELR_EL2 += 4.
                                if ec = EsrDecode.EC_SMC64 then ctxWr64 ctx CTX_G_ELR_EL2 (pc + 4UL)
                                let act = VPsci.handle vgic.NumVcpus (ctxGpr ctx 0) (ctxGpr ctx 1) (ctxGpr ctx 2) (ctxGpr ctx 3)
                                match act with
                                | VPsci.PsciContinue rv -> ctxSetGpr ctx 0 (uint64 rv)
                                | VPsci.PsciCpuOn (_, _, _, rv) -> ctxSetGpr ctx 0 (uint64 rv)
                                | VPsci.PsciCpuOff ->
                                    VPl011.flushLine uart
                                    putS "[HV-EL2] PSCI CPU_OFF -> clean VM exit\n"
                                    cleanExit <- true
                                    running <- false
                                | VPsci.PsciSystemOff ->
                                    VPl011.flushLine uart
                                    putS "[HV-EL2] PSCI SYSTEM_OFF -> clean VM exit\n"
                                    cleanExit <- true
                                    running <- false
                                | VPsci.PsciSystemReset ->
                                    VPl011.flushLine uart
                                    putS "[HV-EL2] PSCI SYSTEM_RESET -> clean VM exit\n"
                                    cleanExit <- true
                                    running <- false

                            elif ec = EsrDecode.EC_WFI_WFE then
                                wfiExits <- wfiExits + 1L
                                ctxWr64 ctx CTX_G_ELR_EL2 (pc + 4UL)
                                // Wait briefly until guest vTimer expires or pending IRQ arrives
                                let struct (armed, expired, delta) = guestVtimerStatus ctx
                                if armed && not expired && not (VGicV3.hasPendingEnabled vgic) then
                                    let maxWait = if freq >= 1000L then uint64 (freq / 100L) else 500000UL // up to 10 ms
                                    let waitTicks = if delta < maxWait then delta else maxWait
                                    let deadline = uint64 (ArchHw.rdCounter ()) + waitTicks
                                    while uint64 (ArchHw.rdCounter ()) < deadline do
                                        yield_ ()
                                else
                                    yield_ ()

                            elif ec = EsrDecode.EC_SYSREG then
                                let sr = EsrDecode.decodeSysreg esr
                                // ICC_SGI1R_EL1 write (op0=3, op1=0, CRn=12, CRm=11, op2=5)
                                if not sr.IsRead && sr.Op0 = 3 && sr.Op1 = 0 && sr.CRn = 12 && sr.CRm = 11 && sr.Op2 = 5 then
                                    let sgiVal = ctxGpr ctx sr.Rt
                                    let sgiId = int ((sgiVal >>> 24) &&& 0xFUL)
                                    let irm = ((sgiVal >>> 40) &&& 1UL) <> 0UL
                                    if irm || (sgiVal &&& 1UL) <> 0UL then
                                        VGicV3.setPending vgic sgiId
                                elif sr.IsRead then
                                    ctxSetGpr ctx sr.Rt 0UL
                                ctxWr64 ctx CTX_G_ELR_EL2 (pc + 4UL)

                            elif ec = EsrDecode.EC_IABT_LOWER then
                                let ipa = EsrDecode.faultIpa hpfar far
                                putS "[HV-EL2] Stage-2 Instruction Abort ipa=0x"
                                putxL (int64 ipa)
                                putS " pc=0x"
                                putxL (int64 pc)
                                putS " esr=0x"
                                putxL (int64 esr)
                                nl ()
                                running <- false
                            else
                                putS "[HV-EL2] unhandled sync exit ec=0x"
                                putx ec
                                putS " esr=0x"
                                putxL (int64 esr)
                                putS " pc=0x"
                                putxL (int64 pc)
                                nl ()
                                running <- false

                    VPl011.flushLine uart
                    if mode = 1 then
                        let hostCanaryAfter = kRd64 (kvaOfPaddr (paddrOf 0x40200000L)) 0<bytes>
                        let canaryOk = hostCanaryBefore = hostCanaryAfter
                        putS "[HV-EL2] Proof A summary: exits="
                        putd (int exits)
                        putS " mmio="
                        putd (int mmioExits)
                        putS " wfi="
                        putd (int wfiExits)
                        putS " ich_lr_irqs="
                        putd (int irqInjects)
                        putS " s2_oob_denied="
                        putd (int oobDenied)
                        putS " host_ram_intact="
                        putd (if canaryOk then 1 else 0)
                        nl ()
                        cleanExit <- cleanExit && canaryOk && irqInjects > 0L && oobDenied > 0L
                    else
                        putS "[HV-EL2] Proof B summary: exits="
                        putd (int exits)
                        putS " mmio="
                        putd (int mmioExits)
                        putS " wfi="
                        putd (int wfiExits)
                        putS " ich_lr_irqs="
                        putd (int irqInjects)
                        putS " uart_tx="
                        putd (int uart.TxCount)
                        nl ()

                    el2TlbiS2 vttbr 0UL
                    cleanup ()
                    putS (if cleanExit then "[HV-EL2] VM result=PASS\n" else "[HV-EL2] VM result=FAIL\n")
                    if fwcfgFind "opt/fsc/hv/poweroff" <> 0 then
                        archHalCall0 30 |> ignore
                    cleanExit

#endif

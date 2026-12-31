module ArchHvApple

// ============================================================================
// Phase 1: Apple Silicon M1-M3 EL2 Quirks & Virtual Platform Support.
//
// Built cleanly on top of os/arch/arm64/el2_hv.fs (ArchHv):
//   1. 16 KiB Apple Silicon guest boot profile (VTTBR_EL2, VTCR_EL2 16K granule,
//      HCR_EL2, CPTR_EL2, Apple MIDR/MPIDR, 24 MHz refclk for AVPBooter/XNU).
//   2. Apple IMPDEF sysreg trap decoder/handler (S3_0..S3_7 Apple HID, CYC_OVRD,
//      PMU/CPMU/UPM, SPRR, GXF, APRR, VMKEY/PAC, AMX, Fast IPI) with safe
//      shadow/RAZ/WI/feature-masked emulation AND a structured unknown-IMPDEF
//      trap logger so bare-metal M1 XNU bringup never dies silently.
//   3. Complete vAIC (Apple Interrupt Controller v1 for M1 & v2 for M2/M3)
//      MMIO emulation: REV, INFO/INFO1..3, WHOAMI, IPI_SET/CLR, IPI_MASK,
//      SW_SET/CLR, MASK_SET/CLR, TARGET_CPU, EVENT ack, 24 MHz timer FIQ/IRQ
//      routing, and multi-vCPU HCR_EL2.VI/VF synthesis.
//
// Obeys os/ARCHITECTURE.md strictly:
//   - [<NoAlloc>] is reserved ONLY for low-level trap/encoding primitives.
//   - Zero ambient authority: clock sources and trap callbacks are passed
//     explicitly at construction; runs identically inside EL2 and HOST_TEST.
//   - Zero mutable globals; all state lives in per-VM / per-vCPU records.
// ============================================================================

open ArchHv

// ---- Apple Silicon Architectural Constants ---------------------------------

[<Literal>]
let APPLE_REFCLK_HZ = 24000000UL

[<Literal>]
let APPLE_RAM_BASE_IPA = 0x800000000UL

[<Literal>]
let APPLE_AIC_BASE_IPA = 0x23B100000UL

[<Literal>]
let APPLE_AIC_SIZE = 0x00008000UL

[<Literal>]
let APPLE_M1_IPA_BITS = 42

[<Literal>]
let APPLE_M1_PA_RANGE = 3UL // 42-bit PA (ID_AA64MMFR0_EL1.PARange = 3)

// Apple Silicon MIDR_EL1 values (Implementer = 0x61 'a')
[<Literal>]
let MIDR_APPLE_M1_ICESTORM = 0x611F0221UL
[<Literal>]
let MIDR_APPLE_M1_FIRESTORM = 0x611F0231UL
[<Literal>]
let MIDR_APPLE_M2_BLIZZARD = 0x611F0321UL
[<Literal>]
let MIDR_APPLE_M2_AVALANCHE = 0x611F0331UL
[<Literal>]
let MIDR_APPLE_M3_IBIZA = 0x611F0431UL
[<Literal>]
let MIDR_APPLE_VMAPPLE = 0x610F0000UL

// Additional HCR_EL2 bits for Apple Silicon / XNU guests
[<Literal>]
let HCR_TID3_BIT = 0x00040000UL   // bit 18: trap ID group 3 reads
[<Literal>]
let HCR_TIDCP_BIT = 0x00100000UL  // bit 20: trap IMPDEF S3_* sysregs cleanly to EL2
[<Literal>]
let HCR_TACR_BIT = 0x00200000UL   // bit 21: trap ACTLR_EL1 accesses
[<Literal>]
let HCR_TWED_BIT = 0x00000000UL

// CPTR_EL2 for XNU: RES1 bits [13:12]=11, [9:0]=0x3FF -> 0x33FF; FP/SIMD enabled (TFP=0)
[<Literal>]
let CPTR_EL2_APPLE_XNU = 0x000033FFUL
[<Literal>]
let CPTR_EL2_TRAP_FP = 0x00000400UL // TFP bit 10

// Initial EL1 state for AVPBooter / XNU entry (LE, MMU off, caches off, RES1 bits)
[<Literal>]
let SCTLR_EL1_XNU_INIT = 0x30D00800UL
[<Literal>]
let SPSR_EL2_EL1H_MASKED = 0x3C5UL

// ---- Small pure-F# string formatting helpers (rbt-compiler safe) -----------

let private hexDigit (n: int) : char =
    if n < 10 then char (int '0' + n) else char (int 'A' + (n - 10))

let private appendChars (buf: char[]) (pos: int) (s: string) : int =
    let mutable p = pos
    let mutable i = 0
    while i < s.Length && p < buf.Length do
        buf.[p] <- s.[i]
        p <- p + 1
        i <- i + 1
    p

let private appendDec (buf: char[]) (pos: int) (v: int) : int =
    if v = 0 then
        if pos < buf.Length then buf.[pos] <- '0'; pos + 1 else pos
    else
        let tmp = Array.zeroCreate<char> 16
        let mutable n = if v < 0 then -v else v
        let mutable k = 0
        while n > 0 && k < 16 do
            tmp.[k] <- char (int '0' + (n % 10))
            n <- n / 10
            k <- k + 1
        let mutable p = pos
        if v < 0 && p < buf.Length then
            buf.[p] <- '-'
            p <- p + 1
        while k > 0 && p < buf.Length do
            k <- k - 1
            buf.[p] <- tmp.[k]
            p <- p + 1
        p

let private appendHex64 (buf: char[]) (pos: int) (v: uint64) : int =
    let mutable p = appendChars buf pos "0x"
    let mutable shift = 60
    let mutable started = false
    while shift >= 0 && p < buf.Length do
        let nib = int ((v >>> shift) &&& 0xFUL)
        if nib <> 0 || started || shift = 0 then
            started <- true
            buf.[p] <- hexDigit nib
            p <- p + 1
        shift <- shift - 4
    p

let private finishString (buf: char[]) (len: int) : string =
    let out = Array.zeroCreate<char> len
    let mutable i = 0
    while i < len do
        out.[i] <- buf.[i]
        i <- i + 1
    System.String(out)

// ============================================================================
// 1. 16 KiB Apple Silicon Guest Boot Profile (VTTBR/VTCR/HCR/CPTR for XNU)
// ============================================================================

module BootProfile =

    type CpuMicroarch =
        | AppleM1Firestorm
        | AppleM1Icestorm
        | AppleM2Avalanche
        | AppleM2Blizzard
        | AppleM3Ibiza
        | AppleVmApple

    type AppleBootConfig =
        { IpaBits: int
          PaRangePs: uint64
          Vmid: int
          Vmid16: bool
          Stage2RootPa: uint64
          CpuIndex: int
          ClusterIndex: int
          Microarch: CpuMicroarch
          TrapImpdefSysregs: bool
          TrapIdGroup3: bool
          TrapActlr: bool
          EnableFpSimd: bool }

    type AppleBootState =
        { Granule: int
          IpaBits: int
          PaRangePs: uint64
          Vmid: int
          Vmid16: bool
          VtcrEl2: uint64
          VttbrEl2: uint64
          HcrEl2Base: uint64
          CoprocTrapEl2: uint64
          VpidrEl2: uint64
          VmpidrEl2: uint64
          RefClkHz: uint64
          SctlrEl1Init: uint64
          SpsrEl2Init: uint64 }

    [<NoAlloc>]
    let midrForMicroarch (arch: CpuMicroarch) : uint64 =
        match arch with
        | AppleM1Firestorm -> MIDR_APPLE_M1_FIRESTORM
        | AppleM1Icestorm -> MIDR_APPLE_M1_ICESTORM
        | AppleM2Avalanche -> MIDR_APPLE_M2_AVALANCHE
        | AppleM2Blizzard -> MIDR_APPLE_M2_BLIZZARD
        | AppleM3Ibiza -> MIDR_APPLE_M3_IBIZA
        | AppleVmApple -> MIDR_APPLE_VMAPPLE

    /// Encode Apple Silicon MPIDR_EL1: RES1 bit 31, Aff1 = cluster, Aff0 = core.
    [<NoAlloc>]
    let encodeAppleMpidr (cluster: int) (core: int) : uint64 =
        0x80000000UL
        ||| ((uint64 cluster &&& 0xFFUL) <<< 8)
        ||| (uint64 core &&& 0xFFUL)

    /// Compute HCR_EL2 for Apple Silicon XNU guest execution.
    [<NoAlloc>]
    let encodeAppleHcr (trapImpdef: bool) (trapId3: bool) (trapActlr: bool) (viPending: bool) (vfPending: bool) : uint64 =
        let mutable hcr = HCR_GUEST_BASE
        if trapImpdef then hcr <- hcr ||| HCR_TIDCP_BIT
        if trapId3 then hcr <- hcr ||| HCR_TID3_BIT
        if trapActlr then hcr <- hcr ||| HCR_TACR_BIT
        if viPending then hcr <- hcr ||| HCR_VI_BIT
        if vfPending then hcr <- hcr ||| HCR_VF_BIT
        hcr

    /// Compute CPTR_EL2 for Apple Silicon XNU guest execution.
    [<NoAlloc>]
    let encodeAppleCptr (enableFpSimd: bool) : uint64 =
        if enableFpSimd then CPTR_EL2_APPLE_XNU
        else CPTR_EL2_APPLE_XNU ||| CPTR_EL2_TRAP_FP

    let defaultConfig (vmid: int) (s2RootPa: uint64) (cpuIndex: int) : AppleBootConfig =
        { IpaBits = APPLE_M1_IPA_BITS
          PaRangePs = APPLE_M1_PA_RANGE
          Vmid = vmid
          Vmid16 = true
          Stage2RootPa = s2RootPa
          CpuIndex = cpuIndex
          ClusterIndex = cpuIndex >>> 2
          Microarch = AppleM1Firestorm
          TrapImpdefSysregs = true
          TrapIdGroup3 = false
          TrapActlr = true
          EnableFpSimd = true }

    let build (cfg: AppleBootConfig) : AppleBootState option =
        let pMask = S2Mmu.pageMask S2Mmu.Granule16K
        if cfg.IpaBits < 36 || cfg.IpaBits > 48 || cfg.PaRangePs > 5UL then None
        elif cfg.Vmid <= 0 || (not cfg.Vmid16 && cfg.Vmid > 255) || cfg.Vmid > 65535 then None
        elif cfg.Stage2RootPa = 0UL || (cfg.Stage2RootPa &&& pMask) <> 0UL then None
        else
            let vtcr = S2Mmu.encodeVtcr S2Mmu.Granule16K cfg.IpaBits cfg.PaRangePs cfg.Vmid16
            let vttbr = S2Mmu.encodeVttbr cfg.Vmid cfg.Stage2RootPa cfg.Vmid16
            if vtcr = 0UL then None
            else
                Some
                    { Granule = S2Mmu.Granule16K
                      IpaBits = cfg.IpaBits
                      PaRangePs = cfg.PaRangePs
                      Vmid = cfg.Vmid
                      Vmid16 = cfg.Vmid16
                      VtcrEl2 = vtcr
                      VttbrEl2 = vttbr
                      HcrEl2Base = encodeAppleHcr cfg.TrapImpdefSysregs cfg.TrapIdGroup3 cfg.TrapActlr false false
                      CoprocTrapEl2 = encodeAppleCptr cfg.EnableFpSimd
                      VpidrEl2 = midrForMicroarch cfg.Microarch
                      VmpidrEl2 = encodeAppleMpidr cfg.ClusterIndex (cfg.CpuIndex &&& 3)
                      RefClkHz = APPLE_REFCLK_HZ
                      SctlrEl1Init = SCTLR_EL1_XNU_INIT
                      SpsrEl2Init = SPSR_EL2_EL1H_MASKED }

    [<NoAlloc>]
    let hcrWithInterrupts (state: AppleBootState) (viPending: bool) (vfPending: bool) : uint64 =
        let vi = if viPending then HCR_VI_BIT else 0UL
        let vf = if vfPending then HCR_VF_BIT else 0UL
        (state.HcrEl2Base &&& ~~~(HCR_VI_BIT ||| HCR_VF_BIT)) ||| vi ||| vf

// ============================================================================
// 2. Complete Virtual Apple Interrupt Controller (vAIC v1 & v2)
//    + 24 MHz Apple Refclk Timer FIQ/IRQ Routing + Fast IPI Support
// ============================================================================

module VAicFull =

    type AicVersion =
        | AicV1
        | AicV2

    type TimerRoute =
        | RouteFiq
        | RouteIrq

    // AICv1 register offsets
    [<Literal>]
    let AIC1_REV = 0x0000
    [<Literal>]
    let AIC1_INFO = 0x0004
    [<Literal>]
    let AIC1_RST = 0x0010
    [<Literal>]
    let AIC1_GLB_CFG = 0x0014
    [<Literal>]
    let AIC1_TIME_LO = 0x0020
    [<Literal>]
    let AIC1_TIME_HI = 0x0028
    [<Literal>]
    let AIC1_WHOAMI = 0x2000
    [<Literal>]
    let AIC1_EVENT = 0x2004
    [<Literal>]
    let AIC1_IPI_SET = 0x2008
    [<Literal>]
    let AIC1_IPI_CLR = 0x200C
    [<Literal>]
    let AIC1_IPI_MASK_SET = 0x2024
    [<Literal>]
    let AIC1_IPI_MASK_CLR = 0x2028
    [<Literal>]
    let AIC1_TARGET_CPU_BASE = 0x3000
    [<Literal>]
    let AIC1_SW_SET_BASE = 0x4000
    [<Literal>]
    let AIC1_SW_CLR_BASE = 0x4080
    [<Literal>]
    let AIC1_MASK_SET_BASE = 0x4100
    [<Literal>]
    let AIC1_MASK_CLR_BASE = 0x4180
    [<Literal>]
    let AIC1_HW_STATE_BASE = 0x4200

    // AICv2 register offsets
    [<Literal>]
    let AIC2_REV = 0x0000
    [<Literal>]
    let AIC2_INFO1 = 0x0004
    [<Literal>]
    let AIC2_INFO2 = 0x0008
    [<Literal>]
    let AIC2_INFO3 = 0x000C
    [<Literal>]
    let AIC2_CFG = 0x0014
    [<Literal>]
    let AIC2_IRQ_CFG_BASE = 0x2000
    [<Literal>]
    let AIC2_EVENT_REG = 0xC000

    // Event encodings returned by AIC_EVENT / AIC2_EVENT
    [<Literal>]
    let EVENT_TYPE_NONE = 0u
    [<Literal>]
    let EVENT_TYPE_HW = 1u
    [<Literal>]
    let EVENT_TYPE_IPI = 4u

    [<Literal>]
    let IPI_TYPE_OTHER = 1u
    [<Literal>]
    let IPI_TYPE_SELF = 2u
    [<Literal>]
    let IPI_BIT_SELF = 0x80000000u

    type VcpuTimerState =
        { mutable CntvCtl: uint64
          mutable CntvCval: uint64
          mutable CntvOff: uint64
          mutable Route: TimerRoute }

    type State =
        { Version: AicVersion
          NumVcpus: int
          NumIrqs: int
          NumWords: int
          ReadCounter: unit -> uint64
          mutable GlobalCfg: uint32
          // Per-HW-IRQ arrays (NumWords = NumIrqs / 32)
          PendingHw: uint32[]
          SwPending: uint32[]
          MaskedHw: uint32[]
          TargetCpu: uint32[]
          // Per-vCPU IPI & Timer state
          IpiPendingOther: bool[]
          IpiPendingSelf: bool[]
          IpiMaskOther: bool[]
          IpiMaskSelf: bool[]
          FastIpiPending: bool[]
          Timers: VcpuTimerState[]
          mutable EventAckCount: int64
          mutable IpiDeliverCount: int64 }

    let create (version: AicVersion) (numVcpus: int) (numIrqs: int) (readCounter: unit -> uint64) : State =
        let nCpus = if numVcpus < 1 then 1 elif numVcpus > 16 then 16 else numVcpus
        let alignedIrqs =
            let raw = if numIrqs < 32 then 32 elif numIrqs > 1024 then 1024 else numIrqs
            (raw + 31) &&& ~~~31
        let words = alignedIrqs >>> 5
        let masked = Array.create words 0xFFFFFFFFu
        let target = Array.create alignedIrqs 1u // default route all HW IRQs to CPU 0
        let timers = Array.zeroCreate<VcpuTimerState> nCpus
        let mutable i = 0
        while i < nCpus do
            timers.[i] <- { CntvCtl = 0UL; CntvCval = 0UL; CntvOff = 0UL; Route = RouteFiq }
            i <- i + 1
        { Version = version
          NumVcpus = nCpus
          NumIrqs = alignedIrqs
          NumWords = words
          ReadCounter = readCounter
          GlobalCfg = 1u
          PendingHw = Array.zeroCreate words
          SwPending = Array.zeroCreate words
          MaskedHw = masked
          TargetCpu = target
          IpiPendingOther = Array.zeroCreate nCpus
          IpiPendingSelf = Array.zeroCreate nCpus
          IpiMaskOther = Array.zeroCreate nCpus
          IpiMaskSelf = Array.zeroCreate nCpus
          FastIpiPending = Array.zeroCreate nCpus
          Timers = timers
          EventAckCount = 0L
          IpiDeliverCount = 0L }

    // 24 MHz Apple reference clock conversion helpers
    [<NoAlloc>]
    let nsToTicks24MHz (ns: uint64) : uint64 =
        // 24,000,000 Hz = 24 ticks per 1,000 ns = 3 ticks per 125 ns
        (ns / 1000UL) * 24UL + ((ns % 1000UL) * 24UL) / 1000UL

    [<NoAlloc>]
    let ticks24MHzToNs (ticks: uint64) : uint64 =
        (ticks / 24UL) * 1000UL + ((ticks % 24UL) * 1000UL) / 24UL

    let setTimerRoute (a: State) (vcpu: int) (route: TimerRoute) : unit =
        if vcpu >= 0 && vcpu < a.NumVcpus then
            a.Timers.[vcpu].Route <- route

    let updateVcpuTimer (a: State) (vcpu: int) (cntvCtl: uint64) (cntvCval: uint64) (cntvOff: uint64) : unit =
        if vcpu >= 0 && vcpu < a.NumVcpus then
            let t = a.Timers.[vcpu]
            t.CntvCtl <- cntvCtl
            t.CntvCval <- cntvCval
            t.CntvOff <- cntvOff

    /// Evaluate virtual timer status at 24 MHz Apple refclk: (armed, expired, remainingTicks).
    let timerStatus (a: State) (vcpu: int) : struct (bool * bool * uint64) =
        if vcpu < 0 || vcpu >= a.NumVcpus then struct (false, false, 0UL)
        else
            let t = a.Timers.[vcpu]
            let enabled = (t.CntvCtl &&& 1UL) <> 0UL
            let masked = (t.CntvCtl &&& 2UL) <> 0UL
            if not enabled || masked then struct (false, false, 0UL)
            else
                let now = a.ReadCounter () - t.CntvOff
                if now >= t.CntvCval then struct (true, true, 0UL)
                else struct (true, false, t.CntvCval - now)

    let assertHwIrq (a: State) (irq: int) : unit =
        if irq >= 0 && irq < a.NumIrqs then
            let w = irq >>> 5
            a.PendingHw.[w] <- a.PendingHw.[w] ||| (1u <<< (irq &&& 31))

    let clearHwIrq (a: State) (irq: int) : unit =
        if irq >= 0 && irq < a.NumIrqs then
            let w = irq >>> 5
            a.PendingHw.[w] <- a.PendingHw.[w] &&& ~~~(1u <<< (irq &&& 31))

    let unmaskHwIrq (a: State) (irq: int) : unit =
        if irq >= 0 && irq < a.NumIrqs then
            let w = irq >>> 5
            a.MaskedHw.[w] <- a.MaskedHw.[w] &&& ~~~(1u <<< (irq &&& 31))

    let maskHwIrq (a: State) (irq: int) : unit =
        if irq >= 0 && irq < a.NumIrqs then
            let w = irq >>> 5
            a.MaskedHw.[w] <- a.MaskedHw.[w] ||| (1u <<< (irq &&& 31))

    let setIrqTargetCpu (a: State) (irq: int) (cpuMask: uint32) : unit =
        if irq >= 0 && irq < a.NumIrqs then
            a.TargetCpu.[irq] <- cpuMask

    /// Deliver an Apple Fast IPI (from S3_5_C15_C0_0/1 MSRs) to target vCPU.
    let sendFastIpi (a: State) (targetVcpu: int) : bool =
        if targetVcpu >= 0 && targetVcpu < a.NumVcpus then
            a.FastIpiPending.[targetVcpu] <- true
            a.IpiDeliverCount <- a.IpiDeliverCount + 1L
            true
        else false

    let clearFastIpi (a: State) (vcpu: int) : unit =
        if vcpu >= 0 && vcpu < a.NumVcpus then
            a.FastIpiPending.[vcpu] <- false

    let isFastIpiPending (a: State) (vcpu: int) : bool =
        vcpu >= 0 && vcpu < a.NumVcpus && a.FastIpiPending.[vcpu]

    let private hasPendingHwForVcpu (a: State) (vcpu: int) : bool =
        if vcpu < 0 || vcpu >= a.NumVcpus || (a.GlobalCfg &&& 1u) = 0u then false
        else
            let cpuBit = 1u <<< vcpu
            let mutable found = false
            let mutable w = 0
            while w < a.NumWords && not found do
                let active = (a.PendingHw.[w] ||| a.SwPending.[w]) &&& ~~~a.MaskedHw.[w]
                if active <> 0u then
                    let mutable b = 0
                    while b < 32 && not found do
                        if (active &&& (1u <<< b)) <> 0u then
                            let irq = (w <<< 5) ||| b
                            if (a.TargetCpu.[irq] &&& cpuBit) <> 0u then
                                found <- true
                        b <- b + 1
                w <- w + 1
            found

    let private hasPendingMmioIpiForVcpu (a: State) (vcpu: int) : bool =
        if vcpu < 0 || vcpu >= a.NumVcpus then false
        else
            (a.IpiPendingSelf.[vcpu] && not a.IpiMaskSelf.[vcpu])
            || (a.IpiPendingOther.[vcpu] && not a.IpiMaskOther.[vcpu])

    /// Compute virtual IRQ / FIQ bits (HCR_EL2.VI / HCR_EL2.VF) for a specific vCPU.
    let hcrVirtualBits (a: State) (vcpu: int) : uint64 =
        if vcpu < 0 || vcpu >= a.NumVcpus then 0UL
        else
            let mutable vi = hasPendingHwForVcpu a vcpu || hasPendingMmioIpiForVcpu a vcpu
            let mutable vf = a.FastIpiPending.[vcpu]
            let struct (_, tExpired, _) = timerStatus a vcpu
            if tExpired then
                match a.Timers.[vcpu].Route with
                | RouteFiq -> vf <- true
                | RouteIrq -> vi <- true
            (if vi then HCR_VI_BIT else 0UL) ||| (if vf then HCR_VF_BIT else 0UL)

    /// Acknowledge highest-priority pending event for `vcpu`:
    ///   1. SELF IPI (AICv1)
    ///   2. OTHER IPI (AICv1)
    ///   3. Lowest-numbered unmasked pending HW/SW IRQ targeted at `vcpu`
    /// Per Apple AIC hardware semantics, acking a HW IRQ automatically masks it until MASK_CLR!
    let ackEvent (a: State) (vcpu: int) : uint32 =
        if vcpu < 0 || vcpu >= a.NumVcpus then 0u
        elif a.Version = AicV1 && a.IpiPendingSelf.[vcpu] && not a.IpiMaskSelf.[vcpu] then
            a.EventAckCount <- a.EventAckCount + 1L
            (EVENT_TYPE_IPI <<< 16) ||| IPI_TYPE_SELF
        elif a.Version = AicV1 && a.IpiPendingOther.[vcpu] && not a.IpiMaskOther.[vcpu] then
            a.EventAckCount <- a.EventAckCount + 1L
            (EVENT_TYPE_IPI <<< 16) ||| IPI_TYPE_OTHER
        else
            let cpuBit = 1u <<< vcpu
            let mutable foundIrq = -1
            let mutable w = 0
            while w < a.NumWords && foundIrq < 0 do
                let active = (a.PendingHw.[w] ||| a.SwPending.[w]) &&& ~~~a.MaskedHw.[w]
                if active <> 0u then
                    let mutable b = 0
                    while b < 32 && foundIrq < 0 do
                        if (active &&& (1u <<< b)) <> 0u then
                            let irq = (w <<< 5) ||| b
                            if (a.TargetCpu.[irq] &&& cpuBit) <> 0u then
                                foundIrq <- irq
                        b <- b + 1
                w <- w + 1
            if foundIrq < 0 then 0u
            else
                let wIdx = foundIrq >>> 5
                let bit = 1u <<< (foundIrq &&& 31)
                a.PendingHw.[wIdx] <- a.PendingHw.[wIdx] &&& ~~~bit
                a.SwPending.[wIdx] <- a.SwPending.[wIdx] &&& ~~~bit
                a.MaskedHw.[wIdx] <- a.MaskedHw.[wIdx] ||| bit // hardware auto-masks on ACK
                a.EventAckCount <- a.EventAckCount + 1L
                (EVENT_TYPE_HW <<< 16) ||| uint32 foundIrq

    // AICv2 dynamic bank offsets (exact match with os/arch/arm64/apple_soc.fs)
    let aic2SwSetBase (a: State) : int = AIC2_IRQ_CFG_BASE + a.NumIrqs * 4
    let aic2SwClrBase (a: State) : int = aic2SwSetBase a + a.NumWords * 4
    let aic2MaskSetBase (a: State) : int = aic2SwClrBase a + a.NumWords * 4
    let aic2MaskClrBase (a: State) : int = aic2MaskSetBase a + a.NumWords * 4

    /// MMIO read from vAIC for calling `vcpu` at byte offset `off`.
    let mmioRead (a: State) (vcpu: int) (off: int) : uint32 =
        let cpu = if vcpu >= 0 && vcpu < a.NumVcpus then vcpu else 0
        match a.Version with
        | AicV1 ->
            if off = AIC1_REV then 1u
            elif off = AIC1_INFO then
                uint32 a.NumIrqs ||| (uint32 (a.NumVcpus - 1) <<< 16)
            elif off = AIC1_GLB_CFG then a.GlobalCfg
            elif off = AIC1_TIME_LO then uint32 (a.ReadCounter () &&& 0xFFFFFFFFUL)
            elif off = AIC1_TIME_HI then uint32 (a.ReadCounter () >>> 32)
            elif off = AIC1_WHOAMI then uint32 cpu
            elif off = AIC1_EVENT then ackEvent a cpu
            elif off >= AIC1_TARGET_CPU_BASE && off < AIC1_TARGET_CPU_BASE + a.NumIrqs * 4 then
                let idx = (off - AIC1_TARGET_CPU_BASE) >>> 2
                a.TargetCpu.[idx]
            elif off >= AIC1_SW_SET_BASE && off < AIC1_SW_SET_BASE + a.NumWords * 4 then
                a.SwPending.[(off - AIC1_SW_SET_BASE) >>> 2]
            elif off >= AIC1_MASK_SET_BASE && off < AIC1_MASK_SET_BASE + a.NumWords * 4 then
                a.MaskedHw.[(off - AIC1_MASK_SET_BASE) >>> 2]
            elif off >= AIC1_MASK_CLR_BASE && off < AIC1_MASK_CLR_BASE + a.NumWords * 4 then
                a.MaskedHw.[(off - AIC1_MASK_CLR_BASE) >>> 2]
            elif off >= AIC1_HW_STATE_BASE && off < AIC1_HW_STATE_BASE + a.NumWords * 4 then
                let w = (off - AIC1_HW_STATE_BASE) >>> 2
                a.PendingHw.[w] ||| a.SwPending.[w]
            else 0u
        | AicV2 ->
            let swSet = aic2SwSetBase a
            let swClr = aic2SwClrBase a
            let mSet = aic2MaskSetBase a
            let mClr = aic2MaskClrBase a
            let bankBytes = a.NumWords * 4
            if off = AIC2_REV then 2u
            elif off = AIC2_INFO1 then
                uint32 a.NumIrqs ||| (1u <<< 24) // 1 die
            elif off = AIC2_INFO2 then uint32 a.NumVcpus
            elif off = AIC2_INFO3 then uint32 a.NumIrqs ||| (1u <<< 16)
            elif off = AIC2_CFG then a.GlobalCfg
            elif off = AIC2_EVENT_REG then ackEvent a cpu
            elif off >= AIC2_IRQ_CFG_BASE && off < AIC2_IRQ_CFG_BASE + a.NumIrqs * 4 then
                let idx = (off - AIC2_IRQ_CFG_BASE) >>> 2
                a.TargetCpu.[idx]
            elif off >= swSet && off < swSet + bankBytes then
                a.SwPending.[(off - swSet) >>> 2]
            elif off >= swClr && off < swClr + bankBytes then
                a.SwPending.[(off - swClr) >>> 2]
            elif off >= mSet && off < mSet + bankBytes then
                a.MaskedHw.[(off - mSet) >>> 2]
            elif off >= mClr && off < mClr + bankBytes then
                a.MaskedHw.[(off - mClr) >>> 2]
            else 0u

    /// MMIO write to vAIC from calling `vcpu` at byte offset `off`.
    let mmioWrite (a: State) (vcpu: int) (off: int) (value: uint32) : unit =
        let cpu = if vcpu >= 0 && vcpu < a.NumVcpus then vcpu else 0
        match a.Version with
        | AicV1 ->
            if off = AIC1_RST then
                let mutable w = 0
                while w < a.NumWords do
                    a.PendingHw.[w] <- 0u
                    a.SwPending.[w] <- 0u
                    a.MaskedHw.[w] <- 0xFFFFFFFFu
                    w <- w + 1
                let mutable c = 0
                while c < a.NumVcpus do
                    a.IpiPendingOther.[c] <- false
                    a.IpiPendingSelf.[c] <- false
                    a.FastIpiPending.[c] <- false
                    c <- c + 1
            elif off = AIC1_GLB_CFG then
                a.GlobalCfg <- value
            elif off = AIC1_IPI_SET then
                if (value &&& IPI_BIT_SELF) <> 0u then
                    a.IpiPendingSelf.[cpu] <- true
                    a.IpiDeliverCount <- a.IpiDeliverCount + 1L
                let mutable c = 0
                while c < a.NumVcpus do
                    if (value &&& (1u <<< c)) <> 0u then
                        a.IpiPendingOther.[c] <- true
                        a.IpiDeliverCount <- a.IpiDeliverCount + 1L
                    c <- c + 1
            elif off = AIC1_IPI_CLR then
                if (value &&& IPI_BIT_SELF) <> 0u then
                    a.IpiPendingSelf.[cpu] <- false
                if (value &&& 1u) <> 0u || (value &&& (1u <<< cpu)) <> 0u then
                    a.IpiPendingOther.[cpu] <- false
            elif off = AIC1_IPI_MASK_SET then
                if (value &&& IPI_BIT_SELF) <> 0u then a.IpiMaskSelf.[cpu] <- true
                if (value &&& 1u) <> 0u then a.IpiMaskOther.[cpu] <- true
            elif off = AIC1_IPI_MASK_CLR then
                if (value &&& IPI_BIT_SELF) <> 0u then a.IpiMaskSelf.[cpu] <- false
                if (value &&& 1u) <> 0u then a.IpiMaskOther.[cpu] <- false
            elif off >= AIC1_TARGET_CPU_BASE && off < AIC1_TARGET_CPU_BASE + a.NumIrqs * 4 then
                let idx = (off - AIC1_TARGET_CPU_BASE) >>> 2
                a.TargetCpu.[idx] <- value
            elif off >= AIC1_SW_SET_BASE && off < AIC1_SW_SET_BASE + a.NumWords * 4 then
                let w = (off - AIC1_SW_SET_BASE) >>> 2
                a.SwPending.[w] <- a.SwPending.[w] ||| value
            elif off >= AIC1_SW_CLR_BASE && off < AIC1_SW_CLR_BASE + a.NumWords * 4 then
                let w = (off - AIC1_SW_CLR_BASE) >>> 2
                a.SwPending.[w] <- a.SwPending.[w] &&& ~~~value
            elif off >= AIC1_MASK_SET_BASE && off < AIC1_MASK_SET_BASE + a.NumWords * 4 then
                let w = (off - AIC1_MASK_SET_BASE) >>> 2
                a.MaskedHw.[w] <- a.MaskedHw.[w] ||| value
            elif off >= AIC1_MASK_CLR_BASE && off < AIC1_MASK_CLR_BASE + a.NumWords * 4 then
                let w = (off - AIC1_MASK_CLR_BASE) >>> 2
                a.MaskedHw.[w] <- a.MaskedHw.[w] &&& ~~~value
        | AicV2 ->
            let swSet = aic2SwSetBase a
            let swClr = aic2SwClrBase a
            let mSet = aic2MaskSetBase a
            let mClr = aic2MaskClrBase a
            let bankBytes = a.NumWords * 4
            if off = AIC2_CFG then a.GlobalCfg <- value
            elif off >= AIC2_IRQ_CFG_BASE && off < AIC2_IRQ_CFG_BASE + a.NumIrqs * 4 then
                let idx = (off - AIC2_IRQ_CFG_BASE) >>> 2
                let targetBit = 1u <<< (int (value &&& 0xFu) % a.NumVcpus)
                a.TargetCpu.[idx] <- if value = 0u then 1u else targetBit
            elif off >= swSet && off < swSet + bankBytes then
                let w = (off - swSet) >>> 2
                a.SwPending.[w] <- a.SwPending.[w] ||| value
            elif off >= swClr && off < swClr + bankBytes then
                let w = (off - swClr) >>> 2
                a.SwPending.[w] <- a.SwPending.[w] &&& ~~~value
            elif off >= mSet && off < mSet + bankBytes then
                let w = (off - mSet) >>> 2
                a.MaskedHw.[w] <- a.MaskedHw.[w] ||| value
            elif off >= mClr && off < mClr + bankBytes then
                let w = (off - mClr) >>> 2
                a.MaskedHw.[w] <- a.MaskedHw.[w] &&& ~~~value

// ============================================================================
// 3. Apple IMPDEF System Register Trap Decoder, Handler & Structured Logger
// ============================================================================

module AppleSysreg =

    /// Pack ARM64 sysreg (op0, op1, CRn, CRm, op2) into canonical 16-bit key.
    [<NoAlloc>]
    let encodeKey (op0: int) (op1: int) (crn: int) (crm: int) (op2: int) : uint32 =
        (uint32 (op0 &&& 3) <<< 14)
        ||| (uint32 (op1 &&& 7) <<< 11)
        ||| (uint32 (crn &&& 0xF) <<< 7)
        ||| (uint32 (crm &&& 0xF) <<< 3)
        ||| uint32 (op2 &&& 7)

    [<NoAlloc>]
    let keyOf (sr: EsrDecode.SysregInfo) : uint32 =
        encodeKey sr.Op0 sr.Op1 sr.CRn sr.CRm sr.Op2

    /// Build synthetic ESR_EL2 value for EC_SYSREG (useful for tests & replay).
    [<NoAlloc>]
    let encodeEsrSysreg (op0: int) (op1: int) (crn: int) (crm: int) (op2: int) (rt: int) (isRead: bool) : uint64 =
        (uint64 EsrDecode.EC_SYSREG <<< 26)
        ||| (1UL <<< 25) // IL = 32-bit
        ||| (uint64 (op0 &&& 3) <<< 20)
        ||| (uint64 (op2 &&& 7) <<< 17)
        ||| (uint64 (op1 &&& 7) <<< 14)
        ||| (uint64 (crn &&& 0xF) <<< 10)
        ||| (uint64 (rt &&& 0x1F) <<< 5)
        ||| (uint64 (crm &&& 0xF) <<< 1)
        ||| (if isRead then 1UL else 0UL)

    // Canonical Apple Silicon M1-M3 IMPDEF sysreg keys
    // S3_0_C15_*: Apple HID registers
    let KEY_HID0 = encodeKey 3 0 15 0 0
    let KEY_HID1 = encodeKey 3 0 15 1 0
    let KEY_HID3 = encodeKey 3 0 15 3 0
    let KEY_HID4 = encodeKey 3 0 15 4 0
    let KEY_HID5 = encodeKey 3 0 15 5 0
    let KEY_HID7 = encodeKey 3 0 15 7 0
    let KEY_HID8 = encodeKey 3 0 15 8 0
    let KEY_HID9 = encodeKey 3 0 15 9 0
    let KEY_HID11 = encodeKey 3 0 15 11 0
    let KEY_HID13 = encodeKey 3 0 15 13 0
    let KEY_HID14 = encodeKey 3 0 15 14 0
    let KEY_HID16 = encodeKey 3 0 15 15 0

    // S3_1_C15_* & S3_2_C15_*: Apple Core PMU (CPMU)
    let KEY_PMCR0 = encodeKey 3 1 15 0 0
    let KEY_PMCR1 = encodeKey 3 1 15 1 0
    let KEY_PMCR2 = encodeKey 3 1 15 2 0
    let KEY_PMCR3 = encodeKey 3 1 15 3 0
    let KEY_PMCR4 = encodeKey 3 1 15 4 0
    let KEY_PMESR0 = encodeKey 3 1 15 5 0
    let KEY_PMESR1 = encodeKey 3 1 15 6 0
    let KEY_PMSR = encodeKey 3 1 15 7 0
    let KEY_PMC0 = encodeKey 3 2 15 0 0
    let KEY_PMC1 = encodeKey 3 2 15 1 0
    let KEY_PMC2 = encodeKey 3 2 15 2 0
    let KEY_PMC3 = encodeKey 3 2 15 3 0
    let KEY_PMC4 = encodeKey 3 2 15 4 0
    let KEY_PMC5 = encodeKey 3 2 15 5 0
    let KEY_PMC6 = encodeKey 3 2 15 6 0
    let KEY_PMC7 = encodeKey 3 2 15 7 0

    // S3_4_C15_*: VMKEY / PAC / APRR / AMX
    let KEY_VMKEYLO_EL2 = encodeKey 3 4 15 1 0
    let KEY_VMKEYHI_EL2 = encodeKey 3 4 15 1 1
    let KEY_APSTS_EL1 = encodeKey 3 4 15 1 2
    let KEY_APCTL_EL1 = encodeKey 3 4 15 1 3
    let KEY_KERNKEYLO_EL1 = encodeKey 3 4 15 1 4
    let KEY_KERNKEYHI_EL1 = encodeKey 3 4 15 1 5
    let KEY_APRR_EL0 = encodeKey 3 4 15 2 0
    let KEY_APRR_EL1 = encodeKey 3 4 15 2 1
    let KEY_AMX_CTL_EL1 = encodeKey 3 4 15 2 4
    let KEY_APRR_JIT_ENABLE = encodeKey 3 4 15 2 6
    let KEY_APRR_JIT_NEXT = encodeKey 3 4 15 2 7
    let KEY_AMX_STATE_T_EL1 = encodeKey 3 4 15 4 6
    let KEY_AMX_CONFIG_EL1 = encodeKey 3 4 15 4 7

    // S3_5_C15_*: Fast IPI & CYC_OVRD
    let KEY_IPI_RR_LOCAL = encodeKey 3 5 15 0 0
    let KEY_IPI_RR_GLOBAL = encodeKey 3 5 15 0 1
    let KEY_IPI_SR = encodeKey 3 5 15 1 1
    let KEY_IPI_CR = encodeKey 3 5 15 3 1
    let KEY_CYC_OVRD = encodeKey 3 5 15 5 0

    // S3_6_C15_*: SPRR & GXF
    let KEY_SPRR_CONFIG_EL1 = encodeKey 3 6 15 1 0
    let KEY_GXF_CONFIG_EL1 = encodeKey 3 6 15 1 2
    let KEY_SPRR_PERM_EL0 = encodeKey 3 6 15 1 5
    let KEY_SPRR_PERM_EL1 = encodeKey 3 6 15 1 6
    let KEY_SPRR_UMASK0_EL1 = encodeKey 3 6 15 1 7
    let KEY_GXF_STATUS_EL1 = encodeKey 3 6 15 8 0
    let KEY_GXF_ENTER_EL1 = encodeKey 3 6 15 8 1
    let KEY_GXF_ABORT_EL1 = encodeKey 3 6 15 8 2
    let KEY_VBAR_GL1 = encodeKey 3 6 15 8 3

    // Architectural IMPDEF-adjacent registers trapped by HCR_EL2.TACR / XNU boot
    let KEY_ACTLR_EL1 = encodeKey 3 0 1 0 1
    let KEY_AIDR_EL1 = encodeKey 3 1 0 0 7

    type SysregFamily =
        | RegHid of idx: int
        | RegCycOvrd
        | RegPmuCtrl of idx: int
        | RegPmuCounter of idx: int
        | RegSprr of idx: int
        | RegGxf of idx: int
        | RegAprr of idx: int
        | RegVmKey of idx: int
        | RegAmx of idx: int
        | RegFastIpi of kind: int
        | RegActlr
        | RegAidr
        | RegUnknownImpdef

    type UnknownPolicy =
        | SafeRazWi
        | InjectUndef

    type TrapAction =
        | EmulatedRead of value: uint64 * family: SysregFamily
        | EmulatedWrite of family: SysregFamily
        | TrapInjectUndef of key: uint32

    type TrapLogEntry =
        { Seq: int64
          Timestamp: uint64
          VcpuId: int
          Pc: uint64
          Op0: int
          Op1: int
          CRn: int
          CRm: int
          Op2: int
          Rt: int
          IsRead: bool
          Value: uint64
          Family: SysregFamily }

    let classify (sr: EsrDecode.SysregInfo) : SysregFamily =
        let k = keyOf sr
        if k = KEY_HID0 then RegHid 0
        elif k = KEY_HID1 then RegHid 1
        elif k = KEY_HID3 then RegHid 3
        elif k = KEY_HID4 then RegHid 4
        elif k = KEY_HID5 then RegHid 5
        elif k = KEY_HID7 then RegHid 7
        elif k = KEY_HID8 then RegHid 8
        elif k = KEY_HID9 then RegHid 9
        elif k = KEY_HID11 then RegHid 11
        elif k = KEY_HID13 then RegHid 13
        elif k = KEY_HID14 then RegHid 14
        elif k = KEY_HID16 then RegHid 15
        elif k = KEY_CYC_OVRD then RegCycOvrd
        elif k = KEY_PMCR0 then RegPmuCtrl 0
        elif k = KEY_PMCR1 then RegPmuCtrl 1
        elif k = KEY_PMCR2 then RegPmuCtrl 2
        elif k = KEY_PMCR3 then RegPmuCtrl 3
        elif k = KEY_PMCR4 then RegPmuCtrl 4
        elif k = KEY_PMESR0 then RegPmuCtrl 5
        elif k = KEY_PMESR1 then RegPmuCtrl 6
        elif k = KEY_PMSR then RegPmuCtrl 7
        elif k = KEY_PMC0 then RegPmuCounter 0
        elif k = KEY_PMC1 then RegPmuCounter 1
        elif k = KEY_PMC2 then RegPmuCounter 2
        elif k = KEY_PMC3 then RegPmuCounter 3
        elif k = KEY_PMC4 then RegPmuCounter 4
        elif k = KEY_PMC5 then RegPmuCounter 5
        elif k = KEY_PMC6 then RegPmuCounter 6
        elif k = KEY_PMC7 then RegPmuCounter 7
        elif k = KEY_SPRR_CONFIG_EL1 then RegSprr 0
        elif k = KEY_SPRR_PERM_EL0 then RegSprr 1
        elif k = KEY_SPRR_PERM_EL1 then RegSprr 2
        elif k = KEY_SPRR_UMASK0_EL1 then RegSprr 3
        elif k = KEY_GXF_CONFIG_EL1 then RegGxf 0
        elif k = KEY_GXF_STATUS_EL1 then RegGxf 1
        elif k = KEY_GXF_ENTER_EL1 then RegGxf 2
        elif k = KEY_GXF_ABORT_EL1 then RegGxf 3
        elif k = KEY_VBAR_GL1 then RegGxf 4
        elif k = KEY_APRR_EL0 then RegAprr 0
        elif k = KEY_APRR_EL1 then RegAprr 1
        elif k = KEY_APRR_JIT_ENABLE then RegAprr 2
        elif k = KEY_APRR_JIT_NEXT then RegAprr 3
        elif k = KEY_VMKEYLO_EL2 then RegVmKey 0
        elif k = KEY_VMKEYHI_EL2 then RegVmKey 1
        elif k = KEY_APSTS_EL1 then RegVmKey 2
        elif k = KEY_APCTL_EL1 then RegVmKey 3
        elif k = KEY_KERNKEYLO_EL1 then RegVmKey 4
        elif k = KEY_KERNKEYHI_EL1 then RegVmKey 5
        elif k = KEY_AMX_CTL_EL1 then RegAmx 0
        elif k = KEY_AMX_STATE_T_EL1 then RegAmx 1
        elif k = KEY_AMX_CONFIG_EL1 then RegAmx 2
        elif k = KEY_IPI_RR_LOCAL then RegFastIpi 0
        elif k = KEY_IPI_RR_GLOBAL then RegFastIpi 1
        elif k = KEY_IPI_SR then RegFastIpi 2
        elif k = KEY_IPI_CR then RegFastIpi 3
        elif k = KEY_ACTLR_EL1 then RegActlr
        elif k = KEY_AIDR_EL1 then RegAidr
        else RegUnknownImpdef

    let formatSysregName (op0: int) (op1: int) (crn: int) (crm: int) (op2: int) : string =
        let buf = Array.zeroCreate<char> 32
        let mutable p = 0
        p <- appendChars buf p "S"
        p <- appendDec buf p op0
        p <- appendChars buf p "_"
        p <- appendDec buf p op1
        p <- appendChars buf p "_C"
        p <- appendDec buf p crn
        p <- appendChars buf p "_C"
        p <- appendDec buf p crm
        p <- appendChars buf p "_"
        p <- appendDec buf p op2
        finishString buf p

    let formatTrapEntry (e: TrapLogEntry) : string =
        let buf = Array.zeroCreate<char> 160
        let mutable p = 0
        p <- appendChars buf p "[IMPDEF#"
        p <- appendDec buf p (int e.Seq)
        p <- appendChars buf p " vcpu="
        p <- appendDec buf p e.VcpuId
        p <- appendChars buf p " pc="
        p <- appendHex64 buf p e.Pc
        p <- appendChars buf p " "
        p <- appendChars buf p (if e.IsRead then "MRS " else "MSR ")
        p <- appendChars buf p (formatSysregName e.Op0 e.Op1 e.CRn e.CRm e.Op2)
        p <- appendChars buf p " x"
        p <- appendDec buf p e.Rt
        p <- appendChars buf p "="
        p <- appendHex64 buf p e.Value
        p <- appendChars buf p "]"
        finishString buf p

    type State =
        { VcpuId: int
          Policy: UnknownPolicy
          ReadClock: unit -> uint64
          OnUnknownTrap: (TrapLogEntry -> unit) option
          Aic: VAicFull.State option
          // Per-vCPU shadow register banks
          Hid: uint64[]
          mutable CycOvrd: uint64
          PmuCtrl: uint64[]
          PmuCnt: uint64[]
          Sprr: uint64[]
          Gxf: uint64[]
          Aprr: uint64[]
          VmKey: uint64[]
          Amx: uint64[]
          mutable Actlr: uint64
          mutable Aidr: uint64
          // Structured ring buffer for unknown IMPDEF sysreg traps
          UnknownLog: TrapLogEntry[]
          mutable UnknownWriteIdx: int
          mutable UnknownTotalCount: int64
          mutable KnownTrapCount: int64 }

    let create
        (vcpuId: int)
        (policy: UnknownPolicy)
        (logCapacity: int)
        (readClock: unit -> uint64)
        (aic: VAicFull.State option)
        (onUnknownTrap: (TrapLogEntry -> unit) option) : State =
        let cap = if logCapacity < 16 then 16 elif logCapacity > 1024 then 1024 else logCapacity
        let emptyEntry =
            { Seq = 0L; Timestamp = 0UL; VcpuId = vcpuId; Pc = 0UL
              Op0 = 0; Op1 = 0; CRn = 0; CRm = 0; Op2 = 0; Rt = 0
              IsRead = true; Value = 0UL; Family = RegUnknownImpdef }
        { VcpuId = vcpuId
          Policy = policy
          ReadClock = readClock
          OnUnknownTrap = onUnknownTrap
          Aic = aic
          Hid = Array.zeroCreate 16
          CycOvrd = 0UL
          PmuCtrl = Array.zeroCreate 8
          PmuCnt = Array.zeroCreate 8
          Sprr = Array.zeroCreate 4
          Gxf = Array.zeroCreate 5
          Aprr = Array.zeroCreate 4
          VmKey = Array.zeroCreate 6
          Amx = Array.zeroCreate 3
          Actlr = 0UL
          Aidr = 0x00000001UL // Apple Silicon virtual revision 1
          UnknownLog = Array.create cap emptyEntry
          UnknownWriteIdx = 0
          UnknownTotalCount = 0L
          KnownTrapCount = 0L }

    let private recordUnknown (st: State) (pc: uint64) (sr: EsrDecode.SysregInfo) (value: uint64) : TrapLogEntry =
        st.UnknownTotalCount <- st.UnknownTotalCount + 1L
        let entry =
            { Seq = st.UnknownTotalCount
              Timestamp = st.ReadClock ()
              VcpuId = st.VcpuId
              Pc = pc
              Op0 = sr.Op0
              Op1 = sr.Op1
              CRn = sr.CRn
              CRm = sr.CRm
              Op2 = sr.Op2
              Rt = sr.Rt
              IsRead = sr.IsRead
              Value = value
              Family = RegUnknownImpdef }
        st.UnknownLog.[st.UnknownWriteIdx] <- entry
        st.UnknownWriteIdx <- (st.UnknownWriteIdx + 1) % st.UnknownLog.Length
        match st.OnUnknownTrap with
        | Some cb -> cb entry
        | None -> ()
        entry

    /// Retrieve recorded unknown IMPDEF sysreg trap entries in chronological order.
    let unknownEntries (st: State) : TrapLogEntry[] =
        let cap = st.UnknownLog.Length
        let count = if st.UnknownTotalCount < int64 cap then int st.UnknownTotalCount else cap
        let out = Array.zeroCreate<TrapLogEntry> count
        let startIdx = if st.UnknownTotalCount < int64 cap then 0 else st.UnknownWriteIdx
        let mutable i = 0
        while i < count do
            out.[i] <- st.UnknownLog.[(startIdx + i) % cap]
            i <- i + 1
        out

    /// Decode and emulate an EC_SYSREG trap (from ESR_EL2) for an Apple Silicon guest.
    let handleTrap (st: State) (esr: uint64) (pc: uint64) (writeVal: uint64) : TrapAction =
        let sr = EsrDecode.decodeSysreg esr
        let fam = classify sr
        match fam with
        | RegHid idx ->
            st.KnownTrapCount <- st.KnownTrapCount + 1L
            if sr.IsRead then EmulatedRead (st.Hid.[idx], fam)
            else
                // Mask off dangerous host-only bits if needed; preserve guest shadow state
                st.Hid.[idx] <- writeVal
                EmulatedWrite fam

        | RegCycOvrd ->
            st.KnownTrapCount <- st.KnownTrapCount + 1L
            if sr.IsRead then EmulatedRead (st.CycOvrd, fam)
            else
                // Mask WFI-mode override bits [23:22] so guest WFI always traps cleanly to EL2
                st.CycOvrd <- writeVal &&& ~~~0x00C00000UL
                EmulatedWrite fam

        | RegPmuCtrl idx ->
            st.KnownTrapCount <- st.KnownTrapCount + 1L
            if sr.IsRead then EmulatedRead (st.PmuCtrl.[idx], fam)
            else
                st.PmuCtrl.[idx] <- writeVal
                EmulatedWrite fam

        | RegPmuCounter idx ->
            st.KnownTrapCount <- st.KnownTrapCount + 1L
            if sr.IsRead then
                // If PMCR0 bit 0 (counter 0 enable) is set, advance PMC0 from monotonic refclk
                let v =
                    if idx = 0 && (st.PmuCtrl.[0] &&& 1UL) <> 0UL then
                        st.PmuCnt.[0] + st.ReadClock ()
                    else st.PmuCnt.[idx]
                EmulatedRead (v, fam)
            else
                st.PmuCnt.[idx] <- writeVal
                EmulatedWrite fam

        | RegSprr idx ->
            st.KnownTrapCount <- st.KnownTrapCount + 1L
            if sr.IsRead then
                // Feature-masked: SPRR_CONFIG_EL1 bit 0 (enable) stays 0 so guest uses standard AP bits
                let v = if idx = 0 then st.Sprr.[0] &&& ~~~1UL else st.Sprr.[idx]
                EmulatedRead (v, fam)
            else
                st.Sprr.[idx] <- if idx = 0 then writeVal &&& ~~~1UL else writeVal
                EmulatedWrite fam

        | RegGxf idx ->
            st.KnownTrapCount <- st.KnownTrapCount + 1L
            if sr.IsRead then
                // Feature-masked: GXF_CONFIG_EL1 & GXF_STATUS_EL1 report GXF disabled (0)
                let v = if idx = 0 || idx = 1 then 0UL else st.Gxf.[idx]
                EmulatedRead (v, fam)
            else
                if idx <> 1 then st.Gxf.[idx] <- if idx = 0 then 0UL else writeVal
                EmulatedWrite fam

        | RegAprr idx ->
            st.KnownTrapCount <- st.KnownTrapCount + 1L
            if sr.IsRead then EmulatedRead (st.Aprr.[idx], fam)
            else
                st.Aprr.[idx] <- writeVal
                EmulatedWrite fam

        | RegVmKey idx ->
            st.KnownTrapCount <- st.KnownTrapCount + 1L
            if sr.IsRead then EmulatedRead (st.VmKey.[idx], fam)
            else
                st.VmKey.[idx] <- writeVal
                EmulatedWrite fam

        | RegAmx idx ->
            st.KnownTrapCount <- st.KnownTrapCount + 1L
            if sr.IsRead then
                // Feature-masked AMX: report safe non-crashing disabled/shadow state
                let v = if idx = 0 then st.Amx.[0] &&& ~~~0x1UL else st.Amx.[idx]
                EmulatedRead (v, fam)
            else
                st.Amx.[idx] <- if idx = 0 then writeVal &&& ~~~0x1UL else writeVal
                EmulatedWrite fam

        | RegFastIpi kind ->
            st.KnownTrapCount <- st.KnownTrapCount + 1L
            if kind = 0 || kind = 1 then
                // IPI_RR_LOCAL (0) or IPI_RR_GLOBAL (1): target core in [7:0], cluster in [23:16]
                if not sr.IsRead then
                    let core = int (writeVal &&& 0xFFUL)
                    let cluster = if kind = 1 then int ((writeVal >>> 16) &&& 0xFFUL) else (st.VcpuId >>> 2)
                    let target = (cluster <<< 2) ||| core
                    match st.Aic with
                    | Some a -> VAicFull.sendFastIpi a target |> ignore
                    | None -> ()
                    EmulatedWrite fam
                else EmulatedRead (0UL, fam)
            elif kind = 2 then
                // IPI_SR: bit 0 = pending fast IPI (W1C on write)
                if sr.IsRead then
                    let pend =
                        match st.Aic with
                        | Some a -> if VAicFull.isFastIpiPending a st.VcpuId then 1UL else 0UL
                        | None -> 0UL
                    EmulatedRead (pend, fam)
                else
                    if (writeVal &&& 1UL) <> 0UL then
                        match st.Aic with
                        | Some a -> VAicFull.clearFastIpi a st.VcpuId
                        | None -> ()
                    EmulatedWrite fam
            else
                // IPI_CR
                if sr.IsRead then EmulatedRead (0UL, fam) else EmulatedWrite fam

        | RegActlr ->
            st.KnownTrapCount <- st.KnownTrapCount + 1L
            if sr.IsRead then EmulatedRead (st.Actlr, fam)
            else
                st.Actlr <- writeVal
                EmulatedWrite fam

        | RegAidr ->
            st.KnownTrapCount <- st.KnownTrapCount + 1L
            if sr.IsRead then EmulatedRead (st.Aidr, fam) else EmulatedWrite fam

        | RegUnknownImpdef ->
            recordUnknown st pc sr (if sr.IsRead then 0UL else writeVal) |> ignore
            match st.Policy with
            | InjectUndef -> TrapInjectUndef (keyOf sr)
            | SafeRazWi ->
                if sr.IsRead then EmulatedRead (0UL, RegUnknownImpdef)
                else EmulatedWrite RegUnknownImpdef

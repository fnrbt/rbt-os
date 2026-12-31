// Comprehensive unit & integration test suite for macOS vmapple + PVG Phases 1-3:
//   - Phase 1 (os/arch/arm64/el2_apple.fs): 16 KiB Apple Silicon BootProfile,
//     Apple IMPDEF sysreg trap decoder/handler + unknown-IMPDEF structured logger,
//     complete vAIC v1 & v2 MMIO/IPI/Fast-IPI/24 MHz timer FIQ & IRQ routing.
//   - Phase 2 (os/vmapple_{adt,cfg,aes,bdif}.fs): ADT binary encode/decode/validate,
//     vmapple-cfg identity & NVRAM, vmapple-aes NIST FIPS 197 + SP 800-38A CBC +
//     IEEE 1619 XTS/CTS over GuestDma, vmapple-bdif aux-storage + root-disk over
//     attenuated BlockBacking + GuestDma.
//   - Phase 3 (os/pvg_mmio.fs): apple-gfx-mmio PGDevice ring/IOSurface/TaskMem/AIR
//     shader submission -> PVG-TRACE binary export -> decode -> pretty-print ->
//     deterministic replay verifying identical PvgFrontend calls.
//   - End-to-End Simulated AVPBooter -> XNU early boot handoff.
//
// Run: dotnet fsi --define:HOST_TEST scripts/test_macos_vmapple_pvg.fsx

#load "../tools/hostbuild/layer/HostPrelude.fs" "../os/rc_attrs.fs" "../os/units.fs" "../tools/hostbuild/layer/HostMem.fs" "../tools/hostbuild/layer/VirtualClock.fs" "../tools/hostbuild/layer/HostIrq.fs" "../tools/hostbuild/layer/Raw.fs" "../os/addr.fs" "../os/arch/arm64/platform.fs" "../os/arch/arm64/FdtRanges.fs" "../os/arch/arm64/hal.fs" "../os/arch/arm64/hw.fs" "../os/arch/arm64/el2_hv.fs" "../os/arch/arm64/el2_apple.fs" "../os/vmapple_adt.fs" "../os/vmapple_cfg.fs" "../os/vmapple_aes.fs" "../os/vmapple_bdif.fs" "../os/pvg_mmio.fs"

open System
open ArchHv
open ArchHvApple
open VmAppleAdt
open VmAppleCfg
open VmAppleAes
open VmAppleBdif
open PvgMmio

let mutable passed = 0
let mutable failed = 0

let check (name: string) (cond: bool) =
    if cond then passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s" name

let checkEq (name: string) (expected: 'T) (actual: 'T) =
    if expected = actual then passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s (expected=%A actual=%A)" name expected actual

let hexToBytes (hex: string) : byte[] =
    let clean = hex.Replace(" ", "")
    let len = clean.Length / 2
    let out = Array.zeroCreate<byte> len
    for i = 0 to len - 1 do
        out.[i] <- Convert.ToByte(clean.Substring(i * 2, 2), 16)
    out

let bytesToHex (b: byte[]) : string =
    let chars = Array.zeroCreate<char> (b.Length * 2)
    let digits = "0123456789abcdef"
    for i = 0 to b.Length - 1 do
        chars.[i * 2] <- digits.[int (b.[i] >>> 4)]
        chars.[i * 2 + 1] <- digits.[int (b.[i] &&& 0xFuy)]
    String(chars)

let bytesEq (a: byte[]) (b: byte[]) : bool =
    if a.Length <> b.Length then false
    else
        let mutable ok = true
        for i = 0 to a.Length - 1 do
            if a.[i] <> b.[i] then ok <- false
        ok

let putU32Le (b: byte[]) (o: int) (v: uint32) =
    b.[o] <- byte (v &&& 0xFFu)
    b.[o + 1] <- byte ((v >>> 8) &&& 0xFFu)
    b.[o + 2] <- byte ((v >>> 16) &&& 0xFFu)
    b.[o + 3] <- byte ((v >>> 24) &&& 0xFFu)

let putU64Le (b: byte[]) (o: int) (v: uint64) =
    putU32Le b o (uint32 (v &&& 0xFFFFFFFFUL))
    putU32Le b (o + 4) (uint32 (v >>> 32))

let getU32Le (b: byte[]) (o: int) : uint32 =
    uint32 b.[o] ||| (uint32 b.[o + 1] <<< 8) ||| (uint32 b.[o + 2] <<< 16) ||| (uint32 b.[o + 3] <<< 24)

let getU64Le (b: byte[]) (o: int) : uint64 =
    uint64 (getU32Le b o) ||| (uint64 (getU32Le b (o + 4)) <<< 32)

/// Create an explicit attenuated mock GuestDma backed by a bounded guest RAM array.
let createMockGuestRam (baseIpa: uint64) (sizeBytes: int) : byte[] * GuestDma =
    let ram = Array.zeroCreate<byte> sizeBytes
    let dma =
        { ReadBytes = fun ipa dst dstOff len ->
            let raw = rawGuestIpa ipa
            if len < 0 || dstOff < 0 || dstOff + len > dst.Length || raw < baseIpa then false
            else
                let off64 = raw - baseIpa
                if off64 + uint64 len > uint64 sizeBytes then false
                else
                    let off = int off64
                    for i = 0 to len - 1 do dst.[dstOff + i] <- ram.[off + i]
                    true
          WriteBytes = fun ipa src srcOff len ->
            let raw = rawGuestIpa ipa
            if len < 0 || srcOff < 0 || srcOff + len > src.Length || raw < baseIpa then false
            else
                let off64 = raw - baseIpa
                if off64 + uint64 len > uint64 sizeBytes then false
                else
                    let off = int off64
                    for i = 0 to len - 1 do ram.[off + i] <- src.[srcOff + i]
                    true }
    ram, dma

let createMockBlockBacking (sizeBytes: int) (sectorSize: int) (readOnly: bool) : byte[] * int ref * BlockBacking =
    let disk = Array.zeroCreate<byte> sizeBytes
    let flushes = ref 0
    let backing =
        { SectorSize = sectorSize
          TotalBytes = uint64 sizeBytes
          ReadOnly = readOnly
          ReadAt = fun off dst dstOff len ->
            if len < 0 || dstOff < 0 || dstOff + len > dst.Length || off + uint64 len > uint64 sizeBytes then false
            else
                let o = int off
                for i = 0 to len - 1 do dst.[dstOff + i] <- disk.[o + i]
                true
          WriteAt = fun off src srcOff len ->
            if readOnly || len < 0 || srcOff < 0 || srcOff + len > src.Length || off + uint64 len > uint64 sizeBytes then false
            else
                let o = int off
                for i = 0 to len - 1 do disk.[o + i] <- src.[srcOff + i]
                true
          Flush = fun () ->
            flushes.Value <- flushes.Value + 1
            true }
    disk, flushes, backing

// ============================================================================
// 1. Phase 1 Tests: Apple Silicon 16K BootProfile, IMPDEF Sysregs, vAIC v1/v2
// ============================================================================

// 1a. 16 KiB Apple Silicon Guest BootProfile
let bpCfg = BootProfile.defaultConfig 5 0x810004000UL 2
let bpOpt = BootProfile.build bpCfg
check "Apple BootProfile builds cleanly for 16K-aligned root PA" bpOpt.IsSome
let bp = bpOpt.Value
checkEq "BootProfile granule = 16K" S2Mmu.Granule16K bp.Granule
checkEq "BootProfile IpaBits = 42" 42 bp.IpaBits
checkEq "BootProfile VTCR TG0=16K(2)" 2UL ((bp.VtcrEl2 >>> 14) &&& 3UL)
checkEq "BootProfile VTCR T0SZ=22" 22UL (bp.VtcrEl2 &&& 0x3FUL)
checkEq "BootProfile VTCR SL0=1" 1UL ((bp.VtcrEl2 >>> 6) &&& 3UL)
checkEq "BootProfile VTCR PS=3(42b)" 3UL ((bp.VtcrEl2 >>> 16) &&& 7UL)
checkEq "BootProfile VTCR VS=16-bit VMID" 1UL ((bp.VtcrEl2 >>> 19) &&& 1UL)
checkEq "BootProfile VTTBR VMID=5" 5UL ((bp.VttbrEl2 >>> 48) &&& 0xFFFFUL)
checkEq "BootProfile VTTBR root PA" 0x810004000UL (bp.VttbrEl2 &&& 0x0000FFFFFFFFFFFFUL)
check "BootProfile HCR has TIDCP" ((bp.HcrEl2Base &&& HCR_TIDCP_BIT) <> 0UL)
check "BootProfile HCR has TACR" ((bp.HcrEl2Base &&& HCR_TACR_BIT) <> 0UL)
checkEq "BootProfile CPTR FP enabled" CPTR_EL2_APPLE_XNU bp.CoprocTrapEl2
checkEq "BootProfile Firestorm MIDR" MIDR_APPLE_M1_FIRESTORM bp.VpidrEl2
checkEq "BootProfile MPIDR cpu2" 0x80000002UL bp.VmpidrEl2
checkEq "BootProfile RefClk = 24 MHz" 24000000UL bp.RefClkHz
checkEq "BootProfile HCR + VI/VF" (bp.HcrEl2Base ||| HCR_VI_BIT ||| HCR_VF_BIT) (BootProfile.hcrWithInterrupts bp true true)
// Reject misaligned 4K root PA & VMID 0
check "BootProfile rejects 4K-only aligned PA" (BootProfile.build { bpCfg with Stage2RootPa = 0x810001000UL }).IsNone
check "BootProfile rejects VMID=0" (BootProfile.build { bpCfg with Vmid = 0 }).IsNone

// 1b. Complete vAIC v1 (M1) & v2 (M2/M3) + 24 MHz Timer Routing + Fast IPI
let mutable simTicks = 24000000UL // 1.000 s at 24 MHz
let readSimClk () = simTicks

checkEq "24 MHz nsToTicks 1ms = 24000" 24000UL (VAicFull.nsToTicks24MHz 1000000UL)
checkEq "24 MHz ticksToNs 24000 = 1ms" 1000000UL (VAicFull.ticks24MHzToNs 24000UL)

let aic1 = VAicFull.create VAicFull.AicV1 4 128 readSimClk
checkEq "vAICv1 REV = 1" 1u (VAicFull.mmioRead aic1 0 VAicFull.AIC1_REV)
checkEq "vAICv1 INFO = 128 irqs, maxCpu=3" (128u ||| (3u <<< 16)) (VAicFull.mmioRead aic1 0 VAicFull.AIC1_INFO)
checkEq "vAICv1 WHOAMI cpu0" 0u (VAicFull.mmioRead aic1 0 VAicFull.AIC1_WHOAMI)
checkEq "vAICv1 WHOAMI cpu3" 3u (VAicFull.mmioRead aic1 3 VAicFull.AIC1_WHOAMI)
checkEq "vAICv1 TIME_LO = 24M" 24000000u (VAicFull.mmioRead aic1 0 VAicFull.AIC1_TIME_LO)

// Route IRQ 75 (word 2, bit 11) to CPU 2 and assert it
VAicFull.mmioWrite aic1 0 (VAicFull.AIC1_TARGET_CPU_BASE + 75 * 4) (1u <<< 2)
VAicFull.assertHwIrq aic1 75
checkEq "vAICv1 masked IRQ 75 -> cpu2 VI=0" 0UL (VAicFull.hcrVirtualBits aic1 2)
// Unmask IRQ 75 via MASK_CLR word 2
VAicFull.mmioWrite aic1 2 (VAicFull.AIC1_MASK_CLR_BASE + 2 * 4) (1u <<< 11)
checkEq "vAICv1 unmasked IRQ 75 -> cpu0 VI=0" 0UL (VAicFull.hcrVirtualBits aic1 0)
checkEq "vAICv1 unmasked IRQ 75 -> cpu2 VI=1" HCR_VI_BIT (VAicFull.hcrVirtualBits aic1 2)
// Ack IRQ 75 on CPU 2 -> EVENT_TYPE_HW | 75 AND hardware auto-masks IRQ 75!
checkEq "vAICv1 EVENT ack IRQ 75" ((VAicFull.EVENT_TYPE_HW <<< 16) ||| 75u) (VAicFull.mmioRead aic1 2 VAicFull.AIC1_EVENT)
checkEq "vAICv1 after ack -> VI=0" 0UL (VAicFull.hcrVirtualBits aic1 2)
check "vAICv1 auto-masked IRQ 75 on ack" ((VAicFull.mmioRead aic1 2 (VAicFull.AIC1_MASK_SET_BASE + 2 * 4) &&& (1u <<< 11)) <> 0u)

// MMIO IPI_SET/CLR: CPU 0 sends OTHER IPI to CPU 1 & SELF IPI to CPU 0
VAicFull.mmioWrite aic1 0 VAicFull.AIC1_IPI_SET (VAicFull.IPI_BIT_SELF ||| (1u <<< 1))
checkEq "vAICv1 cpu0 SELF IPI -> VI" HCR_VI_BIT (VAicFull.hcrVirtualBits aic1 0)
checkEq "vAICv1 cpu1 OTHER IPI -> VI" HCR_VI_BIT (VAicFull.hcrVirtualBits aic1 1)
checkEq "vAICv1 cpu0 acks SELF IPI" ((VAicFull.EVENT_TYPE_IPI <<< 16) ||| VAicFull.IPI_TYPE_SELF) (VAicFull.mmioRead aic1 0 VAicFull.AIC1_EVENT)
checkEq "vAICv1 cpu1 acks OTHER IPI" ((VAicFull.EVENT_TYPE_IPI <<< 16) ||| VAicFull.IPI_TYPE_OTHER) (VAicFull.mmioRead aic1 1 VAicFull.AIC1_EVENT)
VAicFull.mmioWrite aic1 0 VAicFull.AIC1_IPI_CLR VAicFull.IPI_BIT_SELF
VAicFull.mmioWrite aic1 1 VAicFull.AIC1_IPI_CLR (1u <<< 1)
checkEq "vAICv1 cpu0 IPI cleared" 0UL (VAicFull.hcrVirtualBits aic1 0)
checkEq "vAICv1 cpu1 IPI cleared" 0UL (VAicFull.hcrVirtualBits aic1 1)

// 24 MHz virtual timer FIQ & IRQ routing
VAicFull.updateVcpuTimer aic1 0 1UL (simTicks + 12000UL) 0UL // armed, expires in 0.5 ms
let struct (tArm0, tExp0, tRem0) = VAicFull.timerStatus aic1 0
check "vAICv1 timer armed not expired" (tArm0 && not tExp0 && tRem0 = 12000UL)
checkEq "vAICv1 timer not expired -> VF=0" 0UL (VAicFull.hcrVirtualBits aic1 0)
simTicks <- simTicks + 12000UL
checkEq "vAICv1 timer expired -> RouteFiq sets VF" HCR_VF_BIT (VAicFull.hcrVirtualBits aic1 0)
VAicFull.setTimerRoute aic1 0 VAicFull.RouteIrq
checkEq "vAICv1 timer expired -> RouteIrq sets VI" HCR_VI_BIT (VAicFull.hcrVirtualBits aic1 0)
VAicFull.setTimerRoute aic1 0 VAicFull.RouteFiq
VAicFull.updateVcpuTimer aic1 0 0UL 0UL 0UL // disable timer

// AICv2 (M2/M3) dynamic offsets & event ack
let aic2 = VAicFull.create VAicFull.AicV2 4 256 readSimClk
checkEq "vAICv2 REV = 2" 2u (VAicFull.mmioRead aic2 0 VAicFull.AIC2_REV)
checkEq "vAICv2 INFO2 cpus=4" 4u (VAicFull.mmioRead aic2 0 VAicFull.AIC2_INFO2)
checkEq "vAICv2 INFO3 maxIrq=256" (256u ||| (1u <<< 16)) (VAicFull.mmioRead aic2 0 VAicFull.AIC2_INFO3)
VAicFull.mmioWrite aic2 0 (VAicFull.aic2SwSetBase aic2 + 4) (1u <<< 5) // SW IRQ 37
VAicFull.mmioWrite aic2 0 (VAicFull.aic2MaskClrBase aic2 + 4) (1u <<< 5)
checkEq "vAICv2 SW IRQ 37 -> VI=1" HCR_VI_BIT (VAicFull.hcrVirtualBits aic2 0)
checkEq "vAICv2 EVENT ack IRQ 37" ((VAicFull.EVENT_TYPE_HW <<< 16) ||| 37u) (VAicFull.mmioRead aic2 0 VAicFull.AIC2_EVENT_REG)

// 1c. Apple IMPDEF Sysreg Trap Handler + Unknown-IMPDEF Structured Logger + Fast IPI
let unknownCbEntries = ResizeArray<AppleSysreg.TrapLogEntry>()
let sys0 = AppleSysreg.create 0 AppleSysreg.SafeRazWi 32 readSimClk (Some aic1) (Some (fun e -> unknownCbEntries.Add(e)))
let sys1 = AppleSysreg.create 1 AppleSysreg.SafeRazWi 32 readSimClk (Some aic1) None

// HID0 write/read
let esrHid0Wr = AppleSysreg.encodeEsrSysreg 3 0 15 0 0 3 false
let esrHid0Rd = AppleSysreg.encodeEsrSysreg 3 0 15 0 0 3 true
checkEq "IMPDEF HID0 write" (AppleSysreg.EmulatedWrite (AppleSysreg.RegHid 0)) (AppleSysreg.handleTrap sys0 esrHid0Wr 0xFFFFFE0007001000UL 0x12345678UL)
checkEq "IMPDEF HID0 read" (AppleSysreg.EmulatedRead (0x12345678UL, AppleSysreg.RegHid 0)) (AppleSysreg.handleTrap sys0 esrHid0Rd 0xFFFFFE0007001004UL 0UL)

// CYC_OVRD masks WFI-override bits [23:22]
let esrCycWr = AppleSysreg.encodeEsrSysreg 3 5 15 5 0 1 false
let esrCycRd = AppleSysreg.encodeEsrSysreg 3 5 15 5 0 1 true
AppleSysreg.handleTrap sys0 esrCycWr 0x1000UL 0x00FF0001UL |> ignore
checkEq "IMPDEF CYC_OVRD masks bits 23:22" (AppleSysreg.EmulatedRead (0x003F0001UL, AppleSysreg.RegCycOvrd)) (AppleSysreg.handleTrap sys0 esrCycRd 0x1004UL 0UL)

// SPRR_CONFIG_EL1 & GXF_STATUS_EL1 feature-masked safely disabled
let esrSprrWr = AppleSysreg.encodeEsrSysreg 3 6 15 1 0 2 false
let esrSprrRd = AppleSysreg.encodeEsrSysreg 3 6 15 1 0 2 true
AppleSysreg.handleTrap sys0 esrSprrWr 0x1008UL 0xFFUL |> ignore
checkEq "IMPDEF SPRR_CONFIG bit0 masked" (AppleSysreg.EmulatedRead (0xFEUL, AppleSysreg.RegSprr 0)) (AppleSysreg.handleTrap sys0 esrSprrRd 0x100CUL 0UL)
let esrGxfStRd = AppleSysreg.encodeEsrSysreg 3 6 15 8 0 2 true
checkEq "IMPDEF GXF_STATUS = 0" (AppleSysreg.EmulatedRead (0UL, AppleSysreg.RegGxf 1)) (AppleSysreg.handleTrap sys0 esrGxfStRd 0x1010UL 0UL)

// PMU: enable PMCR0 bit 0 -> PMC0 reflects monotonic counter
let esrPmcr0Wr = AppleSysreg.encodeEsrSysreg 3 1 15 0 0 4 false
let esrPmc0Rd = AppleSysreg.encodeEsrSysreg 3 2 15 0 0 4 true
AppleSysreg.handleTrap sys0 esrPmcr0Wr 0x1014UL 1UL |> ignore
match AppleSysreg.handleTrap sys0 esrPmc0Rd 0x1018UL 0UL with
| AppleSysreg.EmulatedRead (v, AppleSysreg.RegPmuCounter 0) -> check "IMPDEF PMC0 advances with clock" (v = simTicks)
| other -> check (sprintf "IMPDEF PMC0 unexpected %A" other) false

// VMKEY / APRR / AMX
let esrVmKeyWr = AppleSysreg.encodeEsrSysreg 3 4 15 1 0 5 false
let esrVmKeyRd = AppleSysreg.encodeEsrSysreg 3 4 15 1 0 5 true
AppleSysreg.handleTrap sys0 esrVmKeyWr 0x101CUL 0xCAFEBABE11223344UL |> ignore
checkEq "IMPDEF VMKEYLO roundtrip" (AppleSysreg.EmulatedRead (0xCAFEBABE11223344UL, AppleSysreg.RegVmKey 0)) (AppleSysreg.handleTrap sys0 esrVmKeyRd 0x1020UL 0UL)
let esrAmxWr = AppleSysreg.encodeEsrSysreg 3 4 15 2 4 6 false
let esrAmxRd = AppleSysreg.encodeEsrSysreg 3 4 15 2 4 6 true
AppleSysreg.handleTrap sys0 esrAmxWr 0x1024UL 0x15UL |> ignore
checkEq "IMPDEF AMX_CTL disabled bit0" (AppleSysreg.EmulatedRead (0x14UL, AppleSysreg.RegAmx 0)) (AppleSysreg.handleTrap sys0 esrAmxRd 0x1028UL 0UL)

// Fast IPI MSRs (CPU 0 -> CPU 1 via S3_5_C15_C0_0) integrated with vAIC!
let esrFastIpiSend = AppleSysreg.encodeEsrSysreg 3 5 15 0 0 7 false
let esrFastIpiSrRd = AppleSysreg.encodeEsrSysreg 3 5 15 1 1 7 true
let esrFastIpiSrWr = AppleSysreg.encodeEsrSysreg 3 5 15 1 1 7 false
AppleSysreg.handleTrap sys0 esrFastIpiSend 0x102CUL 1UL |> ignore
checkEq "Fast IPI sets VF on vCPU 1" HCR_VF_BIT (VAicFull.hcrVirtualBits aic1 1)
checkEq "Fast IPI SR=1 on vCPU 1" (AppleSysreg.EmulatedRead (1UL, AppleSysreg.RegFastIpi 2)) (AppleSysreg.handleTrap sys1 esrFastIpiSrRd 0x2000UL 0UL)
AppleSysreg.handleTrap sys1 esrFastIpiSrWr 0x2004UL 1UL |> ignore
checkEq "Fast IPI cleared on vCPU 1" 0UL (VAicFull.hcrVirtualBits aic1 1)

// Unknown IMPDEF sysreg (S3_6_C15_C9_7) -> safely RAZ/WI + logged with exact formatted name!
let esrUnkRd = AppleSysreg.encodeEsrSysreg 3 6 15 9 7 9 true
let esrUnkWr = AppleSysreg.encodeEsrSysreg 3 6 15 9 7 10 false
checkEq "Unknown IMPDEF read -> RAZ" (AppleSysreg.EmulatedRead (0UL, AppleSysreg.RegUnknownImpdef)) (AppleSysreg.handleTrap sys0 esrUnkRd 0xFFFFFE0007009990UL 0UL)
checkEq "Unknown IMPDEF write -> WI" (AppleSysreg.EmulatedWrite AppleSysreg.RegUnknownImpdef) (AppleSysreg.handleTrap sys0 esrUnkWr 0xFFFFFE0007009994UL 0xDEADBEEFUL)
checkEq "Unknown IMPDEF callback fired twice" 2 unknownCbEntries.Count
let logEntries = AppleSysreg.unknownEntries sys0
checkEq "Unknown IMPDEF ring count = 2" 2 logEntries.Length
let fmt0 = AppleSysreg.formatTrapEntry logEntries.[0]
let fmt1 = AppleSysreg.formatTrapEntry logEntries.[1]
check "Unknown IMPDEF format contains S3_6_C15_C9_7" (fmt0.Contains("S3_6_C15_C9_7") && fmt0.Contains("MRS"))
check "Unknown IMPDEF write format contains MSR & value" (fmt1.Contains("MSR") && fmt1.Contains("0xDEADBEEF"))

// Strict InjectUndef policy
let sysStrict = AppleSysreg.create 0 AppleSysreg.InjectUndef 16 readSimClk None None
match AppleSysreg.handleTrap sysStrict esrUnkRd 0x3000UL 0UL with
| AppleSysreg.TrapInjectUndef k -> checkEq "Strict policy returns key" (AppleSysreg.encodeKey 3 6 15 9 7) k
| other -> check (sprintf "Strict policy expected TrapInjectUndef got %A" other) false

// ============================================================================
// 2. Phase 2.1 Tests: Apple Device Tree (ADT) Binary Encode / Decode / Validate
// ============================================================================

let adtCfg = VmAppleAdt.defaultConfig ()
let adtTree = VmAppleAdt.buildMacOsGuestAdt adtCfg
let adtBin = VmAppleAdt.encode adtTree
check "ADT binary nonzero and 4-byte aligned" (adtBin.Length >= 2048 && (adtBin.Length &&& 3) = 0)
checkEq "ADT measureNode matches encoded length" adtBin.Length (VmAppleAdt.measureNode adtTree)

match VmAppleAdt.decode adtBin with
| AdtErr e -> check (sprintf "ADT decode failed: %A" e) false
| AdtOk decoded ->
    match VmAppleAdt.validateMacOsGuestAdt decoded with
    | AdtErr e -> check (sprintf "ADT validate failed: %A" e) false
    | AdtOk summary ->
        checkEq "ADT product = VirtualMac2,1" "VirtualMac2,1" summary.ProductName
        checkEq "ADT cpuCount = 4" 4 summary.CpuCount
        checkEq "ADT timebase = 24 MHz" 24000000u summary.TimebaseHz
        check "ADT has all vmapple devices"
            (summary.HasAic && summary.HasUart0 && summary.HasVmAppleCfg &&
             summary.HasVmAppleAes && summary.HasVmAppleBdif && summary.HasAppleGfxMmio)
        checkEq "ADT virtio-mmio slots = 4" 4 summary.VirtioSlotCount
    // Verify specific decoded node properties
    let cpu0 = VmAppleAdt.findPath decoded [ "cpus"; "cpu0" ]
    let cpu2 = VmAppleAdt.findPath decoded [ "cpus"; "cpu2" ]
    check "ADT cpu0 exists" cpu0.IsSome
    check "ADT cpu2 exists" cpu2.IsSome
    checkEq "ADT cpu0 cluster-type = P (Firestorm)" (Some "P") (VmAppleAdt.readPropString cpu0.Value "cluster-type")
    checkEq "ADT cpu2 cluster-type = E (Icestorm)" (Some "E") (VmAppleAdt.readPropString cpu2.Value "cluster-type")
    checkEq "ADT cpu0 timebase = 24 MHz" (Some 24000000u) (VmAppleAdt.readPropU32 cpu0.Value "timebase-frequency")
    let chosen = (VmAppleAdt.findPath decoded [ "chosen" ]).Value
    checkEq "ADT chosen ECID" (Some adtCfg.Ecid) (VmAppleAdt.readPropU64 chosen "unique-chip-id")
    let memMap = (VmAppleAdt.findPath decoded [ "chosen"; "memory-map" ]).Value
    let ramReg = VmAppleAdt.readPropU64s memMap "RAM"
    check "ADT memory-map RAM matches" (ramReg.IsSome && ramReg.Value.[0] = VMAPPLE_RAM_BASE && ramReg.Value.[1] = adtCfg.RamSize)
    let pvgNode = (VmAppleAdt.findPath decoded [ "arm-io"; "apple-gfx-mmio" ]).Value
    let pvgReg = VmAppleAdt.readPropU64s pvgNode "reg"
    check "ADT apple-gfx-mmio reg matches" (pvgReg.IsSome && pvgReg.Value.[0] = VMAPPLE_PVG_BASE && pvgReg.Value.[1] = VMAPPLE_PVG_SIZE)
    let apcie = VmAppleAdt.findPath decoded [ "arm-io"; "apcie" ]
    check "ADT apcie host bridge exists" apcie.IsSome

// Negative tests: truncated blob & trailing garbage
let truncAdt = Array.sub adtBin 0 64
match VmAppleAdt.decode truncAdt with
| AdtErr _ -> check "ADT decoder rejects truncated blob" true
| AdtOk _ -> check "ADT decoder should reject truncated blob" false

let badTail = Array.zeroCreate<byte> (adtBin.Length + 4)
Array.blit adtBin 0 badTail 0 adtBin.Length
match VmAppleAdt.decode badTail with
| AdtErr (TrailingBytes 4) -> check "ADT decoder rejects trailing bytes" true
| other -> check (sprintf "ADT trailing bytes unexpected %A" other) false

// ============================================================================
// 3. Phase 2.2 Tests: vmapple-cfg Platform Identity & NVRAM Store
// ============================================================================

let mutable syncedNvram : byte[] option = None
let cfgInit = { VmAppleCfg.defaultInit () with OnNvramSync = Some (fun snap -> syncedNvram <- Some snap) }
let vcfg = VmAppleCfg.create cfgInit

checkEq "vmapple-cfg version = 2" 2UL (VmAppleCfg.mmioRead vcfg VmAppleCfg.OFF_VERSION 4)
checkEq "vmapple-cfg nrCpus = 4" 4UL (VmAppleCfg.mmioRead vcfg VmAppleCfg.OFF_NR_CPUS 4)
checkEq "vmapple-cfg ECID 64-bit" cfgInit.Ecid (VmAppleCfg.mmioRead vcfg VmAppleCfg.OFF_ECID_LO 8)
checkEq "vmapple-cfg board-id" 0x90UL (VmAppleCfg.mmioRead vcfg VmAppleCfg.OFF_BOARD_ID 4)
checkEq "vmapple-cfg chip-id" 0xFE00UL (VmAppleCfg.mmioRead vcfg VmAppleCfg.OFF_CHIP_ID 4)
checkEq "vmapple-cfg RAM size 64-bit" 0x100000000UL (VmAppleCfg.mmioRead vcfg VmAppleCfg.OFF_RAM_SIZE_LO 8)
// Read first 4 bytes of HwModel ("Virt")
checkEq "vmapple-cfg HwModel[0..3] = 'Virt'" 0x74726956UL (VmAppleCfg.mmioRead vcfg VmAppleCfg.OFF_HW_MODEL 4)
// Read first 4 bytes of UUID
checkEq "vmapple-cfg UUID[0..3] = 'RBTO'" 0x4F544252UL (VmAppleCfg.mmioRead vcfg VmAppleCfg.OFF_MACHINE_UUID 4)

// RunFlags handoff R/W
VmAppleCfg.mmioWrite vcfg VmAppleCfg.OFF_RUN_FLAGS 4 0x41565031UL
checkEq "vmapple-cfg RunFlags" 0x41565031UL (VmAppleCfg.mmioRead vcfg VmAppleCfg.OFF_RUN_FLAGS 4)

// High-level Apple NVRAM key=value\0 + MMIO cursor & sync
check "vmapple-cfg setNvramVar boot-args" (VmAppleCfg.setNvramVar vcfg "boot-args" "-v serial=3")
check "vmapple-cfg setNvramVar auto-boot" (VmAppleCfg.setNvramVar vcfg "auto-boot" "true")
checkEq "vmapple-cfg getNvramVar boot-args" (Some "-v serial=3") (VmAppleCfg.getNvramVar vcfg "boot-args")
checkEq "vmapple-cfg getNvramVar auto-boot" (Some "true") (VmAppleCfg.getNvramVar vcfg "auto-boot")
// Update existing key preserves siblings
check "vmapple-cfg update boot-args" (VmAppleCfg.setNvramVar vcfg "boot-args" "-v keepsyms=1")
checkEq "vmapple-cfg updated boot-args" (Some "-v keepsyms=1") (VmAppleCfg.getNvramVar vcfg "boot-args")
checkEq "vmapple-cfg sibling preserved" (Some "true") (VmAppleCfg.getNvramVar vcfg "auto-boot")
check "vmapple-cfg NVRAM dirty before sync" ((VmAppleCfg.mmioRead vcfg VmAppleCfg.OFF_STATUS 4 &&& uint64 VmAppleCfg.STATUS_NVRAM_DIRTY) <> 0UL)
VmAppleCfg.mmioWrite vcfg VmAppleCfg.OFF_COMMAND 4 (uint64 VmAppleCfg.CMD_NVRAM_SYNC)
check "vmapple-cfg NVRAM clean after sync" ((VmAppleCfg.mmioRead vcfg VmAppleCfg.OFF_STATUS 4 &&& uint64 VmAppleCfg.STATUS_NVRAM_DIRTY) = 0UL)
check "vmapple-cfg OnNvramSync callback delivered snapshot" (syncedNvram.IsSome && syncedNvram.Value.Length = 4096)

// Indexed MMIO cursor write & direct window read
VmAppleCfg.mmioWrite vcfg VmAppleCfg.OFF_NVRAM_CURSOR 4 0x200UL
VmAppleCfg.mmioWrite vcfg VmAppleCfg.OFF_NVRAM_DATA 4 0xCAFEBABEUL
checkEq "vmapple-cfg cursor advanced by 4" 0x204UL (VmAppleCfg.mmioRead vcfg VmAppleCfg.OFF_NVRAM_CURSOR 4)
checkEq "vmapple-cfg direct window read matches" 0xCAFEBABEUL (VmAppleCfg.mmioRead vcfg (VmAppleCfg.OFF_NVRAM_WINDOW + 0x200) 4)

// ============================================================================
// 4. Phase 2.3 Tests: vmapple-aes NIST FIPS 197 + SP 800-38A + IEEE 1619 XTS
// ============================================================================

// 4a. Official NIST FIPS 197 Appendix C.3 (AES-256 ECB)
let fipsKey = Array.init 32 byte
let fipsPt = hexToBytes "00112233445566778899aabbccddeeff"
let fipsExpectedCt = hexToBytes "8ea2b7ca516745bfeafc49904b496089"
let fipsKs = AesCore.expandKey256 fipsKey 0
let fipsCt = Array.zeroCreate<byte> 16
let fipsDec = Array.zeroCreate<byte> 16
AesCore.encryptBlock fipsKs fipsPt 0 fipsCt 0
AesCore.decryptBlock fipsKs fipsCt 0 fipsDec 0
checkEq "FIPS 197 C.3 AES-256 ECB encrypt" (bytesToHex fipsExpectedCt) (bytesToHex fipsCt)
checkEq "FIPS 197 C.3 AES-256 ECB decrypt" (bytesToHex fipsPt) (bytesToHex fipsDec)

// 4b. Official NIST SP 800-38A F.2.5/F.2.6 (AES-256-CBC 4 blocks) over MMIO + GuestDma!
let ramBase = 0x800000000UL
let guestRam, guestDma = createMockGuestRam ramBase 0x200000 // 2 MiB mock guest RAM
let mutable aesIrqCount = 0
let aesDev = VmAppleAes.create (VmAppleAes.defaultInit guestDma (fun () -> aesIrqCount <- aesIrqCount + 1))
VmAppleAes.mmioWrite aesDev VmAppleAes.OFF_INT_MASK 4 1UL

let cbcKey = hexToBytes "603deb1015ca71be2b73aef0857d77811f352c073b6108d72d9810a30914dff4"
let cbcIv = hexToBytes "000102030405060708090a0b0c0d0e0f"
let cbcPt = hexToBytes "6bc1bee22e409f96e93d7e117393172aae2d8a571e03ac9c9eb76fac45af8e5130c81c46a35ce411e5fbc1191a0a52eff69f2445df4f9b17ad2b417be66c3710"
let cbcExpected = hexToBytes "f58c4c04d6e5f1ba779eabfb5f7bfbd69cfc4e967edb808d679f777bc6702c7d39f23369a9d9bacfa530e26304231461b2eb05e2c39be9fcda6c19078c6a9d1b"

let srcIpaCbc = mkGuestIpa (ramBase + 0x1000UL)
let dstIpaCbc = mkGuestIpa (ramBase + 0x2000UL)
let decIpaCbc = mkGuestIpa (ramBase + 0x3000UL)
check "DMA write CBC plaintext" (guestDma.WriteBytes srcIpaCbc cbcPt 0 cbcPt.Length)

// Program key & IV via MMIO registers
for i = 0 to 7 do
    VmAppleAes.mmioWrite aesDev (VmAppleAes.OFF_KEY_BASE + i * 4) 4 (uint64 (getU32Le cbcKey (i * 4)))
for i = 0 to 3 do
    VmAppleAes.mmioWrite aesDev (VmAppleAes.OFF_IV_BASE + i * 4) 4 (uint64 (getU32Le cbcIv (i * 4)))
VmAppleAes.mmioWrite aesDev VmAppleAes.OFF_SRC_IPA_LO 8 (rawGuestIpa srcIpaCbc)
VmAppleAes.mmioWrite aesDev VmAppleAes.OFF_DST_IPA_LO 8 (rawGuestIpa dstIpaCbc)
VmAppleAes.mmioWrite aesDev VmAppleAes.OFF_LENGTH 4 (uint64 cbcPt.Length)
// Mode=0 (CBC Enc), KeySlot=0 (Explicit), Go=0x100
VmAppleAes.mmioWrite aesDev VmAppleAes.OFF_CMD_CTRL 4 0x100UL

let cbcActualCt = Array.zeroCreate<byte> 64
check "DMA read CBC ciphertext" (guestDma.ReadBytes dstIpaCbc cbcActualCt 0 64)
checkEq "NIST SP 800-38A F.2.5 AES-256-CBC encrypt via MMIO+DMA" (bytesToHex cbcExpected) (bytesToHex cbcActualCt)
checkEq "vmapple-aes raised IRQ" 1 aesIrqCount

// Reload IV and decrypt via MMIO+DMA
for i = 0 to 3 do
    VmAppleAes.mmioWrite aesDev (VmAppleAes.OFF_IV_BASE + i * 4) 4 (uint64 (getU32Le cbcIv (i * 4)))
VmAppleAes.mmioWrite aesDev VmAppleAes.OFF_SRC_IPA_LO 8 (rawGuestIpa dstIpaCbc)
VmAppleAes.mmioWrite aesDev VmAppleAes.OFF_DST_IPA_LO 8 (rawGuestIpa decIpaCbc)
VmAppleAes.mmioWrite aesDev VmAppleAes.OFF_CMD_CTRL 4 0x101UL // Mode=1 (CBC Dec)
let cbcActualDec = Array.zeroCreate<byte> 64
check "DMA read CBC decrypted" (guestDma.ReadBytes decIpaCbc cbcActualDec 0 64)
checkEq "NIST SP 800-38A F.2.6 AES-256-CBC decrypt via MMIO+DMA" (bytesToHex cbcPt) (bytesToHex cbcActualDec)

// 4c. Official IEEE P1619-2007 AES-256-XTS Vectors (V10, V11, and 37-byte CTS!)
let xtsKey512 = hexToBytes "27182818284590452353602874713526624977572470936999595749669676273141592653589793238462643383279502884197169399375105820974944592"
let xtsPt32 = Array.init 32 byte
let xtsTweak0 = Array.zeroCreate<byte> 16
let xtsExpV10 = hexToBytes "3a060a8cad115a6f44572e3759e43c8fcad8bfcb233ff6ad71b7c1e7ca651508"
let xtsTweakFF = hexToBytes "ff000000000000000000000000000000"
let xtsExpV11 = hexToBytes "1c3b3a102f770386e4836c99e370cf9bea00803f5e482357a4ae12d414a3e63b"
let xtsPtCts37 = Array.init 37 (fun i -> byte ((i * 7 + 3) &&& 0xFF))
let xtsExpCts37 = hexToBytes "0b440cb6ed08d3b34a05fa5d38359c679bc2633e2119bbadd647be022f823d1ce6035edf5f"

// Submit IEEE 1619 Vector 10 via 112-byte guest-RAM Command Descriptor FIFO!
let xtsSrcIpa = mkGuestIpa (ramBase + 0x4000UL)
let xtsDstIpa = mkGuestIpa (ramBase + 0x5000UL)
let xtsDecIpa = mkGuestIpa (ramBase + 0x6000UL)
let xtsDescIpa = mkGuestIpa (ramBase + 0x7000UL)
guestDma.WriteBytes xtsSrcIpa xtsPt32 0 32 |> ignore

let makeAesDesc (ctrl: uint32) (len: uint32) (src: GuestIpa) (dst: GuestIpa) (iv: byte[]) (key: byte[]) =
    let d = Array.zeroCreate<byte> 112
    putU32Le d 0 ctrl
    putU32Le d 4 len
    putU64Le d 8 (rawGuestIpa src)
    putU64Le d 16 (rawGuestIpa dst)
    Array.blit iv 0 d 24 16
    Array.blit key 0 d 40 (min 64 key.Length)
    d

let descV10 = makeAesDesc 2u 32u xtsSrcIpa xtsDstIpa xtsTweak0 xtsKey512 // Mode=2 (XTS Enc), KeyExplicit
guestDma.WriteBytes xtsDescIpa descV10 0 112 |> ignore
VmAppleAes.mmioWrite aesDev VmAppleAes.OFF_DESC_IPA_LO 8 (rawGuestIpa xtsDescIpa)
let xtsOutV10 = Array.zeroCreate<byte> 32
guestDma.ReadBytes xtsDstIpa xtsOutV10 0 32 |> ignore
checkEq "IEEE 1619 V10 AES-256-XTS encrypt (descriptor DMA)" (bytesToHex xtsExpV10) (bytesToHex xtsOutV10)

let descV10Dec = makeAesDesc 3u 32u xtsDstIpa xtsDecIpa xtsTweak0 xtsKey512 // Mode=3 (XTS Dec)
guestDma.WriteBytes xtsDescIpa descV10Dec 0 112 |> ignore
VmAppleAes.mmioWrite aesDev VmAppleAes.OFF_DESC_IPA_LO 8 (rawGuestIpa xtsDescIpa)
let xtsDecV10 = Array.zeroCreate<byte> 32
guestDma.ReadBytes xtsDecIpa xtsDecV10 0 32 |> ignore
checkEq "IEEE 1619 V10 AES-256-XTS decrypt (descriptor DMA)" (bytesToHex xtsPt32) (bytesToHex xtsDecV10)

// IEEE 1619 Vector 11 (tweak = 0xFF) & 37-byte CTS partial-block encrypt + decrypt
let ksX1 = AesCore.expandKey256 xtsKey512 0
let ksX2 = AesCore.expandKey256 xtsKey512 32
let outV11 = Array.zeroCreate<byte> 32
check "IEEE 1619 V11 XTS encrypt ok" (AesCore.xtsEncrypt ksX1 ksX2 xtsTweakFF xtsPt32 outV11 32)
checkEq "IEEE 1619 V11 AES-256-XTS ciphertext" (bytesToHex xtsExpV11) (bytesToHex outV11)

let outCts = Array.zeroCreate<byte> 37
let decCts = Array.zeroCreate<byte> 37
check "IEEE 1619 CTS 37B encrypt ok" (AesCore.xtsEncrypt ksX1 ksX2 xtsTweakFF xtsPtCts37 outCts 37)
checkEq "IEEE 1619 CTS 37B ciphertext matches OpenSSL" (bytesToHex xtsExpCts37) (bytesToHex outCts)
check "IEEE 1619 CTS 37B decrypt ok" (AesCore.xtsDecrypt ksX1 ksX2 xtsTweakFF outCts decCts 37)
checkEq "IEEE 1619 CTS 37B decrypt roundtrip" (bytesToHex xtsPtCts37) (bytesToHex decCts)

// Virtual hardware keyslot (KeyGid0) encrypt -> decrypt roundtrip
let gidInIpa = mkGuestIpa (ramBase + 0x8000UL)
let gidCtIpa = mkGuestIpa (ramBase + 0x8400UL)
let gidDecIpa = mkGuestIpa (ramBase + 0x8800UL)
let keybagPt = Array.init 64 (fun i -> byte (0xA0 + i))
guestDma.WriteBytes gidInIpa keybagPt 0 64 |> ignore
check "AES GID0 XTS encrypt" (VmAppleAes.execute aesDev ModeXtsEncrypt KeyGid0 gidInIpa gidCtIpa 64)
let gidCt = Array.zeroCreate<byte> 64
guestDma.ReadBytes gidCtIpa gidCt 0 64 |> ignore
check "AES GID0 ciphertext differs from plaintext" (not (bytesEq keybagPt gidCt))
check "AES GID0 XTS decrypt" (VmAppleAes.execute aesDev ModeXtsDecrypt KeyGid0 gidCtIpa gidDecIpa 64)
let gidDec = Array.zeroCreate<byte> 64
guestDma.ReadBytes gidDecIpa gidDec 0 64 |> ignore
checkEq "AES GID0 roundtrip matches" (bytesToHex keybagPt) (bytesToHex gidDec)

// ============================================================================
// 5. Phase 2.4 Tests: vmapple-bdif Paravirt Block Device (aux + root)
// ============================================================================

let auxDisk, auxFlushes, auxBacking = createMockBlockBacking 65536 4096 false
let rootDisk, rootFlushes, rootBacking = createMockBlockBacking 131072 4096 true // read-only root-disk!
// Seed root-disk at offset 0x2000 with 8 KiB pattern (spans 2x 4 KiB scratch chunks!)
for i = 0 to 8191 do rootDisk.[0x2000 + i] <- byte ((i * 13 + 7) &&& 0xFF)

let mutable bdifIrqCount = 0
let bdif =
    VmAppleBdif.create
        { Dma = guestDma
          RaiseIrq = fun () -> bdifIrqCount <- bdifIrqCount + 1
          AuxStorage = Some auxBacking
          RootDisk = Some rootBacking }
VmAppleBdif.mmioWrite bdif VmAppleBdif.OFF_INT_MASK 4 1UL

// Inspect aux-storage (slot 0)
VmAppleBdif.mmioWrite bdif VmAppleBdif.OFF_DEV_SELECT 4 0UL
checkEq "bdif aux size = 64 KiB" 65536UL (VmAppleBdif.mmioRead bdif VmAppleBdif.OFF_DEV_SIZE_LO 8)
checkEq "bdif aux blksize = 4096" 4096UL (VmAppleBdif.mmioRead bdif VmAppleBdif.OFF_DEV_BLKSIZE 4)
checkEq "bdif aux flags = PRESENT (RW)" (uint64 VmAppleBdif.DEV_FLAG_PRESENT) (VmAppleBdif.mmioRead bdif VmAppleBdif.OFF_DEV_FLAGS 4)

// Write 6 KiB to aux-storage at offset 0x1000 via MMIO, flush, then read back to different guest IPA!
let auxWriteData = Array.init 6144 (fun i -> byte ((i * 29 + 3) &&& 0xFF))
let bdifSrcIpa = mkGuestIpa (ramBase + 0x10000UL)
let bdifDstIpa = mkGuestIpa (ramBase + 0x14000UL)
guestDma.WriteBytes bdifSrcIpa auxWriteData 0 6144 |> ignore

VmAppleBdif.mmioWrite bdif VmAppleBdif.OFF_OFFSET_LO 8 0x1000UL
VmAppleBdif.mmioWrite bdif VmAppleBdif.OFF_LENGTH 4 6144UL
VmAppleBdif.mmioWrite bdif VmAppleBdif.OFF_DMA_IPA_LO 8 (rawGuestIpa bdifSrcIpa)
VmAppleBdif.mmioWrite bdif VmAppleBdif.OFF_CMD 4 (uint64 VmAppleBdif.CMD_WRITE)
checkEq "bdif aux write status OK" (uint64 (VmAppleBdif.STATUS_READY ||| VmAppleBdif.STATUS_DONE)) (VmAppleBdif.mmioRead bdif VmAppleBdif.OFF_STATUS 4)

VmAppleBdif.mmioWrite bdif VmAppleBdif.OFF_CMD 4 (uint64 VmAppleBdif.CMD_FLUSH)
checkEq "bdif aux flush invoked backing" 1 auxFlushes.Value

VmAppleBdif.mmioWrite bdif VmAppleBdif.OFF_DMA_IPA_LO 8 (rawGuestIpa bdifDstIpa)
VmAppleBdif.mmioWrite bdif VmAppleBdif.OFF_CMD 4 (uint64 VmAppleBdif.CMD_READ)
let auxReadBack = Array.zeroCreate<byte> 6144
guestDma.ReadBytes bdifDstIpa auxReadBack 0 6144 |> ignore
check "bdif aux 6 KiB write->flush->read roundtrip" (bytesEq auxWriteData auxReadBack)

// Read 8 KiB from root-disk (slot 1) via packed 32-byte DMA command descriptor!
let bdifRootDst = mkGuestIpa (ramBase + 0x18000UL)
let bdifDescIpa = mkGuestIpa (ramBase + 0x1C000UL)
let bdifDesc = Array.zeroCreate<byte> 32
putU32Le bdifDesc 0 1u // SlotRootDisk
putU32Le bdifDesc 4 VmAppleBdif.CMD_READ
putU32Le bdifDesc 8 8192u
putU64Le bdifDesc 16 0x2000UL
putU64Le bdifDesc 24 (rawGuestIpa bdifRootDst)
guestDma.WriteBytes bdifDescIpa bdifDesc 0 32 |> ignore
VmAppleBdif.mmioWrite bdif VmAppleBdif.OFF_DESC_IPA_LO 8 (rawGuestIpa bdifDescIpa)
let rootReadBack = Array.zeroCreate<byte> 8192
guestDma.ReadBytes bdifRootDst rootReadBack 0 8192 |> ignore
check "bdif root-disk 8 KiB descriptor read matches" (bytesEq (Array.sub rootDisk 0x2000 8192) rootReadBack)

// Strict read-only denial on root-disk (zero side effects!)
let savedRootByte0 = rootDisk.[0]
VmAppleBdif.mmioWrite bdif VmAppleBdif.OFF_DEV_SELECT 4 1UL
VmAppleBdif.mmioWrite bdif VmAppleBdif.OFF_OFFSET_LO 8 0UL
VmAppleBdif.mmioWrite bdif VmAppleBdif.OFF_LENGTH 4 512UL
VmAppleBdif.mmioWrite bdif VmAppleBdif.OFF_DMA_IPA_LO 8 (rawGuestIpa bdifSrcIpa)
VmAppleBdif.mmioWrite bdif VmAppleBdif.OFF_CMD 4 (uint64 VmAppleBdif.CMD_WRITE)
check "bdif RO root-disk rejects write with ERR_RO" ((VmAppleBdif.mmioRead bdif VmAppleBdif.OFF_STATUS 4 &&& uint64 VmAppleBdif.STATUS_ERR_RO) <> 0UL)
checkEq "bdif RO root-disk untouched" savedRootByte0 rootDisk.[0]

// Out-of-bounds & invalid slot denial
check "bdif rejects OOB read" (not (VmAppleBdif.executeCommand bdif SlotAuxStorage BdifRead 65000UL bdifDstIpa 1024))
check "bdif rejects invalid slot" (not (VmAppleBdif.executeCommand bdif (SlotUnknown 9u) BdifRead 0UL bdifDstIpa 512))
check "bdif raised IRQs" (bdifIrqCount >= 5)

// ============================================================================
// 6. Phase 3 Tests: apple-gfx-mmio + PVG-TRACE + Deterministic Offline Replay
// ============================================================================

/// Helper frontend that records an exact canonical transcript of every frontend call.
let createRecordingFrontend () : ResizeArray<string> * PvgFrontend =
    let log = ResizeArray<string>()
    let fe =
        { OnDeviceReset = fun () -> log.Add("RESET")
          OnCreateIoSurface = fun info ->
            log.Add(sprintf "SURF_NEW:%u:%ux%u:%u:%A:%x:%x" info.SurfaceId info.Width info.Height info.BytesPerRow info.Format (rawGuestIpa info.BackingIpa) info.BackingBytes)
            true
          OnDestroyIoSurface = fun sid -> log.Add(sprintf "SURF_DEL:%u" sid)
          OnMapTaskMemory = fun tm ->
            log.Add(sprintf "TM_MAP:%u:%u:%x:%x:%x:%x" tm.TaskId tm.MapId (rawGuestIpa tm.GuestIpa) tm.GuestVa tm.Length tm.Flags)
            true
          OnUnmapTaskMemory = fun tid mid -> log.Add(sprintf "TM_UNMAP:%u:%u" tid mid)
          OnShaderBlob = fun libId fmt blob ->
            log.Add(sprintf "SHADER:%u:%A:%s" libId fmt (bytesToHex blob))
            true
          OnCommand = fun seqId cmd payload ->
            log.Add(sprintf "CMD:%u:%A:%d" seqId cmd payload.Length)
            COMP_OK
          OnPresent = fun sid dispId tok -> log.Add(sprintf "PRESENT:%u:%u:%u" sid dispId tok)
          OnFenceCompleted = fun fid -> log.Add(sprintf "FENCE:%u" fid) }
    log, fe

let liveLog, liveFrontend = createRecordingFrontend ()
let traceStore = PvgMmio.createMemoryByteStore 131072
let traceRec = PvgMmio.createRecorder traceStore
let mutable pvgIrqCount = 0
let mutable pvgClock = 1000UL
let nextPvgClk () =
    pvgClock <- pvgClock + 10UL
    pvgClock

let pvg =
    PvgMmio.create
        { Dma = guestDma
          RaiseIrq = fun () -> pvgIrqCount <- pvgIrqCount + 1
          ReadClock = nextPvgClk
          Frontend = liveFrontend
          TraceRecorder = Some traceRec
          DisplayWidth = 2560u
          DisplayHeight = 1600u
          DisplayScale = 2u }

checkEq "PVG magic = PVG1" (uint64 PVG_MAGIC) (PvgMmio.mmioReadAtPc pvg 0xFFFFFE0008000000UL OFF_MAGIC 4)
checkEq "PVG version = 1.2" (uint64 PVG_VERSION) (PvgMmio.mmioReadAtPc pvg 0xFFFFFE0008000004UL OFF_VERSION 4)
checkEq "PVG Retina width" 2560UL (PvgMmio.mmioReadAtPc pvg 0xFFFFFE0008000008UL OFF_DISPLAY_WIDTH 4)

// Configure submission ring (32 entries @ +0x20000) & completion ring (32 entries @ +0x24000)
let cmdRingIpa = mkGuestIpa (ramBase + 0x20000UL)
let compRingIpa = mkGuestIpa (ramBase + 0x24000UL)
let payloadPoolBase = ramBase + 0x28000UL

PvgMmio.mmioWriteAtPc pvg 0x100UL OFF_CTRL 4 (uint64 PVG_CTRL_RESET)
PvgMmio.mmioWriteAtPc pvg 0x104UL OFF_CMD_RING_IPA_LO 8 (rawGuestIpa cmdRingIpa)
PvgMmio.mmioWriteAtPc pvg 0x108UL OFF_CMD_RING_SIZE 4 32UL
PvgMmio.mmioWriteAtPc pvg 0x10CUL OFF_COMP_RING_IPA_LO 8 (rawGuestIpa compRingIpa)
PvgMmio.mmioWriteAtPc pvg 0x110UL OFF_COMP_RING_SIZE 4 32UL
PvgMmio.mmioWriteAtPc pvg 0x114UL OFF_INT_MASK 4 (uint64 (PVG_INT_COMPLETION ||| PVG_INT_PRESENT ||| PVG_INT_FENCE))
PvgMmio.mmioWriteAtPc pvg 0x118UL OFF_CTRL 4 (uint64 (PVG_CTRL_ENABLE_RING ||| PVG_CTRL_ENABLE_IRQ))

let mutable ringTail = 0u
let mutable poolOff = 0UL
let enqueueRing (seqId: uint32) (op: uint32) (a0: uint32) (a1: uint32) (payload: byte[]) =
    let pIpa =
        if payload.Length = 0 then mkGuestIpa 0UL
        else
            let ipa = mkGuestIpa (payloadPoolBase + poolOff)
            guestDma.WriteBytes ipa payload 0 payload.Length |> ignore
            poolOff <- poolOff + uint64 ((payload.Length + 63) &&& ~~~63)
            ipa
    let desc = Array.zeroCreate<byte> 32
    putU32Le desc 0 seqId
    putU32Le desc 4 op
    putU32Le desc 8 a0
    putU32Le desc 12 a1
    putU64Le desc 16 (rawGuestIpa pIpa)
    putU32Le desc 24 (uint32 payload.Length)
    putU32Le desc 28 0u
    let slotIpa = addGuestIpa cmdRingIpa (uint64 (ringTail % 32u) * 32UL)
    guestDma.WriteBytes slotIpa desc 0 32 |> ignore
    ringTail <- ringTail + 1u

// 1) CreateContext
enqueueRing 1u OP_CREATE_CONTEXT 10u 0u [||]
// 2) CreateIoSurface (1920x1080 BGRA8)
let surfPayload = Array.zeroCreate<byte> 32
putU32Le surfPayload 0 1920u
putU32Le surfPayload 4 1080u
putU32Le surfPayload 8 (1920u * 4u)
putU32Le surfPayload 12 80u // MTLPixelFormatBGRA8Unorm
putU64Le surfPayload 16 (ramBase + 0x100000UL)
putU64Le surfPayload 24 (1920UL * 1080UL * 4UL)
enqueueRing 2u OP_CREATE_IOSURFACE 101u 0u surfPayload
// 3) MapTaskMemory
let tmPayload = Array.zeroCreate<byte> 28
putU64Le tmPayload 0 (ramBase + 0x80000UL)
putU64Le tmPayload 8 0x100000000UL
putU64Le tmPayload 16 0x40000UL
putU32Le tmPayload 24 3u
enqueueRing 3u OP_MAP_TASK_MEMORY 7u 1u tmPayload
// 4) Submit Apple AIR Metallib ("MTLB") shader library!
let airBlob = [| 0x4Duy; 0x54uy; 0x4Cuy; 0x42uy; 0x02uy; 0x00uy; 0x07uy; 0x00uy; 0xAAuy; 0xBBuy; 0xCCuy; 0xDDuy; 0x11uy; 0x22uy; 0x33uy; 0x44uy |]
enqueueRing 4u OP_SUBMIT_SHADER_LIB 501u 0u airBlob
// 5) Submit raw LLVM Bitcode ("BC\xC0\xDE") shader library!
let bcBlob = [| 0x42uy; 0x43uy; 0xC0uy; 0xDEuy; 0x21uy; 0x0Cuy; 0x00uy; 0x00uy; 0x55uy; 0x66uy; 0x77uy; 0x88uy |]
enqueueRing 5u OP_SUBMIT_SHADER_LIB 502u 0u bcBlob
// 6) CreatePipeline (vertex=501, fragment=502)
let pipePayload = Array.zeroCreate<byte> 8
putU32Le pipePayload 0 501u; putU32Le pipePayload 4 502u
enqueueRing 6u OP_CREATE_PIPELINE 900u 0u pipePayload
// 7) SubmitRenderPass (ctx=10, targetSurf=101, pipe=900, verts=3, inst=1)
let rpPayload = Array.zeroCreate<byte> 12
putU32Le rpPayload 0 900u; putU32Le rpPayload 4 3u; putU32Le rpPayload 8 1u
enqueueRing 7u OP_SUBMIT_RENDER_PASS 10u 101u rpPayload
// 8) SubmitCompute (ctx=10, pipe=900, 16x16x1)
let cmpPayload = Array.zeroCreate<byte> 12
putU32Le cmpPayload 0 16u; putU32Le cmpPayload 4 16u; putU32Le cmpPayload 8 1u
enqueueRing 8u OP_SUBMIT_COMPUTE 10u 900u cmpPayload
// 9) PresentSurface (surf=101, display=0, syncToken=777)
let presPayload = Array.zeroCreate<byte> 8
putU64Le presPayload 0 777UL
enqueueRing 9u OP_PRESENT_SURFACE 101u 0u presPayload
// 10) SignalFence (fenceId=42)
let fencePayload = Array.zeroCreate<byte> 8
putU64Le fencePayload 0 42UL
enqueueRing 10u OP_SIGNAL_FENCE 0u 0u fencePayload
// 11) UnmapTaskMemory + DestroyIoSurface + DestroyContext
enqueueRing 11u OP_UNMAP_TASK_MEMORY 7u 1u [||]
enqueueRing 12u OP_DESTROY_IOSURFACE 101u 0u [||]
enqueueRing 13u OP_DESTROY_CONTEXT 10u 0u [||]

// Ring doorbell!
PvgMmio.mmioWriteAtPc pvg 0x200UL OFF_CMD_RING_TAIL 4 (uint64 ringTail)
PvgMmio.mmioWriteAtPc pvg 0x204UL OFF_DOORBELL 4 1UL

checkEq "PVG processed 13 commands" 13L pvg.CommandsProcessed
checkEq "PVG captured 2 shaders" 2L pvg.ShadersCaptured
checkEq "PVG cmd head caught up to tail" 13UL (PvgMmio.mmioReadAtPc pvg 0x208UL OFF_CMD_RING_HEAD 4)
checkEq "PVG comp tail = 13" 13UL (PvgMmio.mmioReadAtPc pvg 0x20CUL OFF_COMP_RING_TAIL 4)
checkEq "PVG last fence = 42" 42UL (PvgMmio.mmioReadAtPc pvg 0x210UL OFF_LAST_FENCE_LO 8)
checkEq "PVG surfaces cleaned up to 0" 0UL (PvgMmio.mmioReadAtPc pvg 0x214UL OFF_SURFACE_COUNT 4)
checkEq "PVG taskmems cleaned up to 0" 0UL (PvgMmio.mmioReadAtPc pvg 0x218UL OFF_TASKMEM_COUNT 4)
check "PVG raised completion/present/fence IRQ" (pvgIrqCount >= 1)

// Verify all 13 completion ring entries in guest RAM have COMP_OK
let compBuf = Array.zeroCreate<byte> 16
for i = 0 to 12 do
    guestDma.ReadBytes (addGuestIpa compRingIpa (uint64 i * 16UL)) compBuf 0 16 |> ignore
    checkEq (sprintf "PVG completion[%d] seqId" i) (uint32 (i + 1)) (getU32Le compBuf 0)
    checkEq (sprintf "PVG completion[%d] status=OK" i) COMP_OK (getU32Le compBuf 4)

// Export PVG-TRACE binary blob -> decode -> pretty-print -> deterministic replay!
let traceBlob = PvgMmio.exportTraceBytes traceRec
check "PVG-TRACE binary blob starts with PVGT" (traceBlob.Length > TRACE_HEADER_SIZE && getU32Le traceBlob 0 = TRACE_MAGIC)
checkEq "PVG-TRACE dropped count = 0" 0u traceRec.DroppedCount

match PvgTraceCodec.decode traceBlob with
| TraceErr e -> check (sprintf "PVG-TRACE decode failed: %A" e) false
| TraceOk decodedEvents ->
    check "PVG-TRACE decoded all recorded events" (decodedEvents.Length = int traceRec.EventCount && decodedEvents.Length >= 40)
    // Verify pretty-printer outputs readable lines for AIR shader blob & IOSurface
    let formattedLines = decodedEvents |> List.map PvgTraceCodec.formatEvent
    check "PVG-TRACE pretty-print includes AIR_MTLB" (formattedLines |> List.exists (fun s -> s.Contains("SHADER_BLOB") && s.Contains("AIR_MTLB")))
    check "PVG-TRACE pretty-print includes LLVM_BC" (formattedLines |> List.exists (fun s -> s.Contains("SHADER_BLOB") && s.Contains("LLVM_BC")))
    check "PVG-TRACE pretty-print includes IOSURF_NEW" (formattedLines |> List.exists (fun s -> s.Contains("IOSURF_NEW") && s.Contains("1920x1080")))

// Deterministic replay from raw binary trace into an independent frontend!
let replayLog, replayFrontend = createRecordingFrontend ()
match PvgReplayer.replayBinary traceBlob replayFrontend with
| TraceErr e -> check (sprintf "PVG-TRACE replay failed: %A" e) false
| TraceOk report ->
    checkEq "Replay frontend failures = 0" 0 report.FrontendFailures
    checkEq "Replay device resets = 1" 1 report.DeviceResets
    checkEq "Replay surfaces created = 1" 1 report.SurfacesCreated
    checkEq "Replay surfaces destroyed = 1" 1 report.SurfacesDestroyed
    checkEq "Replay taskmems mapped = 1" 1 report.TaskMemsMapped
    checkEq "Replay taskmems unmapped = 1" 1 report.TaskMemsUnmapped
    checkEq "Replay shaders = 2" 2 report.ShadersReplayed
    checkEq "Replay presents = 1" 1 report.PresentsReplayed
    checkEq "Replay fences = 1" 1 report.FencesReplayed
    checkEq "Replay frontend call count matches live EXACTLY" liveLog.Count replayLog.Count
    let mutable identical = liveLog.Count = replayLog.Count
    for i = 0 to min liveLog.Count replayLog.Count - 1 do
        if liveLog.[i] <> replayLog.[i] then
            identical <- false
            printfn "REPLAY MISMATCH[%d]: live=%s replay=%s" i liveLog.[i] replayLog.[i]
    check "PVG-TRACE deterministic replay produces 100% IDENTICAL PvgFrontend calls!" identical

// Negative trace decode check (bad magic)
let badTrace = Array.copy traceBlob
badTrace.[0] <- 0xFFuy
match PvgTraceCodec.decode badTrace with
| TraceErr (TraceBadMagic _) -> check "PVG-TRACE rejects bad magic" true
| other -> check (sprintf "PVG-TRACE bad magic unexpected %A" other) false

// ============================================================================
// 7. End-to-End Simulated AVPBooter -> XNU Early Boot Handoff Integration Test
// ============================================================================

let bootRamBase = 0x800000000UL
let bootRam, bootDma = createMockGuestRam bootRamBase 0x100000 // 1 MiB guest RAM slice
let mutable bootClk = 48000000UL // 2.000 s at 24 MHz
let readBootClk () =
    bootClk <- bootClk + 240UL // +10 us per read
    bootClk

// 1) Instantiate 16K Apple Silicon EL2 BootProfile + vAIC + AppleSysreg
let bootProfile = (BootProfile.build (BootProfile.defaultConfig 1 0x800004000UL 0)).Value
let bootAic = VAicFull.create VAicFull.AicV1 4 128 readBootClk
let bootSysreg = AppleSysreg.create 0 AppleSysreg.SafeRazWi 64 readBootClk (Some bootAic) None

// 2) Build & load Apple Device Tree into guest RAM at +0x40000
let bootAdtCfg =
    { VmAppleAdt.defaultConfig () with
        RamBase = mkGuestIpa bootRamBase
        RamSize = 0x100000UL
        DeviceTreeIpa = mkGuestIpa (bootRamBase + 0x40000UL)
        KernelIpa = mkGuestIpa (bootRamBase + 0x20000UL) }
let bootAdtBytes = VmAppleAdt.encode (VmAppleAdt.buildMacOsGuestAdt bootAdtCfg)
check "E2E load ADT into guest RAM" (bootDma.WriteBytes bootAdtCfg.DeviceTreeIpa bootAdtBytes 0 bootAdtBytes.Length)

// 3) Create vmapple-cfg, vmapple-aes, vmapple-bdif (with encrypted XNU Mach-O header on root-disk!), and pvg_mmio
let bootCfg = VmAppleCfg.create (VmAppleCfg.defaultInit ())
let bootAes = VmAppleAes.create (VmAppleAes.defaultInit bootDma (fun () -> VAicFull.assertHwIrq bootAic 3))
let bootAuxBytes, _, bootAuxBack = createMockBlockBacking 32768 4096 false
let bootRootBytes, _, bootRootBack = createMockBlockBacking 65536 4096 true
// Encrypt a 4 KiB fake XNU Mach-O kernelcache sector using GID0 XTS key and place it at root-disk offset 0x1000
let plainKernelPage = Array.zeroCreate<byte> 4096
putU32Le plainKernelPage 0 0xFEEDFACFu // MH_MAGIC_64 (Mach-O 64-bit)
putU32Le plainKernelPage 4 0x0100000Cu // CPU_TYPE_ARM64
let encKs1 = AesCore.expandKey256 bootAes.Gid0Key64 0
let encKs2 = AesCore.expandKey256 bootAes.Gid0Key64 32
let sectorTweak = Array.zeroCreate<byte> 16
putU64Le sectorTweak 0 1UL
let encKernelPage = Array.zeroCreate<byte> 4096
check "E2E encrypt Mach-O kernelcache sector" (AesCore.xtsEncrypt encKs1 encKs2 sectorTweak plainKernelPage encKernelPage 4096)
Array.blit encKernelPage 0 bootRootBytes 0x1000 4096

let bootBdif =
    VmAppleBdif.create
        { Dma = bootDma
          RaiseIrq = fun () -> VAicFull.assertHwIrq bootAic 4
          AuxStorage = Some bootAuxBack
          RootDisk = Some bootRootBack }

let bootPvgLiveLog, bootPvgLiveFe = createRecordingFrontend ()
let bootTraceRec = PvgMmio.createRecorder (PvgMmio.createMemoryByteStore 65536)
let bootPvg =
    PvgMmio.create
        { Dma = bootDma
          RaiseIrq = fun () -> VAicFull.assertHwIrq bootAic 5
          ReadClock = readBootClk
          Frontend = bootPvgLiveFe
          TraceRecorder = Some bootTraceRec
          DisplayWidth = 1920u
          DisplayHeight = 1080u
          DisplayScale = 2u }

// Unmask vmapple device IRQs 3 (AES), 4 (BDIF), 5 (PVG) on vAIC
VAicFull.mmioWrite bootAic 0 VAicFull.AIC1_MASK_CLR_BASE ((1u <<< 3) ||| (1u <<< 4) ||| (1u <<< 5))
VmAppleAes.mmioWrite bootAes VmAppleAes.OFF_INT_MASK 4 1UL
VmAppleBdif.mmioWrite bootBdif VmAppleBdif.OFF_INT_MASK 4 1UL

// Stage A (AVPBooter): Read & validate ADT from guest RAM, check vmapple-cfg ECID, mark AVPBooter active
let dtReadBuf = Array.zeroCreate<byte> bootAdtBytes.Length
check "E2E AVPBooter reads ADT from guest RAM" (bootDma.ReadBytes bootAdtCfg.DeviceTreeIpa dtReadBuf 0 dtReadBuf.Length)
match VmAppleAdt.decode dtReadBuf with
| AdtOk dt ->
    match VmAppleAdt.validateMacOsGuestAdt dt with
    | AdtOk s -> check "E2E AVPBooter validated ADT" (s.HasAic && s.HasVmAppleAes && s.HasVmAppleBdif && s.HasAppleGfxMmio)
    | AdtErr _ -> check "E2E AVPBooter ADT validate failed" false
| AdtErr _ -> check "E2E AVPBooter ADT decode failed" false

checkEq "E2E AVPBooter reads ECID from vmapple-cfg" bootAdtCfg.Ecid (VmAppleCfg.mmioRead bootCfg VmAppleCfg.OFF_ECID_LO 8)
VmAppleCfg.mmioWrite bootCfg VmAppleCfg.OFF_RUN_FLAGS 4 0x41565031UL // "AVP1"

// Stage B (AVPBooter): Read encrypted kernelcache page from vmapple-bdif root-disk -> guest RAM @ +0x20000
VmAppleBdif.mmioWrite bootBdif VmAppleBdif.OFF_DEV_SELECT 4 1UL
VmAppleBdif.mmioWrite bootBdif VmAppleBdif.OFF_OFFSET_LO 8 0x1000UL
VmAppleBdif.mmioWrite bootBdif VmAppleBdif.OFF_LENGTH 4 4096UL
VmAppleBdif.mmioWrite bootBdif VmAppleBdif.OFF_DMA_IPA_LO 8 (rawGuestIpa bootAdtCfg.KernelIpa)
VmAppleBdif.mmioWrite bootBdif VmAppleBdif.OFF_CMD 4 (uint64 VmAppleBdif.CMD_READ)
checkEq "E2E vAIC delivers BDIF IRQ 4" ((VAicFull.EVENT_TYPE_HW <<< 16) ||| 4u) (VAicFull.mmioRead bootAic 0 VAicFull.AIC1_EVENT)

// Stage C (AVPBooter): Decrypt kernelcache page in-place via vmapple-aes (GID0 XTS) & verify Mach-O 64 magic!
for i = 0 to 3 do
    VmAppleAes.mmioWrite bootAes (VmAppleAes.OFF_IV_BASE + i * 4) 4 (uint64 (getU32Le sectorTweak (i * 4)))
VmAppleAes.mmioWrite bootAes VmAppleAes.OFF_SRC_IPA_LO 8 (rawGuestIpa bootAdtCfg.KernelIpa)
VmAppleAes.mmioWrite bootAes VmAppleAes.OFF_DST_IPA_LO 8 (rawGuestIpa bootAdtCfg.KernelIpa)
VmAppleAes.mmioWrite bootAes VmAppleAes.OFF_LENGTH 4 4096UL
// Mode=3 (XTS Dec), KeySlot=2 (GID0 -> 2<<2 = 8), Go=0x100
VmAppleAes.mmioWrite bootAes VmAppleAes.OFF_CMD_CTRL 4 (0x100UL ||| 8UL ||| 3UL)
checkEq "E2E vAIC delivers AES IRQ 3" ((VAicFull.EVENT_TYPE_HW <<< 16) ||| 3u) (VAicFull.mmioRead bootAic 0 VAicFull.AIC1_EVENT)
let decHdr = Array.zeroCreate<byte> 8
bootDma.ReadBytes bootAdtCfg.KernelIpa decHdr 0 8 |> ignore
checkEq "E2E decrypted kernelcache MH_MAGIC_64" 0xFEEDFACFu (getU32Le decHdr 0)
checkEq "E2E decrypted kernelcache CPU_TYPE_ARM64" 0x0100000Cu (getU32Le decHdr 4)

// Stage D (XNU Early Boot): Update handoff flag, probe Apple IMPDEF sysregs, arm 24 MHz timer, init PVG framebuffer!
VmAppleCfg.mmioWrite bootCfg VmAppleCfg.OFF_RUN_FLAGS 4 0x584E5531UL // "XNU1"
checkEq "E2E handoff flag = XNU1" 0x584E5531UL (VmAppleCfg.mmioRead bootCfg VmAppleCfg.OFF_RUN_FLAGS 4)
// XNU probes HID4 + unknown Apple sysreg S3_4_C15_C14_3
AppleSysreg.handleTrap bootSysreg (AppleSysreg.encodeEsrSysreg 3 0 15 4 0 1 true) 0xFFFFFE0007100000UL 0UL |> ignore
AppleSysreg.handleTrap bootSysreg (AppleSysreg.encodeEsrSysreg 3 4 15 14 3 2 true) 0xFFFFFE0007100004UL 0UL |> ignore
checkEq "E2E XNU unknown IMPDEF sysreg logged" 1L bootSysreg.UnknownTotalCount

// Arm 24 MHz virtual timer to expire immediately -> HCR_EL2 gets VF!
VAicFull.updateVcpuTimer bootAic 0 1UL (bootClk - 100UL) 0UL
let bootHcr = BootProfile.hcrWithInterrupts bootProfile false ((VAicFull.hcrVirtualBits bootAic 0 &&& HCR_VF_BIT) <> 0UL)
check "E2E XNU timer FIQ asserted into HCR_EL2.VF" ((bootHcr &&& HCR_VF_BIT) <> 0UL)

// XNU brings up apple-gfx-mmio boot framebuffer + AIR shader + Present -> export & replay boot trace!
let bCmdIpa = mkGuestIpa (bootRamBase + 0x60000UL)
let bCompIpa = mkGuestIpa (bootRamBase + 0x62000UL)
let bPayIpa = mkGuestIpa (bootRamBase + 0x64000UL)
PvgMmio.mmioWriteAtPc bootPvg 0xFFFFFE0007200000UL OFF_CMD_RING_IPA_LO 8 (rawGuestIpa bCmdIpa)
PvgMmio.mmioWriteAtPc bootPvg 0xFFFFFE0007200004UL OFF_CMD_RING_SIZE 4 16UL
PvgMmio.mmioWriteAtPc bootPvg 0xFFFFFE0007200008UL OFF_COMP_RING_IPA_LO 8 (rawGuestIpa bCompIpa)
PvgMmio.mmioWriteAtPc bootPvg 0xFFFFFE000720000CUL OFF_COMP_RING_SIZE 4 16UL
PvgMmio.mmioWriteAtPc bootPvg 0xFFFFFE0007200010UL OFF_INT_MASK 4 7UL
PvgMmio.mmioWriteAtPc bootPvg 0xFFFFFE0007200014UL OFF_CTRL 4 (uint64 (PVG_CTRL_ENABLE_RING ||| PVG_CTRL_ENABLE_IRQ))

// Descriptor 0: Create boot IOSurface #1
let bSurf = Array.zeroCreate<byte> 32
putU32Le bSurf 0 1920u; putU32Le bSurf 4 1080u; putU32Le bSurf 8 (1920u * 4u); putU32Le bSurf 12 80u
putU64Le bSurf 16 (bootRamBase + 0x80000UL); putU64Le bSurf 24 0x10000UL
bootDma.WriteBytes bPayIpa bSurf 0 32 |> ignore
let d0 = Array.zeroCreate<byte> 32
putU32Le d0 0 1u; putU32Le d0 4 OP_CREATE_IOSURFACE; putU32Le d0 8 1u; putU64Le d0 16 (rawGuestIpa bPayIpa); putU32Le d0 24 32u
bootDma.WriteBytes bCmdIpa d0 0 32 |> ignore

// Descriptor 1: Submit boot AIR shader
let bAir = [| 0x4Duy; 0x54uy; 0x4Cuy; 0x42uy; 0x02uy; 0x00uy; 0x01uy; 0x00uy |]
let bAirIpa = addGuestIpa bPayIpa 64UL
bootDma.WriteBytes bAirIpa bAir 0 bAir.Length |> ignore
let d1 = Array.zeroCreate<byte> 32
putU32Le d1 0 2u; putU32Le d1 4 OP_SUBMIT_SHADER_LIB; putU32Le d1 8 1u; putU64Le d1 16 (rawGuestIpa bAirIpa); putU32Le d1 24 (uint32 bAir.Length)
bootDma.WriteBytes (addGuestIpa bCmdIpa 32UL) d1 0 32 |> ignore

// Descriptor 2: Present boot framebuffer
let d2 = Array.zeroCreate<byte> 32
putU32Le d2 0 3u; putU32Le d2 4 OP_PRESENT_SURFACE; putU32Le d2 8 1u; putU32Le d2 12 0u
bootDma.WriteBytes (addGuestIpa bCmdIpa 64UL) d2 0 32 |> ignore

PvgMmio.mmioWriteAtPc bootPvg 0xFFFFFE0007200020UL OFF_CMD_RING_TAIL 4 3UL
PvgMmio.mmioWriteAtPc bootPvg 0xFFFFFE0007200024UL OFF_DOORBELL 4 1UL
checkEq "E2E vAIC delivers PVG IRQ 5" ((VAicFull.EVENT_TYPE_HW <<< 16) ||| 5u) (VAicFull.mmioRead bootAic 0 VAicFull.AIC1_EVENT)

let bootTraceBlob = PvgMmio.exportTraceBytes bootTraceRec
let bootReplayLog, bootReplayFe = createRecordingFrontend ()
match PvgReplayer.replayBinary bootTraceBlob bootReplayFe with
| TraceOk r ->
    checkEq "E2E boot PVG-TRACE replay failures=0" 0 r.FrontendFailures
    checkEq "E2E boot PVG-TRACE replay matches live" (Seq.toList bootPvgLiveLog) (Seq.toList bootReplayLog)
| TraceErr e -> check (sprintf "E2E boot PVG-TRACE replay failed: %A" e) false

// ============================================================================
// 6. Live-Verified Apple `_PGDevice` (0x1000..0x1234) & `PGIOSurfaceHostDevice`
//    (0x1000..0x1030) MMIO Register & Handshake Alignment Tests
// ============================================================================
let pgTestRam, pgTestDma = createMockGuestRam 0x70000000UL 0x10000
let pgTestLog, pgTestFe = createRecordingFrontend ()
let pgTestRec = PvgMmio.createRecorder (PvgMmio.createMemoryByteStore 32768)
let mutable pgTestClk = 5000UL
let pgTestDev =
    PvgMmio.create {
        Dma = pgTestDma
        RaiseIrq = fun () -> ()
        ReadClock = fun () -> pgTestClk <- pgTestClk + 10UL; pgTestClk
        Frontend = pgTestFe
        TraceRecorder = Some pgTestRec
        DisplayWidth = 1920u
        DisplayHeight = 1080u
        DisplayScale = 2u
    }

// Real Apple _PGDevice binaryVersion negotiation (1..6 -> bit 31 ACK; 0 / >=10 rejected)
PvgMmio.mmioWrite pgTestDev PG_REG_BINARY_VERSION 4 6UL
checkEq "PGDevice binaryVersion=6 ACKed with bit 31" 0x80000006UL (PvgMmio.mmioRead pgTestDev PG_REG_BINARY_VERSION 4)
PvgMmio.mmioWrite pgTestDev PG_REG_BINARY_VERSION 4 10UL
checkEq "PGDevice binaryVersion=10 rejected (no bit 31)" 10UL (PvgMmio.mmioRead pgTestDev PG_REG_BINARY_VERSION 4)
PvgMmio.mmioWrite pgTestDev PG_REG_BINARY_VERSION 4 1UL
checkEq "PGDevice binaryVersion=1 ACKed with bit 31" 0x80000001UL (PvgMmio.mmioRead pgTestDev PG_REG_BINARY_VERSION 4)

// Real Apple _PGDevice RootPage + FIFO setup + Display / EFI registers
PvgMmio.mmioWrite pgTestDev PG_REG_ROOT_PAGE 4 0x70000UL
checkEq "PGDevice RootPage latches PFN" 0x70000UL (PvgMmio.mmioRead pgTestDev PG_REG_ROOT_PAGE 4)
PvgMmio.mmioWrite pgTestDev PG_REG_FIFO_BASE_PAGE 4 0x70010UL
PvgMmio.mmioWrite pgTestDev PG_REG_FIFO_LENGTH 4 0x4000UL
PvgMmio.mmioWrite pgTestDev PG_REG_FIFO_START 4 0UL
PvgMmio.mmioWrite pgTestDev PG_REG_ENABLE_FIFO 4 1UL
check "PGDevice enableFifo enables FIFO" pgTestDev.PgFifoEnabled
PvgMmio.mmioWrite pgTestDev PG_REG_FIFO_WRITTEN 4 0x100UL
PvgMmio.mmioWrite pgTestDev PG_REG_WAKE_FIFO 4 0UL
checkEq "PGDevice wakeFifo count=1" 1u pgTestDev.PgFifoWakeCount
checkEq "PGDevice readInterruptFault clean=0" 0UL (PvgMmio.mmioRead pgTestDev PG_REG_READ_INT_FAULT 4)
checkEq "PGDevice fifoFaultOffset clean=0" 0UL (PvgMmio.mmioRead pgTestDev PG_REG_FIFO_FAULT_OFFSET 4)
checkEq "PGDevice guestDisplayPortCount=1" 1UL (PvgMmio.mmioRead pgTestDev PG_REG_GUEST_DISPLAY_PORT_COUNT 4)
PvgMmio.mmioWrite pgTestDev PG_REG_EFI_DISPLAY 4 0UL
PvgMmio.mmioWrite pgTestDev PG_REG_EFI_FB_START 4 0x70020000UL
PvgMmio.mmioWrite pgTestDev PG_REG_EFI_FB_STRIDE 4 7680UL
checkEq "PGDevice EFI FB start readback" 0x70020000UL (PvgMmio.mmioRead pgTestDev PG_REG_EFI_FB_START 4)
checkEq "PGDevice EFI FB stride readback" 7680UL (PvgMmio.mmioRead pgTestDev PG_REG_EFI_FB_STRIDE 4)
PvgMmio.mmioWrite pgTestDev PG_REG_RING_DISPLAY_DOORBELL 4 0UL
checkEq "PGDevice display doorbell fired present" 1u pgTestDev.PgDisplayDoorbellCount

// Real Apple PGIOSurfaceHostDevice Region 1 MMIO (0x1000..0x1030, unmapped = ~0ULL)
checkEq "PGIOSFC status/ver = 1" 1UL (PvgMmio.iosfcMmioRead pgTestDev PGIOSFC_REG_STATUS_VER 8)
checkEq "PGIOSFC unmapped offset = ~0ULL" 0xFFFFFFFFFFFFFFFFUL (PvgMmio.iosfcMmioRead pgTestDev 0x1038 8)
PvgMmio.iosfcMmioWrite pgTestDev PGIOSFC_REG_RING_BASE 8 0x70000000UL
PvgMmio.iosfcMmioWrite pgTestDev PGIOSFC_REG_RING_SIZE 8 0x1000UL
PvgMmio.iosfcMmioWrite pgTestDev PGIOSFC_REG_DESC_BASE 8 0x70004000UL
PvgMmio.iosfcMmioWrite pgTestDev PGIOSFC_REG_RING_HEAD 8 0UL
PvgMmio.iosfcMmioWrite pgTestDev PGIOSFC_REG_RING_TAIL 8 4UL
PvgMmio.iosfcMmioWrite pgTestDev PGIOSFC_REG_WAKE_DOORBELL 8 1UL
checkEq "PGIOSFC RingBase readback" 0x70000000UL (PvgMmio.iosfcMmioRead pgTestDev PGIOSFC_REG_RING_BASE 8)
checkEq "PGIOSFC RingSize readback" 0x1000UL (PvgMmio.iosfcMmioRead pgTestDev PGIOSFC_REG_RING_SIZE 8)
checkEq "PGIOSFC DescBase readback" 0x70004000UL (PvgMmio.iosfcMmioRead pgTestDev PGIOSFC_REG_DESC_BASE 8)
checkEq "PGIOSFC RingTail readback" 4UL (PvgMmio.iosfcMmioRead pgTestDev PGIOSFC_REG_RING_TAIL 8)
checkEq "PGIOSFC WakeCount = 1" 1UL pgTestDev.IosfcWakeCount

printfn "test_macos_vmapple_pvg: %d passed, %d failed" passed failed
if failed > 0 then exit 1
